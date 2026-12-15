// ─────────────────────────────────────────────────────────────
// 📽️ DapperProjectionCheckpointStore — 投影 Checkpoint 的 Dapper 实现
// ─────────────────────────────────────────────────────────────
using Dapper;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using PalDDD.Core;
using static PalDDD.Dapper.DapperSqlErrorClassifier;

using PalDDD.Projections;
namespace PalDDD.Dapper;

/// <summary>Dapper 投影 checkpoint 存储 — 实现 <see cref="IProjectionCheckpointStore"/>。</summary>
public sealed class DapperProjectionCheckpointStore : IProjectionCheckpointStore, IResumableProjectionCheckpointStore, IProjectionLeaseRenewalStore, IProjectionStartStateStore
{
    private readonly DbConnection _connection;
    private readonly DbTransaction? _transaction;
    /// <summary>生效事务（二轮评审 T5）：显式构造参数优先，否则查同连接 DapperUnitOfWork
    /// 的 ambient 活动事务——DI 解析的 Store（构造时无事务）也能参与 UoW 事务边界。</summary>
    private DbTransaction? Tx => _transaction ?? DapperAmbientTransaction.TryGet(_connection);

    private readonly string _insertSql;
    private readonly DapperDbType _dbType;

    /// <param name="transaction">可选共享事务（用于 UnitOfWork 模式）。</param>
    /// <param name="dbType">数据库方言（选择 INSERT 语法与时间参数格式）。
    /// v33 P3 声明：默认 Sqlite 仅为既有直连调用方兼容；非 SQLite 用户必须显式传 dbType
    ///（PG 报类型错误可见，MySQL 静默时差混存）。</param>
    public DapperProjectionCheckpointStore(
        DbConnection connection,
        DapperDbType dbType = DapperDbType.Sqlite,
        DbTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        DapperConnectionGuard.Validate(connection, dbType);
        _connection = connection;
        _transaction = transaction;
        _insertSql = dbType == DapperDbType.MySql ? InsertMySql : InsertDefault;
        _dbType = dbType;
    }

    public async ValueTask<ProjectionCheckpoint?> GetAsync(
        string projectionName,
        string sourceName,
        string position,
        CancellationToken ct = default)
    {
        ValidateKeyParts(projectionName, sourceName, position);
        var connection = await EnsureOpenAsync(ct).ConfigureAwait(false);
        return await GetCoreAsync(connection, Tx, projectionName, sourceName, position, ct).ConfigureAwait(false);
    }

    private static async ValueTask<ProjectionCheckpoint?> GetCoreAsync(
        DbConnection connection,
        DbTransaction? tx,
        string projectionName,
        string sourceName,
        string position,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await connection.QueryFirstOrDefaultAsync<ProjectionCheckpointRow>(

                SelectOne,
                new { projectionName, sourceName, position },
                tx).ConfigureAwait(false) is { } row
            ? row.ToCheckpoint()
            : null;
    }

    /// <summary>
    /// T1-07（2026-12-12 审计）：三态启动——先走既有 <see cref="TryStartAsync"/>（语义零变化），
    /// 零结果时回查既有检查点区分「已完成」与「被他人持有」（处理器据此停止本组而不标
    /// Failed，详见 T1-06 的处理器语义）。
    /// </summary>
    public async ValueTask<ProjectionStartResult> TryStartWithOutcomeAsync(
        string projectionName,
        string sourceName,
        string position,
        DateTimeOffset startedAt,
        TimeSpan processingTimeout,
        CancellationToken ct = default)
    {
        var checkpoint = await TryStartAsync(
            projectionName, sourceName, position, startedAt, processingTimeout, ct).ConfigureAwait(false);
        if (checkpoint is not null)
            return new ProjectionStartResult(ProjectionStartOutcome.Started, checkpoint);

        var existing = await GetAsync(projectionName, sourceName, position, ct).ConfigureAwait(false);
        return existing?.Status switch
        {
            ProjectionCheckpointStatus.Completed =>
                new ProjectionStartResult(ProjectionStartOutcome.AlreadyCompleted, null),
            ProjectionCheckpointStatus.Processing =>
                new ProjectionStartResult(ProjectionStartOutcome.HeldByOther, null),
            _ => new ProjectionStartResult(ProjectionStartOutcome.NotReady, null),
        };
    }

    public async ValueTask<ProjectionCheckpoint?> TryStartAsync(
        string projectionName,
        string sourceName,
        string position,
        DateTimeOffset startedAt,
        TimeSpan processingTimeout,
        CancellationToken ct = default)
    {
        ValidateKeyParts(projectionName, sourceName, position);
        // ITM-107 修复：processingTimeout 必须非负——负值使租约即刻过期
        // （leaseUntil = startedAt + timeout < startedAt），僵尸抢占语义失效。
        // 允许 TimeSpan.Zero：租约即刻过期是方言探针"超时接管（timeout=0）可重入"的
        // 合法测试语义（与 DapperInboxStore 同款无正数约束的 Inbox 路径对齐）；
        // 仅禁止负值（leaseUntil 早于 startedAt 的退化状态）。
        // TimeSpan 不实现 INumberBase，用显式比较。
        if (processingTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(processingTimeout), "processingTimeout must not be negative.");
        var leaseUntil = startedAt + processingTimeout;
        var connection = await EnsureOpenAsync(ct).ConfigureAwait(false);
        // D2：整笔取得检查点执行权与游标/未完成区间维护放在同一本地事务（调用方已开事务则并入），
        // 保证崩溃或失败时不会出现「检查点已写但游标未记洞」的不一致状态。
        DbTransaction? ownTx = null;
        var tx = Tx;
        if (tx is null)
        {
            ownTx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            tx = ownTx;
        }
        try
        {
            // R10（2026-12-15 评审）：读取当前代号——新租约对象携带此代号，后续完成/失败/续期
            // 都以「当前代号 == checkpoint.Generation」守卫，重置前的旧租约请求不得确认新代工作。
            var generation = await ReadGenerationAsync(connection, projectionName, sourceName, tx, ct).ConfigureAwait(false);

            // 2026-10-21：PG/SQLite 走单语句 UPSERT + RETURNING。新建、失败重试、租约过期接管
            // 三种“取得执行权”的情形由一条语句判定并落库，零行即 Completed 或租约未过期。
            // 原路径为 INSERT（冲突后）+ 回读 + CAS 更新，冲突侧 3 次往返。
            if (_dbType is DapperDbType.PostgreSql or DapperDbType.Sqlite)
            {
                var atomic = await TryStartAtomicAsync(
                    connection, tx, projectionName, sourceName, position, startedAt, leaseUntil, generation, ct).ConfigureAwait(false);
                if (atomic is not null)
                    await UpdateCursorAfterStartAsync(
                        connection, tx, projectionName, sourceName, position, generation, ct).ConfigureAwait(false);
                await CommitOwnedAsync(ownTx, ct).ConfigureAwait(false);
                return atomic;
            }

            // 三十八轮 P1 回归修复：MySQL 路径 InsertMySql 为普通 INSERT——唯一约束冲突抛
            // MySqlException(1062)，捕获后 inserted=0 转下方 existing 回查分支（Completed 判断/
            // 租约判断/CAS 抢占语义恢复可达）。原 ON DUPLICATE KEY UPDATE revision = revision +
            // inserted == 1 判断在 MySqlConnector 默认 UseAffectedRows=false（found rows）下
            // 冲突时也返回 1，伪造 Processing checkpoint。PG/SQLite（ON CONFLICT DO NOTHING）
            // 冲突不抛异常，此 catch 仅 MySQL 可达。
            int inserted;
            try
            {
                inserted = await connection.ExecuteAsync(

                        _insertSql,
                        // 2026-09-14 CI 修复：枚举参数显式 int 化——Dapper.AOT 生成拦截器把枚举
                        // 直传驱动，PG 拒绝（InvalidCastException: Writing values of
                        // 'ProjectionCheckpointStatus' is not supported）；经典路径驱动容忍，
                        // 本地盲区（DialectProbe 本地 Skip + 探针未覆盖 Checkpoint）由 CI 容器暴露。
                        // 对齐全 Store 既有模式（Saga `(int)state.Status` 等）。
                        new { projectionName, sourceName, position, status = (int)ProjectionCheckpointStatus.Processing, startedAt = ToTimeParam(startedAt), leaseUntil = ToTimeParam(leaseUntil) },
                        tx).ConfigureAwait(false);
            }
            catch (DbException ex) when (_dbType == DapperDbType.MySql && IsUniqueConstraintViolation(ex))
            {
                inserted = 0; // 唯一约束冲突——记录已存在，非错误
            }
            if (inserted == 1)
            {
                var created = new ProjectionCheckpoint(
                    projectionName,
                    sourceName,
                    position,
                    ProjectionCheckpointStatus.Processing,
                    startedAt)
                {
                    Generation = generation
                };
                created.MarkProcessing(startedAt, processingTimeout);
                await UpdateCursorAfterStartAsync(
                    connection, tx, projectionName, sourceName, position, generation, ct).ConfigureAwait(false);
                await CommitOwnedAsync(ownTx, ct).ConfigureAwait(false);
                return created;
            }

            var existing = await GetCoreAsync(connection, tx, projectionName, sourceName, position, ct).ConfigureAwait(false);
            if (existing is null || existing.Status == ProjectionCheckpointStatus.Completed)
            {
                await CommitOwnedAsync(ownTx, ct).ConfigureAwait(false);
                return null;
            }

            if (existing.Status == ProjectionCheckpointStatus.Processing && existing.LeaseUntil > startedAt)
            {
                await CommitOwnedAsync(ownTx, ct).ConfigureAwait(false);
                return null;
            }

            var rows = await connection.ExecuteAsync(

                    MarkProcessing,
                    new
                    {
                        projectionName,
                        sourceName,
                        position,
                        startedAt = ToTimeParam(startedAt),
                        leaseUntil = ToTimeParam(leaseUntil),
                        revision = existing.Revision
                    },
                    tx).ConfigureAwait(false);

            if (rows == 0)
            {
                await CommitOwnedAsync(ownTx, ct).ConfigureAwait(false);
                return null;
            }

            // R10：接管后的租约对象携带当前代号（Rehydrate 拷贝现有字段 + 代号后 MarkProcessing）。
            var successor = ProjectionCheckpoint.Rehydrate(
                existing.ProjectionName,
                existing.SourceName,
                existing.Position,
                existing.Status,
                existing.UpdatedAt,
                existing.LeaseUntil,
                existing.Revision,
                existing.Error,
                generation);
            successor.MarkProcessing(startedAt, processingTimeout);
            await UpdateCursorAfterStartAsync(
                connection, tx, projectionName, sourceName, position, generation, ct).ConfigureAwait(false);
            await CommitOwnedAsync(ownTx, ct).ConfigureAwait(false);
            return successor;
        }
        finally
        {
            if (ownTx is not null)
                await ownTx.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// PG/SQLite 原子取得检查点执行权：INSERT 与条件 UPDATE 合一，返回 revision 即成功。
    /// 条件与逐语句路径逐条等价：Completed（1）不再翻转；Processing（0）仅在租约过期时接管；
    /// Failed（2）可重试。
    /// </summary>
    private async ValueTask<ProjectionCheckpoint?> TryStartAtomicAsync(
        DbConnection connection,
        DbTransaction? tx,
        string projectionName,
        string sourceName,
        string position,
        DateTimeOffset startedAt,
        DateTimeOffset leaseUntil,
        long generation,
        CancellationToken ct)
    {
        var revision = await connection.QueryFirstOrDefaultAsync<long?>(
            UpsertProcessing,
            new
            {
                projectionName,
                sourceName,
                position,
                startedAt = ToTimeParam(startedAt),
                leaseUntil = ToTimeParam(leaseUntil),
                processing = (int)ProjectionCheckpointStatus.Processing,
                completed = (int)ProjectionCheckpointStatus.Completed
            },
            tx).ConfigureAwait(false);

        return revision is { } startedRevision
            ? ProjectionCheckpoint.Rehydrate(
                projectionName,
                sourceName,
                position,
                ProjectionCheckpointStatus.Processing,
                startedAt,
                leaseUntil,
                startedRevision,
                error: null,
                generation)
            : null;
    }

    /// <summary>PG/SQLite 原子取得执行权 SQL（revision 返回即本次成功）。</summary>
    private const string UpsertProcessing = """
        INSERT INTO projection_checkpoints (
            projection_name, source_name, position, status, updated_at, lease_until, revision, error)
        VALUES (@projectionName, @sourceName, @position, @processing, @startedAt, @leaseUntil, 1, NULL)
        ON CONFLICT (projection_name, source_name, position) DO UPDATE
        SET status = @processing,
            updated_at = @startedAt,
            lease_until = @leaseUntil,
            revision = projection_checkpoints.revision + 1,
            error = NULL
        WHERE projection_checkpoints.status <> @completed
          AND (projection_checkpoints.status <> @processing
               OR projection_checkpoints.lease_until IS NULL
               OR projection_checkpoints.lease_until <= @startedAt)
        RETURNING revision
        """;

    public async ValueTask MarkCompletedAsync(
        ProjectionCheckpoint checkpoint,
        DateTimeOffset completedAt,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        var connection = await EnsureOpenAsync(ct).ConfigureAwait(false);
        DbTransaction? ownTx = null;
        var tx = Tx;
        if (tx is null)
        {
            ownTx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            tx = ownTx;
        }
        try
        {
            var rows = await connection.ExecuteAsync(

                    MarkCompleted,
                    new
                    {
                        checkpoint.ProjectionName,
                        checkpoint.SourceName,
                        checkpoint.Position,
                        completedAt = ToTimeParam(completedAt),
                        checkpoint.Revision,
                        checkpoint.Generation
                    },
                    tx).ConfigureAwait(false);
            // P2 修复：乐观并发（WHERE revision=@revision）冲突时 rows=0，DB 状态未变——
            // 不再无条件变更本地对象，避免调用方误以为落库成功（对齐 EFCore 版 detach 语义）
            if (rows > 0)
            {
                await UpdateCursorAfterCompletedAsync(
                    connection, tx, checkpoint.ProjectionName, checkpoint.SourceName,
                    checkpoint.Position, checkpoint.Generation, ct).ConfigureAwait(false);
                await CommitOwnedAsync(ownTx, ct).ConfigureAwait(false);
                checkpoint.MarkCompleted(completedAt);
            }
            else
            {
                await CommitOwnedAsync(ownTx, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (ownTx is not null)
                await ownTx.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask MarkFailedAsync(
        ProjectionCheckpoint checkpoint,
        string failureReason,
        DateTimeOffset failedAt,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(failureReason);
        // v22 B 批：截断兜底——PD24 管线截断族
        // v27 P3（B 片 N2）：守卫前置——原截断先于 null/空白守卫执行，null 输入抛 NRE 而非
        // ArgumentException（对照姊妹 DapperOutboxStore.MarkDead 的守卫在前形态）
        // ITM-638 修复（跨栈契约一致）：Truncate(2040) 改 FailureReason.Normalize——PalORM
        // PalOrmProjectionCheckpointStore.MarkFailedAsync 与 EFCore ProjectionCheckpointDbContext
        // 均走 Normalize（截 MaxLength=2000 + 空白归一 "(no message)"），Dapper 用 2040 使同输入
        // 跨栈存储值分叉；Normalize 内部复用 Truncate（含 UTF-16 代理对守卫），无需另行处理截断。
        failureReason = FailureReason.Normalize(failureReason);

        var connection = await EnsureOpenAsync(ct).ConfigureAwait(false);
        DbTransaction? ownTx = null;
        var tx = Tx;
        if (tx is null)
        {
            ownTx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            tx = ownTx;
        }
        try
        {
            var rows = await connection.ExecuteAsync(

                    MarkFailed,
                    new
                    {
                        checkpoint.ProjectionName,
                        checkpoint.SourceName,
                        checkpoint.Position,
                        failedAt = ToTimeParam(failedAt),
                        error = failureReason,
                        checkpoint.Revision,
                        checkpoint.Generation
                    },
                    tx).ConfigureAwait(false);
            // P2 修复：同 MarkCompletedAsync——并发冲突（rows=0）时不变更本地对象
            if (rows > 0)
            {
                await UpdateCursorAfterFailedAsync(
                    connection, tx, checkpoint.ProjectionName, checkpoint.SourceName,
                    checkpoint.Position, checkpoint.Generation, ct).ConfigureAwait(false);
                await CommitOwnedAsync(ownTx, ct).ConfigureAwait(false);
                checkpoint.MarkFailed(failureReason, failedAt);
            }
            else
            {
                await CommitOwnedAsync(ownTx, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (ownTx is not null)
                await ownTx.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask ResetAsync(
        string projectionName,
        string sourceName,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);

        var connection = await EnsureOpenAsync(ct).ConfigureAwait(false);
        // R10（2026-12-15 评审）：重置 = 删除旧检查点 + 代号递增（同一事务）。旧代遗留的
        // 租约凭证（Revision/Generation）在新代不再匹配任何条件更新。
        var tx = Tx;
        DbTransaction? ownTx = null;
        if (tx is null)
        {
            ownTx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            tx = ownTx;
        }
        try
        {
            await connection.ExecuteAsync(
                Reset,
                new { projectionName, sourceName },
                tx).ConfigureAwait(false);
            // D2：重置同时清空游标与未完成区间（新代从空状态开始，旧代遗留物不污染续读）。
            await connection.ExecuteAsync(
                CursorDeleteIncompleteAll,
                new { projectionName, sourceName },
                tx).ConfigureAwait(false);
            await connection.ExecuteAsync(
                CursorDelete,
                new { projectionName, sourceName },
                tx).ConfigureAwait(false);
            var bumpSql = _dbType == DapperDbType.MySql ? BumpEpochMySql : BumpEpochUpsert;
            await connection.ExecuteAsync(
                bumpSql,
                new { projectionName, sourceName },
                tx).ConfigureAwait(false);
            if (ownTx is not null)
                await ownTx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (ownTx is not null)
                await ownTx.DisposeAsync().ConfigureAwait(false);
        }
    }

    // ─────────────────────────────────────────────────────────────
    // D1/D2 持久化连续完成游标：按 (投影, 源) 主键读游标；未完成区间单独存表
    // ─────────────────────────────────────────────────────────────

    private static async ValueTask CommitOwnedAsync(DbTransaction? ownTx, CancellationToken ct)
    {
        if (ownTx is not null)
            await ownTx.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async ValueTask<ProjectionCursorRow?> GetCursorRowAsync(
        DbConnection connection,
        DbTransaction? tx,
        string projectionName,
        string sourceName,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await connection.QueryFirstOrDefaultAsync<ProjectionCursorRow>(
            CursorSelect,
            new { projectionName, sourceName },
            tx).ConfigureAwait(false);
    }

    private async ValueTask<(ProjectionCursorRow Cursor, bool Initialized)> EnsureCursorAsync(
        DbConnection connection,
        DbTransaction? tx,
        string projectionName,
        string sourceName,
        long generation,
        CancellationToken ct)
    {
        var cursor = await GetCursorRowAsync(connection, tx, projectionName, sourceName, ct).ConfigureAwait(false);
        if (cursor is not null && cursor.Generation == generation)
            return (cursor, false);

        if (cursor is not null)
        {
            await connection.ExecuteAsync(
                CursorDeleteIncompleteAll, new { projectionName, sourceName }, tx).ConfigureAwait(false);
            await connection.ExecuteAsync(
                CursorDelete, new { projectionName, sourceName }, tx).ConfigureAwait(false);
        }

        var castType = CursorCastType;
        var textType = CursorTextType;
        var invalidExpr = _dbType == DapperDbType.PostgreSql
            ? "COALESCE(SUM(CASE WHEN position !~ '^[[:space:]]*([+-]?[0-9]+)[[:space:]]*$' THEN 1 ELSE 0 END), 0)"
            : $"COALESCE(SUM(CASE WHEN CAST(CAST(position AS {castType}) AS {textType}) <> position THEN 1 ELSE 0 END), 0)";
        var invalidSql = $"SELECT {invalidExpr} FROM projection_checkpoints WHERE projection_name=@projectionName AND source_name=@sourceName";
        long invalid;
        if (_dbType == DapperDbType.PostgreSql)
        {
            try
            {
#pragma warning disable S2077 // invalidSql 由方言常量构造，值侧参数化
                invalid = await connection.QueryFirstOrDefaultAsync<long?>(
                    invalidSql, new { projectionName, sourceName }, tx).ConfigureAwait(false) ?? 0;
#pragma warning restore S2077
            }
            catch (DbException ex) when (IsPositionCastFailure(ex))
            {
                invalid = 1; // PG 非数值 CAST 直接抛 22P02/22007——按脏数据回退
            }
        }
        else
        {
#pragma warning disable S2077 // invalidSql 由方言常量构造，值侧参数化
            invalid = await connection.QueryFirstOrDefaultAsync<long?>(
                invalidSql, new { projectionName, sourceName }, tx).ConfigureAwait(false) ?? 0;
#pragma warning restore S2077
        }

        if (invalid > 0)
        {
            var fallback = new ProjectionCursorRow { Generation = generation, Fallback = 1 };
            await connection.ExecuteAsync(
                InsertCursorSql,
                new
                {
                    projectionName,
                    sourceName,
                    generation,
                    nextPosition = (long?)null,
                    minIncomplete = (long?)null,
                    incompleteCount = 0L,
                    fallback = 1
                },
                tx).ConfigureAwait(false);
            return (fallback, true);
        }

        var aggregateSql = $"SELECT MIN(CASE WHEN status <> 1 THEN CAST(position AS {castType}) END) AS MinIncomplete, MAX(CASE WHEN status = 1 THEN CAST(position AS {castType}) END) AS MaxCompleted FROM projection_checkpoints WHERE projection_name=@projectionName AND source_name=@sourceName";
        CursorAggregateRow? aggregate;
        try
        {
#pragma warning disable S2077 // aggregateSql 由方言常量构造，值侧参数化
            aggregate = await connection.QueryFirstOrDefaultAsync<CursorAggregateRow>(
                aggregateSql, new { projectionName, sourceName }, tx).ConfigureAwait(false);
#pragma warning restore S2077
        }
        catch (DbException ex) when (IsPositionCastFailure(ex))
        {
            // PG 的 CAST 遇非数值 position 直接抛 22P02/22007——回退游标，续读取旧聚合路径。
            var fallback = new ProjectionCursorRow { Generation = generation, Fallback = 1 };
            await connection.ExecuteAsync(
                InsertCursorSql,
                new
                {
                    projectionName,
                    sourceName,
                    generation,
                    nextPosition = (long?)null,
                    minIncomplete = (long?)null,
                    incompleteCount = 0L,
                    fallback = 1
                },
                tx).ConfigureAwait(false);
            return (fallback, true);
        }
        long? minIncomplete = aggregate?.MinIncomplete;
        long? nextPosition = aggregate?.MaxCompleted is { } maxCompleted ? maxCompleted + 1 : null;
        await connection.ExecuteAsync(
            InsertIncompleteFromCheckpointsSql,
            new { projectionName, sourceName, generation },
            tx).ConfigureAwait(false);
        var incompleteCount = await connection.QueryFirstOrDefaultAsync<long?>(
            CountIncompleteSql,
            new { projectionName, sourceName, generation },
            tx).ConfigureAwait(false) ?? 0;
        var created = new ProjectionCursorRow
        {
            Generation = generation,
            NextPosition = nextPosition,
            MinIncomplete = minIncomplete,
            IncompleteCount = incompleteCount,
            Fallback = 0
        };
        await connection.ExecuteAsync(
            InsertCursorSql,
            new
            {
                projectionName,
                sourceName,
                generation,
                nextPosition,
                minIncomplete,
                incompleteCount,
                fallback = 0
            },
            tx).ConfigureAwait(false);
        return (created, true);
    }

    private async ValueTask UpdateCursorAfterStartAsync(
        DbConnection connection,
        DbTransaction? tx,
        string projectionName,
        string sourceName,
        string position,
        long generation,
        CancellationToken ct)
    {
        var (cursor, initialized) = await EnsureCursorAsync(
            connection, tx, projectionName, sourceName, generation, ct).ConfigureAwait(false);
        if (initialized || cursor.Fallback != 0)
            return;
        if (!TryParsePosition(position, out var value))
        {
            await SetCursorFallbackAsync(connection, tx, projectionName, sourceName, generation, ct).ConfigureAwait(false);
            return;
        }
        await AddIncompleteAsync(connection, tx, projectionName, sourceName, generation, value, cursor, ct).ConfigureAwait(false);
    }

    private async ValueTask UpdateCursorAfterFailedAsync(
        DbConnection connection,
        DbTransaction? tx,
        string projectionName,
        string sourceName,
        string position,
        long generation,
        CancellationToken ct)
    {
        var (cursor, initialized) = await EnsureCursorAsync(
            connection, tx, projectionName, sourceName, generation, ct).ConfigureAwait(false);
        if (initialized || cursor.Fallback != 0)
            return;
        if (!TryParsePosition(position, out var value))
        {
            await SetCursorFallbackAsync(connection, tx, projectionName, sourceName, generation, ct).ConfigureAwait(false);
            return;
        }
        await AddIncompleteAsync(connection, tx, projectionName, sourceName, generation, value, cursor, ct).ConfigureAwait(false);
    }

    private async ValueTask UpdateCursorAfterCompletedAsync(
        DbConnection connection,
        DbTransaction? tx,
        string projectionName,
        string sourceName,
        string position,
        long generation,
        CancellationToken ct)
    {
        var (cursor, initialized) = await EnsureCursorAsync(
            connection, tx, projectionName, sourceName, generation, ct).ConfigureAwait(false);
        if (initialized || cursor.Fallback != 0)
            return;
        if (!TryParsePosition(position, out var value))
        {
            await SetCursorFallbackAsync(connection, tx, projectionName, sourceName, generation, ct).ConfigureAwait(false);
            return;
        }

        var deleted = await connection.ExecuteAsync(
            DeleteIncompletePointSql,
            new { projectionName, sourceName, generation, position = value },
            tx).ConfigureAwait(false);
        var count = cursor.IncompleteCount;
        var min = cursor.MinIncomplete;
        if (deleted > 0)
        {
            count = Math.Max(0, count - 1);
            if (min == value)
            {
                min = count == 0
                    ? null
                    : await connection.QueryFirstOrDefaultAsync<long?>(
                        SelectMinIncompleteSql,
                        new { projectionName, sourceName, generation },
                        tx).ConfigureAwait(false);
            }
        }
        var next = value + 1;
        var nextPosition = cursor.NextPosition is { } current && current >= next ? current : next;
        await connection.ExecuteAsync(
            UpdateCursorAfterCompletedSql,
            new
            {
                projectionName,
                sourceName,
                generation,
                nextPosition,
                minIncomplete = min,
                incompleteCount = count
            },
            tx).ConfigureAwait(false);
    }

    private async ValueTask AddIncompleteAsync(
        DbConnection connection,
        DbTransaction? tx,
        string projectionName,
        string sourceName,
        long generation,
        long position,
        ProjectionCursorRow cursor,
        CancellationToken ct)
    {
        var inserted = await connection.ExecuteAsync(
            InsertIncompletePointSql,
            new { projectionName, sourceName, generation, position },
            tx).ConfigureAwait(false);
        if (inserted <= 0)
            return;
        var count = cursor.IncompleteCount + 1;
        var min = cursor.MinIncomplete is { } current && current <= position ? current : position;
        await connection.ExecuteAsync(
            UpdateCursorAfterAddSql,
            new
            {
                projectionName,
                sourceName,
                generation,
                incompleteCount = count,
                minIncomplete = min
            },
            tx).ConfigureAwait(false);
    }

    private static async ValueTask SetCursorFallbackAsync(
        DbConnection connection,
        DbTransaction? tx,
        string projectionName,
        string sourceName,
        long generation,
        CancellationToken ct)
    {
        await connection.ExecuteAsync(
            SetCursorFallbackSql,
            new { projectionName, sourceName, generation },
            tx).ConfigureAwait(false);
    }

    private string CursorCastType => _dbType switch
    {
        DapperDbType.PostgreSql => "BIGINT",
        DapperDbType.MySql => "SIGNED",
        _ => "INTEGER",
    };

    private string CursorTextType => _dbType == DapperDbType.MySql ? "CHAR" : "TEXT";

    private static bool TryParsePosition(string position, out long value)
        => long.TryParse(position, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out value);

    private string InsertCursorSql => _dbType == DapperDbType.MySql
        ? """
          INSERT INTO projection_checkpoint_cursors
              (projection_name, source_name, generation, next_position, min_incomplete, incomplete_count, fallback)
          VALUES (@projectionName, @sourceName, @generation, @nextPosition, @minIncomplete, @incompleteCount, @fallback)
          ON DUPLICATE KEY UPDATE
              generation = VALUES(generation),
              next_position = VALUES(next_position),
              min_incomplete = VALUES(min_incomplete),
              incomplete_count = VALUES(incomplete_count),
              fallback = VALUES(fallback)
          """
        : """
          INSERT INTO projection_checkpoint_cursors
              (projection_name, source_name, generation, next_position, min_incomplete, incomplete_count, fallback)
          VALUES (@projectionName, @sourceName, @generation, @nextPosition, @minIncomplete, @incompleteCount, @fallback)
          ON CONFLICT (projection_name, source_name) DO UPDATE SET
              generation = excluded.generation,
              next_position = excluded.next_position,
              min_incomplete = excluded.min_incomplete,
              incomplete_count = excluded.incomplete_count,
              fallback = excluded.fallback
          """;

    private string InsertIncompletePointSql => _dbType == DapperDbType.MySql
        ? """
          INSERT IGNORE INTO projection_checkpoint_incomplete_ranges
              (projection_name, source_name, generation, start_position, end_position)
          VALUES (@projectionName, @sourceName, @generation, @position, @position)
          """
        : """
          INSERT INTO projection_checkpoint_incomplete_ranges
              (projection_name, source_name, generation, start_position, end_position)
          VALUES (@projectionName, @sourceName, @generation, @position, @position)
          ON CONFLICT (projection_name, source_name, generation, start_position) DO NOTHING
          """;

    private string InsertIncompleteFromCheckpointsSql
    {
        get
        {
            var castType = CursorCastType;
            var select = $"SELECT projection_name, source_name, @generation, CAST(position AS {castType}), CAST(position AS {castType}) FROM projection_checkpoints WHERE projection_name=@projectionName AND source_name=@sourceName AND status <> 1";
            return _dbType == DapperDbType.MySql
                ? $"INSERT IGNORE INTO projection_checkpoint_incomplete_ranges (projection_name, source_name, generation, start_position, end_position) {select}"
                : $"INSERT INTO projection_checkpoint_incomplete_ranges (projection_name, source_name, generation, start_position, end_position) {select} ON CONFLICT (projection_name, source_name, generation, start_position) DO NOTHING";
        }
    }

    private const string CursorSelect = """
        SELECT generation AS Generation,
               next_position AS NextPosition,
               min_incomplete AS MinIncomplete,
               incomplete_count AS IncompleteCount,
               fallback AS Fallback
        FROM projection_checkpoint_cursors
        WHERE projection_name = @projectionName AND source_name = @sourceName
        """;

    private const string CursorDelete = """
        DELETE FROM projection_checkpoint_cursors
        WHERE projection_name = @projectionName AND source_name = @sourceName
        """;

    private const string CursorDeleteIncompleteAll = """
        DELETE FROM projection_checkpoint_incomplete_ranges
        WHERE projection_name = @projectionName AND source_name = @sourceName
        """;

    private const string CountIncompleteSql = """
        SELECT COUNT(*) FROM projection_checkpoint_incomplete_ranges
        WHERE projection_name = @projectionName AND source_name = @sourceName AND generation = @generation
        """;

    private const string DeleteIncompletePointSql = """
        DELETE FROM projection_checkpoint_incomplete_ranges
        WHERE projection_name = @projectionName AND source_name = @sourceName
          AND generation = @generation AND start_position = @position
        """;

    private const string SelectMinIncompleteSql = """
        SELECT MIN(start_position) FROM projection_checkpoint_incomplete_ranges
        WHERE projection_name = @projectionName AND source_name = @sourceName AND generation = @generation
        """;

    private const string UpdateCursorAfterAddSql = """
        UPDATE projection_checkpoint_cursors
        SET incomplete_count = @incompleteCount, min_incomplete = @minIncomplete
        WHERE projection_name = @projectionName AND source_name = @sourceName AND generation = @generation
        """;

    private const string UpdateCursorAfterCompletedSql = """
        UPDATE projection_checkpoint_cursors
        SET next_position = @nextPosition,
            min_incomplete = @minIncomplete,
            incomplete_count = @incompleteCount
        WHERE projection_name = @projectionName AND source_name = @sourceName AND generation = @generation
        """;

    private const string SetCursorFallbackSql = """
        UPDATE projection_checkpoint_cursors
        SET fallback = 1
        WHERE projection_name = @projectionName AND source_name = @sourceName AND generation = @generation
        """;

    [SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes",
        Justification = "Dapper 运行时通过 AOT 拦截器/物化管线实例化此 DTO。")]
    internal sealed class ProjectionCursorRow
    {
        public long Generation { get; set; }
        public long? NextPosition { get; set; }
        public long? MinIncomplete { get; set; }
        public long IncompleteCount { get; set; }
        public int Fallback { get; set; }
    }

    [SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes",
        Justification = "Dapper 运行时通过 AOT 拦截器/物化管线实例化此 DTO。")]
    internal sealed class CursorAggregateRow
    {
        public long? MinIncomplete { get; set; }
        public long? MaxCompleted { get; set; }
    }

    /// <summary>R10：读取 (投影, 源) 当前代号；无行时 0。</summary>
    private static async ValueTask<long> ReadGenerationAsync(
        DbConnection connection,
        string projectionName,
        string sourceName,
        DbTransaction? tx,
        CancellationToken ct)
    {
        var value = await connection.QueryFirstOrDefaultAsync<long?>(
            ReadGeneration,
            new { projectionName, sourceName },
            tx).ConfigureAwait(false);
        return value ?? 0;
    }

    /// <summary>增量回放续读位置（R6/P0-3，ADR-028）——单语句聚合（方言 CAST position 为数值）：
    /// MIN(非 Completed 位置) / 无洞时 MAX(位置)+1 / 无行 null 三态；数值 CAST 失败（PG 对非数值
    /// 串抛错）按优化面回退语义返回 null 走全量回放。语义详见接口 remarks。</summary>
    public async ValueTask<string?> GetResumePositionAsync(
        string projectionName,
        string sourceName,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);

        var connection = await EnsureOpenAsync(ct).ConfigureAwait(false);
        // D2：优先只按主键读取持久游标（扫描量 1 行，不随检查点历史增长）；游标缺失
        //（旧库/手工预置行）或已标记非数值回退时保留旧聚合路径。
        var cursor = await GetCursorRowAsync(connection, Tx, projectionName, sourceName, ct).ConfigureAwait(false);
        if (cursor is not null && cursor.Fallback == 0)
        {
            var fast = cursor.MinIncomplete ?? cursor.NextPosition;
            return fast is { } fastValue
                ? fastValue.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : null;
        }
        return await GetLegacyResumePositionAsync(connection, projectionName, sourceName, ct).ConfigureAwait(false);
    }

    private async ValueTask<string?> GetLegacyResumePositionAsync(
        DbConnection connection,
        string projectionName,
        string sourceName,
        CancellationToken ct)
    {
        var castType = _dbType switch
        {
            DapperDbType.PostgreSql => "BIGINT",
            DapperDbType.MySql => "SIGNED", // MySQL CAST 目标类型为 SIGNED/UNSIGNED（无裸 INTEGER）
            _ => "INTEGER",
        };
        // R11 F4：SQLite/MySQL 的 CAST 对 "99abc" 是截断（99）而非报错，单纯聚合会把
        // 脏位置当数值并返回 max+1，续读跳过 6..99。增加 round-trip 守卫：CAST 结果
        // 再转文本必须与原文逐字相同；任一不匹配即按接口契约回退全量（返回 null）。
        // D1/D2：PG 改为正则守卫 + CASE 包裹 CAST，避免在调用方事务中因 CAST 失败触发
        // 25P02（事务 aborted）；非数值行由 InvalidPositions > 0 直接回退全量。
        var textType = _dbType == DapperDbType.MySql ? "CHAR" : "TEXT";
        var isPg = _dbType == DapperDbType.PostgreSql;
        const string pgNumericPredicate = "position ~ '^[[:space:]]*([+-]?[0-9]+)[[:space:]]*$'";
        var invalidPositionsExpr = isPg
            ? $"COALESCE(SUM(CASE WHEN NOT ({pgNumericPredicate}) THEN 1 ELSE 0 END), 0)"
            : $"COALESCE(SUM(CASE WHEN CAST(CAST(position AS {castType}) AS {textType}) <> position THEN 1 ELSE 0 END), 0)";
        var castPosition = isPg
            ? $"CASE WHEN {pgNumericPredicate} THEN CAST(position AS {castType}) END"
            : $"CAST(position AS {castType})";
        var sql = $"SELECT MIN(CASE WHEN status <> 1 THEN {castPosition} END) AS FirstIncomplete, MAX({castPosition}) AS MaxPosition, {invalidPositionsExpr} AS InvalidPositions FROM projection_checkpoints WHERE projection_name = @projectionName AND source_name = @sourceName";
        try
        {
#pragma warning disable S2077 // sql 由方言常量 castType/textType 构造，值侧参数化
            var row = await connection.QueryFirstOrDefaultAsync<ResumeRow>(
                sql, new { projectionName, sourceName }, Tx).ConfigureAwait(false);
#pragma warning restore S2077
            if (row is null)
                return null; // 理论不可达（聚合恒返一行）——防御性按无行处理
            if (row.InvalidPositions > 0)
                return null; // 非数值/非规范 Position——数值契约外，回退全量
            var resume = row.FirstIncomplete
                ?? (row.MaxPosition is { } max ? max + 1 : (long?)null);
            return resume is { } value
                ? value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : null;
        }
        catch (DbException ex) when (IsPositionCastFailure(ex))
        {
            // R11 F4 + R13 F14：只有 PG 的「非数值 Position → CAST」失败（22P02/22007）
            // 才按脏数据回退全量。原实现 catch 全部 DbException——连接中断/超时/死锁
            // 被误分类成「无可续读位置」并触发全量回放（与 EF 栈已收窄的口径分叉）。
            return null;
        }
    }

    /// <summary>R13 F14：Position CAST 失败判定（与 EF 的 IsPositionCastFailure 同口径）。</summary>
    internal static bool IsPositionCastFailure(DbException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.SqlState is "22P02" or "22007";
    }

    /// <summary>R12 C-02：心跳续租——revision + Processing 守卫，只更新租约/更新时间。</summary>
    public async ValueTask<bool> RenewLeaseAsync(
        ProjectionCheckpoint checkpoint,
        DateTimeOffset now,
        TimeSpan processingTimeout,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (processingTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(processingTimeout), "processingTimeout must not be negative.");
        // MA0015：异常 paramName 指向入参 checkpoint（字段来自它），不指向字段本身。
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpoint.ProjectionName, nameof(checkpoint));
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpoint.SourceName, nameof(checkpoint));
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpoint.Position, nameof(checkpoint));

        var connection = await EnsureOpenAsync(ct).ConfigureAwait(false);
        var affected = await connection.ExecuteAsync(
            """
            UPDATE projection_checkpoints
            SET lease_until = @leaseUntil, updated_at = @now
            WHERE projection_name = @projectionName AND source_name = @sourceName AND position = @position
              AND revision = @revision AND status = @processing
              AND COALESCE((SELECT generation FROM projection_checkpoint_epochs WHERE projection_name = @projectionName AND source_name = @sourceName), 0) = @generation
            """,
            new
            {
                leaseUntil = ToTimeParam(now + processingTimeout),
                now = ToTimeParam(now),
                projectionName = checkpoint.ProjectionName,
                sourceName = checkpoint.SourceName,
                position = checkpoint.Position,
                revision = checkpoint.Revision,
                generation = checkpoint.Generation,
                processing = (int)ProjectionCheckpointStatus.Processing,
            },
            Tx).ConfigureAwait(false);
        if (affected == 0)
            return false;
        return true;
    }

    /// <summary>续读聚合行（Dapper 物化 DTO）。</summary>
    [SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes",
        Justification = "Dapper 运行时通过 AOT 拦截器/物化管线实例化此 DTO。")]
    internal sealed class ResumeRow
    {
        public long? FirstIncomplete { get; set; }
        public long? MaxPosition { get; set; }
        public long InvalidPositions { get; set; }
    }


    // ITM-796（2026-09-19）：IsUniqueConstraintViolation 私有副本收口至
    // DapperSqlErrorClassifier（码集并集）——IL2075 抑制随类迁移，调用点经
    // using static 解析至类成员

    /// <summary>
    /// P2 修复（ToMySqlParameter 接线补齐）：按方言选择时间参数格式。
    /// <para>
    /// P2/P3 修复（十七轮）：返回 <c>object</c>（DateTimeOffset 装箱一次）是刻意的收口防线——
    /// 强类型返回会诱导调用方绕过本方法自行格式化，方言错配（PG text OID / MySQL session tz）
    /// 将重新进入；五 Store 同款声明（Outbox/Inbox/Saga/EventLog/Checkpoint）。装箱开销相对 SQL 执行成本可忽略。
    /// </para>
    /// </summary>
    private object ToTimeParam(DateTimeOffset value)
        => _dbType switch
        {
            DapperDbType.MySql => DapperAotInitializer.ToMySqlParameter(value),
            // P1 修复（八轮评审）：PG 传原生 DateTimeOffset——Npgsql 映射 timestamptz；
            // "O" string 按 text OID 发送，timestamptz <= text 无比较运算符，WHERE 必炸 42883
            DapperDbType.PostgreSql => value,
            _ => DapperAotInitializer.ToSqliteParameter(value)
        };

    private async ValueTask<DbConnection> EnsureOpenAsync(CancellationToken ct = default)
    {
        var connection = _connection;
        if (connection.State != ConnectionState.Open) await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    private static void ValidateKeyParts(string projectionName, string sourceName, string position)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(position);
    }

    private const string SelectOne = """
        SELECT projection_name AS ProjectionName,
               source_name AS SourceName,
               position AS Position,
               status AS Status,
               updated_at AS UpdatedAt,
               lease_until AS LeaseUntil,
               revision AS Revision,
               error AS Error,
               COALESCE((SELECT generation FROM projection_checkpoint_epochs e WHERE e.projection_name = projection_checkpoints.projection_name AND e.source_name = projection_checkpoints.source_name), 0) AS Generation
        FROM projection_checkpoints
        WHERE projection_name = @projectionName
          AND source_name = @sourceName
          AND position = @position
        """;

    private const string InsertDefault = """
        INSERT INTO projection_checkpoints (
            projection_name, source_name, position, status, updated_at, lease_until, revision, error)
        VALUES (@projectionName, @sourceName, @position, @status, @startedAt, @leaseUntil, 1, NULL)
        ON CONFLICT DO NOTHING
        """;

    private const string InsertMySql = """
        INSERT INTO projection_checkpoints (
            projection_name, source_name, position, status, updated_at, lease_until, revision, error)
        VALUES (@projectionName, @sourceName, @position, @status, @startedAt, @leaseUntil, 1, NULL)
        """;

    private const string MarkProcessing = """
        UPDATE projection_checkpoints
        SET status = 0,
            updated_at = @startedAt,
            lease_until = @leaseUntil,
            revision = revision + 1,
            error = NULL
        WHERE projection_name = @projectionName
          AND source_name = @sourceName
          AND position = @position
          AND revision = @revision
          AND status <> 1
        """;

    // v69 勘正：仅 Processing 可完成（对齐 EFCore v53 口径——v62 的 status<>1 允许
    // Failed→Completed 翻转，与 EFCore「Failed/Completed 实例的 MarkCompleted 不再翻转」
    // 注释矛盾；测试 ProjectionCheckpoint_MarkCompleted_FailedSnapshot_DoesNotFlip 锁定）。
    // 说明移出 SQL 字面量：嵌在 `AND status = 0` 的行尾会让后续追加的谓词被数据库静默注释。
    private const string MarkCompleted = """
        UPDATE projection_checkpoints
        SET status = 1,
            updated_at = @completedAt,
            revision = revision + 1,
            error = NULL
        WHERE projection_name = @ProjectionName
          AND source_name = @SourceName
          AND position = @Position
          AND revision = @Revision
          AND status = 0
          AND COALESCE((SELECT generation FROM projection_checkpoint_epochs WHERE projection_name = @ProjectionName AND source_name = @SourceName), 0) = @Generation
        """;

    private const string MarkFailed = """
        UPDATE projection_checkpoints
        SET status = 2,
            updated_at = @failedAt,
            revision = revision + 1,
            error = @error
        WHERE projection_name = @ProjectionName
          AND source_name = @SourceName
          AND position = @Position
          AND revision = @Revision
          AND status <> 1
          AND COALESCE((SELECT generation FROM projection_checkpoint_epochs WHERE projection_name = @ProjectionName AND source_name = @SourceName), 0) = @Generation
        """;

    private const string Reset = """
        DELETE FROM projection_checkpoints
        WHERE projection_name = @projectionName
          AND source_name = @sourceName
        """;

    /// <summary>R10：读取 (投影, 源) 当前代号。</summary>
    private const string ReadGeneration = """
        SELECT generation FROM projection_checkpoint_epochs
        WHERE projection_name = @projectionName AND source_name = @sourceName
        """;

    /// <summary>R10：代号递增（SQLite/PG）。</summary>
    private const string BumpEpochUpsert = """
        INSERT INTO projection_checkpoint_epochs (projection_name, source_name, generation)
        VALUES (@projectionName, @sourceName, 1)
        ON CONFLICT (projection_name, source_name)
        DO UPDATE SET generation = projection_checkpoint_epochs.generation + 1
        """;

    /// <summary>R10：代号递增（MySQL）。</summary>
    private const string BumpEpochMySql = """
        INSERT INTO projection_checkpoint_epochs (projection_name, source_name, generation)
        VALUES (@projectionName, @sourceName, 1)
        ON DUPLICATE KEY UPDATE generation = generation + 1
        """;

    [SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes",
        Justification = "Dapper 运行时通过 AOT 拦截器/物化管线实例化此 DTO 用于 QueryFirstOrDefaultAsync<ProjectionCheckpointRow> 物化。")]
    internal sealed class ProjectionCheckpointRow
    {
        public string ProjectionName { get; set; } = "";
        public string SourceName { get; set; } = "";
        public string Position { get; set; } = "";
        public ProjectionCheckpointStatus Status { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        // 三十八轮 P3 修复：DB 出现 NULL lease_until 行（手工运维插入等）时非空物化直接抛
        // Dapper 物化异常——改 nullable 并在 ToCheckpoint 兜底 default（当前写入路径不产生
        // NULL，此为防御性容错）
        public DateTimeOffset? LeaseUntil { get; set; }
        public long Revision { get; set; }
        public string? Error { get; set; }
        public long Generation { get; set; }

        public ProjectionCheckpoint ToCheckpoint()
            => ProjectionCheckpoint.Rehydrate(
                ProjectionName,
                SourceName,
                Position,
                Status,
                UpdatedAt,
                LeaseUntil ?? default,
                Revision,
                Error,
                Generation);
    }

}
