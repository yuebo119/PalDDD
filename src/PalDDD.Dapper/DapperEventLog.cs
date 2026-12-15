// ─────────────────────────────────────────────────────────────
// 📜 DapperEventLog — Dapper 事件日志（乐观并发 + DbDataReader 真流式读取）
// ─────────────────────────────────────────────────────────────
// AOT 安全性：
//   ✅ 读取路径是 DbDataReader 逐行 yield（SequentialAccess），峰值内存只与本行载荷相关；
//      原 QueryAsync<EventLogRow> 的反射物化路径已删除（EventLogRow/ToRecordedEvent 0 引用）。
//   ✅ 手写 SQL — 所有 SQL 在编译时确定，零动态构建。
//
// 💡 什么是事件日志（EventLog）？
//   ｜ 事件溯源（Event Sourcing）的核心存储模式——只追加（Append-Only），不修改。
//   ｜ 每个事件按顺序记录到 Events 表，通过 StreamName + StreamVersion 唯一定位。
//   ｜ 聚合的当前状态 = 从第一个事件开始重放到最新的结果。
//   ｜ 好处：完整审计历史、时间旅行调试、事件回放重建投影。
//
// 💡 乐观并发控制（Optimistic Concurrency）：
//   ｜ AppendAsync 先查询 MAX(StreamVersion)，再用 ExpectedStreamVersion 校验。
//   ｜ 如果版本不匹配 → 抛出 EventStreamConcurrencyException。
//   ｜ 这避免了悲观锁，同时保证了事件流的顺序一致性。
//
// 💡 跨数据库差异：
//   ｜ PostgreSQL → RETURNING GlobalPosition（一条语句拿到自增ID）
//   ｜ MySQL → SELECT LAST_INSERT_ID()
//   ｜ SQLite → SELECT last_insert_rowid()
// ─────────────────────────────────────────────────────────────

using System.Data;
using System.Text;
using Dapper;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using PalUlid = ByteAether.Ulid.Ulid;
using static PalDDD.Dapper.DapperSqlErrorClassifier;

using PalDDD.Core.Diagnostics;
using PalDDD.EventLog;
using System.Runtime.InteropServices;
namespace PalDDD.Dapper;

/// <summary>Dapper 事件日志 — 实现 IEventLog 接口</summary>
/// <remarks>v8 声明：唯一不显式 EnsureOpen 的 Store——依赖 Dapper CommandDefinition
/// auto-open/close 兜底（事务场景连接必已 open）。
/// v9 修复 P1-1：本注释原以行内 // 形式加在类声明行，把 ": IEventLog" 吞进注释行尾——
/// 接口声明静默丢失（build/测试/快照三重缺口均未拦，验证轮 v9 抓出）；现移入 XML doc 并恢复声明。</remarks>
public sealed class DapperEventLog : IEventLog, IEventLogVersionReader
{
    private readonly DbConnection _connection;
    private readonly DbTransaction? _transaction;
    /// <summary>生效事务（二轮评审 T5）：显式构造参数优先，否则查同连接 DapperUnitOfWork
    /// 的 ambient 活动事务——DI 解析的 Store（构造时无事务）也能参与 UoW 事务边界。</summary>
    private DbTransaction? Tx => _transaction ?? DapperAmbientTransaction.TryGet(_connection);

    private readonly DapperDbType _dbType;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// 读取时优先使用 event_id_bin（M4）。默认 false 回退文本列；存量行回填后置 true。
    /// </summary>
    public bool UseBinaryEventId { get; set; }

    /// <param name="dbType">数据库类型（用于选择 INSERT ... RETURNING / LAST_INSERT_ID / last_insert_rowid 语法）。
    /// v33 P3 声明：默认 Sqlite 仅为既有直连调用方兼容；非 SQLite 用户必须显式传 dbType
    ///（PG 报类型错误可见，MySQL 静默时差混存）。</param>
    public DapperEventLog(
        DbConnection connection,
        DbTransaction? transaction = null,
        DapperDbType dbType = DapperDbType.Sqlite,
        TimeProvider? timeProvider = null)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        DapperConnectionGuard.Validate(connection, dbType);
        _transaction = transaction;
        _dbType = dbType;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async ValueTask<AppendEventsResult> AppendAsync(
        string streamName,
        ExpectedStreamVersion expectedVersion,
        IReadOnlyList<EventData> events,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamName);
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0) throw new ArgumentException("至少需要一个事件。", nameof(events));
        // R04（2026-12-15 评审）：入口先检查取消令牌——传已取消令牌时不得写入任何行
        //（修前令牌被忽略，已取消调用仍写入 1 行）。
        cancellationToken.ThrowIfCancellationRequested();

        // v37 P3：写侧观测（镜像 v36 PalOrmEventLog 修复形态，对齐 EventLogDbContext 与
        // InMemoryEventLog 的 StartEventLogAppend 形态）——Dapper 路径此前完全无 Activity/
        // metrics，追加耗时与吞吐不可见；成功路径 return 前 EventLogAppended 计数
        //（并发冲突等异常路径不计数，与 EFCore/PalORM 姊妹一致）
        using var activity = PalActivitySource.StartEventLogAppend(streamName, events.Count);

        var result = await AppendCoreAsync(streamName, expectedVersion, events, cancellationToken).ConfigureAwait(false);

        // T2-01（ADR-042 勘正版）：追加成功后把提交水位推进到本批最大位置。
        // T3-09：append 已提交后水位只是一条辅助语句——用独立令牌并降级失败，
        // 修前沿用请求令牌，取消窗口把已提交写入报成失败，调用方重试撞唯一索引。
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

    // 写入语句不接收取消令牌是既有行为（半途取消会留下部分写入），本次改动不改变该语义。
    private async ValueTask<AppendEventsResult> AppendCoreAsync(
        string streamName,
        ExpectedStreamVersion expectedVersion,
        IReadOnlyList<EventData> events,
        CancellationToken cancellationToken)
    {
        // R04：进入任何写入前检查取消令牌（命令重载不接受 ct——Dapper.AOT 约束；以显式
        // 检查点覆盖入口与写入前两个时机）。
        cancellationToken.ThrowIfCancellationRequested();
        // I（2026-10-10 优化轮，r3 实证后收窄为 PG 门控）：单事件原子追加快路径——
        // INSERT..SELECT 子查询在服务端原子计算 MAX(stream_version)+1，读+插单往返（原路径
        // MAX 预查 + INSERT 两次往返），同时消除该子路径的 TOCTOU 窗口。**方言门控依据
        //（2026-10-10 三方言实测）**：PG -15%（968→820μs，E2.6% ✓，网络往返主导收益成立）；
        // MySQL -5.3% 但 E6.8%（噪声带内，证据不足，不启用）；SQLite +44% 反向劣化
        //（本地往返近零，省往返收益被子查询复杂度反超）——故仅 PG 走本路径，MySQL/SQLite
        // 维持原路径不变。
        // B4（EPSL 地毯审计 2026-10-16）：快路径从 Any 单形态扩展为四版本语义全覆盖——
        // Exact/NoStream/StreamExists 加守卫谓词（服务端原子判定，失匹零行插入），语义与
        // 预查 + Matches 失败逐字一致（重查实际版本转并发异常），省预查往返。k>1 走批路径。
        if (events.Count == 1 && _dbType == DapperDbType.PostgreSql)
        {
            var evt = events[0];
            var nowFast = _timeProvider.GetUtcNow();
            // 参数形态镜像下方慢路径（byte[] 显式 DbType.Binary 的 AOT 实验结论同源），
            // 唯一差异：StreamVersion 不传（服务端原子计算）
            var dpFast = new DynamicParameters();
            dpFast.Add("EventId", DapperAotInitializer.ToSqliteParameter(evt.EventId));
            dpFast.Add("EventIdBin", evt.EventId.ToByteArray(), DbType.Binary);
            dpFast.Add("EventName", evt.EventName);
            dpFast.Add("StreamName", streamName);
            dpFast.Add("SchemaVersion", evt.SchemaVersion);
            dpFast.Add("ContentType", evt.ContentType);
            dpFast.Add("Payload", evt.PayloadArray, DbType.Binary);
            dpFast.Add("Metadata", evt.MetadataArray, DbType.Binary);
            dpFast.Add("RecordedAt", ToTimeParam(nowFast));
            dpFast.Add("ActorId", evt.Audit.ActorId);
            dpFast.Add("Reason", evt.Audit.Reason);
            dpFast.Add("CorrelationId", evt.Audit.CorrelationId?.ToString(null, System.Globalization.CultureInfo.InvariantCulture));
            dpFast.Add("CausationId", evt.Audit.CausationId?.ToString(null, System.Globalization.CultureInfo.InvariantCulture));
            dpFast.Add("TraceParent", evt.Audit.TraceParent);
            dpFast.Add("TraceState", evt.Audit.TraceState);
            var sqlFast = expectedVersion.Kind switch
            {
                ExpectedStreamVersionKind.NoStream => EventLogSql.AppendSingleNoStreamPG,
                ExpectedStreamVersionKind.StreamExists => EventLogSql.AppendSingleStreamExistsPG,
                ExpectedStreamVersionKind.Exact => EventLogSql.AppendSingleExactPG,
                _ => EventLogSql.AppendSingleAnyPG,
            };
            if (expectedVersion.Kind == ExpectedStreamVersionKind.Exact)
                dpFast.Add("ExpectedVersion", expectedVersion.Version);

            List<AppendSingleRow> rows;
            try
            {
                rows = (await _connection.QueryAsync<AppendSingleRow>(sqlFast, dpFast, Tx).ConfigureAwait(false)).ToList();
            }
            catch (System.Data.Common.DbException ex) when (IsUniqueConstraintViolation(ex))
            {
                var idExists = false;
                long? actualVersion = null;
                var classifySucceeded = false;
                try
                {
                    idExists = await _connection.QuerySingleAsync<int>(
                        EventLogSql.EventIdExists, new { id = evt.EventId }, Tx).ConfigureAwait(false) > 0;
                    actualVersion = await _connection.QueryFirstOrDefaultAsync<long?>(
                        EventLogSql.MaxVersion, new { name = streamName }, Tx).ConfigureAwait(false);
                    classifySucceeded = true;
                }
                catch (System.Data.Common.DbException)
                {
                    // 分类查询自败（如 PG aborted 事务 25P02）——放弃分类，原始冲突异常上抛
                }
                if (classifySucceeded)
                {
                    if (idExists)
                        throw;
                    throw new EventStreamConcurrencyException(streamName, expectedVersion, actualVersion ?? -1);
                }
                throw;
            }

            // B4：守卫形态（非 Any）失匹 = 零行插入（无异常）——重查实际版本转统一并发
            // 异常（与预查路径 Matches 失败同款分类）；aborted 事务下重查自败，actual=-1
            // 保守上抛（外层事务回滚，不产生误判）。Any 无守卫谓词恒 1 行，本分支不可达。
            if (rows.Count == 0)
            {
                long? guardActual = null;
                try
                {
                    guardActual = await _connection.QueryFirstOrDefaultAsync<long?>(
                        EventLogSql.MaxVersion, new { name = streamName }, Tx).ConfigureAwait(false);
                }
                catch (System.Data.Common.DbException)
                {
                    // 重查自败——保守上抛并发异常（actual=-1）
                }
                throw new EventStreamConcurrencyException(streamName, expectedVersion, guardActual ?? -1);
            }

            var row = rows[0];
            PalMetrics.EventLogAppended.Add(1);
            return new AppendEventsResult(
                streamName, row.StreamVersion, row.StreamVersion, row.GlobalPosition, row.GlobalPosition);
        }

        // 2026-10-20 性能轮：PG 多条追加原子化。原路径是 MAX 预检 + 多行 INSERT 两次往返；
        // 守卫版本（NoStream/StreamExists/Exact）可把版本判定下推为 INSERT..SELECT 的 WHERE
        // 谓词，服务端原子计算 MAX+序号，单往返完成判定与写入（单事件 PG 快路径的多行推广）。
        // 行数上限复用 PostgreSqlBatchRowLimit：每行 13 个参数 + 2 个共享参数，PG 占位符上限
        // 65535，超过约 5041 行会溢出；超限回落下方预检 + 分块路径（单块仍为单语句）。
        // Any 保持原预检路径：无版本守卫时唯一冲突无法区分「并发追加」与「批内 EventId 重复」，
        // 预检快照是现有分类语义的基准。
        var now = _timeProvider.GetUtcNow();
        if (events.Count > 1
            && events.Count <= PostgreSqlBatchRowLimit
            && _dbType == DapperDbType.PostgreSql
            && expectedVersion.Kind != ExpectedStreamVersionKind.Any)
        {
            return await AppendEventBatchPostgreSqlAtomicAsync(
                streamName, expectedVersion, now, events, Tx, cancellationToken).ConfigureAwait(false);
        }

        // 📐 事务契约（P2 定案声明）：批量追加的原子性由调用方事务保证——传入
        // Tx 则整批可回滚；未传时中途失败会留下前半批（部分写入）。
        // EFCore 版在内部事务中自动回滚，Dapper 版依赖外部 UoW（两版契约差异是
        // Dapper 连接由调用方持有的设计结果——与 PalORM 版一致）。
        // 1. 乐观并发检查（P0-2 修复：原 expectedVersion.Matches 返回值被丢弃）
        var currentVersion = await _connection.QueryFirstOrDefaultAsync<long?>(
            EventLogSql.MaxVersion,
                new { name = streamName }, Tx).ConfigureAwait(false);
        if (!expectedVersion.Matches(currentVersion ?? -1))
            throw new EventStreamConcurrencyException(streamName, expectedVersion, currentVersion ?? -1);

        // 2. 批量插入事件 — 根据数据库类型选择返回 ID 语法
        var version = (currentVersion ?? -1) + 1;
        var firstVersion = version;

        var sql = _dbType switch
        {
            DapperDbType.PostgreSql => EventLogSql.InsertPG,
            DapperDbType.MySql => EventLogSql.InsertMySql,
            _ => EventLogSql.InsertSqlite
        };

        // B-4（EPSL 地毯审计 2026-10-11）：PG k>1 多行 VALUES + RETURNING 单往返——原 k 次
        // INSERT..RETURNING 各一往返（批化锚对照 Outbox AddBatch5）。冲突分类等价：多行
        // INSERT 单语句原子（任一行违反唯一索引整批不入库），冲突后重查 MaxVersion——高于
        // 预检查快照即外部并发写入者（转统一并发异常），等于快照即批内/存量 EventId 重复
        //（原样上抛，与逐条路径的 P3 九轮分类同构）。
        // A12（S1 轮，2026-10-15）：门控扩展 SQLite——B-4 原注释「MySQL/SQLite 自增无多行
        // RETURNING 语义」对 SQLite 不成立：多行 VALUES + RETURNING 是 SQL 标准形态
        //（3.35+），Microsoft.Data.Sqlite 支持（仓内 InsertSqlite 单行 RETURNING 与 PalORM
        // SQLite 租约 UPDATE..RETURNING 均在用）；其引用的「三方言实测定案」是
        // INSERT..SELECT 子查询形态（Any 单语句快路径，SQLite +44% 劣化不启用），与多行
        // VALUES 形态不同，不构成对本形态的否决。
        // B2（EPSL 地毯审计 2026-10-16）：门控扩展 MySQL——原「登记延后」的两条理由逐一
        // 实证后均不成立：① 无 RETURNING 属实但可用「多行 VALUES INSERT + 版本范围回查
        // MIN/MAX」两往返达成（无自增连续性假设，见 EventLogSql.PositionRangeMySql）；
        // ②「自增连续性在 innodb_autoinc_lock_mode=2 下不保证」对已知行数的多行 VALUES
        // 不成立——wslc mysql84 8.4.11 mode 2 实测：5 行多行 INSERT 的
        // LAST_INSERT_ID()=首行值且 min/max=1/5 连续无间隙（mode 2 的间隙仅作用于
        // 行数不确定的 bulk insert）。且本实现不依赖连续性（范围回查按版本区间）。
        // 收益：k 次 INSERT..SELECT LAST_INSERT_ID 往返 → 2 往返（INSERT + 范围回查），
        // k≥3 净胜（k=5 典型形态 5→2）。MySQL 行上限 4000（14 参/行 = 56000 < PG/MySQL
        // 65535 占位符上限；SQL 文本 ~1MB < max_allowed_packet 默认 64MB）。
        // T2-06（2026-12-13）：MySQL 行上限再按 payload 字节预算收紧——行数上限只约束
        // 占位符数，不约束单语句字节数；二进制参数经 MySQL 文本协议十六进制编码放大
        // 约一倍，4000 行 × 16 KB payload 实测 132 MB packet（默认 max_allowed_packet
        // 64 MB 直接拒绝）。预算固定 8 MB 原始数据（编码后约 16 MB，留 4 倍余量）。
        var batchRowLimit = EffectiveBatchRowLimit(_dbType, events, start: 0);
        if (events.Count > 1 && batchRowLimit > 0)
        {
            if (events.Count <= batchRowLimit)
            {
                if (_dbType == DapperDbType.MySql)
                    return await AppendEventBatchMySqlAsync(
                        streamName, expectedVersion, currentVersion, version, now, events, Tx, cancellationToken).ConfigureAwait(false);
                return await AppendEventBatchAsync(
                    streamName, expectedVersion, currentVersion, version, now, events, Tx, cancellationToken).ConfigureAwait(false);
            }

            // R03（2026-12-15 评审）+ 性能 A（2026-12-15 评审）：超过单条语句行上限时按上限
            // 分块，每块一条多行语句（消除 SQLite > 64 条退化为逐条的成本突变）；无外部事务
            // 时自建事务，保证一次逻辑追加默认原子（修前 SQLite 65/128 条失败留 64/127 行）。
            // 有外部事务时回滚责任归调用方（文档已在事务契约声明）。
            // MySQL payload 预算按每个偏移重新累加（修前复用首段步长：1+1+5 后次组可累积
            // 15 MiB 超过 8 MiB 目标）；单条超目标按 1 行块处理（由部署侧 max_allowed_packet 定）。
            cancellationToken.ThrowIfCancellationRequested();
            var ownTx = Tx is null ? await _connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false) : null;
            var tx = Tx ?? ownTx;
            try
            {
                var firstGlobalPosChunked = 0L;
                var lastGlobalPosChunked = 0L;
                for (var offset = 0; offset < events.Count;)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var chunkStep = _dbType == DapperDbType.MySql
                        ? EffectiveBatchRowLimit(_dbType, events, offset)
                        : batchRowLimit;
                    var count = Math.Min(chunkStep, events.Count - offset);
                    var chunk = SliceEvents(events, offset, count);
                    var chunkCurrentVersion = currentVersion + offset;
                    var chunkFirstVersion = version + offset;
                    var result = _dbType == DapperDbType.MySql
                        ? await AppendEventBatchMySqlAsync(streamName, expectedVersion, chunkCurrentVersion, chunkFirstVersion, now, chunk, tx, cancellationToken).ConfigureAwait(false)
                        : await AppendEventBatchAsync(streamName, expectedVersion, chunkCurrentVersion, chunkFirstVersion, now, chunk, tx, cancellationToken).ConfigureAwait(false);
                    if (offset == 0)
                        firstGlobalPosChunked = result.FirstGlobalPosition;
                    lastGlobalPosChunked = result.LastGlobalPosition;
                    offset += count;
                }
                if (ownTx is not null)
                    await ownTx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new AppendEventsResult(
                    streamName, firstVersion, firstVersion + events.Count - 1,
                    firstGlobalPosChunked, lastGlobalPosChunked);
            }
            catch
            {
                if (ownTx is not null)
                {
                    try { await ownTx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception rbEx) when (rbEx is InvalidOperationException or System.Data.Common.DbException) { /* 事务已失效 */ }
                }
                throw;
            }
            finally
            {
                if (ownTx is not null)
                    await ownTx.DisposeAsync().ConfigureAwait(false);
            }
        }

        long firstGlobalPos = 0;
        long lastGlobalPos = 0; // P1 修复（四轮评审）：循环内跟踪，替代算术推导
        // F7 声明（第五十四轮片4，2026-09-19）：events 含 null 元素时循环内 NRE（evt.EventId
        // 解引用）——与 PalOrmEventLog.cs:74-76 同分叉同声明（省一次遍历，失败点相同仅异常
        // 类型不同）；EF 栈是逐元素 ThrowIfNull 的 ArgumentException。行为 2:1 已知，三方
        // 对齐属独立变更（若做，对齐方向为入口统一 ThrowIfNull）
        // R03：多条逐条路径无外部事务时自建事务，保证一次逻辑追加默认原子。
        cancellationToken.ThrowIfCancellationRequested();
        var loopOwnTx = events.Count > 1 && Tx is null
            ? await _connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        var loopTx = Tx ?? loopOwnTx;
        try
        {
            for (int i = 0; i < events.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var evt = events[i];
                long pos;
                try
                {
                    // 🔬 AOT 实验：参数走 DynamicParameters——1.1.0 List expansion 把匿名对象里的
                    //    byte[]（Payload/Metadata）误判为 IN 列表做 PackListParameters 展开（SQL 变
                    //    行值，SQLite "row value misused"）；byte[] 用显式 DbType.Binary。
                    var dp = new DynamicParameters();
                    dp.Add("EventId", DapperAotInitializer.ToSqliteParameter(evt.EventId));
                    dp.Add("EventIdBin", evt.EventId.ToByteArray(), DbType.Binary);
                    dp.Add("EventName", evt.EventName);
                    dp.Add("StreamName", streamName);
                    dp.Add("StreamVersion", version++);
                    dp.Add("SchemaVersion", evt.SchemaVersion);
                    dp.Add("ContentType", evt.ContentType);
                    // v65 P3 零拷贝路径（对齐 StoredEvent.From 用法）：PayloadArray/MetadataArray
                    // 是 EventData 构造期 ToArray 得到的同一数组实例，EventData 构造后不可变（公开
                    // API 契约，EventData.cs:60-73 声明 internal 消费方只读不写），Dapper 仅读取
                    // 后立即发送——免去每事件 payload/metadata 各一次防御性拷贝。
                    dp.Add("Payload", evt.PayloadArray, DbType.Binary);
                    dp.Add("Metadata", evt.MetadataArray, DbType.Binary);
                    dp.Add("RecordedAt", ToTimeParam(now));
                    // 修复覆盖残留：此前硬编码 null——actor/reason 也从未真正持久化过；
                    // 现按 EventData.Audit 全量映射 6 字段（对齐 PalORM/EFCore）
                    dp.Add("ActorId", evt.Audit.ActorId);
                    dp.Add("Reason", evt.Audit.Reason);
                    dp.Add("CorrelationId", evt.Audit.CorrelationId?.ToString(null, System.Globalization.CultureInfo.InvariantCulture));
                    dp.Add("CausationId", evt.Audit.CausationId?.ToString(null, System.Globalization.CultureInfo.InvariantCulture));
                    dp.Add("TraceParent", evt.Audit.TraceParent);
                    dp.Add("TraceState", evt.Audit.TraceState);
                    pos = await _connection.QuerySingleAsync<long>(sql, dp, loopTx).ConfigureAwait(false);
                }
                catch (System.Data.Common.DbException ex) when (IsUniqueConstraintViolation(ex))
                {
                    // P2 修复：TOCTOU 窗口（预检查后并发写入）由唯一索引兜底，转换为统一并发异常。
                    // EventId 冲突误译防护（对齐 EFCore 版）：版本仍满足期望说明是 EventId 唯一
                    // 索引撞（重复事件 ID），原样上抛而非转并发异常
                    // P2 修复（stale version）：冲突后重查实际版本再分类——预检查快照可能已陈旧
                    // P1 修复（八轮评审）：重查必须挂接 Tx——Microsoft.Data.Sqlite 要求
                    // 命令挂接连接的活动事务（传 null 在 UoW 事务内抛 InvalidOperationException，
                    // 吞掉本应转换的并发异常）。PG 事务 aborted（25P02）下同事务重查自身会抛——
                    // 无法分类时保守上抛原始冲突异常（外层事务将回滚，不会产生误判）。
                    long? actualVersion = null;
                    var requerySucceeded = false;
                    try
                    {
                        actualVersion = await _connection.QueryFirstOrDefaultAsync<long?>(
                            EventLogSql.MaxVersion, new { name = streamName }, loopTx).ConfigureAwait(false);
                        requerySucceeded = true;
                    }
                    catch (System.Data.Common.DbException)
                    {
                        // 重查失败（如 PG aborted 事务）——放弃分类，走原始异常上抛
                    }
                    // P3 修复（九轮）：批内前序 INSERT 已推进 MaxVersion（同事务可见），失败事件
                    // 的赋值版本（version-1）未落库——无外部写入者的基线是 version-2；外部并发
                    // 写入者只会落在我们的失败点位或更高（>= version-1）。据此分类：命中基线说明
                    // 是批内 EventId 重复，原样上抛原始异常；超出基线说明存在并发写入者，转统一
                    // 并发异常。
                    if (requerySucceeded && (actualVersion ?? -1) >= version - 1)
                        throw new EventStreamConcurrencyException(streamName, expectedVersion, actualVersion ?? -1);
                    throw;
                }

                if (i == 0) firstGlobalPos = pos;
                lastGlobalPos = pos; // P1 修复（四轮评审，PD17）：循环内每次更新，不用算术推导（并发下 GlobalPosition 非连续）——对齐 PalORM 版同方法
            }

            if (loopOwnTx is not null)
                await loopOwnTx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (loopOwnTx is not null)
            {
                try { await loopOwnTx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception rbEx) when (rbEx is InvalidOperationException or System.Data.Common.DbException) { /* 事务已失效 */ }
            }
            throw;
        }
        finally
        {
            if (loopOwnTx is not null)
                await loopOwnTx.DisposeAsync().ConfigureAwait(false);
        }

        // v37 P3：写侧 metrics（对齐 EventLogDbContext/InMemoryEventLog/PalOrmEventLog 的
        // EventLogAppended——成功追加的事件数，异常路径不计数）
        PalMetrics.EventLogAppended.Add(events.Count);
        return new AppendEventsResult(
            streamName, firstVersion, version - 1, firstGlobalPos, lastGlobalPos);
    }

    /// <summary>PG 多行批插入行数上限——13 个每行参数 × 行数 + 共享参数须低于 PG 65535 占位符上限（4000 行 = 52002 参数）。</summary>
    private const int PostgreSqlBatchRowLimit = 4000;

    /// <summary>B2（EPSL 地毯审计 2026-10-16）：MySQL 多行批插入行数上限——与 PG 同口径
    /// （14 参/行 = 56000 < MySQL 65535 占位符上限；SQL 文本 ~1MB < max_allowed_packet
    /// 默认 64MB）。MySQL 无 RETURNING，位置经版本范围回查（PositionRangeMySql）。</summary>
    private const int MySqlBatchRowLimit = 4000;

    /// <summary>A12（S1 轮，2026-10-15）：SQLite 批量化行上限——多行 VALUES + RETURNING
    /// 为 SQL 标准形态（3.35+，Microsoft.Data.Sqlite 支持；仓内 InsertSqlite 单行
    /// RETURNING 与 PalORM SQLite 租约 UPDATE..RETURNING 均在用）。行数按 SQLite 变量数
    /// 999 防御：每行 13 参 + 2 共享参（StreamName/RecordedAt），64 行 = 834 &lt; 999。</summary>
    private const int SqliteBatchRowLimit = 64;

    /// <summary>A12（S1 轮，2026-10-15）：批量化行上限按方言取——PG 4000（驱动/服务端批能力），
    /// SQLite 64（变量数 999 防御），MySQL 4000（B2：14 参/行 = 56000 < 65535 占位符上限，
    /// SQL 文本 ~1MB < max_allowed_packet 默认 64MB），其他 0（不批量化，走逐条路径）。</summary>
    private static int BatchRowLimit(DapperDbType dbType) => dbType switch
    {
        DapperDbType.PostgreSql => PostgreSqlBatchRowLimit,
        DapperDbType.MySql => MySqlBatchRowLimit,
        DapperDbType.Sqlite => SqliteBatchRowLimit,
        _ => 0,
    };

    /// <summary>T2-06（2026-12-13）：MySQL 单语句 payload 预算（原始字节）——8 MB 原始数据经
    /// 文本协议十六进制编码约 16 MB，低于默认 max_allowed_packet 64 MB 且留 4 倍余量；部署把
    /// max_allowed_packet 配得更小时按比例调低本常量。</summary>
    private const long MySqlBatchPayloadBudgetBytes = 8L * 1024 * 1024;

    /// <summary>
    /// T2-06（2026-12-13）：批量行上限 = 方言行上限与 payload 预算行数的较小者。
    /// 仅 MySQL 应用 payload 预算（其文本协议把二进制参数编码为十六进制，单语句字节数随
    /// payload 线性放大且受 max_allowed_packet 硬限制）；其他方言返回原行上限，零额外遍历。
    /// 单行 payload 超预算时返回 1（该行仍走单行语句，与逐条路径行为一致——超包由部署侧
    /// max_allowed_packet 决定，本预算不改变不可分块的单条写入语义）。
    /// internal：真库用例（bench 探针）与本仓测试经 InternalsVisibleTo 直接验证预算分块。
    /// </summary>
    internal static int EffectiveBatchRowLimit(DapperDbType dbType, IReadOnlyList<EventData> events)
        => EffectiveBatchRowLimit(dbType, events, start: 0);

    /// <summary>
    /// 2026-12-15 评审：从 <paramref name="start"/> 偏移重新累加 payload 字节预算——
    /// 每段分块独立计算（修前复用首段估算步长，后续分段可累积超过 8 MiB 目标）。
    /// 单条自身超预算时返回 1（单行块；是否被服务端拒绝由部署侧 max_allowed_packet 决定）。
    /// </summary>
    internal static int EffectiveBatchRowLimit(DapperDbType dbType, IReadOnlyList<EventData> events, int start)
    {
        var rowLimit = BatchRowLimit(dbType);
        if (dbType != DapperDbType.MySql || rowLimit == 0)
            return rowLimit;

        long bytes = 0;
        var rowsWithinBudget = 0;
        for (var i = start; i < events.Count; i++)
        {
            var evt = events[i];
            bytes += evt.PayloadArray.Length + (evt.MetadataArray?.Length ?? 0);
            if (bytes > MySqlBatchPayloadBudgetBytes)
                break;
            rowsWithinBudget++;
        }
        return Math.Min(rowLimit, Math.Max(rowsWithinBudget, 1));
    }

    /// <summary>按行上限切片（2026-10-19）：避免 Skip/Take 迭代器，单次预分配。</summary>
    private static List<EventData> SliceEvents(IReadOnlyList<EventData> events, int offset, int count)
    {
        var chunk = new List<EventData>(count);
        for (var i = 0; i < count; i++)
            chunk.Add(events[offset + i]);
        return chunk;
    }

    /// <summary>
    /// 2026-10-20 性能轮：PG 多条守卫追加单语句化。<c>INSERT ... SELECT ... FROM (VALUES ...)
    /// WHERE 版本守卫 RETURNING</c> 在服务端原子计算 <c>MAX(stream_version)+ordinal</c>，省去
    /// 预检往返。守卫失败（零行）与唯一冲突分别转并发异常；唯一冲突在快照未变时按 EventId
    /// 重复原样上抛（与既有批路径分类口径一致）。
    /// </summary>
    private async ValueTask<AppendEventsResult> AppendEventBatchPostgreSqlAtomicAsync(
        string streamName,
        ExpectedStreamVersion expectedVersion,
        DateTimeOffset now,
        IReadOnlyList<EventData> events,
        DbTransaction? tx,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dp = new DynamicParameters();
        dp.Add("StreamName", streamName);
        dp.Add("RecordedAt", ToTimeParam(now));

        var sb = new StringBuilder(420 + events.Count * 260)
            .Append("INSERT INTO events (event_id, event_id_bin, event_name, stream_name, stream_version, schema_version, content_type, payload, metadata, recorded_at, actor_id, reason, correlation_id, causation_id, trace_parent, trace_state) ")
            .Append("SELECT v.eid, v.eidbin, v.en, @StreamName, COALESCE((SELECT MAX(stream_version) FROM events WHERE stream_name = @StreamName), -1) + v.ord, v.scv, v.ct, v.pl, v.md, @RecordedAt, v.aid, v.rs, v.cid, v.cau, v.tp, v.ts FROM (VALUES ");

        for (var i = 0; i < events.Count; i++)
        {
            var evt = events[i];
            var p = $"b{i}_";
            if (i > 0)
                sb.Append(", ");
            sb.Append('(').Append(i + 1)
              .Append(", @").Append(p).Append("eid, @").Append(p).Append("eidbin, @").Append(p).Append("en, @")
              .Append(p).Append("scv, @").Append(p).Append("ct, @").Append(p).Append("pl, @").Append(p)
              .Append("md, @").Append(p).Append("aid, @").Append(p).Append("rs, @").Append(p)
              .Append("cid, @").Append(p).Append("cau, @").Append(p).Append("tp, @").Append(p).Append("ts)");

            dp.Add(p + "eid", DapperAotInitializer.ToSqliteParameter(evt.EventId));
            dp.Add(p + "eidbin", evt.EventId.ToByteArray(), DbType.Binary);
            dp.Add(p + "en", evt.EventName);
            dp.Add(p + "scv", evt.SchemaVersion);
            dp.Add(p + "ct", evt.ContentType);
            dp.Add(p + "pl", evt.PayloadArray, DbType.Binary);
            dp.Add(p + "md", evt.MetadataArray, DbType.Binary);
            dp.Add(p + "aid", evt.Audit.ActorId);
            dp.Add(p + "rs", evt.Audit.Reason);
            dp.Add(p + "cid", evt.Audit.CorrelationId?.ToString(null, System.Globalization.CultureInfo.InvariantCulture));
            dp.Add(p + "cau", evt.Audit.CausationId?.ToString(null, System.Globalization.CultureInfo.InvariantCulture));
            dp.Add(p + "tp", evt.Audit.TraceParent);
            dp.Add(p + "ts", evt.Audit.TraceState);
        }

        sb.Append(") AS v(ord, eid, eidbin, en, scv, ct, pl, md, aid, rs, cid, cau, tp, ts) ");
        sb.Append(expectedVersion.Kind switch
        {
            ExpectedStreamVersionKind.NoStream =>
                "WHERE COALESCE((SELECT MAX(stream_version) FROM events WHERE stream_name = @StreamName), -1) = -1",
            ExpectedStreamVersionKind.StreamExists =>
                "WHERE COALESCE((SELECT MAX(stream_version) FROM events WHERE stream_name = @StreamName), -1) >= 0",
            _ => "WHERE COALESCE((SELECT MAX(stream_version) FROM events WHERE stream_name = @StreamName), -1) = @ExpectedVersion",
        });
        if (expectedVersion.Kind == ExpectedStreamVersionKind.Exact)
            dp.Add("ExpectedVersion", expectedVersion.Version);
        sb.Append(" RETURNING global_position, stream_version");

        List<AppendSingleRow> rows;
        try
        {
            rows = (await _connection.QueryAsync<AppendSingleRow>(sb.ToString(), dp, tx).ConfigureAwait(false)).ToList();
        }
        catch (System.Data.Common.DbException ex) when (IsUniqueConstraintViolation(ex))
        {
            throw await ClassifyAtomicBatchConflictAsync(streamName, expectedVersion, events, ex, tx).ConfigureAwait(false);
        }

        if (rows.Count != events.Count)
        {
            var actual = await _connection.QueryFirstOrDefaultAsync<long?>(
                EventLogSql.MaxVersion, new { name = streamName }, tx).ConfigureAwait(false);
            throw new EventStreamConcurrencyException(streamName, expectedVersion, actual ?? -1);
        }

        PalMetrics.EventLogAppended.Add(events.Count);
        return new AppendEventsResult(
            streamName,
            rows.Min(static r => r.StreamVersion),
            rows.Max(static r => r.StreamVersion),
            rows.Min(static r => r.GlobalPosition),
            rows.Max(static r => r.GlobalPosition));
    }

    /// <summary>原子批追加的唯一冲突分类：快照未变即 EventId 重复（原样上抛），否则转并发异常。</summary>
    private async ValueTask<Exception> ClassifyAtomicBatchConflictAsync(
        string streamName,
        ExpectedStreamVersion expectedVersion,
        IReadOnlyList<EventData> events,
        System.Data.Common.DbException original,
        DbTransaction? tx)
    {
        long? actual = null;
        bool? eventIdExists = null;
        var requerySucceeded = false;
        try
        {
            actual = await _connection.QueryFirstOrDefaultAsync<long?>(
                EventLogSql.MaxVersion, new { name = streamName }, tx).ConfigureAwait(false);
            eventIdExists = await AnyEventIdExistsAsync(events, tx).ConfigureAwait(false);
            requerySucceeded = true;
        }
        catch (System.Data.Common.DbException)
        {
            // 重查自败（如 PG aborted 事务）——保守上抛原始冲突异常
        }

        if (requerySucceeded)
        {
            // EventId 已落库 = 调用方重放同一事件（或批内重复），不是版本并发冲突，原样上抛。
            if (eventIdExists == true)
                return original;

            var mismatch = expectedVersion.Kind switch
            {
                ExpectedStreamVersionKind.NoStream => (actual ?? -1) >= 0,
                // R14 F2：StreamExists 不约束具体版本，冲突且 EventId 不重复即「并发写入先到」。
                // 原 `(actual ?? -1) < 0` 在流已存在时恒 false，使该分支的并发冲突永不转
                // EventStreamConcurrencyException（调用方按文档捕获该类型重试时拿不到）。
                ExpectedStreamVersionKind.StreamExists => eventIdExists == false,
                ExpectedStreamVersionKind.Exact => (actual ?? -1) != expectedVersion.Version,
                _ => true,
            };
            if (mismatch)
                return new EventStreamConcurrencyException(streamName, expectedVersion, actual ?? -1);
        }

        return original;
    }

    /// <summary>批内是否存在任一已落库的 EventId（区分「重放同一事件」与「并发版本冲突」）。
    /// 每块 400 行，避免 PG 占位符上限；查询本身失败由调用方保守回退原始异常。</summary>
    private async ValueTask<bool> AnyEventIdExistsAsync(IReadOnlyList<EventData> events, DbTransaction? tx)
    {
        const int chunkRows = 400;
        for (var start = 0; start < events.Count; start += chunkRows)
        {
            var count = Math.Min(chunkRows, events.Count - start);
            var parameters = new DynamicParameters();
            var sql = new StringBuilder(64 + (count * 16))
                .Append("SELECT COUNT(*) FROM events WHERE event_id IN (");
            for (var i = 0; i < count; i++)
            {
                if (i > 0)
                    sql.Append(',');
                var name = "e" + i;
                sql.Append('@').Append(name);
                parameters.Add(name, DapperAotInitializer.ToSqliteParameter(events[start + i].EventId));
            }
            sql.Append(')');
            var existing = await _connection.QuerySingleAsync<int>(
                sql.ToString(), parameters, tx).ConfigureAwait(false);
            if (existing > 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// B-4（EPSL 地毯审计 2026-10-11）：PG k&gt;1 多行 VALUES + RETURNING 批量追加——
    /// k 次 INSERT..RETURNING 往返收为单往返；RETURNING 行序与 VALUES 序的关系 PG 未作
    /// 保证，first/last 全局位置取返回集合的 Min/Max（序无关，与逐条路径的「first=首行、
    /// last=末行」在单语句内等价——同语句内序列值单调）。
    /// </summary>
    private async Task<AppendEventsResult> AppendEventBatchAsync(
        string streamName,
        ExpectedStreamVersion expectedVersion,
        long? currentVersion,
        long firstVersion,
        DateTimeOffset now,
        IReadOnlyList<EventData> events,
        DbTransaction? tx,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // F7 同款声明：events 含 null 元素时此处 NRE（evt.EventId 解引用），失败点与逐条路径相同
        // T2-06（2026-12-13）：PG 走 unnest 数组形态（固定 SQL 文本、16 个参数），
        // SQLite 无数组参数能力，保留多行 VALUES。
        var (sql, dp) = _dbType == DapperDbType.PostgreSql
            ? BuildPgUnnestInsert(streamName, firstVersion, ToTimeParam(now), events)
            : BuildBatchInsert(streamName, firstVersion, ToTimeParam(now), events, returningGlobalPosition: true);

        List<long> positions;
        try
        {
            positions = (await _connection.QueryAsync<long>(sql, dp, tx).ConfigureAwait(false)).ToList();
        }
        catch (System.Data.Common.DbException ex) when (IsUniqueConstraintViolation(ex))
        {
            // 单语句原子（整批不入库）：重查 MaxVersion 分类——高于预检查快照 = 外部并发
            // 写入者；等于快照 = 批内/存量 EventId 重复（原样上抛）。PG aborted 事务
            //（25P02）下分类查询自败——保守上抛原始冲突异常（与逐条路径同款）。
            long? actualVersion = null;
            var requerySucceeded = false;
            try
            {
                actualVersion = await _connection.QueryFirstOrDefaultAsync<long?>(
                    EventLogSql.MaxVersion, new { name = streamName }, tx).ConfigureAwait(false);
                requerySucceeded = true;
            }
            catch (System.Data.Common.DbException)
            {
                // 重查失败：保留原异常路径（诊断查询尽力而为，失败不掩盖主因）
            }
            if (requerySucceeded && (actualVersion ?? -1) > (currentVersion ?? -1))
                throw new EventStreamConcurrencyException(streamName, expectedVersion, actualVersion ?? -1);
            throw;
        }

        PalMetrics.EventLogAppended.Add(events.Count);
        return new AppendEventsResult(
            streamName, firstVersion, firstVersion + events.Count - 1, positions.Min(), positions.Max());
    }

    /// <summary>
    /// B2（EPSL 地毯审计 2026-10-16）：MySQL k&gt;1 多行 VALUES 批量追加——MySQL 无
    /// RETURNING，INSERT 后按本批版本区间回查 MIN/MAX 全局位置（PositionRangeMySql，
    /// (stream_name, stream_version) 唯一索引served，无自增连续性假设）。k 次
    /// INSERT..SELECT LAST_INSERT_ID 往返 → 2 往返，k≥3 净胜。冲突分类与 PG 批路径
    /// 同构（单语句原子 + MaxVersion 重查）。
    /// </summary>
    private async Task<AppendEventsResult> AppendEventBatchMySqlAsync(
        string streamName,
        ExpectedStreamVersion expectedVersion,
        long? currentVersion,
        long firstVersion,
        DateTimeOffset now,
        IReadOnlyList<EventData> events,
        DbTransaction? tx,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (sql, dp) = BuildBatchInsert(streamName, firstVersion, ToTimeParam(now), events, returningGlobalPosition: false);

        try
        {
            await _connection.ExecuteAsync(sql, dp, tx).ConfigureAwait(false);
        }
        catch (System.Data.Common.DbException ex) when (IsUniqueConstraintViolation(ex))
        {
            // 与 PG 批路径同款分类：高于预检查快照 = 外部并发写入者；等于快照 = 批内/存量
            // EventId 重复（原样上抛）。MySQL aborted 事务下重查自败——保守上抛原始异常。
            long? actualVersion = null;
            var requerySucceeded = false;
            try
            {
                actualVersion = await _connection.QueryFirstOrDefaultAsync<long?>(
                    EventLogSql.MaxVersion, new { name = streamName }, tx).ConfigureAwait(false);
                requerySucceeded = true;
            }
            catch (System.Data.Common.DbException)
            {
                // 重查失败：保留原异常路径（诊断查询尽力而为，失败不掩盖主因）
            }
            if (requerySucceeded && (actualVersion ?? -1) > (currentVersion ?? -1))
                throw new EventStreamConcurrencyException(streamName, expectedVersion, actualVersion ?? -1);
            throw;
        }

        // 版本区间回查首末全局位置（区间由唯一索引 + 冲突分类保证只含本批行）
        var range = await _connection.QuerySingleAsync<PositionRange>(
            EventLogSql.PositionRangeMySql,
            new { name = streamName, from = firstVersion, to = firstVersion + events.Count - 1 },
            tx).ConfigureAwait(false);

        PalMetrics.EventLogAppended.Add(events.Count);
        return new AppendEventsResult(
            streamName, firstVersion, firstVersion + events.Count - 1, range.Min, range.Max);
    }

    /// <summary>B2：MySQL 批量化位置范围回查结果（列别名 Min/Max 按名映射）。</summary>
    /// <remarks>
    /// 2026-10-21 AOT 勘正：原 private 嵌套导致 Dapper.AOT 生成代码无法引用该类型，
    /// 调用点静默回落经典 Reflection.Emit 路径（NativeAOT 下 PlatformNotSupportedException）。
    /// 改 internal 后生成器可见，与同程序集生成代码同一可访问面。
    /// </remarks>
    [StructLayout(LayoutKind.Auto)]
    internal readonly record struct PositionRange(long Min, long Max);

    /// <summary>
    /// T2-06（2026-12-13）：PG 批量插入的 unnest 数组形态——13 个数组参数 + 3 个标量，
    /// 取代每行 14 占位符的多行 VALUES（4000 行 = 56000 占位符 → 16 个参数），SQL 文本
    /// 固定不随批宽增长。真库 A/B（PG 18.6，4000 行）：1 KB payload 200→56 ms（-72%）；
    /// 16 KB payload 596→543 ms（-9%，传输量主导）。<c>WITH ORDINALITY</c> 提供行序，
    /// <c>stream_version = @FirstVersion + ord - 1</c>；RETURNING 行序仍不保证，first/last
    /// 全局位置取返回集合 Min/Max（与多行 VALUES 路径同一口径）。
    /// 原子版本守卫路径（<see cref="AppendEventBatchPostgreSqlAtomicAsync"/>）保持多行
    /// VALUES——守卫子查询与 unnest 的组合计划未实测，不纳入本次改动。
    /// </summary>
    private static (string Sql, DynamicParameters Parameters) BuildPgUnnestInsert(
        string streamName, long firstVersion, object recordedAt, IReadOnlyList<EventData> events)
    {
        var dp = new DynamicParameters();
        dp.Add("StreamName", streamName);
        dp.Add("RecordedAt", recordedAt);
        dp.Add("FirstVersion", firstVersion);

        var count = events.Count;
        var eids = new string[count];
        var bins = new byte[count][];
        var names = new string[count];
        var scvs = new int[count];
        var cts = new string[count];
        var pls = new byte[count][];
        var mds = new byte[count][];
        var aids = new string?[count];
        var rsns = new string?[count];
        var cids = new string?[count];
        var caus = new string?[count];
        var tps = new string?[count];
        var tss = new string?[count];
        for (var i = 0; i < count; i++)
        {
            var evt = events[i];
            eids[i] = (string)DapperAotInitializer.ToSqliteParameter(evt.EventId);
            bins[i] = evt.EventId.ToByteArray();
            names[i] = evt.EventName;
            scvs[i] = evt.SchemaVersion;
            cts[i] = evt.ContentType;
            // 零拷贝口径同多行 VALUES：PayloadArray/MetadataArray 构造期数组只读直传
            pls[i] = evt.PayloadArray;
            mds[i] = evt.MetadataArray;
            aids[i] = evt.Audit.ActorId;
            rsns[i] = evt.Audit.Reason;
            cids[i] = evt.Audit.CorrelationId?.ToString(null, System.Globalization.CultureInfo.InvariantCulture);
            caus[i] = evt.Audit.CausationId?.ToString(null, System.Globalization.CultureInfo.InvariantCulture);
            tps[i] = evt.Audit.TraceParent;
            tss[i] = evt.Audit.TraceState;
        }

        // DbType.Object 是 PG 数组参数的必要提示（同 T2-04 批量谓词路径）
        dp.Add("eids", eids, DbType.Object);
        dp.Add("bins", bins, DbType.Object);
        dp.Add("names", names, DbType.Object);
        dp.Add("scvs", scvs, DbType.Object);
        dp.Add("cts", cts, DbType.Object);
        dp.Add("pls", pls, DbType.Object);
        dp.Add("mds", mds, DbType.Object);
        dp.Add("aids", aids, DbType.Object);
        dp.Add("rsns", rsns, DbType.Object);
        dp.Add("cids", cids, DbType.Object);
        dp.Add("caus", caus, DbType.Object);
        dp.Add("tps", tps, DbType.Object);
        dp.Add("tss", tss, DbType.Object);

        const string sql = """
            INSERT INTO events (event_id, event_id_bin, event_name, stream_name, stream_version, schema_version, content_type, payload, metadata, recorded_at, actor_id, reason, correlation_id, causation_id, trace_parent, trace_state)
            SELECT e, b, n, @StreamName, @FirstVersion + (ord - 1), s, c, p, m, @RecordedAt, a, r, ci, ca, tp, ts
            FROM unnest(@eids::text[], @bins::bytea[], @names::text[], @scvs::int[], @cts::text[], @pls::bytea[], @mds::bytea[], @aids::text[], @rsns::text[], @cids::text[], @caus::text[], @tps::text[], @tss::text[])
                WITH ORDINALITY AS t(e, b, n, s, c, p, m, a, r, ci, ca, tp, ts, ord)
            RETURNING global_position
            """;
        return (sql, dp);
    }

    /// <summary>
    /// B2：多行 VALUES INSERT 构造（PG RETURNING 与 MySQL 范围回查两形态共用单一来源）——
    /// 每行 14 参数 + StreamName/RecordedAt 两共享参数；逐条路径同款零拷贝口径
    /// （PayloadArray/MetadataArray 只读直传，DbType.Binary 显式标注）。
    /// </summary>
    private static (string Sql, DynamicParameters Parameters) BuildBatchInsert(
        string streamName, long firstVersion, object recordedAt, IReadOnlyList<EventData> events, bool returningGlobalPosition)
    {
        var dp = new DynamicParameters();
        dp.Add("StreamName", streamName);
        dp.Add("RecordedAt", recordedAt);

        var sb = new StringBuilder(320 + events.Count * 236)
            .Append("INSERT INTO events (event_id, event_id_bin, event_name, stream_name, stream_version, schema_version, content_type, payload, metadata, recorded_at, actor_id, reason, correlation_id, causation_id, trace_parent, trace_state) VALUES ");
        for (var i = 0; i < events.Count; i++)
        {
            var evt = events[i];
            var p = $"b{i}_";
            if (i > 0)
                sb.Append(", ");
            sb.Append("(@").Append(p).Append("eid, @").Append(p).Append("eidbin, @").Append(p).Append("en, @StreamName, @").Append(p)
              .Append("sv, @").Append(p).Append("scv, @").Append(p).Append("ct, @").Append(p)
              .Append("pl, @").Append(p).Append("md, @RecordedAt, @").Append(p).Append("aid, @").Append(p)
              .Append("rs, @").Append(p).Append("cid, @").Append(p).Append("cau, @").Append(p)
              .Append("tp, @").Append(p).Append("ts)");

            dp.Add(p + "eid", DapperAotInitializer.ToSqliteParameter(evt.EventId));
            dp.Add(p + "eidbin", evt.EventId.ToByteArray(), DbType.Binary);
            dp.Add(p + "en", evt.EventName);
            dp.Add(p + "sv", firstVersion + i);
            dp.Add(p + "scv", evt.SchemaVersion);
            dp.Add(p + "ct", evt.ContentType);
            // v65 P3 零拷贝口径同逐条路径：PayloadArray/MetadataArray 为 EventData 构造期数组，只读直传
            dp.Add(p + "pl", evt.PayloadArray, DbType.Binary);
            dp.Add(p + "md", evt.MetadataArray, DbType.Binary);
            dp.Add(p + "aid", evt.Audit.ActorId);
            dp.Add(p + "rs", evt.Audit.Reason);
            dp.Add(p + "cid", evt.Audit.CorrelationId?.ToString(null, System.Globalization.CultureInfo.InvariantCulture));
            dp.Add(p + "cau", evt.Audit.CausationId?.ToString(null, System.Globalization.CultureInfo.InvariantCulture));
            dp.Add(p + "tp", evt.Audit.TraceParent);
            dp.Add(p + "ts", evt.Audit.TraceState);
        }
        if (returningGlobalPosition)
            sb.Append(" RETURNING global_position");
        return (sb.ToString(), dp);
    }

    public async IAsyncEnumerable<RecordedEvent> ReadStreamAsync(
        string streamName, long fromVersion = 0, int maxCount = int.MaxValue,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // ITM-163 修复：补 streamName 空白守卫（对齐 EventLogDbContext/InMemoryEventLog 同款）
        ArgumentException.ThrowIfNullOrWhiteSpace(streamName);
        // P3 修复（二十一轮）：补 fromVersion 非负守卫（对齐 EFCore/PalORM 版 ThrowIfLessThan(fromVersion, 0)）
        ArgumentOutOfRangeException.ThrowIfLessThan(fromVersion, 0);
        // ITM-080 修复：补 maxCount 守卫（对齐 EFCore/PalORM/InMemory 版 ThrowIfLessThan(maxCount, 1)）——
        // maxCount=0 时 SQLite `LIMIT 0` 返回空结果（契约要求抛 ArgumentOutOfRangeException）；
        // maxCount<0 时 SQLite `LIMIT -1` = 无限制（危险——负数意图不明时全量拉取，绕过调用方上限）
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);

        // RecordedEvent 构造函数 internal 且属性只读；读路径经 DbDataReader 逐行取值后
        // 调用 RehydrateFromBytes（无 DTO、无反射物化）。
        // v38 P3：读侧观测补齐（v37 补了写侧，读侧 PD24 残留——镜像 EventLogDbContext:97/138
        // 与 PalOrmEventLog:199/239 的 StartEventLogReadStream/StartEventLogReadAll +
        // EventLogRead 计数形态）——读取耗时与吞吐此前不可见。
        using var activity = PalActivitySource.StartEventLogReadStream(streamName, fromVersion);

        var read = 0;
        // ITM-167 同款：计数与 metrics 置入 finally——迭代器被消费方提前 Dispose（await
        // foreach 中 break/抛异常）时循环后语句不执行，finally 在任何退出路径都记录已产出
        // 计数；计数在 yield 前（对齐 EventLogDbContext/PalOrmEventLog/InMemoryEventLog）。
        try
        {
            // 2026-10-19 性能实施轮：DbDataReader 真流式（SequentialAccess）——按行读取并
            // 立即映射，峰值内存只与本行载荷相关（不是 LIMIT 分页、不是整表缓冲）。
            await foreach (var evt in ReadEventsCoreAsync(
                UseBinaryEventId ? EventLogSql.ReadStreamBinary : EventLogSql.ReadStream,
                streamName, fromVersion, maxCount, binaryProjection: UseBinaryEventId, cancellationToken).ConfigureAwait(false))
            {
                checked { read++; }
                yield return evt;
            }
        }
        finally
        {
            // v25 P3 指标族（D5）口径：EventLogRead 计数保留，无 SetTag
            PalMetrics.EventLogRead.Add(read);
        }
    }

    public async IAsyncEnumerable<RecordedEvent> ReadAllAsync(
        long fromPosition = 0, int maxCount = int.MaxValue,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // P3 修复（二十一轮）：补 fromPosition 非负守卫（对齐 EFCore/PalORM 版 ThrowIfLessThan(fromPosition, 0)）
        ArgumentOutOfRangeException.ThrowIfLessThan(fromPosition, 0);
        // ITM-080 修复：补 maxCount 守卫（同 ReadStreamAsync——SQLite `LIMIT -1` = 无限制的方言陷阱）
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);

        // v38 P3：读侧观测补齐（同 ReadStreamAsync——镜像 EventLogDbContext:138 /
        // PalOrmEventLog:239 的 StartEventLogReadAll + EventLogRead 计数形态）。
        using var activity = PalActivitySource.StartEventLogReadAll(fromPosition);

        var read = 0;
        // ITM-167 同款：计数与 metrics 置入 finally + yield 前计数（同 ReadStreamAsync）。
        try
        {
            // T2-01（ADR-042 勘正版）：取提交水位作为上界。水位行或水位表缺失时返回 null，
            // 走不带上界的原 SQL，行为与实施前一致。
            var watermark = await TryReadWatermarkAsync(cancellationToken).ConfigureAwait(false);
            var sql = watermark is null
                ? (UseBinaryEventId ? EventLogSql.ReadAllBinary : EventLogSql.ReadAll)
                : (UseBinaryEventId ? EventLogSql.ReadAllWithinWatermarkBinary : EventLogSql.ReadAllWithinWatermark);

            await foreach (var evt in ReadEventsCoreAsync(
                sql,
                streamName: null, fromPosition, maxCount, binaryProjection: UseBinaryEventId, cancellationToken,
                to: watermark).ConfigureAwait(false))
            {
                checked { read++; }
                yield return evt;
            }
        }
        finally
        {
            // v25 P3 指标族（D5）口径：EventLogRead 计数保留，无 SetTag
            PalMetrics.EventLogRead.Add(read);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// ADR-039 / 审计 A1：复用 <c>EventLogSql.MaxVersion</c> 单行聚合（与 AppendAsync 的
    /// 并发检查同一条 SQL），零事件物化。流不存在返回 -1。
    /// </remarks>
    public async ValueTask<long> GetStreamVersionAsync(
        string streamName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamName);
        cancellationToken.ThrowIfCancellationRequested();

        var max = await _connection.QueryFirstOrDefaultAsync<long?>(
            EventLogSql.MaxVersion, new { name = streamName }, Tx).ConfigureAwait(false);
        return max ?? -1L;
    }

    /// <summary>
    /// 真流式读取（2026-10-19 性能实施轮）：DbDataReader + SequentialAccess 逐行产出，
    /// 不再经 Dapper QueryAsync 先物化全部行。连接所有权：仅当本方法打开连接时才在
    /// 枚举结束时关闭；调用方已打开的连接/事务保持原状。
    /// </summary>
    private async IAsyncEnumerable<RecordedEvent> ReadEventsCoreAsync(
        string sql,
        string? streamName,
        long from,
        int max,
        bool binaryProjection,
        [EnumeratorCancellation] CancellationToken ct,
        long? to = null)
    {
        var openedHere = false;
        if (_connection.State != ConnectionState.Open)
        {
            await _connection.OpenAsync(ct).ConfigureAwait(false);
            openedHere = true;
        }

        await using var cmd = _connection.CreateCommand();
        // nosemgrep: csharp.lang.security.sqli.csharp-sqli.csharp-sqli -- sql 来自调用方传入的编译期常量（EventLogSql.ReadStream/ReadAll 族），无插值；值全部经 AddReadParameter 参数化
        cmd.CommandText = sql;
        cmd.Transaction = Tx;
        if (streamName is not null)
            AddReadParameter(cmd, "@name", streamName);
        AddReadParameter(cmd, "@from", from);
        AddReadParameter(cmd, "@max", max);
        if (to is { } upper)
            AddReadParameter(cmd, "@to", upper);

        DbDataReader? reader = null;
        try
        {
            // 2026-10-19：不使用 SequentialAccess——M4 的 event_id_bin 由 ALTER TABLE 追加在
            // 物理列末，与 ReadOrdinals 的逻辑顺序不同；SequentialAccess 要求按物理列序单调
            // 读取，按名取 ordinal 后跨列回读会在 PG 上抛 "Invalid attempt to read from column"。
            // SingleResult 仍是逐行流式（不物化全部行），允许行内随机列访问。
            reader = await cmd.ExecuteReaderAsync(CommandBehavior.SingleResult, ct).ConfigureAwait(false);
            var ordinals = ReadOrdinals.Create(reader, binaryProjection);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                yield return ReadRecordedEvent(reader, ordinals, UseBinaryEventId);
        }
        finally
        {
            if (reader is not null)
                await reader.DisposeAsync().ConfigureAwait(false);
            if (openedHere)
                await _connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>按列名取一次 ordinal，逐行按 ordinal 读取（避免每行字符串查找）。</summary>
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct ReadOrdinals(
        int GlobalPosition,
        int EventId,
        int EventIdBin,
        int EventName,
        int StreamName,
        int StreamVersion,
        int SchemaVersion,
        int ContentType,
        int Payload,
        int Metadata,
        int RecordedAt,
        int ActorId,
        int Reason,
        int CorrelationId,
        int CausationId,
        int TraceParent,
        int TraceState)
    {
        public static ReadOrdinals Create(DbDataReader reader, bool binaryProjection)
            => new(
                reader.GetOrdinal("global_position"),
                binaryProjection ? -1 : reader.GetOrdinal("event_id"),
                binaryProjection ? reader.GetOrdinal("event_id_bin") : -1,
                reader.GetOrdinal("event_name"),
                reader.GetOrdinal("stream_name"),
                reader.GetOrdinal("stream_version"),
                reader.GetOrdinal("schema_version"),
                reader.GetOrdinal("content_type"),
                reader.GetOrdinal("payload"),
                reader.GetOrdinal("metadata"),
                reader.GetOrdinal("recorded_at"),
                reader.GetOrdinal("actor_id"),
                reader.GetOrdinal("reason"),
                reader.GetOrdinal("correlation_id"),
                reader.GetOrdinal("causation_id"),
                reader.GetOrdinal("trace_parent"),
                reader.GetOrdinal("trace_state"));
    }

    /// <summary>
    /// 单行映射（零拷贝载荷引用直传）。审计字段全空时复用 <see cref="EventAuditMetadata.Empty"/>，
    /// 与 EF/PalORM/JSONL 导入同款。
    /// </summary>
    private static RecordedEvent ReadRecordedEvent(DbDataReader reader, in ReadOrdinals o, bool useBinaryEventId)
    {
        // SingleResult 允许行内随机列访问；按 ID 模式只取实际使用的列：
        // 二进制模式回填行跳过 26 字符文本分配，文本模式跳过 16B 二进制读取。
        // 二进制列 NULL（未回填/旧行）时才回退读文本列。
        var globalPosition = reader.GetInt64(o.GlobalPosition);
        byte[]? eventIdBin = null;
        string? eventIdText = null;
        if (useBinaryEventId)
        {
            eventIdBin = reader.IsDBNull(o.EventIdBin) ? null : reader.GetFieldValue<byte[]>(o.EventIdBin);
            if (eventIdBin is not { Length: 16 })
            {
                // 二进制投影不加载文本列：未回填行直接失败，避免静默返回空 ID。
                if (o.EventId < 0)
                    throw new InvalidOperationException(
                        $"Event at global position {globalPosition} has no 16-byte event_id_bin; run the M4 backfill before enabling binary reads.");
                eventIdText = reader.GetString(o.EventId);
            }
        }
        else
        {
            eventIdText = reader.GetString(o.EventId);
        }
        var eventName = reader.GetString(o.EventName);
        var streamName = reader.GetString(o.StreamName);
        var streamVersion = reader.GetInt64(o.StreamVersion);
        var schemaVersion = reader.GetInt32(o.SchemaVersion);
        var contentType = reader.GetString(o.ContentType);
        var payload = reader.GetFieldValue<byte[]>(o.Payload);
        var metadata = reader.IsDBNull(o.Metadata) ? [] : reader.GetFieldValue<byte[]>(o.Metadata);
        var recordedAt = ReadDateTimeOffset(reader, o.RecordedAt);
        var actorId = reader.IsDBNull(o.ActorId) ? null : reader.GetString(o.ActorId);
        var reason = reader.IsDBNull(o.Reason) ? null : reader.GetString(o.Reason);
        PalUlid? correlationId = null;
        if (!reader.IsDBNull(o.CorrelationId))
            correlationId = PalUlid.Parse(reader.GetString(o.CorrelationId));
        PalUlid? causationId = null;
        if (!reader.IsDBNull(o.CausationId))
            causationId = PalUlid.Parse(reader.GetString(o.CausationId));
        var traceParent = reader.IsDBNull(o.TraceParent) ? null : reader.GetString(o.TraceParent);
        var traceState = reader.IsDBNull(o.TraceState) ? null : reader.GetString(o.TraceState);

        var audit = actorId is null && reason is null && correlationId is null && causationId is null
            && traceParent is null && traceState is null
                ? EventAuditMetadata.Empty
                : new EventAuditMetadata(actorId, reason, correlationId, causationId, traceParent, traceState);

        var eventId = eventIdBin is { Length: 16 }
            ? PalUlid.New(eventIdBin)
            : PalUlid.Parse(eventIdText!);

        return RecordedEvent.RehydrateFromBytes(
            streamName,
            streamVersion,
            globalPosition,
            recordedAt,
            eventId,
            eventName,
            schemaVersion,
            contentType,
            payload,
            metadata,
            audit);
    }

    /// <summary>三方言 recorded_at 取值（SQLite TEXT / MySQL DATETIME / PG timestamptz）。</summary>
    private static DateTimeOffset ReadDateTimeOffset(DbDataReader reader, int ordinal)
        => reader.GetValue(ordinal) switch
        {
            DateTimeOffset dto => dto,
            DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
            string text => DateTimeOffset.Parse(
                text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind),
            var other => throw new InvalidOperationException(
                $"Unexpected recorded_at column type '{other.GetType().Name}'.")
        };

    private static void AddReadParameter(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    // ── 提交水位（T2-01，ADR-042 勘正版）──

    /// <summary>水位行的键；单行表，一个事件日志一个水位。</summary>
    private const string WatermarkId = "default";

    /// <summary>PG 事务内保护水位语句的保存点名。</summary>
    private const string WatermarkSavepoint = "palddd_event_log_watermark";

    /// <summary>水位表状态：未知，尚待探测。</summary>
    private const int WatermarkTableUnknown = 0;

    /// <summary>水位表状态：已确认存在。</summary>
    private const int WatermarkTablePresent = 1;

    /// <summary>
    /// 水位表状态：已确认不存在。本实例不再发水位语句，避免未建表的调用方在每次追加与
    /// 读取上多付一次必然失败的往返。实例为 Scoped，新 scope 会重新探测一次。
    /// </summary>
    private const int WatermarkTableAbsent = 2;

    // 不用 volatile 修饰符：字段经 ref 传给 Volatile.Read/Write，两者互斥（CS0420）。
    private int _watermarkTableState;

    /// <summary>
    /// 把提交水位推进到 <paramref name="lastGlobalPosition"/>（取较大值，不回退）。
    /// 追加挂在外部事务上时，水位语句加入同一事务，随事件一起提交或回滚。
    /// <para>
    /// 水位表由调用方建表。表缺失时跳过推进并计数 <see cref="PalMetrics.EventLogWatermarkSkipped"/>，
    /// 已完成的写入不受影响。PG 的事务在访问缺失表后会进入 aborted 状态（25P02，实测），
    /// 所以挂外部事务且尚未探测过时，先用保存点包住水位语句，失败即回滚到保存点，
    /// 外层业务事务得以继续。SQLite 与 MySQL 访问缺失表后事务仍可用（实测），直接执行。
    /// </para>
    /// </summary>
    private async Task AdvanceWatermarkAsync(long lastGlobalPosition, CancellationToken ct)
    {
        if (Volatile.Read(ref _watermarkTableState) == WatermarkTableAbsent)
        {
            PalMetrics.EventLogWatermarkSkipped.Add(1);
            return;
        }

        var openedHere = false;
        if (_connection.State != ConnectionState.Open)
        {
            await _connection.OpenAsync(ct).ConfigureAwait(false);
            openedHere = true;
        }

        try
        {
            var tx = Tx;
            var useSavepoint = tx is not null
                && _dbType == DapperDbType.PostgreSql
                && Volatile.Read(ref _watermarkTableState) == WatermarkTableUnknown;

            if (useSavepoint)
                await ExecutePlainAsync("SAVEPOINT " + WatermarkSavepoint, tx, ct).ConfigureAwait(false);

            try
            {
                await using var cmd = _connection.CreateCommand();
                cmd.CommandText = _dbType switch
                {
                    DapperDbType.PostgreSql => EventLogSql.AdvanceWatermarkPostgreSql,
                    DapperDbType.MySql => EventLogSql.AdvanceWatermarkMySql,
                    _ => EventLogSql.AdvanceWatermarkSqlite,
                };
                cmd.Transaction = tx;
                AddReadParameter(cmd, "@id", WatermarkId);
                AddReadParameter(cmd, "@watermark", lastGlobalPosition);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                Volatile.Write(ref _watermarkTableState, WatermarkTablePresent);
            }
            catch (Exception ex) when (DapperSqlErrorClassifier.IsTableMissing(ex))
            {
                Volatile.Write(ref _watermarkTableState, WatermarkTableAbsent);
                PalMetrics.EventLogWatermarkSkipped.Add(1);
                if (useSavepoint)
                    await ExecutePlainAsync("ROLLBACK TO SAVEPOINT " + WatermarkSavepoint, tx, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            if (useSavepoint)
                await ExecutePlainAsync("RELEASE SAVEPOINT " + WatermarkSavepoint, tx, ct).ConfigureAwait(false);
        }
        finally
        {
            if (openedHere)
                await _connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>在指定事务内执行一条无参语句（保存点的建立、回滚与释放）。</summary>
    private async Task ExecutePlainAsync(string sql, System.Data.Common.DbTransaction? tx, CancellationToken ct)
    {
        await using var cmd = _connection.CreateCommand();
        // nosemgrep: csharp.lang.security.sqli.csharp-sqli.csharp-sqli -- sql 仅由调用方传入的常量保存点名（WatermarkSavepoint），无插值、无外部输入
        cmd.CommandText = sql; // NOSONAR: S2077 仅常量保存点名，无外部输入
        cmd.Transaction = tx;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 读取提交水位；水位行或水位表不存在时返回 null（调用方按「不限制上界」处理）。
    /// PG 事务内访问缺失表会让事务进入 aborted 状态（25P02，实测），所以挂外部事务且
    /// 尚未探测过时用保存点保护，读失败后回滚到保存点。
    /// </summary>
    private async ValueTask<long?> TryReadWatermarkAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _watermarkTableState) == WatermarkTableAbsent)
            return null;

        var openedHere = false;
        if (_connection.State != ConnectionState.Open)
        {
            await _connection.OpenAsync(ct).ConfigureAwait(false);
            openedHere = true;
        }

        try
        {
            var tx = Tx;
            var useSavepoint = tx is not null
                && _dbType == DapperDbType.PostgreSql
                && Volatile.Read(ref _watermarkTableState) == WatermarkTableUnknown;

            if (useSavepoint)
                await ExecutePlainAsync("SAVEPOINT " + WatermarkSavepoint, tx, ct).ConfigureAwait(false);

            try
            {
                await using var cmd = _connection.CreateCommand();
                cmd.CommandText = EventLogSql.ReadWatermark;
                cmd.Transaction = tx;
                AddReadParameter(cmd, "@id", WatermarkId);
                var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                // 查询成功即证明表存在，无行时返回 null（首次追加前的新库）。
                Volatile.Write(ref _watermarkTableState, WatermarkTablePresent);
                return value is null or DBNull
                    ? null
                    : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (DapperSqlErrorClassifier.IsTableMissing(ex))
            {
                Volatile.Write(ref _watermarkTableState, WatermarkTableAbsent);
                if (useSavepoint)
                    await ExecutePlainAsync("ROLLBACK TO SAVEPOINT " + WatermarkSavepoint, tx, CancellationToken.None).ConfigureAwait(false);
                return null;
            }
            finally
            {
                if (useSavepoint)
                    await ExecutePlainAsync("RELEASE SAVEPOINT " + WatermarkSavepoint, tx, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            if (openedHere)
                await _connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// P2 修复（七轮评审）：按方言选择时间参数格式——对齐 Outbox/Inbox/Checkpoint 三 Store。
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
            // "O" 格式 string 按 text OID 发送，PG 8.3+ 的 timestamptz <= text 无比较
            // 运算符（隐式转换已移除），WHERE 比较上下文必炸 42883
            DapperDbType.PostgreSql => value,
            _ => DapperAotInitializer.ToSqliteParameter(value)
        };

    // ITM-796（2026-09-19）：IsUniqueConstraintViolation 私有副本（DbException 签名）
    // 收口至 DapperSqlErrorClassifier（码集并集）——IL2075 抑制随类迁移；
    // 调用点经 using static 解析至类成员

    /// <summary>
    /// I（2026-10-10 优化轮）：单事件 Any 快路径的回读行——三方言模板以显式 PascalCase
    /// 别名对齐（PG RETURNING 别名 / MySQL/SQLite 聚合单行 SELECT 别名），不依赖
    /// MatchNamesWithUnderscores 全局开关。
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812",
        Justification = "由 Dapper.AOT 生成代码物化（2026-10-21 起调用点走拦截器，不再是运行时反射）。")]
    internal sealed class AppendSingleRow
    {
#pragma warning disable S1144 // Dapper 运行时反射物化使用 init 访问器
        public long GlobalPosition { get; init; }
        public long StreamVersion { get; init; }
#pragma warning restore S1144
    }
}
