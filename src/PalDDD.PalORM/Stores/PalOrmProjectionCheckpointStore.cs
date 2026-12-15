using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using PalORM;
using PalDDD.Core;
using PalDDD.Projections;

namespace PalDDD.PalORM.Stores;

/// <summary>
/// Projection Checkpoint Store 的 PalORM 实现 —— 双泛型核心基类（全程手写 SQL）。
/// <para>
/// <b>复合主键限制</b>：表 <c>projection_checkpoints</c> 是三列复合主键 —— PALORM019 拒绝实体注册。
/// <see cref="GetAsync"/> 用 <see cref="DbDataReader"/> 手动映射（QueryFirstAsync 对未注册类型返回空对象）。
/// </para>
/// <para>
/// <b>时间戳读取（ITM-242）</b>：MySQL DATETIME 回读的 DateTime Kind=Unspecified，隐式
/// DateTime→DateTimeOffset 转换对 Unspecified 套<b>本地时区偏移</b>（探针实测 -8h 累积回拨）。
/// <see cref="GetAsync"/> 统一 <see cref="DateTime.SpecifyKind"/>(Utc) 使隐式转换套 offset 0
///（Npgsql timestamptz / SQLite 带偏移文本均返回 Kind=Utc，幂等无害）。
/// </para>
/// <para>
/// <b>raw command 事务（ITM-243）</b>：手动 reader 查询经 <see cref="CreateRawCommand"/> 创建命令并挂接
/// <c>PalOrmAmbientTransaction</c>（IUnitOfWork 事务边界 Session 键控传导）——MySQL 活动事务下
/// 未挂 cmd.Transaction 的命令抛 InvalidOperationException（MySqlConnector 严格校验）。
/// </para>
/// </summary>
public class PalOrmProjectionCheckpointStore<TProvider> : IProjectionCheckpointStore, IResumableProjectionCheckpointStore, IProjectionLeaseRenewalStore, IProjectionStartStateStore
    where TProvider : IDbProvider
{
    [SuppressMessage("Performance", "CA1051:Do not declare visible instance fields",
        Justification = "框架库基类 —— 派生类需直接访问 Session。")]
    protected readonly DataSession<TProvider> Session;

    /// <summary>
    /// T1-08（2026-12-12 审计）：可选会话工厂——续租走独立会话，避免与 handler 共享
    /// 同一 <see cref="DataSession{TProvider}"/> 的连接/环境事务（并发命令冲突会使续租
    /// 失败、租约到期被抢，抵消 R12 C-02 心跳修复的目的）。null = 回落 Session
    /// （旧行为；调用方需自行保证续租与业务写不并发使用同一会话）。
    /// </summary>
    private readonly IDataSessionFactory<TProvider>? _sessionFactory;

    /// <summary>构造 Projection Checkpoint Store（无独立续租会话，回落共享 Session）。</summary>
    public PalOrmProjectionCheckpointStore(DataSession<TProvider> session)
        : this(session, sessionFactory: null)
    {
    }

    /// <summary>构造 Projection Checkpoint Store（可注入独立续租会话工厂，见 <see cref="_sessionFactory"/>）。</summary>
    public PalOrmProjectionCheckpointStore(
        DataSession<TProvider> session,
        IDataSessionFactory<TProvider>? sessionFactory)
    {
        ArgumentNullException.ThrowIfNull(session); // v22 C-1
        Session = session;
        _sessionFactory = sessionFactory;
    }

    /// <inheritdoc />
    public async ValueTask<ProjectionCheckpoint?> GetAsync(
        string projectionName, string sourceName, string position, CancellationToken ct = default)
    {
        // ITM-163 修复：补 key 空白守卫（对齐 DapperProjectionCheckpointStore/InMemoryProjectionCheckpointStore）
        ValidateKeyParts(projectionName, sourceName, position);
        // 复合主键表全程手写 SQL —— GetRawConnection + 手动 reader（QueryFirstAsync 对未注册类型返回空对象）
        // P2/P3 修复（十七轮）：修正矛盾注释——CheckpointRow 投影 DTO 已删除（Models 死代码，Store 从未使用）
        // ITM-243：经 CreateRawCommand 挂接 IUnitOfWork 环境事务
        await using var cmd = CreateRawCommand();
        cmd.CommandText = "SELECT projection_name, source_name, position, status, updated_at, lease_until, revision, error, COALESCE((SELECT generation FROM projection_checkpoint_epochs e WHERE e.projection_name = projection_checkpoints.projection_name AND e.source_name = projection_checkpoints.source_name), 0) FROM projection_checkpoints WHERE projection_name = @p0 AND source_name = @p1 AND position = @p2";
        AddParam(cmd, "@p0", projectionName);
        AddParam(cmd, "@p1", sourceName);
        AddParam(cmd, "@p2", position);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;

        return ProjectionCheckpoint.Rehydrate(
            reader.GetString(0), reader.GetString(1), reader.GetString(2),
            (ProjectionCheckpointStatus)reader.GetInt32(3),
            // v44 P3：updated_at IsDBNull 容错（对齐同 reader lease_until ITM-270 形态；
            // v43 在 IdempotencyStore 补同族容错时本列姊妹漏网——手工运维行 NULL 可达）
            reader.IsDBNull(4) ? default : GetUtc(reader, 4),
            // ITM-270（R41，对齐 DapperProjectionCheckpointStore 三十八轮 P3）：NULL lease_until 行
            // （手工运维插入；Dapper 正式 DDL 的该列可空，跨栈共用表场景 NULL 合法）容错为 default
            // 而非抛 SqlNullValueException——防御性容错，当前 PalORM 写入路径不产生 NULL
            reader.IsDBNull(5) ? default : GetUtc(reader, 5),
            reader.GetInt64(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.GetInt64(8));
    }

    /// <inheritdoc />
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
        string projectionName, string sourceName, string position,
        DateTimeOffset startedAt, TimeSpan processingTimeout, CancellationToken ct = default)
    {
        // ITM-163 修复：补 key 空白守卫（对齐 DapperProjectionCheckpointStore/InMemoryProjectionCheckpointStore）
        ValidateKeyParts(projectionName, sourceName, position);
        // ITM-133 修复：processingTimeout 必须非负（对齐 DapperProjectionCheckpointStore ITM-107 同款）——
        // 负值使 leaseUntil = startedAt + timeout < startedAt，僵尸抢占语义失效
        if (processingTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(processingTimeout), "processingTimeout must not be negative.");
        var leaseUntil = startedAt + processingTimeout;
        var statusProcessing = (int)ProjectionCheckpointStatus.Processing;

        // D2：取得检查点执行权与游标维护同事务（已有 ambient 事务时并入调用方边界）。
        var ambient = PalOrmAmbientTransaction.TryGet(Session);
        DbTransaction? ownTx = null;
        if (ambient is null)
        {
            ownTx = await Session.BeginTransactionAsync(ct: ct).ConfigureAwait(false);
            PalOrmAmbientTransaction.Set(Session, ownTx);
        }
        try
        {
            // R10（2026-12-15 评审）：读取当前代号——新租约对象携带此代号，完成/失败/续期
            // 的条件更新同时比较「当前代号 == checkpoint.Generation」，旧代请求不得确认新代工作。
            var generation = await ReadGenerationAsync(projectionName, sourceName, ct).ConfigureAwait(false);

            // 方言分叉：PG/SQLite 用 ON CONFLICT DO NOTHING；MySQL 用普通 INSERT + 唯一约束冲突异常捕获。
            // 三十八轮 P1 回归修复：三十七轮 A1 的 ON DUPLICATE KEY UPDATE revision = revision +
            // affected > 0 判断在 MySqlConnector 默认 UseAffectedRows=false（found rows）下冲突时也返回 1，
            // 伪造 Processing checkpoint 绕过 Completed 判断/租约判断/CAS 抢占。现对齐 PalOrmIdempotencyStore
            // ITM-228 同款模式：冲突抛 1062 → affected=0 → 回查分支。
            int affected;
            if (TProvider.SupportsReturningClause)
            {
                affected = await Session.ExecuteAsync($"INSERT INTO projection_checkpoints (projection_name, source_name, position, status, updated_at, lease_until, revision, error) VALUES ({projectionName}, {sourceName}, {position}, {statusProcessing}, {startedAt}, {leaseUntil}, 1, NULL) ON CONFLICT DO NOTHING", ct).ConfigureAwait(false);
            }
            else
            {
                try
                {
                    affected = await Session.ExecuteAsync($"INSERT INTO projection_checkpoints (projection_name, source_name, position, status, updated_at, lease_until, revision, error) VALUES ({projectionName}, {sourceName}, {position}, {statusProcessing}, {startedAt}, {leaseUntil}, 1, NULL)", ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (SqlErrorClassifier.IsUniqueKeyViolation(ex))
                {
                    affected = 0; // 唯一约束冲突——记录已存在，非错误
                }
            }

            if (affected > 0)
            {
                var created = ProjectionCheckpoint.Rehydrate(
                    projectionName, sourceName, position,
                    ProjectionCheckpointStatus.Processing, startedAt,
                    leaseUntil, 1, null, generation);
                await UpdateCursorAfterStartAsync(projectionName, sourceName, position, generation, ct).ConfigureAwait(false);
                await CommitOwnedAsync(ownTx, ct).ConfigureAwait(false);
                return created;
            }

            var existing = await GetAsync(projectionName, sourceName, position, ct).ConfigureAwait(false);
            if (existing is null) return null;
            if (existing.Status == ProjectionCheckpointStatus.Completed) return null;
            if (existing.Status == ProjectionCheckpointStatus.Processing && existing.LeaseUntil > startedAt)
                return null;

            var expectedRevision = existing.Revision;
            var statusCompleted = (int)ProjectionCheckpointStatus.Completed;
            affected = await Session.ExecuteAsync(
                $"UPDATE projection_checkpoints SET status = {statusProcessing}, updated_at = {startedAt}, lease_until = {leaseUntil}, revision = revision + 1, error = NULL WHERE projection_name = {projectionName} AND source_name = {sourceName} AND position = {position} AND revision = {expectedRevision} AND status <> {statusCompleted}",
                ct).ConfigureAwait(false);
            if (affected == 0) return null;

            // R10：接管后的租约对象携带当前代号。
            var successor = ProjectionCheckpoint.Rehydrate(
                existing.ProjectionName, existing.SourceName, existing.Position,
                existing.Status, existing.UpdatedAt, existing.LeaseUntil,
                existing.Revision, existing.Error, generation);
            successor.MarkProcessing(startedAt, processingTimeout);
            await UpdateCursorAfterStartAsync(projectionName, sourceName, position, generation, ct).ConfigureAwait(false);
            await CommitOwnedAsync(ownTx, ct).ConfigureAwait(false);
            return successor;
        }
        finally
        {
            if (ownTx is not null)
            {
                try { await ownTx.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is InvalidOperationException or DbException) { /* 事务已失效/已释放 */ }
                Session.UseTransaction(null);
                PalOrmAmbientTransaction.Set(Session, null);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask MarkCompletedAsync(ProjectionCheckpoint checkpoint, DateTimeOffset completedAt, CancellationToken ct = default)
    {
        // ITM-163 修复：补 checkpoint null 守卫（对齐 DapperProjectionCheckpointStore/InMemoryProjectionCheckpointStore）
        ArgumentNullException.ThrowIfNull(checkpoint);
        var expectedRevision = checkpoint.Revision;
        var statusCompleted = (int)ProjectionCheckpointStatus.Completed;

        var ambient = PalOrmAmbientTransaction.TryGet(Session);
        DbTransaction? ownTx = null;
        if (ambient is null)
        {
            ownTx = await Session.BeginTransactionAsync(ct: ct).ConfigureAwait(false);
            PalOrmAmbientTransaction.Set(Session, ownTx);
        }
        try
        {
            var affected = await Session.ExecuteAsync(
                $"UPDATE projection_checkpoints SET status = {statusCompleted}, updated_at = {completedAt}, revision = revision + 1, error = NULL WHERE projection_name = {checkpoint.ProjectionName} AND source_name = {checkpoint.SourceName} AND position = {checkpoint.Position} AND revision = {expectedRevision} AND status = {(int)ProjectionCheckpointStatus.Processing} AND COALESCE((SELECT generation FROM projection_checkpoint_epochs WHERE projection_name = {checkpoint.ProjectionName} AND source_name = {checkpoint.SourceName}), 0) = {checkpoint.Generation}", // v69 勘正：仅 Processing 可完成（对齐 EFCore v53——v62 status<>Completed 允许 Failed 翻转，口径偏宽）
                ct).ConfigureAwait(false);
            // 修复覆盖残留：对齐 Dapper 版同方法（rows>0 才变更本地对象）——
            // 乐观锁冲突时 DB 未变，不假装落库成功
            if (affected > 0)
            {
                await UpdateCursorAfterCompletedAsync(
                    checkpoint.ProjectionName, checkpoint.SourceName, checkpoint.Position,
                    checkpoint.Generation, ct).ConfigureAwait(false);
                await CommitOwnedAsync(ownTx, ct).ConfigureAwait(false);
                checkpoint.MarkCompleted(completedAt);
            }
        }
        finally
        {
            if (ownTx is not null)
            {
                try { await ownTx.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is InvalidOperationException or DbException) { /* 事务已失效/已释放 */ }
                Session.UseTransaction(null);
                PalOrmAmbientTransaction.Set(Session, null);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask MarkFailedAsync(ProjectionCheckpoint checkpoint, string failureReason, DateTimeOffset failedAt, CancellationToken ct = default)
    {
        // ITM-163 修复：补 checkpoint null + failureReason 空白守卫（对齐 DapperProjectionCheckpointStore/InMemoryProjectionCheckpointStore）
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(failureReason);
        // v26 P3 截断族：failureReason 入库前 Core.FailureReason.Normalize 截断（对齐
        // PalOrmOutboxStore ITM-082 存储层兜底先例，收敛到 Core 公共方法：2000 上限 +
        // 空白归一）——超长 ex.Message 会让 MarkFailed 的持久化抛列截断异常（error 列
        // 上限 2048 族），终态保存本身失败掩盖原始异常（ITM-167/175）；本地对象同步截断值
        var reason = FailureReason.Normalize(failureReason);
        var expectedRevision = checkpoint.Revision;
        var statusFailed = (int)ProjectionCheckpointStatus.Failed;
        var statusCompleted = (int)ProjectionCheckpointStatus.Completed;

        var ambient = PalOrmAmbientTransaction.TryGet(Session);
        DbTransaction? ownTx = null;
        if (ambient is null)
        {
            ownTx = await Session.BeginTransactionAsync(ct: ct).ConfigureAwait(false);
            PalOrmAmbientTransaction.Set(Session, ownTx);
        }
        try
        {
            var affected = await Session.ExecuteAsync(
                $"UPDATE projection_checkpoints SET status = {statusFailed}, updated_at = {failedAt}, revision = revision + 1, error = {reason} WHERE projection_name = {checkpoint.ProjectionName} AND source_name = {checkpoint.SourceName} AND position = {checkpoint.Position} AND revision = {expectedRevision} AND status <> {statusCompleted} AND COALESCE((SELECT generation FROM projection_checkpoint_epochs WHERE projection_name = {checkpoint.ProjectionName} AND source_name = {checkpoint.SourceName}), 0) = {checkpoint.Generation}",
                ct).ConfigureAwait(false);
            if (affected > 0)
            {
                await UpdateCursorAfterFailedAsync(
                    checkpoint.ProjectionName, checkpoint.SourceName, checkpoint.Position,
                    checkpoint.Generation, ct).ConfigureAwait(false);
                await CommitOwnedAsync(ownTx, ct).ConfigureAwait(false);
                checkpoint.MarkFailed(reason, failedAt);
            }
        }
        finally
        {
            if (ownTx is not null)
            {
                try { await ownTx.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is InvalidOperationException or DbException) { /* 事务已失效/已释放 */ }
                Session.UseTransaction(null);
                PalOrmAmbientTransaction.Set(Session, null);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask ResetAsync(string projectionName, string sourceName, CancellationToken ct = default)
    {
        // ITM-163 修复：补 names 空白守卫（对齐 DapperProjectionCheckpointStore/InMemoryProjectionCheckpointStore）
        ArgumentException.ThrowIfNullOrWhiteSpace(projectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        // R10（2026-12-15 评审）：重置 = 删除旧检查点 + 代号递增（同一事务）。
        var ambient = PalOrmAmbientTransaction.TryGet(Session);
        DbTransaction? ownTx = null;
        if (ambient is null)
        {
            ownTx = await Session.BeginTransactionAsync(ct: ct).ConfigureAwait(false);
            PalOrmAmbientTransaction.Set(Session, ownTx);
        }
        try
        {
            await Session.ExecuteAsync(
                $"DELETE FROM projection_checkpoints WHERE projection_name = {projectionName} AND source_name = {sourceName}",
                ct).ConfigureAwait(false);
            // D2：重置同时清空游标与未完成区间（新代从空状态开始）。
            await using (var deleteIncomplete = CreateRawCommand())
            {
                deleteIncomplete.CommandText = "DELETE FROM projection_checkpoint_incomplete_ranges WHERE projection_name = @p0 AND source_name = @p1";
                AddParam(deleteIncomplete, "@p0", projectionName);
                AddParam(deleteIncomplete, "@p1", sourceName);
                await deleteIncomplete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await using (var deleteCursor = CreateRawCommand())
            {
                deleteCursor.CommandText = "DELETE FROM projection_checkpoint_cursors WHERE projection_name = @p0 AND source_name = @p1";
                AddParam(deleteCursor, "@p0", projectionName);
                AddParam(deleteCursor, "@p1", sourceName);
                await deleteCursor.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await BumpGenerationAsync(projectionName, sourceName, ct).ConfigureAwait(false);
            if (ownTx is not null)
                await ownTx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (ownTx is not null)
            {
                try { await ownTx.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is InvalidOperationException or DbException) { /* 事务已失效/已释放 */ }
                Session.UseTransaction(null);
                PalOrmAmbientTransaction.Set(Session, null);
            }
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

    private sealed class CursorStateRow
    {
        public long Generation { get; set; }
        public long? NextPosition { get; set; }
        public long? MinIncomplete { get; set; }
        public long IncompleteCount { get; set; }
        public bool Fallback { get; set; }
    }

    private async ValueTask<CursorStateRow?> GetCursorRowAsync(
        string projectionName, string sourceName, CancellationToken ct)
    {
        await using var cmd = CreateRawCommand();
        cmd.CommandText = "SELECT generation, next_position, min_incomplete, incomplete_count, fallback FROM projection_checkpoint_cursors WHERE projection_name = @p0 AND source_name = @p1";
        AddParam(cmd, "@p0", projectionName);
        AddParam(cmd, "@p1", sourceName);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return null;
        return new CursorStateRow
        {
            Generation = reader.GetInt64(0),
            NextPosition = reader.IsDBNull(1) ? null : reader.GetInt64(1),
            MinIncomplete = reader.IsDBNull(2) ? null : reader.GetInt64(2),
            IncompleteCount = reader.GetInt64(3),
            Fallback = reader.GetInt32(4) != 0
        };
    }

    private async ValueTask<(CursorStateRow Cursor, bool Initialized)> EnsureCursorAsync(
        string projectionName, string sourceName, long generation, CancellationToken ct)
    {
        var cursor = await GetCursorRowAsync(projectionName, sourceName, ct).ConfigureAwait(false);
        if (cursor is not null && cursor.Generation == generation)
            return (cursor, false);

        if (cursor is not null)
        {
            await using var deleteIncomplete = CreateRawCommand();
            deleteIncomplete.CommandText = "DELETE FROM projection_checkpoint_incomplete_ranges WHERE projection_name = @p0 AND source_name = @p1";
            AddParam(deleteIncomplete, "@p0", projectionName);
            AddParam(deleteIncomplete, "@p1", sourceName);
            await deleteIncomplete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await using var deleteCursor = CreateRawCommand();
            deleteCursor.CommandText = "DELETE FROM projection_checkpoint_cursors WHERE projection_name = @p0 AND source_name = @p1";
            AddParam(deleteCursor, "@p0", projectionName);
            AddParam(deleteCursor, "@p1", sourceName);
            await deleteCursor.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var castType = TProvider.Dialect switch
        {
            global::PalORM.SqlDialect.PostgreSql => "BIGINT",
            global::PalORM.SqlDialect.MySql => "SIGNED",
            _ => "INTEGER",
        };
        var textType = TProvider.Dialect == global::PalORM.SqlDialect.MySql ? "CHAR" : "TEXT";
        var invalidExpr = TProvider.Dialect == global::PalORM.SqlDialect.PostgreSql
            ? "COALESCE(SUM(CASE WHEN position !~ '^[[:space:]]*([+-]?[0-9]+)[[:space:]]*$' THEN 1 ELSE 0 END), 0)"
            : $"COALESCE(SUM(CASE WHEN CAST(CAST(position AS {castType}) AS {textType}) <> position THEN 1 ELSE 0 END), 0)";

        long invalid;
        await using (var invalidCmd = CreateRawCommand())
        {
#pragma warning disable S2077 // castType/textType 为方言常量，值侧参数化
            invalidCmd.CommandText = $"SELECT {invalidExpr} FROM projection_checkpoints WHERE projection_name = @p0 AND source_name = @p1";
#pragma warning restore S2077
            AddParam(invalidCmd, "@p0", projectionName);
            AddParam(invalidCmd, "@p1", sourceName);
            try
            {
                var scalar = await invalidCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                invalid = scalar is null or DBNull
                    ? 0
                    : Convert.ToInt64(scalar, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (DbException ex) when (IsPositionCastFailure(ex))
            {
                invalid = 1; // PG 非数值 CAST 直接抛 22P02/22007——按脏数据回退
            }
        }

        if (invalid > 0)
            return await InsertFallbackCursorAsync(projectionName, sourceName, generation, ct).ConfigureAwait(false);

        long? minIncomplete;
        long? maxCompleted;
        try
        {
            await using var aggregateCmd = CreateRawCommand();
#pragma warning disable S2077 // castType 为方言常量，值侧参数化
            aggregateCmd.CommandText = $"SELECT MIN(CASE WHEN status <> 1 THEN CAST(position AS {castType}) END), MAX(CASE WHEN status = 1 THEN CAST(position AS {castType}) END) FROM projection_checkpoints WHERE projection_name = @p0 AND source_name = @p1";
#pragma warning restore S2077
            AddParam(aggregateCmd, "@p0", projectionName);
            AddParam(aggregateCmd, "@p1", sourceName);
            await using var reader = await aggregateCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                minIncomplete = null;
                maxCompleted = null;
            }
            else
            {
                minIncomplete = reader.IsDBNull(0) ? null : reader.GetInt64(0);
                maxCompleted = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            }
        }
        catch (DbException ex) when (IsPositionCastFailure(ex))
        {
            // PG 的 CAST 遇非数值 position 直接抛 22P02/22007——回退游标，续读取旧聚合路径。
            return await InsertFallbackCursorAsync(projectionName, sourceName, generation, ct).ConfigureAwait(false);
        }

        long? nextPosition = maxCompleted is { } max ? max + 1 : null;
        await using (var insertIncomplete = CreateRawCommand())
        {
            var select = $"SELECT projection_name, source_name, @p2, CAST(position AS {castType}), CAST(position AS {castType}) FROM projection_checkpoints WHERE projection_name = @p0 AND source_name = @p1 AND status <> 1";
#pragma warning disable S2077 // castType 为方言常量，值侧参数化
            insertIncomplete.CommandText = TProvider.Dialect == global::PalORM.SqlDialect.MySql
                ? $"INSERT IGNORE INTO projection_checkpoint_incomplete_ranges (projection_name, source_name, generation, start_position, end_position) {select}"
                : $"INSERT INTO projection_checkpoint_incomplete_ranges (projection_name, source_name, generation, start_position, end_position) {select} ON CONFLICT (projection_name, source_name, generation, start_position) DO NOTHING";
#pragma warning restore S2077
            AddParam(insertIncomplete, "@p0", projectionName);
            AddParam(insertIncomplete, "@p1", sourceName);
            AddParam(insertIncomplete, "@p2", generation);
            await insertIncomplete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        long incompleteCount;
        await using (var countCmd = CreateRawCommand())
        {
            countCmd.CommandText = "SELECT COUNT(*) FROM projection_checkpoint_incomplete_ranges WHERE projection_name = @p0 AND source_name = @p1 AND generation = @p2";
            AddParam(countCmd, "@p0", projectionName);
            AddParam(countCmd, "@p1", sourceName);
            AddParam(countCmd, "@p2", generation);
            var scalar = await countCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            incompleteCount = scalar is null or DBNull
                ? 0
                : Convert.ToInt64(scalar, System.Globalization.CultureInfo.InvariantCulture);
        }

        var created = new CursorStateRow
        {
            Generation = generation,
            NextPosition = nextPosition,
            MinIncomplete = minIncomplete,
            IncompleteCount = incompleteCount,
            Fallback = false
        };
        await InsertCursorAsync(projectionName, sourceName, created, ct).ConfigureAwait(false);
        return (created, true);
    }

    private async ValueTask<(CursorStateRow Cursor, bool Initialized)> InsertFallbackCursorAsync(
        string projectionName, string sourceName, long generation, CancellationToken ct)
    {
        var row = new CursorStateRow { Generation = generation, Fallback = true };
        await InsertCursorAsync(projectionName, sourceName, row, ct).ConfigureAwait(false);
        return (row, true);
    }

    private async ValueTask InsertCursorAsync(
        string projectionName, string sourceName, CursorStateRow row, CancellationToken ct)
    {
        await using var cmd = CreateRawCommand();
        cmd.CommandText = TProvider.Dialect == global::PalORM.SqlDialect.MySql
            ? "INSERT INTO projection_checkpoint_cursors (projection_name, source_name, generation, next_position, min_incomplete, incomplete_count, fallback) VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6) ON DUPLICATE KEY UPDATE generation = VALUES(generation), next_position = VALUES(next_position), min_incomplete = VALUES(min_incomplete), incomplete_count = VALUES(incomplete_count), fallback = VALUES(fallback)"
            : "INSERT INTO projection_checkpoint_cursors (projection_name, source_name, generation, next_position, min_incomplete, incomplete_count, fallback) VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6) ON CONFLICT (projection_name, source_name) DO UPDATE SET generation = excluded.generation, next_position = excluded.next_position, min_incomplete = excluded.min_incomplete, incomplete_count = excluded.incomplete_count, fallback = excluded.fallback";
        AddParam(cmd, "@p0", projectionName);
        AddParam(cmd, "@p1", sourceName);
        AddParam(cmd, "@p2", row.Generation);
        AddParam(cmd, "@p3", row.NextPosition.HasValue ? row.NextPosition.Value : DBNull.Value);
        AddParam(cmd, "@p4", row.MinIncomplete.HasValue ? row.MinIncomplete.Value : DBNull.Value);
        AddParam(cmd, "@p5", row.IncompleteCount);
        AddParam(cmd, "@p6", row.Fallback ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async ValueTask UpdateCursorAfterStartAsync(
        string projectionName, string sourceName, string position, long generation, CancellationToken ct)
    {
        var (cursor, initialized) = await EnsureCursorAsync(projectionName, sourceName, generation, ct).ConfigureAwait(false);
        if (initialized || cursor.Fallback)
            return;
        if (!TryParsePosition(position, out var value))
        {
            await SetCursorFallbackAsync(projectionName, sourceName, generation, ct).ConfigureAwait(false);
            return;
        }
        await AddIncompleteAsync(projectionName, sourceName, generation, value, cursor, ct).ConfigureAwait(false);
    }

    private async ValueTask UpdateCursorAfterFailedAsync(
        string projectionName, string sourceName, string position, long generation, CancellationToken ct)
    {
        var (cursor, initialized) = await EnsureCursorAsync(projectionName, sourceName, generation, ct).ConfigureAwait(false);
        if (initialized || cursor.Fallback)
            return;
        if (!TryParsePosition(position, out var value))
        {
            await SetCursorFallbackAsync(projectionName, sourceName, generation, ct).ConfigureAwait(false);
            return;
        }
        await AddIncompleteAsync(projectionName, sourceName, generation, value, cursor, ct).ConfigureAwait(false);
    }

    private async ValueTask UpdateCursorAfterCompletedAsync(
        string projectionName, string sourceName, string position, long generation, CancellationToken ct)
    {
        var (cursor, initialized) = await EnsureCursorAsync(projectionName, sourceName, generation, ct).ConfigureAwait(false);
        if (initialized || cursor.Fallback)
            return;
        if (!TryParsePosition(position, out var value))
        {
            await SetCursorFallbackAsync(projectionName, sourceName, generation, ct).ConfigureAwait(false);
            return;
        }

        var deleted = 0;
        await using (var deleteCmd = CreateRawCommand())
        {
            deleteCmd.CommandText = "DELETE FROM projection_checkpoint_incomplete_ranges WHERE projection_name = @p0 AND source_name = @p1 AND generation = @p2 AND start_position = @p3";
            AddParam(deleteCmd, "@p0", projectionName);
            AddParam(deleteCmd, "@p1", sourceName);
            AddParam(deleteCmd, "@p2", generation);
            AddParam(deleteCmd, "@p3", value);
            deleted = await deleteCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var count = cursor.IncompleteCount;
        var min = cursor.MinIncomplete;
        if (deleted > 0)
        {
            count = Math.Max(0, count - 1);
            if (min == value)
            {
                if (count == 0)
                {
                    min = null;
                }
                else
                {
                    await using var minCmd = CreateRawCommand();
                    minCmd.CommandText = "SELECT MIN(start_position) FROM projection_checkpoint_incomplete_ranges WHERE projection_name = @p0 AND source_name = @p1 AND generation = @p2";
                    AddParam(minCmd, "@p0", projectionName);
                    AddParam(minCmd, "@p1", sourceName);
                    AddParam(minCmd, "@p2", generation);
                    var scalar = await minCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                    min = scalar is null or DBNull
                        ? null
                        : Convert.ToInt64(scalar, System.Globalization.CultureInfo.InvariantCulture);
                }
            }
        }

        var next = value + 1;
        var nextPosition = cursor.NextPosition is { } current && current >= next ? current : next;
        await using var updateCmd = CreateRawCommand();
        updateCmd.CommandText = "UPDATE projection_checkpoint_cursors SET next_position = @p3, min_incomplete = @p4, incomplete_count = @p5 WHERE projection_name = @p0 AND source_name = @p1 AND generation = @p2";
        AddParam(updateCmd, "@p0", projectionName);
        AddParam(updateCmd, "@p1", sourceName);
        AddParam(updateCmd, "@p2", generation);
        AddParam(updateCmd, "@p3", nextPosition);
        AddParam(updateCmd, "@p4", min.HasValue ? min.Value : DBNull.Value);
        AddParam(updateCmd, "@p5", count);
        await updateCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async ValueTask AddIncompleteAsync(
        string projectionName, string sourceName, long generation,
        long position, CursorStateRow cursor, CancellationToken ct)
    {
        int inserted;
        await using (var insertCmd = CreateRawCommand())
        {
            insertCmd.CommandText = TProvider.Dialect == global::PalORM.SqlDialect.MySql
                ? "INSERT IGNORE INTO projection_checkpoint_incomplete_ranges (projection_name, source_name, generation, start_position, end_position) VALUES (@p0, @p1, @p2, @p3, @p3)"
                : "INSERT INTO projection_checkpoint_incomplete_ranges (projection_name, source_name, generation, start_position, end_position) VALUES (@p0, @p1, @p2, @p3, @p3) ON CONFLICT (projection_name, source_name, generation, start_position) DO NOTHING";
            AddParam(insertCmd, "@p0", projectionName);
            AddParam(insertCmd, "@p1", sourceName);
            AddParam(insertCmd, "@p2", generation);
            AddParam(insertCmd, "@p3", position);
            inserted = await insertCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        if (inserted <= 0)
            return;

        var count = cursor.IncompleteCount + 1;
        var min = cursor.MinIncomplete is { } current && current <= position ? current : position;
        await using var updateCmd = CreateRawCommand();
        updateCmd.CommandText = "UPDATE projection_checkpoint_cursors SET incomplete_count = @p3, min_incomplete = @p4 WHERE projection_name = @p0 AND source_name = @p1 AND generation = @p2";
        AddParam(updateCmd, "@p0", projectionName);
        AddParam(updateCmd, "@p1", sourceName);
        AddParam(updateCmd, "@p2", generation);
        AddParam(updateCmd, "@p3", count);
        AddParam(updateCmd, "@p4", min);
        await updateCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async ValueTask SetCursorFallbackAsync(
        string projectionName, string sourceName, long generation, CancellationToken ct)
    {
        await using var cmd = CreateRawCommand();
        cmd.CommandText = "UPDATE projection_checkpoint_cursors SET fallback = 1 WHERE projection_name = @p0 AND source_name = @p1 AND generation = @p2";
        AddParam(cmd, "@p0", projectionName);
        AddParam(cmd, "@p1", sourceName);
        AddParam(cmd, "@p2", generation);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static bool TryParsePosition(string position, out long value)
        => long.TryParse(position, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out value);

    /// <summary>R10：读取 (投影, 源) 当前代号；无行时 0。</summary>
    private async ValueTask<long> ReadGenerationAsync(string projectionName, string sourceName, CancellationToken ct)
    {
        await using var cmd = CreateRawCommand();
        cmd.CommandText = "SELECT generation FROM projection_checkpoint_epochs WHERE projection_name = @p0 AND source_name = @p1";
        AddParam(cmd, "@p0", projectionName);
        AddParam(cmd, "@p1", sourceName);
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is null or DBNull ? 0 : Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>R10：代号递增（SQLite/PG: ON CONFLICT；MySQL: ON DUPLICATE KEY）。</summary>
    private async Task BumpGenerationAsync(string projectionName, string sourceName, CancellationToken ct)
    {
        await using var cmd = CreateRawCommand();
#pragma warning disable S2077 // 两条 SQL 为内部字面量常量，按方言选择，值侧 @p0/@p1 参数化
        cmd.CommandText = TProvider.Dialect == global::PalORM.SqlDialect.MySql
            ? "INSERT INTO projection_checkpoint_epochs (projection_name, source_name, generation) VALUES (@p0, @p1, 1) ON DUPLICATE KEY UPDATE generation = generation + 1"
            : "INSERT INTO projection_checkpoint_epochs (projection_name, source_name, generation) VALUES (@p0, @p1, 1) ON CONFLICT (projection_name, source_name) DO UPDATE SET generation = projection_checkpoint_epochs.generation + 1";
#pragma warning restore S2077
        AddParam(cmd, "@p0", projectionName);
        AddParam(cmd, "@p1", sourceName);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>增量回放续读位置（R6/P0-3，ADR-028）——raw command 单语句聚合（方言 CAST，
    /// ITM-243 挂接环境事务），语义详见 <see cref="IResumableProjectionCheckpointStore"/>；
    /// 数值 CAST 失败按优化面回退语义返回 null 走全量回放。</summary>
    public async ValueTask<string?> GetResumePositionAsync(string projectionName, string sourceName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);

        var connection = Session.GetRawConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(ct).ConfigureAwait(false);

        // D2：优先只按主键读取持久游标（1 行，不随检查点历史增长）；游标缺失或非数值
        // 回退标记时保留旧聚合路径。
        var cursor = await GetCursorRowAsync(projectionName, sourceName, ct).ConfigureAwait(false);
        if (cursor is not null && !cursor.Fallback)
        {
            var fast = cursor.MinIncomplete ?? cursor.NextPosition;
            return fast is { } fastValue
                ? fastValue.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : null;
        }

        var castType = TProvider.Dialect switch
        {
            global::PalORM.SqlDialect.PostgreSql => "BIGINT",
            global::PalORM.SqlDialect.MySql => "SIGNED", // MySQL CAST 目标为 SIGNED/UNSIGNED（无裸 INTEGER）
            _ => "INTEGER",
        };
        // R11 F4：与 Dapper 实现同款 round-trip 守卫——SQLite/MySQL 的 CAST 对 "99abc"
        // 截断为 99，必须把 CAST 结果再转文本与原文比对；任一不匹配回退全量。
        // D1/D2：PG 改用正则守卫 + CASE 包裹 CAST，避免调用方事务中 CAST 失败导致 25P02。
        var textType = TProvider.Dialect == global::PalORM.SqlDialect.MySql ? "CHAR" : "TEXT";
        var isPg = TProvider.Dialect == global::PalORM.SqlDialect.PostgreSql;
        const string pgNumericPredicate = "position ~ '^[[:space:]]*([+-]?[0-9]+)[[:space:]]*$'";
        var invalidPositionsExpr = isPg
            ? $"COALESCE(SUM(CASE WHEN NOT ({pgNumericPredicate}) THEN 1 ELSE 0 END), 0)"
            : $"COALESCE(SUM(CASE WHEN CAST(CAST(position AS {castType}) AS {textType}) <> position THEN 1 ELSE 0 END), 0)";
        var castPosition = isPg
            ? $"CASE WHEN {pgNumericPredicate} THEN CAST(position AS {castType}) END"
            : $"CAST(position AS {castType})";
        await using var cmd = CreateRawCommand();
#pragma warning disable S2077 // castType/textType 为方言常量（BIGINT/SIGNED/INTEGER/CHAR/TEXT），值侧参数化
        cmd.CommandText = $"SELECT MIN(CASE WHEN status <> 1 THEN {castPosition} END), MAX({castPosition}), {invalidPositionsExpr} FROM projection_checkpoints WHERE projection_name = @p0 AND source_name = @p1";
#pragma warning restore S2077
        AddParam(cmd, "@p0", projectionName);
        AddParam(cmd, "@p1", sourceName);
        try
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                return null; // 理论不可达（聚合恒返一行）——防御性按无行处理
            if (reader.GetInt64(2) > 0)
                return null; // 非数值/非规范 Position——数值契约外，回退全量
            long? firstIncomplete = reader.IsDBNull(0) ? null : reader.GetInt64(0);
            long? maxPosition = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            var resume = firstIncomplete ?? (maxPosition is { } max ? max + 1 : (long?)null);
            return resume is { } value
                ? value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : null;
        }
        catch (System.Data.Common.DbException ex) when (IsPositionCastFailure(ex))
        {
            // R11 F4 + R13 F14：只有 PG 的「非数值 Position → CAST」失败（22P02/22007）
            // 才按脏数据回退全量；连接中断/超时等其他 DbException 必须上抛
            //（与 EF 栈已收窄的口径对齐）。
            return null;
        }
    }

    /// <summary>R13 F14：Position CAST 失败判定（与 EF/Dapper 同口径）。</summary>
    internal static bool IsPositionCastFailure(System.Data.Common.DbException exception)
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

        var leaseUntil = now + processingTimeout;
        FormattableString renewSql =
            $"UPDATE projection_checkpoints SET updated_at = {now}, lease_until = {leaseUntil} WHERE projection_name = {checkpoint.ProjectionName} AND source_name = {checkpoint.SourceName} AND position = {checkpoint.Position} AND revision = {checkpoint.Revision} AND status = {(int)ProjectionCheckpointStatus.Processing} AND COALESCE((SELECT generation FROM projection_checkpoint_epochs WHERE projection_name = {checkpoint.ProjectionName} AND source_name = {checkpoint.SourceName}), 0) = {checkpoint.Generation}";

        // T1-08：优先走独立会话（会话池工厂）——handler 正在业务会话上写投影时，
        // 续租在另一连接上执行，二者无连接/事务级互斥。
        if (_sessionFactory is not null)
        {
            await using var renewalSession = await _sessionFactory.RentAsync(ct).ConfigureAwait(false);
            return await renewalSession.ExecuteAsync(renewSql, ct).ConfigureAwait(false) > 0;
        }

        return await Session.ExecuteAsync(renewSql, ct).ConfigureAwait(false) > 0;
    }

    private static void AddParam(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    /// <summary>
    /// ITM-242：读回时间戳并标记 UTC。MySQL DATETIME 回读的 DateTime Kind=Unspecified，
    /// 隐式 DateTime→DateTimeOffset 转换对 Unspecified 套本地时区偏移（探针实测 -8h 累积回拨）；
    /// SpecifyKind(Utc) 使隐式转换套 offset 0。Npgsql timestamptz 与 SQLite 带偏移文本
    /// 均返回 Kind=Utc（探针实测幂等）。
    /// </summary>
    private static DateTimeOffset GetUtc(DbDataReader reader, int ordinal)
        => new(DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc), TimeSpan.Zero);

    /// <summary>
    /// ITM-243：创建 raw command 并挂接 IUnitOfWork 活动事务。GetRawConnection().CreateCommand()
    /// 的手动命令不自动 enlist（PalORM 仅 ExecuteAsync 路径自动挂 GetActiveTransaction()），
    /// MySQL 活动事务下未挂接抛 InvalidOperationException（MySqlConnector 严格校验，探针实测）。
    /// </summary>
    private DbCommand CreateRawCommand()
    {
        var cmd = Session.GetRawConnection().CreateCommand();
        var tx = PalOrmAmbientTransaction.TryGet(Session);
        if (tx is not null) cmd.Transaction = tx;
        return cmd;
    }

    private static void ValidateKeyParts(string projectionName, string sourceName, string position)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(position);
    }

}
