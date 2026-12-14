using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using ByteAether.Ulid;
using PalORM;
using PalDDD.Core.Diagnostics;
using PalDDD.EventLog;
using PalDDD.PalORM.Models;

namespace PalDDD.PalORM.Stores;

/// <summary>
/// EventLog Store 的 PalORM 实现 —— 双泛型核心基类。
/// <para>
/// <b>EventLog 表名+列名</b>：统一 snake_case（与其他表一致；原 Dapper/EFCore 用 PascalCase，
/// 但 PalORM 手写 SQL 的 FormattableString 不加引号——PG 折叠无引号标识符为小写，导致不匹配。
/// v4 实施修正：统一改为 snake_case）。
/// </para>
/// <para>
/// <b>GlobalPosition 分配</b>：<c>[Key(AutoIncrement=true)]</c> —— Dapper 风格（DB 自增 + RETURNING），
/// 替代 EFCore 的 Hi/Lo 应用层预分配（避免引入 EventLogPositionReserver 依赖）。
/// </para>
/// <para>
/// <b>乐观并发</b>：<see cref="IEventLog.AppendAsync"/> 在 INSERT 前预检查 <c>SELECT MAX(StreamVersion)</c>，
/// 与 <c>ExpectedStreamVersion.Matches</c> 配合实现流版本乐观控制；事件流的唯一索引 (StreamName, StreamVersion) 是兜底。
/// </para>
/// <para>
/// ⚠️ <b>倒挂-跳过风险（v29 P3 声明，镜像 EventLogPositionReserver 三十八轮 Hi/Lo 同款）</b>：
/// DB 自增使 GlobalPosition 的<b>分配序</b>（INSERT 时点）与<b>事务提交序</b>可倒挂——事务 A
/// 先 INSERT 拿到 100 尚未提交、事务 B 后拿 110 先提交时，按 <c>ReadAllAsync(fromPosition)</c>
/// 检查点消费的消费方读到 110（A 未提交不可见）即推进检查点至 110，A 提交后其事件位置 100
/// 已低于检查点，被永久跳过。
/// <para>
/// <b>2026-12-13（T2-01，ADR-042 勘正版）</b>：本栈已按提交水位消除该风险——每次追加成功后把
/// 水位推进到本批最大位置（<c>GREATEST</c>），<c>ReadAllAsync</c> 只返回水位以内的行，在途写者
/// 已取号未提交时水位不会到达它的号段。水位表 <c>event_log_watermark</c> 由调用方建表
///（<c>docs/sql/migration-2026-12-13-event-log-watermark.md</c>）；表缺失时读写行为与本修复前
/// 一致（<c>ReadAllAsync</c> 不限制上界），此时仍需「所有追加方提交延迟相近」或改用
/// <c>ReadStreamAsync</c>（流内 StreamVersion 严格连续，不受自增分配倒挂影响）。
/// </para>
/// </para>
/// <para>
/// 📌 <b>ITM-075 分类对齐（v5.0 兑现，2026-10-27）</b>：批与逐行路径的唯一冲突分类
/// 已升级为与 EFCore 姊妹（EventLogDbContext）同款的三段判定——①批内 EventId 重复 /
/// ②表中已存在批内任一 EventId → 数据错误原样上抛；③EventId 全新但流被并发推进 →
/// 转 <c>EventStreamConcurrencyException</c>。v34 P3 声明的「撞库 + 并发推进同窗叠加
/// 误译为并发异常」权衡自此关闭（PG 单条快路径此前已有同款探测）。
/// </para>
/// </summary>
public class PalOrmEventLog<TProvider> : IEventLog, IEventLogVersionReader
    where TProvider : IDbProvider
{
    [SuppressMessage("Performance", "CA1051:Do not declare visible instance fields",
        Justification = "框架库基类 —— 派生类需直接访问 Session。")]
    protected readonly DataSession<TProvider> Session;

    private readonly TimeProvider _clock;

    /// <summary>
    /// 读取时优先使用 event_id_bin（M4）。默认 false 回退文本列；存量行回填后置 true。
    /// </summary>
    public bool UseBinaryEventId { get; set; }

    /// <summary>构造 EventLog。</summary>
    public PalOrmEventLog(DataSession<TProvider> session, TimeProvider? clock = null)
        : this(session, readFromPrimary: false, clock)
    {
    }

    /// <summary>
    /// T1-18（2026-12-12 审计）读主库开关：<c>readFromPrimary: true</c> 时读路径不走只读副本
    /// （<c>readFromReplica: false</c>）——配置了 <c>ReadConnectionString</c> 的宿主可借此保证
    /// 「写后读一致」（副本复制延迟下，写后立即读主库可见）。默认 false 保持既有副本读行为。
    /// </summary>
    /// <param name="session">数据库会话。</param>
    /// <param name="readFromPrimary">读路径是否强制主库（默认 false = 副本优先，未配置副本时上游回落主库）。</param>
    /// <param name="clock">可选时间提供者。</param>
    public PalOrmEventLog(DataSession<TProvider> session, bool readFromPrimary, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(session); // v22 C-1
        Session = session;
        _clock = clock ?? TimeProvider.System;
        _readFromPrimary = readFromPrimary;
    }

    /// <summary>T1-18：读路径副本开关（false = 既有行为：请求副本，未配置时上游回落主库）。</summary>
    private readonly bool _readFromPrimary;

    /// <inheritdoc />
    public async ValueTask<AppendEventsResult> AppendAsync(
        string streamName, ExpectedStreamVersion expectedVersion,
        IReadOnlyList<EventData> events, CancellationToken cancellationToken = default)
    {
        // P2/P3 修复（十七轮）：补三重入参守卫——镜像 EFCore 版 EventLogDbContext 与
        // Dapper 版 DapperEventLog.AppendAsync 同款（三方一致），空流名/空事件列表
        // 此前会静默产出空结果或污染 events 表（空流名写入无主事件行）
        ArgumentException.ThrowIfNullOrWhiteSpace(streamName);
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0) throw new ArgumentException("至少需要一个事件。", nameof(events));
        // P3 修复（二十一轮）：补取消前置检查（对齐 EFCore 版 AppendAsync 的
        // ThrowIfCancellationRequested）——乐观并发 SELECT MAX 前先响应已取消令牌。
        // 契约差异声明：EFCore 版另有 foreach 元素级 ThrowIfNull(@event)，本版不加——
        // null 元素在循环内解引用（e.EventId）即抛 NullReferenceException，失败点相同
        // 仅异常类型不同；逐元素预检与解引用失败对契约影响无差，省一次遍历。
        cancellationToken.ThrowIfCancellationRequested();

        // v36 P3：补写侧观测（对齐 EFCore EventLogDbContext / InMemoryEventLog 姊妹实现——
        // 三栈中本栈此前零命中）：方法守卫后创建 activity（镜像 EventLogDbContext.AppendAsync :53
        // 与 InMemoryEventLog.AppendAsync :42 的 StartEventLogAppend 形态），成功路径返回前
        // EventLogAppended 计数（镜像 EventLogDbContext :73/:83 两个成功分支的 return 前计数——
        // 写路径非迭代器、异常直接上抛，失败路径不计数与姊妹语义一致，无需 finally）。
        using var activity = PalActivitySource.StartEventLogAppend(streamName, events.Count);

        var result = await AppendCoreAsync(streamName, expectedVersion, events, cancellationToken).ConfigureAwait(false);

        // T2-01（ADR-042 勘正版）：追加成功后把提交水位推进到本批最大位置。所有写入分支
        // 都经本出口，分支新增时不会漏掉。水位表缺失时跳过并计数，不影响已完成的写入。
        // T3-09：append 已提交后水位是辅助语句——独立令牌 + 失败降级，不把成功写入报成失败。
        try
        {
            await AdvanceWatermarkAsync(result.LastGlobalPosition, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or TimeoutException or OperationCanceledException)
        {
            PalMetrics.EventLogWatermarkSkipped.Add(1);
        }
        return result;
    }

    private async ValueTask<AppendEventsResult> AppendCoreAsync(
        string streamName, ExpectedStreamVersion expectedVersion,
        IReadOnlyList<EventData> events, CancellationToken cancellationToken)
    {
        // 单事件 PG 快路径：INSERT ... SELECT MAX+1 ... RETURNING，一次往返完成
        // 版本判定与写入（守卫失匹零行，冲突路径再查）。批量与其它方言保持原路径。
        if (events.Count == 1 && TProvider.Dialect == SqlDialect.PostgreSql)
            return await AppendSinglePostgreSqlAsync(
                streamName, expectedVersion, events[0], _clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);

        // 步骤 1：乐观并发检查 —— 读当前最大 StreamVersion
        var currentMax = await Session.ScalarAsync<long?>(
            $"SELECT MAX(stream_version) FROM events WHERE stream_name = {streamName}",
            ct: cancellationToken).ConfigureAwait(false);
        var currentVersion = currentMax ?? -1;
        if (!expectedVersion.Matches(currentVersion))
            throw new EventStreamConcurrencyException(streamName, expectedVersion, currentVersion);

        // 步骤 2：事件 INSERT
        // A11（S1 轮，2026-10-15）：多行 VALUES 批量化——原逐事件 Session.InsertAsync 使
        // k 事件 append 付 k 次往返（加 MAX 预检共 k+1）。PG/SQLite
        // （TProvider.SupportsReturningClause）改多行 INSERT ... RETURNING 单语句（共 2
        // 往返）；PALORM005 告警注释声称「批量 INSERT 无法保证 GlobalPosition 单调有序 +
        // RETURNING 每行」——返回值只需首末位置，取 min/max 即可，行序映射不成立的要求。
        // MySQL 等无 RETURNING 方言维持逐行 InsertAsync（多行批化的位置回查需 2 次额外
        // 往返，仅 k≥4 净胜——登记延后；自增值连续性在 innodb_autoinc_lock_mode=2 下不
        // 保证，first+k-1 推导不成立）。
        var now = _clock.GetUtcNow();
        long firstGlobalPos;
        long lastGlobalPos;
        if (TProvider.SupportsReturningClause)
        {
            var rowLimit = TProvider.Dialect == SqlDialect.Sqlite ? 2047 : 4095;
            if (events.Count <= rowLimit)
            {
                (firstGlobalPos, lastGlobalPos) = await InsertBatchWithReturningAsync(
                    streamName, expectedVersion, currentVersion, events, now, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                (firstGlobalPos, lastGlobalPos) = await InsertBatchWithReturningChunkedAsync(
                    streamName, expectedVersion, currentVersion, events, now, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (events.Count <= MySqlBatchRowLimit)
        {
            // B11（EPSL 地毯审计 2026-10-16）：MySQL 多行 VALUES 批量化——A11 登记延后的
            // 两条理由实证后均不成立（同 Dapper B2）：① 无 RETURNING 可用「多行 INSERT +
            // 版本区间回查 MIN/MAX」三往返达成（MAX 预检 + INSERT + 回查，较逐行 k+1 在
            // k≥3 净胜）；② innodb_autoinc_lock_mode=2 下已知行数多行 VALUES 的自增块
            // 连续（wslc mysql84 8.4.11 实测：5 行 LAST_INSERT_ID=首行值、min/max=1/5
            // 无间隙），且本实现不依赖连续性（区间回查按版本区间）。行上限 4000
            //（16 参/行 × 4000 = 64000 < MySQL 65535 占位符上限；2026-10-21 勘正原 60000），
            // 超出回落逐行（与 Dapper B2 同口径）。
            (firstGlobalPos, lastGlobalPos) = await InsertBatchMySqlAsync(
                streamName, expectedVersion, currentVersion, events, now, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            (firstGlobalPos, lastGlobalPos) = await InsertRowByRowAsync(
                streamName, expectedVersion, currentVersion, events, now, cancellationToken).ConfigureAwait(false);
        }

        var firstStreamVersion = currentVersion + 1;
        var lastStreamVersion = currentVersion + events.Count;
        // lastGlobalPos 已在循环内每次更新（不再用 firstGlobalPos + count - 1 推导）
        // v36 P3：写侧 metrics（对齐 EventLogDbContext/InMemoryEventLog 的 EventLogAppended）
        PalMetrics.EventLogAppended.Add(events.Count);
        return new AppendEventsResult(streamName, firstStreamVersion, lastStreamVersion, firstGlobalPos, lastGlobalPos);
    }

    // PG 单事件追加 SQL：四种守卫各有完整编译期常量。2026-10-21：原实现每次追加把
    // 约 700 字符的前缀、守卫与 RETURNING 在运行时拼成一个新字符串（约 1.4KB 分配），
    // 常量拼接由编译器折叠，运行期零分配。
    private const string AppendSinglePostgreSqlPrefix =
        "INSERT INTO events (event_id, event_id_bin, event_name, stream_name, stream_version, schema_version, content_type, payload, metadata, recorded_at, actor_id, reason, correlation_id, causation_id, trace_parent, trace_state) " +
        "SELECT @p0, @p1, @p2, @p3, COALESCE((SELECT MAX(stream_version) FROM events WHERE stream_name = @p3), -1) + 1, @p4, @p5, @p6, @p7, @p8, @p9, @p10, @p11, @p12, @p13, @p14";

    private const string AppendSinglePostgreSqlReturning =
        " RETURNING global_position, stream_version";

    private const string AppendSinglePostgreSqlNoStreamGuard =
        " WHERE COALESCE((SELECT MAX(stream_version) FROM events WHERE stream_name = @p3), -1) = -1";

    private const string AppendSinglePostgreSqlStreamExistsGuard =
        " WHERE COALESCE((SELECT MAX(stream_version) FROM events WHERE stream_name = @p3), -1) >= 0";

    private const string AppendSinglePostgreSqlExactGuard =
        " WHERE COALESCE((SELECT MAX(stream_version) FROM events WHERE stream_name = @p3), -1) = @p15";

    /// <summary>
    /// PG 单事件原子追加：服务端 <c>COALESCE(MAX(stream_version),-1)+1</c> 加版本守卫，
    /// 单往返返回 global_position 与 stream_version。守卫失匹零行时重查实际版本转统一
    /// 并发异常；唯一冲突先探 EventId，重复 ID 原样上抛，其余转并发异常。
    /// </summary>
    private async ValueTask<AppendEventsResult> AppendSinglePostgreSqlAsync(
        string streamName,
        ExpectedStreamVersion expectedVersion,
        EventData e,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var sql = expectedVersion.Kind switch
        {
            ExpectedStreamVersionKind.NoStream =>
                AppendSinglePostgreSqlPrefix + AppendSinglePostgreSqlNoStreamGuard + AppendSinglePostgreSqlReturning,
            ExpectedStreamVersionKind.StreamExists =>
                AppendSinglePostgreSqlPrefix + AppendSinglePostgreSqlStreamExistsGuard + AppendSinglePostgreSqlReturning,
            ExpectedStreamVersionKind.Exact =>
                AppendSinglePostgreSqlPrefix + AppendSinglePostgreSqlExactGuard + AppendSinglePostgreSqlReturning,
            _ => AppendSinglePostgreSqlPrefix + AppendSinglePostgreSqlReturning,
        };

        var eventIdText = e.EventId.ToString(null, System.Globalization.CultureInfo.InvariantCulture);
        await using var cmd = CreateRawCommand();
#pragma warning disable S2077 // sql 仅含 @pN 占位符，值全部经 AddParam 参数化绑定
        cmd.CommandText = sql;
#pragma warning restore S2077
        AddParam(cmd, "@p0", eventIdText);
        AddParam(cmd, "@p1", e.EventId.ToByteArray());
        AddParam(cmd, "@p2", e.EventName);
        AddParam(cmd, "@p3", streamName);
        AddParam(cmd, "@p4", e.SchemaVersion);
        AddParam(cmd, "@p5", e.ContentType);
        AddParam(cmd, "@p6", e.PayloadArray);
        AddParam(cmd, "@p7", e.MetadataArray);
        AddParam(cmd, "@p8", now);
        AddParam(cmd, "@p9", e.Audit.ActorId ?? (object)DBNull.Value);
        AddParam(cmd, "@p10", e.Audit.Reason ?? (object)DBNull.Value);
        AddParam(cmd, "@p11", e.Audit.CorrelationId?.ToString(null, System.Globalization.CultureInfo.InvariantCulture) ?? (object)DBNull.Value);
        AddParam(cmd, "@p12", e.Audit.CausationId?.ToString(null, System.Globalization.CultureInfo.InvariantCulture) ?? (object)DBNull.Value);
        AddParam(cmd, "@p13", e.Audit.TraceParent ?? (object)DBNull.Value);
        AddParam(cmd, "@p14", e.Audit.TraceState ?? (object)DBNull.Value);
        if (expectedVersion.Kind == ExpectedStreamVersionKind.Exact)
            AddParam(cmd, "@p15", expectedVersion.Version);

        try
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var globalPosition = reader.GetInt64(0);
                var streamVersion = reader.GetInt64(1);
                PalMetrics.EventLogAppended.Add(1);
                return new AppendEventsResult(
                    streamName, streamVersion, streamVersion, globalPosition, globalPosition);
            }
        }
        catch (DbException ex) when (SqlErrorClassifier.IsUniqueKeyViolation(ex))
        {
            // 2026-10-21 评审（PalOrmEventLog:179）：重查失败不得吞掉原始唯一冲突——
            // PG 在 IUnitOfWork 环境事务内撞唯一约束后事务已 aborted，重查抛 25P02；
            // 原实现让 25P02 替换真实冲突（EventStreamConcurrencyException 与原异常均丢失）。
            try
            {
                var idExists = await Session.ScalarAsync<int>(
                    $"SELECT COUNT(*) FROM events WHERE event_id = {eventIdText}",
                    ct: ct).ConfigureAwait(false) > 0;
                if (idExists)
                    throw; // EventId 重复：与两往返路径同语义，原样上抛
                var actual = await Session.ScalarAsync<long?>(
                    $"SELECT MAX(stream_version) FROM events WHERE stream_name = {streamName}",
                    ct: ct).ConfigureAwait(false);
                throw new EventStreamConcurrencyException(streamName, expectedVersion, actual ?? -1);
            }
            catch (DbException recheckEx) when (!ReferenceEquals(recheckEx, ex))
            {
                ex.Data["UniqueConflictRecheckError"] = recheckEx.Message;
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
                throw; // 不可达：EDI.Throw 已抛出原始异常
            }
        }

        // 守卫失匹（零行插入）：重查实际版本转统一并发异常（对齐预查 Matches 失败）。
        var after = await Session.ScalarAsync<long?>(
            $"SELECT MAX(stream_version) FROM events WHERE stream_name = {streamName}",
            ct: ct).ConfigureAwait(false);
        throw new EventStreamConcurrencyException(streamName, expectedVersion, after ?? -1);
    }

    /// <summary>
    /// 大批量 RETURNING 追加：按方言参数上限分块，并在无 ambient 事务时用本地事务保证
    /// 多块全成或全败。PG 每行 16 参，4095 行 65520 参；SQLite 2047 行 32752 参。
    /// ambient 事务存在时不自行提交，失败由调用方回滚。
    /// </summary>
    private async ValueTask<(long First, long Last)> InsertBatchWithReturningChunkedAsync(
        string streamName,
        ExpectedStreamVersion expectedVersion,
        long currentVersion,
        IReadOnlyList<EventData> events,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var chunkRows = TProvider.Dialect == SqlDialect.Sqlite ? 2047 : 4095;
        var ambient = PalOrmAmbientTransaction.TryGet(Session);
        DbTransaction? ownTx = null;
        if (ambient is null)
        {
            ownTx = await Session.BeginTransactionAsync(ct: ct).ConfigureAwait(false);
            PalOrmAmbientTransaction.Set(Session, ownTx);
        }

        try
        {
            var first = long.MaxValue;
            var last = long.MinValue;
            for (var offset = 0; offset < events.Count; offset += chunkRows)
            {
                var count = Math.Min(chunkRows, events.Count - offset);
                var chunk = new EventData[count];
                for (var i = 0; i < count; i++)
                    chunk[i] = events[offset + i];

                var chunkExpected = offset == 0
                    ? expectedVersion
                    : ExpectedStreamVersion.Exact(currentVersion + offset);
                var (chunkFirst, chunkLast) = await InsertBatchWithReturningAsync(
                    streamName, chunkExpected, currentVersion + offset, chunk, now, ct).ConfigureAwait(false);
                if (chunkFirst < first) first = chunkFirst;
                if (chunkLast > last) last = chunkLast;
            }

            if (ownTx is not null)
                await ownTx.CommitAsync(ct).ConfigureAwait(false);
            return (first, last);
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

    /// <summary>
    /// A11（S1 轮，2026-10-15）：多行 VALUES INSERT ... RETURNING（PG/SQLite）——k 事件由
    /// k 次往返降为 1 次（加 MAX 预检共 2）。RETURNING <b>仅回传 global_position</b>
    ///（2026-10-21 勘正：原文「全部列映射 EventLogRow」失实，16 列物化已于 2026-10-19 移除），
    /// 取 min/max 作首末（返回值只需首末——PALORM005 的
    /// 「无法保证单调有序」顾虑对 min/max 口径不成立）。冲突分类（ITM-075）与逐行形态
    /// 同款：唯一索引冲突 → 重查 MAX 分类（并发写入转统一并发异常 / 否则原样上抛），
    /// 批粒度用本批首事件版本作门槛（INSERT 原子失败，无部分写入）。
    /// </summary>
    private async ValueTask<(long First, long Last)> InsertBatchWithReturningAsync(
        string streamName,
        ExpectedStreamVersion expectedVersion,
        long currentVersion,
        IReadOnlyList<EventData> events,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var (sqlBuilder, args) = BuildBatchInsert(streamName, currentVersion, events, now);
        // 2026-10-19 性能实施轮：调用方只取 min/max 全局位置，RETURNING 只回传位置列。
        // 原实现经 EventLogRow 回传全部 16 列（含 payload/metadata），且 PalORM 的
        // ColumnOrderValidator 要求全列映射；改走 raw reader 直接读 long，既免回传载荷，
        // 也免 DTO 物化。{N} 孔转换为 @pN 参数（一孔一参数，与原绑定形态一致）。
        var sql = sqlBuilder.ToString()
            .Replace("{", "@p", StringComparison.Ordinal)
            .Replace("}", string.Empty, StringComparison.Ordinal)
            + " RETURNING global_position";

        var positions = new List<long>(events.Count);
        try
        {
            await using var cmd = CreateRawCommand();
#pragma warning disable S2077 // sql 仅含 @pN 占位符，值全部经 AddParam 参数化绑定
            // nosemgrep: csharp.lang.security.sqli.csharp-sqli.csharp-sqli -- sql 由 BuildBatchInsert 构造：表/列名为字面量，值全部 @pN 参数化
            cmd.CommandText = sql;
#pragma warning restore S2077
            for (var i = 0; i < args.Count; i++)
                AddParam(cmd, "@p" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), args[i] ?? DBNull.Value);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                positions.Add(reader.GetInt64(0));
        }
        catch (DbException ex) when (SqlErrorClassifier.IsUniqueKeyViolation(ex))
        {
            // ITM-075（批粒度）分类收口共享 helper（B11 提取，RETURNING/MySQL 两批路径同源）
            throw await ClassifyBatchConflictAsync(streamName, expectedVersion, currentVersion, events, ex, ct).ConfigureAwait(false);
        }

        if (positions.Count == 0)
            throw new InvalidOperationException(
                $"Batch INSERT ... RETURNING returned no rows for stream '{streamName}' ({events.Count} event(s) submitted).");

        var first = long.MaxValue;
        var last = long.MinValue;
        foreach (var position in positions)
        {
            if (position < first) first = position;
            if (position > last) last = position;
        }
        return (first, last);
    }

    /// <summary>
    /// B11（EPSL 地毯审计 2026-10-16）：MySQL 多行 VALUES 批量追加——MySQL 无 RETURNING，
    /// INSERT 后按本批版本区间 raw command 回查 MIN/MAX 全局位置（(stream_name,
    /// stream_version) 唯一索引served；区间由唯一索引 + 冲突分类保证只含本批行）。
    /// 往返：MAX 预检 + INSERT + 回查 = 3（逐行 k+1），k≥3 净胜——A11 登记按「位置回查
    /// 需 2 次额外往返」计的 k≥4 阈值因单语句 MIN/MAX 回查修正为 k≥3。冲突分类与
    /// RETURNING 批路径同款（ITM-075 批粒度）。
    /// </summary>
    private async ValueTask<(long First, long Last)> InsertBatchMySqlAsync(
        string streamName,
        ExpectedStreamVersion expectedVersion,
        long currentVersion,
        IReadOnlyList<EventData> events,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var (sql, args) = BuildBatchInsert(streamName, currentVersion, events, now);

        try
        {
            await Session.ExecuteAsync(
                FormattableStringFactory.Create(sql.ToString(), args.ToArray()), ct: ct).ConfigureAwait(false);
        }
        catch (DbException ex) when (SqlErrorClassifier.IsUniqueKeyViolation(ex))
        {
            throw await ClassifyBatchConflictAsync(streamName, expectedVersion, currentVersion, events, ex, ct).ConfigureAwait(false);
        }

        // 版本区间回查首末全局位置（raw command 单往返——MIN/MAX 同语句取回）
        await using var cmd = CreateRawCommand();  // ITM-243：挂接 IUnitOfWork 环境事务
        cmd.CommandText = "SELECT MIN(global_position), MAX(global_position) FROM events WHERE stream_name = @p0 AND stream_version BETWEEN @p1 AND @p2";
        AddParam(cmd, "@p0", streamName);
        AddParam(cmd, "@p1", currentVersion + 1);
        AddParam(cmd, "@p2", currentVersion + events.Count);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                $"Batch INSERT position readback returned no rows for stream '{streamName}' ({events.Count} event(s) submitted).");
        // DBNull 容错：区间无行时 MIN/MAX 为 NULL——与「零行」同罪，抛出不伪装成功
        if (reader.IsDBNull(0) || reader.IsDBNull(1))
            throw new InvalidOperationException(
                $"Batch INSERT position readback returned NULL positions for stream '{streamName}' ({events.Count} event(s) submitted).");
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <summary>B11：MySQL 批量化行上限——16 参/行 × 4000 = 64000 &lt; MySQL 65535 占位符上限
    ///（与 Dapper MySqlBatchRowLimit 同口径）；超出回落逐行路径。</summary>
    private const int MySqlBatchRowLimit = 4000;

    /// <summary>
    /// raw command 工厂（B11 位置回查用）——手动命令不自动 enlist（PalORM 仅 ExecuteAsync
    /// 路径自动挂 GetActiveTransaction()），MySQL 活动事务下未挂接抛
    /// InvalidOperationException（MySqlConnector 严格校验，探针实测）。形态对齐
    /// PalOrmIdempotencyStore/PalOrmSagaStateStore 同款私有工厂（ITM-243）。
    /// </summary>
    private DbCommand CreateRawCommand()
    {
        var cmd = Session.GetRawConnection().CreateCommand();
        var tx = PalOrmAmbientTransaction.TryGet(Session);
        if (tx is not null) cmd.Transaction = tx;
        return cmd;
    }

    private static void AddParam(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    /// <summary>
    /// 多行 VALUES INSERT 构造（RETURNING 批与 MySQL 批共用单一来源，B11 提取）——
    /// 列序与 EventLogRow 映射一致（global_position 自增除外）；Ulid 列按
    /// UlidStringConverter 的 26 字符字符串存储形态直传字符串。{N} 索引孔经
    /// FormattableStringFactory.Create 编入（A11 先例：PalORM 每插值孔只绑一个
    /// DbParameter，SQL 片段禁入插值——PD18）。
    /// </summary>
    private static (System.Text.StringBuilder Sql, List<object?> Args) BuildBatchInsert(
        string streamName, long currentVersion, IReadOnlyList<EventData> events, DateTimeOffset now)
    {
        var sql = new System.Text.StringBuilder(
            "INSERT INTO events (event_id, event_id_bin, event_name, stream_name, stream_version, schema_version, content_type, payload, metadata, recorded_at, actor_id, reason, correlation_id, causation_id, trace_parent, trace_state) VALUES ");
        var args = new List<object?>(events.Count * 15);
        for (var i = 0; i < events.Count; i++)
        {
            var e = events[i];
            if (i > 0) sql.Append(", ");
            sql.Append('(');
            object?[] values =
            [
                e.EventId.ToString(null, System.Globalization.CultureInfo.InvariantCulture), e.EventId.ToByteArray(), e.EventName, streamName, currentVersion + 1 + i,
                e.SchemaVersion, e.ContentType, e.PayloadArray, e.MetadataArray,
                now, e.Audit.ActorId, e.Audit.Reason,
                e.Audit.CorrelationId?.ToString(null, System.Globalization.CultureInfo.InvariantCulture), e.Audit.CausationId?.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                e.Audit.TraceParent, e.Audit.TraceState
            ];
            for (var c = 0; c < values.Length; c++)
            {
                if (c > 0) sql.Append(", ");
                sql.Append('{').Append(args.Count).Append('}');
                args.Add(values[c]);
            }
            sql.Append(')');
        }
        return (sql, args);
    }

    /// <summary>
    /// ITM-075（批粒度）：唯一索引冲突分类——2026-10-27 v5.0 发版轮兑现对齐承诺，升级为三段判定，
    /// 对齐 EFCore 姊妹（EventLogDbContext 三十八轮 P2 形态）：①批内 EventId 重复 /
    /// ②表中已存在批内任一 EventId（逐事件单值 COUNT，形态与 PG 单条快路径同源——
    /// PalORM FormattableString 数组内插无先例，不引入新 SQL 形态）→ 数据错误原样上抛；
    /// ③EventId 全新但流已被并发推进 → 转统一并发异常。此前为单一并发判定（v34 P3
    /// 声明的权衡）：撞库 + 并发推进同窗叠加（逐行路径部分成功等）时误译为并发异常。
    /// RETURNING 批与 MySQL 批共用（B11 提取）。
    /// </summary>
    private async Task<Exception> ClassifyBatchConflictAsync(
        string streamName, ExpectedStreamVersion expectedVersion, long currentVersion,
        IReadOnlyList<EventData> events, DbException original, CancellationToken ct)
    {
        var hasDuplicateEventIdInBatch = events.Select(e => e.EventId).Distinct().Count() != events.Count;
        if (hasDuplicateEventIdInBatch)
            return original;

        long? actualVersion = null;
        var idExists = false;
        var requerySucceeded = false;
        try
        {
            foreach (var e in events)
            {
                var eventIdText = e.EventId.ToString(null, System.Globalization.CultureInfo.InvariantCulture);
                if (await Session.ScalarAsync<int>(
                        $"SELECT COUNT(*) FROM events WHERE event_id = {eventIdText}",
                        ct: ct).ConfigureAwait(false) > 0)
                {
                    idExists = true;
                    break;
                }
            }
            actualVersion = await Session.ScalarAsync<long?>(
                $"SELECT MAX(stream_version) FROM events WHERE stream_name = {streamName}",
                ct: ct).ConfigureAwait(false);
            requerySucceeded = true;
        }
        catch (DbException)
        {
            // 重查失败（如 PG aborted 事务）——放弃分类，走原始异常上抛
        }
        if (!requerySucceeded)
            return original;
        if (idExists)
            return original;   // ② EventId 撞库：数据错误，原样上抛（盲目重试的调用方不该被诱导）
        if ((actualVersion ?? -1) >= currentVersion + 1)
            return new EventStreamConcurrencyException(streamName, expectedVersion, actualVersion ?? -1);   // ③ 流被并发推进
        return original;
    }

    /// <summary>
    /// 逐行 INSERT 回退路径（MySQL 等无 RETURNING 方言）——原循环形态原样保留：
    /// InsertAsync 对自增主键自动回填 GlobalPosition（MySQL 经 LAST_INSERT_ID），
    /// firstGlobalPos 记录首条返回、lastGlobalPos 每次更新（不用算术推导——并发下
    /// GlobalPosition 非连续）。冲突分类（ITM-075）与原形态逐字一致。
    /// </summary>
    private async ValueTask<(long First, long Last)> InsertRowByRowAsync(
        string streamName,
        ExpectedStreamVersion expectedVersion,
        long currentVersion,
        IReadOnlyList<EventData> events,
        DateTimeOffset now,
        CancellationToken ct)
    {
#pragma warning disable PALORM005 // 无 RETURNING 方言的逐行回退（批量位置回查需 2 次额外往返，仅 k≥4 净胜）
        long firstGlobalPos = 0;
        long lastGlobalPos = 0;
        for (var i = 0; i < events.Count; i++)
        {
            var e = events[i];
            var streamVersion = currentVersion + 1 + i;
            var row = new EventLogRow
            {
                EventId = e.EventId,
                EventIdBin = e.EventId.ToByteArray(),
                EventName = e.EventName,
                StreamName = streamName,
                StreamVersion = streamVersion,
                SchemaVersion = e.SchemaVersion,
                ContentType = e.ContentType,
                // v65 P3 零拷贝路径（对齐 StoredEvent.From 与 DapperEventLog 用法）：PayloadArray/
                // MetadataArray 是 EventData 构造期 ToArray 得到的同一数组实例，EventData 构造后
                // 不可变（公开 API 契约，EventData.cs:60-73 声明 internal 消费方只读不写），
                // InsertAsync 仅读取后立即发送——免去每事件 payload/metadata 各一次防御性拷贝。
                Payload = e.PayloadArray,
                Metadata = e.MetadataArray,
                RecordedAt = now,
                ActorId = e.Audit.ActorId,
                Reason = e.Audit.Reason,
                CorrelationId = e.Audit.CorrelationId?.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                CausationId = e.Audit.CausationId?.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                TraceParent = e.Audit.TraceParent,
                TraceState = e.Audit.TraceState,
            };
            EventLogRow inserted;
            try
            {
                inserted = await Session.InsertAsync(row, ct).ConfigureAwait(false);
            }
            catch (DbException ex) when (SqlErrorClassifier.IsUniqueKeyViolation(ex))
            {
                // ITM-075：与批量化路径同款的冲突分类（逐行粒度用本事件版本作门槛）。
                // v5.0 对齐（2026-10-27）：先探本事件 EventId 撞库——逐行路径部分成功时
                // MAX 已被本批前序行推进，单一版本判定会把撞库误译为并发异常（这正是
                // v34 P3 声明的叠加窗口在本路径的可达形态）；撞库原样上抛，仅流被并发
                // 推进才转并发异常（对齐批路径三段判定与 PG 单条快路径）。
                long? actualVersion = null;
                var requerySucceeded = false;
                var idExists = false;
                try
                {
                    var eventIdText = e.EventId.ToString(null, System.Globalization.CultureInfo.InvariantCulture);
                    idExists = await Session.ScalarAsync<int>(
                        $"SELECT COUNT(*) FROM events WHERE event_id = {eventIdText}",
                        ct: ct).ConfigureAwait(false) > 0;
                    actualVersion = await Session.ScalarAsync<long?>(
                        $"SELECT MAX(stream_version) FROM events WHERE stream_name = {streamName}",
                        ct: ct).ConfigureAwait(false);
                    requerySucceeded = true;
                }
                catch (DbException)
                {
                    // 重查失败（如 PG aborted 事务）——放弃分类，走原始异常上抛
                }
                if (requerySucceeded && !idExists && (actualVersion ?? -1) >= streamVersion)
                    throw new EventStreamConcurrencyException(streamName, expectedVersion, actualVersion ?? -1);
                throw;
            }
            if (i == 0) firstGlobalPos = inserted.GlobalPosition;
            lastGlobalPos = inserted.GlobalPosition;
        }
#pragma warning restore PALORM005
        return (firstGlobalPos, lastGlobalPos);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<RecordedEvent> ReadStreamAsync(
        string streamName, long fromVersion = 0, int maxCount = int.MaxValue,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // ITM-163 修复：补 streamName 空白守卫（对齐 EventLogDbContext/InMemoryEventLog 同款）
        ArgumentException.ThrowIfNullOrWhiteSpace(streamName);
        // P3 修复（八轮评审）：补参数守卫，严格对齐 EFCore 版（EventLogDbContext ThrowIfLessThan(maxCount, 1)）
        // P3 修复（二十一轮）：补 fromVersion 非负守卫（对齐 EFCore 版 ThrowIfLessThan(fromVersion, 0)）
        ArgumentOutOfRangeException.ThrowIfLessThan(fromVersion, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        // ITM-079 修复：SQL LIMIT 下推（对齐 Dapper EventLogSql.ReadStream `LIMIT @max` / EFCore
        // EventLogDbContext `.Take` / InMemory 服务端上限）——原实现只做客户端计数截断，DB 仍全量
        // 返回（超长事件流下网络/内存空转）。maxCount != int.MaxValue 时拼接 `LIMIT {maxCount}`
        // 字面量（maxCount 是 int，非注入面；绕开 PalORM FormattableString 把插值参数化为
        // `LIMIT @p` 的 provider 兼容差异——SQLite/PG/MySQL 虽均接受 LIMIT 参数，但 int.MaxValue
        // 参数化在 PG 有边界问题）；等于 int.MaxValue（默认"不设上限"）时不加 LIMIT，由下方
        // 客户端计数兜底。字面量经 FormattableStringFactory.Create 编入 format 文本而非参数。
        var readStreamSql = FormattableStringFactory.Create(
            "SELECT global_position, event_id, event_id_bin, event_name, stream_name, stream_version, schema_version, content_type, payload, metadata, recorded_at, actor_id, reason, correlation_id, causation_id, trace_parent, trace_state FROM events WHERE stream_name = {0} AND stream_version >= {1} ORDER BY stream_version"
                + (maxCount != int.MaxValue ? $" LIMIT {maxCount}" : string.Empty),
            streamName, fromVersion);
        using var activity = PalActivitySource.StartEventLogReadStream(streamName, fromVersion);
        var read = 0;
        // ITM-167 修复：补 metrics（对齐 EventLogDbContext/InMemoryEventLog）并置入 finally——
        // 迭代器被消费方提前 Dispose（await foreach 中 break/抛异常）时尾部语句不执行，
        // finally 在任何退出路径都会记录已产出计数（对齐 InMemoryEventLog 二十一轮）；
        // 计数在 yield 前（对齐 InMemoryEventLog ITM-120）。
        try
        {
            if (UseBinaryEventId)
            {
                var binarySql = FormattableStringFactory.Create(
                    "SELECT global_position, event_id_bin, event_name, stream_name, stream_version, schema_version, content_type, payload, metadata, recorded_at, actor_id, reason, correlation_id, causation_id, trace_parent, trace_state FROM events WHERE stream_name = {0} AND stream_version >= {1} ORDER BY stream_version"
                        + (maxCount != int.MaxValue ? $" LIMIT {maxCount}" : string.Empty),
                    streamName, fromVersion);
                await foreach (var row in Session.QueryAsyncEnumerable<EventLogBinaryRow>(
                    binarySql, readFromReplica: !_readFromPrimary, ct: cancellationToken).ConfigureAwait(false))
                {
                    if (--maxCount < 0) yield break;
                    checked { read++; }
                    yield return ToRecorded(row);
                }
                yield break;
            }

            // 使用流式 QueryAsyncEnumerable —— 恒定内存读取（重要：超长事件流场景）
            // v66 P3：ConfigureAwait(false) 补齐（对齐文件内其余 await）——库代码避免捕获
            // 调用方 SyncContext；对 IAsyncEnumerable 用 ConfiguredAsyncEnumerable 扩展。
            // 读副本标注（2026-09-25 特性审计裁决）：纯读流无 read-after-write 依赖——
            // 上游契约（6.6.0 XML 复核，2026-10-20 升位；6.4.x 系列前核）：readFromReplica=true 且未配置 ReadConnectionString 时
            // 逐位回落主库（未配置=行为不变）；配置后本读流可走副本。6.4.0 ARCH-001 读路由收口（READ-002 opt-in 教义 6.6.0 XML 明示不回归，与 6.4.x 逐字同文）
            // （2026-10-06）后 opt-in 教义明示不回归（CreateReadRoutedCommandAsync 分支③——本调用无事务无并行作用域）。
            await foreach (var row in Session.QueryAsyncEnumerable<EventLogRow>(readStreamSql, readFromReplica: !_readFromPrimary, ct: cancellationToken).ConfigureAwait(false))
            {
                if (--maxCount < 0) yield break; // P3 修复：先减后判（maxCount=0 时零产出，对齐 EFCore ThrowIfLessThan(1)）
                checked { read++; }
                yield return ToRecorded(row, streamName, UseBinaryEventId);
            }
        }
        finally
        {
            // v25 P3 指标族（D5）：pal.eventlog.read_count SetTag 移除——读取数量随
            // maxCount 无界，高基数命中 ITM-229 清理标准（与 InMemory/EFCore 实现同步）；
            // 计数保留在 EventLogRead 指标
            PalMetrics.EventLogRead.Add(read);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<RecordedEvent> ReadAllAsync(
        long fromPosition = 0, int maxCount = int.MaxValue,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // P3 修复（八轮评审）：补参数守卫（对齐 EFCore 版）+ 先判后产出——原"产出 1 条后再判"
        // 在 maxCount=0 时会多产出 1 条；结构与 ReadStreamAsync 统一。
        // P3 修复（二十一轮）：补 fromPosition 非负守卫（对齐 EFCore 版 ThrowIfLessThan(fromPosition, 0)）
        ArgumentOutOfRangeException.ThrowIfLessThan(fromPosition, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        // ITM-079 修复：SQL LIMIT 下推（同 ReadStreamAsync——语义与字面量拼接方式一致）
        // T2-01（ADR-042 勘正版）：取提交水位作为上界。水位行或水位表缺失时返回 null，
        // 走不带上界的原 SQL，行为与实施前一致。
        var watermark = await TryReadWatermarkAsync(cancellationToken).ConfigureAwait(false);
        var limitClause = maxCount != int.MaxValue ? $" LIMIT {maxCount}" : string.Empty;
        var readAllSql = watermark is { } upper
            ? FormattableStringFactory.Create(
                "SELECT global_position, event_id, event_id_bin, event_name, stream_name, stream_version, schema_version, content_type, payload, metadata, recorded_at, actor_id, reason, correlation_id, causation_id, trace_parent, trace_state FROM events WHERE global_position >= {0} AND global_position <= {1} ORDER BY global_position" + limitClause,
                fromPosition, upper)
            : FormattableStringFactory.Create(
                "SELECT global_position, event_id, event_id_bin, event_name, stream_name, stream_version, schema_version, content_type, payload, metadata, recorded_at, actor_id, reason, correlation_id, causation_id, trace_parent, trace_state FROM events WHERE global_position >= {0} ORDER BY global_position" + limitClause,
                fromPosition);
        using var activity = PalActivitySource.StartEventLogReadAll(fromPosition);
        var read = 0;
        // ITM-167 修复：补 metrics 并置入 finally + yield 前计数（同 ReadStreamAsync，
        // 对齐 EventLogDbContext/InMemoryEventLog）。
        try
        {
            if (UseBinaryEventId)
            {
                var binarySql = watermark is { } binaryUpper
                    ? FormattableStringFactory.Create(
                        "SELECT global_position, event_id_bin, event_name, stream_name, stream_version, schema_version, content_type, payload, metadata, recorded_at, actor_id, reason, correlation_id, causation_id, trace_parent, trace_state FROM events WHERE global_position >= {0} AND global_position <= {1} ORDER BY global_position" + limitClause,
                        fromPosition, binaryUpper)
                    : FormattableStringFactory.Create(
                        "SELECT global_position, event_id_bin, event_name, stream_name, stream_version, schema_version, content_type, payload, metadata, recorded_at, actor_id, reason, correlation_id, causation_id, trace_parent, trace_state FROM events WHERE global_position >= {0} ORDER BY global_position" + limitClause,
                        fromPosition);
                await foreach (var row in Session.QueryAsyncEnumerable<EventLogBinaryRow>(
                    binarySql, readFromReplica: !_readFromPrimary, ct: cancellationToken).ConfigureAwait(false))
                {
                    if (--maxCount < 0) yield break;
                    checked { read++; }
                    yield return ToRecorded(row);
                }
                yield break;
            }

            // 读副本标注（同 ReadStreamAsync——纯读流无 read-after-write 依赖，未配置读串时回落主库）
            await foreach (var row in Session.QueryAsyncEnumerable<EventLogRow>(readAllSql, readFromReplica: !_readFromPrimary, ct: cancellationToken).ConfigureAwait(false))
            {
                if (--maxCount < 0) yield break; // P3 修复（八轮评审）：先减后判——对齐 ReadStreamAsync 结构
                checked { read++; }
                yield return ToRecorded(row, row.StreamName, UseBinaryEventId);
            }
        }
        finally
        {
            // v25 P3 指标族（D5）：pal.eventlog.read_count SetTag 移除——同 ReadStreamAsync
            PalMetrics.EventLogRead.Add(read);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// ADR-039 / 审计 A1：与 <see cref="AppendAsync"/> 的并发预检查同一条聚合 SQL，
    /// 零事件物化。流不存在返回 -1。
    /// </remarks>
    public async ValueTask<long> GetStreamVersionAsync(
        string streamName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamName);
        cancellationToken.ThrowIfCancellationRequested();

        var max = await Session.ScalarAsync<long?>(
            $"SELECT MAX(stream_version) FROM events WHERE stream_name = {streamName}",
            ct: cancellationToken).ConfigureAwait(false);
        return max ?? -1L;
    }

    /// <summary>EventLogRow → RecordedEvent 领域类型（零拷贝路径，payload/metadata 直接引用 byte[]）。</summary>
    private static RecordedEvent ToRecorded(EventLogRow row, string streamName, bool useBinaryEventId)
    {
        // P2 定案：审计 6 字段全量还原（此前 4 个追踪字段回填 null，备份/迁移往返后追踪链断）
        var audit = string.IsNullOrEmpty(row.ActorId) && string.IsNullOrEmpty(row.Reason)
            && string.IsNullOrEmpty(row.CorrelationId) && string.IsNullOrEmpty(row.CausationId)
            && string.IsNullOrEmpty(row.TraceParent) && string.IsNullOrEmpty(row.TraceState)
            ? EventAuditMetadata.Empty
            : new EventAuditMetadata(row.ActorId, row.Reason,
                ParseUlid(row.CorrelationId), ParseUlid(row.CausationId),
                row.TraceParent, row.TraceState);

        // P2 修复（零拷贝真化）：Rehydrate 会 ToArray 复制 payload/metadata；
        // InternalsVisibleTo 补 PalORM 后走 RehydrateFromBytes（真零拷贝，与 EFCore/StoredEvent 同路径）
        var eventId = useBinaryEventId && row.EventIdBin is { Length: 16 }
            ? Ulid.New(row.EventIdBin)
            : row.EventId;
        return RecordedEvent.RehydrateFromBytes(
            streamName, row.StreamVersion, row.GlobalPosition, row.RecordedAt,
            eventId, row.EventName, row.SchemaVersion, row.ContentType,
            row.Payload, row.Metadata, audit);
    }

    /// <summary>二进制投影行 → RecordedEvent；NULL/非 16 字节直接失败，不静默回退。</summary>
    private static RecordedEvent ToRecorded(EventLogBinaryRow row)
    {
        var audit = string.IsNullOrEmpty(row.ActorId) && string.IsNullOrEmpty(row.Reason)
            && string.IsNullOrEmpty(row.CorrelationId) && string.IsNullOrEmpty(row.CausationId)
            && string.IsNullOrEmpty(row.TraceParent) && string.IsNullOrEmpty(row.TraceState)
            ? EventAuditMetadata.Empty
            : new EventAuditMetadata(row.ActorId, row.Reason,
                ParseUlid(row.CorrelationId), ParseUlid(row.CausationId),
                row.TraceParent, row.TraceState);

        if (row.EventIdBin is not { Length: 16 })
            throw new InvalidOperationException(
                $"Event at global position {row.GlobalPosition} has no 16-byte event_id_bin; run the M4 backfill before enabling binary reads.");

        return RecordedEvent.RehydrateFromBytes(
            row.StreamName, row.StreamVersion, row.GlobalPosition, row.RecordedAt,
            Ulid.New(row.EventIdBin), row.EventName, row.SchemaVersion, row.ContentType,
            row.Payload, row.Metadata, audit);
    }

    /// <summary>安全解析 Ulid 字符串 —— 脏数据返回 null 而非抛异常（与 OutboxMessageRow P0-6 同风格）。</summary>
    private static Ulid? ParseUlid(string? value)
        => value is not null && Ulid.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var ulid)
            ? ulid
            : (Ulid?)null;

    // ── 提交水位（T2-01，ADR-042 勘正版）──

    /// <summary>水位行的键；单行表，一个事件日志一个水位。</summary>
    private const string WatermarkId = "default";

    /// <summary>PG 事务内保护水位语句的保存点名。</summary>
    private const string WatermarkSavepointName = "palddd_event_log_watermark";

    /// <summary>水位表状态：未知，尚待探测。</summary>
    private const int WatermarkTableUnknown = 0;

    /// <summary>水位表状态：已确认存在。</summary>
    private const int WatermarkTablePresent = 1;

    /// <summary>
    /// 水位表状态：已确认不存在。本实例不再发水位语句，避免未建表的调用方在每次追加与
    /// 读取上多付一次必然失败的往返。
    /// </summary>
    private const int WatermarkTableAbsent = 2;

    private int _watermarkTableState;

    /// <summary>
    /// 把提交水位推进到 <paramref name="lastGlobalPosition"/>（取较大值，不回退）。
    /// 追加挂在环境事务上时，水位语句加入同一事务，随事件一起提交或回滚。
    /// <para>
    /// 水位表由调用方建表。表缺失时跳过推进并计数 <see cref="PalMetrics.EventLogWatermarkSkipped"/>，
    /// 已完成的写入不受影响。PG 的事务在访问缺失表后会进入 aborted 状态（25P02，实测），
    /// 所以挂环境事务且尚未探测过时先用保存点包住，失败即回滚到保存点。SQLite 与 MySQL
    /// 访问缺失表后事务仍可用（实测），直接执行。保存点不显式释放，随事务结束自动清理。
    /// </para>
    /// </summary>
    private async Task AdvanceWatermarkAsync(long lastGlobalPosition, CancellationToken ct)
    {
        if (Volatile.Read(ref _watermarkTableState) == WatermarkTableAbsent)
        {
            PalMetrics.EventLogWatermarkSkipped.Add(1);
            return;
        }

        var tx = PalOrmAmbientTransaction.TryGet(Session);
        var useSavepoint = tx is not null
            && TProvider.Dialect == SqlDialect.PostgreSql
            && Volatile.Read(ref _watermarkTableState) == WatermarkTableUnknown;

        if (useSavepoint)
            await Session.SavepointAsync(tx!, WatermarkSavepointName, ct).ConfigureAwait(false);

        try
        {
            // 方言 UPSERT：SQLite/PG 用 ON CONFLICT，MySQL 用 ON DUPLICATE KEY UPDATE。
            // PG 的 MAX() 是聚合函数，两值取大必须用 GREATEST（PG 18.6 实测 42883）。
            // MySQL 的 VALUES(col) 在 8.0.20 起标记弃用但 8.4 仍可用（真库实测无警告）。
            var sql = TProvider.Dialect switch
            {
                SqlDialect.PostgreSql => FormattableStringFactory.Create(
                    "INSERT INTO event_log_watermark (id, watermark) VALUES ({0}, {1}) ON CONFLICT (id) DO UPDATE SET watermark = GREATEST(event_log_watermark.watermark, excluded.watermark)",
                    WatermarkId, lastGlobalPosition),
                SqlDialect.MySql => FormattableStringFactory.Create(
                    "INSERT INTO event_log_watermark (id, watermark) VALUES ({0}, {1}) ON DUPLICATE KEY UPDATE watermark = GREATEST(event_log_watermark.watermark, VALUES(watermark))",
                    WatermarkId, lastGlobalPosition),
                _ => FormattableStringFactory.Create(
                    "INSERT INTO event_log_watermark (id, watermark) VALUES ({0}, {1}) ON CONFLICT (id) DO UPDATE SET watermark = MAX(event_log_watermark.watermark, excluded.watermark)",
                    WatermarkId, lastGlobalPosition),
            };
            await Session.ExecuteAsync(sql, ct).ConfigureAwait(false);
            Volatile.Write(ref _watermarkTableState, WatermarkTablePresent);
        }
        catch (Exception ex) when (SqlErrorClassifier.IsTableMissing(ex))
        {
            Volatile.Write(ref _watermarkTableState, WatermarkTableAbsent);
            PalMetrics.EventLogWatermarkSkipped.Add(1);
            if (useSavepoint)
                await Session.RollbackToAsync(tx!, WatermarkSavepointName, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 读取提交水位；水位行或水位表不存在时返回 null（调用方按「不限制上界」处理）。
    /// PG 环境事务内访问缺失表会让事务进入 aborted 状态（25P02，实测），故用保存点保护。
    /// </summary>
    private async ValueTask<long?> TryReadWatermarkAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _watermarkTableState) == WatermarkTableAbsent)
            return null;

        var tx = PalOrmAmbientTransaction.TryGet(Session);
        var useSavepoint = tx is not null
            && TProvider.Dialect == SqlDialect.PostgreSql
            && Volatile.Read(ref _watermarkTableState) == WatermarkTableUnknown;

        if (useSavepoint)
            await Session.SavepointAsync(tx!, WatermarkSavepointName, ct).ConfigureAwait(false);

        try
        {
            var value = await Session.ScalarAsync<long?>(
                $"SELECT watermark FROM event_log_watermark WHERE id = {WatermarkId}", ct: ct).ConfigureAwait(false);
            // 查询成功即证明表存在；无行时返回 null（首次追加前的新库）。
            Volatile.Write(ref _watermarkTableState, WatermarkTablePresent);
            return value;
        }
        catch (Exception ex) when (SqlErrorClassifier.IsTableMissing(ex))
        {
            Volatile.Write(ref _watermarkTableState, WatermarkTableAbsent);
            if (useSavepoint)
                await Session.RollbackToAsync(tx!, WatermarkSavepointName, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
    }

}
