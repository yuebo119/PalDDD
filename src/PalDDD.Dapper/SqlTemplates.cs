// ─────────────────────────────────────────────────────────────
// 📋 SqlTemplates — Dapper Store SQL 模板集中管理
// ─────────────────────────────────────────────────────────────
//
// 💡 为什么需要这个文件？
//   ｜ DapperOutboxStore / DapperInboxStore / DapperSagaStateStore / DapperEventLog
//   ｜ 各自内嵌了 SQL 语句。当需要切换数据库（PG→MySQL）或调整 SQL 时，
//   ｜ 需要修改分散在 4 个文件中的 SQL 字符串，容易遗漏和不一致。
//   ｜
//   ｜ SqlTemplates 集中 Outbox/Inbox/SagaState/EventLog 的 SQL：
//   ｜   - 这四族切方言只需修改此文件
//   ｜   - 幂等（DapperIdempotencyStore，10 条）与投影检查点
//   ｜     （DapperProjectionCheckpointStore，9 条）因单消费者内联，未迁入本文件
//   ｜     （2026-10-21 勘正原文「所有 SQL」失实；按 ADR-020 不做迁移）
//   ｜
//   ｜ 使用场景：
//   ｜   DapperOutboxStore 引用 SqlTemplates.OutboxInsert
//   ｜   DapperInboxStore  引用 SqlTemplates.InboxSelect
//   ｜   DapperSagaStateStore 引用 SqlTemplates.SagaActive
//
// ✅ AOT 安全性：所有字段为 public const string，编译时常量，零运行时分配。
//
// 📐 DDD 位置：基础设施层 — Dapper 特定 SQL，不影响领域/应用层。
// ─────────────────────────────────────────────────────────────
namespace PalDDD.Dapper;

/// <summary>
/// Dapper Store 的 SQL 模板集中管理。<br/>
/// 所有 SQL 语句为编译时常量（<c>const string</c>），零运行时开销。<br/>
/// 切换数据库时只需修改此文件，Store 的业务逻辑代码不变。
/// </summary>
/// <remarks>
/// 约定：
///   - 表名和列名使用 <c>snake_case</c>（PostgreSQL/MySQL 标准）
///   - 参数名混合形态（v70 勘正 remarks：本文件主体为 camelCase（@id/@now/@owner），OutboxInsert 与 EventLogSql Insert 系为 PascalCase——Dapper 按名匹配无大小写约定统一，改动 SQL 参数名必须同轮同步调用方匿名成员
///   - PostgreSQL 专用语法（如 RETURNING）通过 Dapper 层的 DapperDbType switch 处理
///   - 状态列为 INT（三十八轮统一：outbox/inbox/saga 等五表状态列全部 INT，枚举值 0 起）——
///     SQL 中以数字字面量出现（0=Pending 等，OutboxInsert 内联 0；StatusPending 常量在 DapperOutboxStore）。
/// </remarks>
public static class SqlTemplates
{
    // ═══════════════════════════════════════════════════════════
    // 📤 Outbox（发件箱）— 保证消息和业务数据在同一事务中持久化
    // ═══════════════════════════════════════════════════════════

    /// <summary>发件箱表名</summary>
    public const string Outbox = "outbox_messages";

    /// <summary>
    /// 插入一条新消息到发件箱。<br/>
    /// 💡 为什么包含 <c>id</c> 列？<br/>
    ///   ｜ PostgreSQL/SQLite 的 TEXT id 列（26 字符 Ulid，DDL 实证）都需要显式传入 id（v53 勘正：原称 PG 为 UUID 列型与 DDL 矛盾）。<br/>
    ///   ｜ <c>OutboxMessage.Id</c> 在构造时已经 <c>PalUlid.New()</c>（ByteAether.Ulid 生成器），
    ///   ｜ 直接传入即可（v25 P3 勘正：原注释 "Guid.NewGuid()" 与实际 Id 类型 PalUlid 不符）。
    /// </summary>
    public const string OutboxInsert =
        "INSERT INTO outbox_messages (id,type,payload,content_type,schema_version,status,created_at,next_attempt_at, correlation_id, causation_id, trace_parent, trace_state) VALUES (@Id,@Type,@Payload,@ContentType,@SchemaVersion,0,@CreatedAt,@NextAttemptAt, @CorrelationId, @CausationId, @TraceParent, @TraceState)";

    /// <summary>
    /// 标记消息为"已处理"。<br/>
    /// 💡 同时清除 <c>locked_by</c> 和 <c>locked_until</c>——释放租约。<br/>
    /// 三十四轮 ITM-210 token 化：补租约 token 守卫——持租调用方匹配
    /// <c>(locked_by, locked_until)</c> 标识对（locked_until 随每次租约单调变化，免 DDL fencing）；
    /// 无租约直呼（@owner 为 NULL）仅放行 <c>locked_by IS NULL</c> 的行。原裸 <c>WHERE id=@id</c>
    /// 对过期重租/同 owner 复用零防护（旧 worker 终态写覆盖新租约）。<br/>
    /// v37 P3（PD17 提示姊妹同步）：补 <c>retry_count=@retryCount</c> fencing（对齐 EFCore
    /// FencedTarget/PalORM 全分支形态）——租约 token 之外再匹配内存快照 retry_count；
    /// 租约期间行内 retry_count 不变（租约 SQL 不触碰该列），不匹配即说明行已被重置/重放，
    /// 拒绝终态写。调用点（DapperOutboxStore.MarkProcessed）须同步传 <c>message.RetryCount</c>。
    /// </summary>
    public const string OutboxMarkProcessed =
        "UPDATE outbox_messages SET status=1,processed_at=@at,error=NULL,next_attempt_at=NULL,locked_by=NULL,locked_until=NULL WHERE id=@id AND retry_count=@retryCount AND status=0 AND ((@owner IS NULL AND locked_by IS NULL) OR (locked_by=@owner AND locked_until=@until))";

    /// <summary>
    /// 批量标记已处理——UPDATE 子句前缀（R4/P0-2，ADR-027，2026-10-14 性能实施轮）。
    /// 调用方（DapperOutboxStore.MarkProcessedBatchAsync）按 RetryCount 分组拼接：
    /// <c>... WHERE id IN (@id0,@id1,…) AND retry_count=@rc AND status=0 AND locked_by=@owner AND locked_until=@until</c>
    /// ——fencing 守卫与 <see cref="OutboxMarkProcessed"/> 逐条形态
    /// 逐字等价（(id, retry_count) 快照 + (owner, until) 租约 token + status 终态守卫），
    /// SET 子句六字段与 <see cref="OutboxMarkProcessed"/> 一致（共享本常量前缀防漂移）。
    /// 组内行数上限 400（SQLite 参数上限 999 防御，实现内分块）。
    /// </summary>
    public const string OutboxMarkProcessedBatchUpdate =
        "UPDATE outbox_messages SET status=1,processed_at=@at,error=NULL,next_attempt_at=NULL,locked_by=NULL,locked_until=NULL WHERE id IN ";

    /// <summary>
    /// T1-10（2026-12-12 审计）：批量标记的整批回滚——部分命中时把本批已标记行恢复为
    /// Pending，使 DB 与本批内存视图一致（调用方按返回 0 重试整批）。守卫用
    /// <c>status=Processed AND processed_at=@at</c>：命中行的租约列已被标记语句清空，
    /// 不能用租约 token；id 唯一 + 本批时间戳等值已足以限定本批写入。
    /// </summary>
    public const string OutboxMarkProcessedBatchRollback =
        "UPDATE outbox_messages SET status=0,processed_at=NULL,next_attempt_at=@now WHERE id IN ";

    /// <summary>
    /// 标记消息为"死信"。<br/>
    /// 💡 死信意味着消息不可恢复——需要人工介入。<br/>
    /// 三十四轮 ITM-210 token 化：同 <see cref="OutboxMarkProcessed"/> 的租约 token 守卫。<br/>
    /// v37 P3（PD17 提示姊妹同步）：同 <see cref="OutboxMarkProcessed"/> 补 <c>retry_count=@retryCount</c>
    /// fencing——调用点（DapperOutboxStore.MarkDead）须同步传 <c>message.RetryCount</c>。
    /// </summary>
    public const string OutboxMarkDead =
        "UPDATE outbox_messages SET status=2,error=@reason,processed_at=@at,next_attempt_at=NULL,locked_by=NULL,locked_until=NULL WHERE id=@id AND retry_count=@retryCount AND status=0 AND ((@owner IS NULL AND locked_by IS NULL) OR (locked_by=@owner AND locked_until=@until))";

    /// <summary>
    /// 释放租约并等待下次重试。<br/>
    /// 💡 <c>retry_count+1</c> 原子递增——当重试次数达到 10 时不再出现在 Pending 列表中。<br/>
    /// P2 修复（八轮评审）：WHERE 补租约守卫——租约过期被其他 worker 抢占后，
    /// 原 worker 的失败释放会清掉新 worker 的锁并误增 retry_count。<br/>
    /// 三十四轮 ITM-210 token 化：守卫从"仅防他人持有"（<c>locked_by IS NULL OR locked_by=@owner</c>）
    /// 升级为 token 完全匹配——NULL 放行分支正是 fencing 缺口（租约释放后旧 worker 复活
    /// Processed 消息）；无租约直呼（@owner 为 NULL）仍放行未租行。<br/>
    /// P2/P3 修复（十七轮）：补 <c>processed_at=NULL</c>——对齐 EFCore 版 ReleaseForRetry 与
    /// <see cref="OutboxRequeueDead"/> 语义：消息重回 Pending 后 processed_at 应清除，
    /// 否则残留上次处理的完成时间（监控/报表误判"已处理又 Pending"）。<br/>
    /// v33 P3：WHERE 补 <c>status=0</c>（Pending）守卫——无租约直呼（@owner 为 NULL）时防把
    /// Processed/Dead 行复活为 Pending（对齐 <see cref="OutboxRequeueDead"/> 的 <c>status=2</c>
    /// 守卫；EFCore OutboxDbContext.ReleaseForRetry / PalOrmOutboxStore.ReleaseForRetry 同轮
    /// 收口）。字面量 0 对应枚举 OutboxStatus.Pending=0（状态列 INT，三十八轮统一口径）；
    /// 合法持租路径不误伤——租约只落在 Pending 行上，持租处理中的行恒为 Pending。<br/>
    /// v37 P3（PD17 提示姊妹同步）：WHERE 补 <c>retry_count=@retryCount</c>——v33 只关了
    /// Status 半边；行已被重置/重放（retry_count 与内存快照不一致）时拒绝递增，防误增。
    /// 调用点（DapperOutboxStore.ReleaseForRetry）须同步传 <c>message.RetryCount</c>。
    /// </summary>
    public const string OutboxReleaseForRetry =
        "UPDATE outbox_messages SET status=0,processed_at=NULL,error=@reason,next_attempt_at=@next,retry_count=retry_count+1,locked_by=NULL,locked_until=NULL WHERE id=@id AND status=0 AND retry_count=@retryCount AND ((@owner IS NULL AND locked_by IS NULL) OR (locked_by=@owner AND locked_until=@until))";

    /// <summary>
    /// 将死信消息重置为 Pending（ops 重投递入口）。<br/>
    /// 💡 仅作用于 <c>status=2</c> 的消息，避免越权把已 Processed/Pending 重置；<c>retry_count</c> 保留失败历史。<br/>
    /// <c>processed_at</c> 清 NULL、<c>error</c> 写入操作审计串。<br/>
    /// ⚠️ 幂等前提由调用方保证（详见 ADR-011）。
    /// </summary>
    public const string OutboxRequeueDead =
        "UPDATE outbox_messages SET status=0,processed_at=NULL,error=@audit,next_attempt_at=@next,locked_by=NULL,locked_until=NULL WHERE id=@id AND status=2";

    /// <summary>原子租约获取 — UPDATE 子句（供外部消费方拼装自定义租约 SQL）。
    /// 契约：@owner/@until 为租约目标值；WHERE id IN 后接消费方提供的 ID 谓词（框架内部
    /// 用 <see cref="OutboxLeaseUpdatePG"/> 等方言完整形态，本常量是方言无关的裸 UPDATE 头）。</summary>
    public const string OutboxLeaseUpdate =
        "UPDATE outbox_messages SET locked_by=@owner, locked_until=@until, next_attempt_at=@until WHERE id IN ";

    /// <summary>
    /// MySQL 专用原子租约获取 — JOIN 形态。<br/>
    /// P1 修复（十一轮·实测发现）：MySQL 不支持 UPDATE ... WHERE id IN (SELECT ... LIMIT)
    /// （真实库实测报 1235 "doesn't yet support 'LIMIT &amp; IN/ALL/ANY/SOME subquery'"）——
    /// 与 PalORM 版（PalOrmOutboxStore MySQL 分支）同款 JOIN 替代，PD17 姊妹同步。
    /// </summary>
    public const string OutboxLeaseUpdateMySql =
        "UPDATE outbox_messages t JOIN (SELECT id FROM outbox_messages WHERE status=0 AND retry_count<@maxRetryCount"
        + " AND next_attempt_at<=@now"
        + " ORDER BY next_attempt_at, created_at LIMIT @n) AS sub ON t.id = sub.id SET t.locked_by=@owner, t.locked_until=@until, t.next_attempt_at=@until";

    /// <summary>
    /// MySQL ≥8.0.18 专用原子租约获取 — JOIN 派生表 FOR UPDATE SKIP LOCKED（ADR-025，2026-10-09）。<br/>
    /// 形态与 EF 栈 MySqlOutboxDbContext 步骤 1 同源（MySqlSkipLockedShapeBenchmarks 实测：8.4.11 上
    /// 零死锁 + 互斥不变量全波通过 + 串行→8W 加速 1.75×）；启用判定见
    /// <see cref="Transactions.MySqlLeasePolicy"/>（旧版/MariaDB/解析失败回退上方无锁模板，
    /// 行为与 ADR-024 接受的现状逐字一致）。PD17 姊妹同步口径：PalOrmOutboxStore MySQL 分支同款。
    /// </summary>
    public const string OutboxLeaseUpdateMySqlSkipLocked =
        "UPDATE outbox_messages t JOIN (SELECT id FROM outbox_messages WHERE status=0 AND retry_count<@maxRetryCount"
        + " AND next_attempt_at<=@now"
        + " ORDER BY next_attempt_at, created_at LIMIT @n FOR UPDATE SKIP LOCKED) AS sub ON t.id = sub.id SET t.locked_by=@owner, t.locked_until=@until, t.next_attempt_at=@until";

    /// <summary>
    /// PG 专用原子租约获取 — 单语句 UPDATE ... RETURNING *（子查询 FOR UPDATE SKIP LOCKED）。<br/>
    /// 优化（二十五轮 API 扫描 A-3）：预拼完整编译期常量——原实现为 DapperOutboxStore 运行时插值
    /// <c>OutboxLeaseUpdate + $"({leaseSubSql} FOR UPDATE SKIP LOCKED) RETURNING *"</c>，
    /// 每次租约分配一次字符串拼接，且文本每次重建与 Npgsql 自动预备（MaxAutoPrepare）的
    /// 固定模板假设相悖；此处子查询字面量整体内联，参数占位符
    /// @owner/@until/@maxRetryCount/@now/@n 保持不变。<br/>
    /// 🔴 P0 修复（历史）：子查询内时间值参数化（@now/@n），非字符串插值——插值格式与
    /// 参数化写入格式不一致会导致比较错配。与 <see cref="SagaLeaseActivePG"/> 同款
    /// SKIP LOCKED 语义：多 worker 并发租约互相跳过已锁行而非阻塞。
    /// </summary>
    public const string OutboxLeaseUpdatePG =
        "UPDATE outbox_messages SET locked_by=@owner, locked_until=@until, next_attempt_at=@until WHERE id IN "
        + "(SELECT id FROM outbox_messages WHERE status=0 AND retry_count<@maxRetryCount"
        + " AND next_attempt_at<=@now"
        + " ORDER BY next_attempt_at NULLS FIRST, created_at LIMIT @n FOR UPDATE SKIP LOCKED) RETURNING *";

    /// <summary>
    /// SQLite（及非 PG/MySQL 方言）原子租约获取 — IN 子查询形态（SQLite 支持子查询内 LIMIT）。<br/>
    /// 优化（二十五轮 API 扫描 A-3）：预拼完整编译期常量——原实现为运行时插值
    /// <c>OutboxLeaseUpdate + $"({leaseSubSql})"</c>，与 PG 路径同因常量化；
    /// 产物与原拼接逐字一致（无 locking clause——SQLite 单写者库级串行，无并发抢占）。
    /// </summary>
    public const string OutboxLeaseUpdateSqlite =
        "UPDATE outbox_messages SET locked_by=@owner, locked_until=@until, next_attempt_at=@until WHERE id IN "
        + "(SELECT id FROM outbox_messages WHERE status=0 AND retry_count<@maxRetryCount"
        + " AND next_attempt_at<=@now"
        + " ORDER BY next_attempt_at, created_at LIMIT @n)";

    /// <summary>
    /// A12（S1 轮，2026-10-15）：SQLite 单语句原子租约——<see cref="OutboxLeaseUpdateSqlite"/>
    /// 加 RETURNING *（Microsoft.Data.Sqlite 支持 UPDATE..RETURNING，3.35+；仓内 EventLog
    /// InsertSqlite 单行 RETURNING 与 PalORM SQLite 租约同形态均在用）。相对两步形态
    /// （UPDATE + <see cref="OutboxSelectByLease"/> 回读）：省回读往返，且按行锁语义返回
    /// 刚锁定行——<see cref="OutboxSelectByLease"/> 注释中 ITM-109 的同 tick 混批窗口
    /// （回读按 (locked_by, locked_until) 匹配会带回上一批遗留行）在此形态下不存在，
    /// 与 PG 路径同语义。列集与 SELECT * 一致（Dapper 映射 OutboxMessage 同形）。
    /// </summary>
    public const string OutboxLeaseUpdateSqliteReturning =
        "UPDATE outbox_messages SET locked_by=@owner, locked_until=@until, next_attempt_at=@until WHERE id IN "
        + "(SELECT id FROM outbox_messages WHERE status=0 AND retry_count<@maxRetryCount"
        + " AND next_attempt_at<=@now"
        + " ORDER BY next_attempt_at, created_at LIMIT @n) RETURNING *";

    /// <summary>按 ID 批量查询 — SELECT 头（供外部消费方拼装自定义回读 SQL）。
    /// 契约：WHERE id IN 后接消费方提供的 ID 谓词；参数占位符逐个绑定 Ulid 文本。</summary>
    public const string OutboxSelectById =
        "SELECT * FROM outbox_messages WHERE id IN ";

    /// <summary>
    /// 查询待处理消息（Pending + 未达重试上限 + 可用时刻已到）。<br/>
    /// 💡 供 <c>GetPendingMessagesAsync</c> 使用，与 <c>LeasePendingMessagesAsync</c> 的子查询条件一致。
    /// </summary>
    public const string OutboxSelectPending =
        "SELECT * FROM outbox_messages WHERE status=@status AND retry_count<@maxRetryCount AND next_attempt_at<=@now ORDER BY next_attempt_at, created_at LIMIT @n";

    /// <summary>
    /// 按状态列举发件箱消息（批次 C，2026-11-04）——读侧补齐，供运维查询死信/积压。
    /// 💡 四栈语义统一：按主键 id 排序（ULID 字典序=创建序），走既有 (status) 索引。
    /// </summary>
    public const string OutboxSelectByStatus =
        "SELECT * FROM outbox_messages WHERE status=@status ORDER BY id LIMIT @n";

    /// <summary>
    /// 按租约标识回读刚锁定的消息。<br/>
    /// 💡 解决非 PG 路径的并发 Bug：子查询在 UPDATE 后重新评估会把锁定行排除。<br/>
    /// 改为按 <c>locked_by=@owner AND locked_until=@until</c> 回读，精确匹配本次租约。
    /// <para>
    /// ITM-109 修复（声明，对齐 PalORM P3 声明）：同 tick 同 until 限制——同一 tick
    /// （同 now → 同 until）内的第二次租约回读会命中第一轮遗留的锁定行（上一批），
    /// 属已知限制；PG RETURNING 路径（<c>SupportsOutboxReturning</c>）按行锁语义返回
    /// 刚锁定行，无此窗口。生产多实例建议使用 PG 路径。
    /// </para>
    /// </summary>
    public const string OutboxSelectByLease =
        "SELECT * FROM outbox_messages WHERE locked_by=@owner AND locked_until=@until";

    // ═══════════════════════════════════════════════════════════
    // 📥 Inbox（收件箱）— 保障每个消费者的每条消息只处理一次
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 查询特定消费者的特定消息。<br/>
    /// 💡 联合唯一约束 <c>(consumer_name, message_id)</c> 保证幂等性。
    /// </summary>
    public const string InboxSelect =
        "SELECT * FROM inbox_messages WHERE consumer_name=@c AND message_id=@m";

    /// <summary>
    /// 按状态列举收件箱消息（批次 C，2026-11-04）——读侧补齐，供运维查询失败/滞留列表。
    /// 💡 四栈语义统一：按自增主键 id 排序=插入序，走既有 (status) 索引。
    /// </summary>
    public const string InboxSelectByStatus =
        "SELECT * FROM inbox_messages WHERE status=@status ORDER BY id LIMIT @n";

    /// <summary>
    /// 开始处理消息 — 状态改为 Processing，尝试次数 +1。<br/>
    /// 💡 原子操作：UPDATE 在同一个 SQL 中完成状态变更和计数递增。
    /// <para>
    /// P1 修复（五轮评审，第七轮 CAS 反弹终结）：用<b>条件守卫</b>替代硬排他——
    /// 允许抢占已超时的 Processing 记录（消费者崩溃后的僵尸恢复），同时防止并发双处理。
    /// 机制：UPDATE 原子性保证第一个 worker 的 processing_started_at=@now 生效后，
    /// 第二个 worker 的超时条件立即失效（新 timestamp 不满足 < @cutoff）。
    /// </para>
    /// </summary>
    public const string InboxStartProcessing =
        // ITM-168 修复：补 last_error=NULL——抢占超时/失败记录重入 Processing 时应清除
        // 旧失败原因（对齐 InMemoryInboxStore successor 重置 LastError、EFCore 版
        // LastError=null、PalORM 版 last_error = NULL 三姊妹语义）；Dapper 原 SQL 未清，
        // DB 侧重试成功前仍残留上次错误，监控/审计误读。
        "UPDATE inbox_messages SET status=1,attempts=attempts+1,processing_started_at=@now,last_error=NULL WHERE id=@id AND (status=0 OR (status=1 AND processing_started_at<@cutoff) OR status=3)";

    /// <summary>
    /// 标记消息处理成功。<br/>
    /// 💡 三十八轮 P2 修复（ITM-210 Inbox 姊妹）：补 <c>processing_started_at</c> 抢占 token 守卫——
    /// worker A 超时后 worker B 经 TryStartProcessing 抢占（CAS 更新该列），A 苏醒后其 Mark 因
    /// token 不匹配零命中，不再覆盖 B 正在处理的行（对齐 Outbox 租约 token 化）。
    /// </summary>
    public const string InboxMarkProcessed =
        "UPDATE inbox_messages SET status=2,processed_at=@at,last_error=NULL WHERE id=@id AND status=1 AND processing_started_at=@startedAt";

    /// <summary>
    /// 标记消息处理失败。<br/>
    /// 💡 保留 <c>last_error</c> 以便排查问题，消息可以重试。<br/>
    /// 💡 三十八轮 P2 修复（ITM-210 Inbox 姊妹）：同 InboxMarkProcessed——补 <c>processing_started_at</c>
    /// 抢占 token 守卫，防止被抢占的旧 worker 写入失败态干扰新 worker。
    /// </summary>
    public const string InboxMarkFailed =
        "UPDATE inbox_messages SET status=3,last_error=@err,processed_at=@processedAt WHERE id=@id AND status=1 AND processing_started_at=@startedAt";

    /// <summary>
    /// PostgreSQL conflict-safe INSERT 语法。<br/>
    /// 💡 <b>单语句原子幂等：</b><c>ON CONFLICT ... DO NOTHING RETURNING id</c> 在同一条 SQL 中完成"已存在则跳过、新插入则返回 id"，
    /// 消除 SQLite/MySQL 路径的 TOCTOU 窗口，生产推荐路径。
    /// </summary>
    public const string InboxInsertPG =
        "INSERT INTO inbox_messages (consumer_name,message_id,status,received_at,processing_started_at,attempts) VALUES (@c,@m,1,@now,@now,1) ON CONFLICT (consumer_name,message_id) DO NOTHING RETURNING id";

    /// <summary>
    /// MySQL conflict-safe INSERT 语法（普通 INSERT，冲突由调用方捕获唯一约束异常）。<br/>
    /// 三十八轮 P1 回归修复：三十七轮 A1 的 <c>ON DUPLICATE KEY UPDATE id = LAST_INSERT_ID(id)</c> 模式存在幂等破口——
    /// <c>SELECT LAST_INSERT_ID()</c> 恒返回一行非 NULL 值（MySQL 官方语义），冲突路径返回已有行 id，
    /// 调用方 <c>HasValue</c> 判断恒真，existing 回查/Processed 判断/超时抢占分支全部不可达（重复投递伪造 Processing 记录）。<br/>
    /// 💡 现改为普通 INSERT + 尾随 <c>SELECT LAST_INSERT_ID()</c>：新插入成功时返回自增 id；
    /// 唯一约束冲突时 INSERT 抛 MySqlException(1062)，由调用方
    /// <c>IsUniqueConstraintViolation</c> 捕获转 existing 回查分支（对齐 PalOrmIdempotencyStore ITM-228 同款模式）。
    /// 不用 INSERT IGNORE（ITM-228：会把截断/非法日期等非重复键错误静默降为 warning），
    /// 不用 affected rows 区分冲突（MySqlConnector 默认 UseAffectedRows=false 报告 found rows）。
    /// </summary>
    public const string InboxInsertMySql =
        "INSERT INTO inbox_messages (consumer_name,message_id,status,received_at,processing_started_at,attempts) VALUES (@c,@m,1,@now,@now,1); SELECT LAST_INSERT_ID();";

    /// <summary>
    /// SQLite conflict-safe INSERT 语法。<br/>
    /// ⚠️ <b>语义弱保证 / TOCTOU 窗口：</b>SQLite 路径由 <c>INSERT OR IGNORE</c> + <c>SELECT last_insert_rowid() WHERE changes() &gt; 0</c>
    /// 两步组成——在并发消费者场景下，理论上存在"消费者 A 已 INSERT 但尚未提交、消费者 B 的 <c>INSERT OR IGNORE</c> 静默忽略、随后的 <c>SELECT</c> 也读不到 A 行"的窗口，导致 B 误判为"无主"并发发起处理。
    /// 单语句原子性由 PostgreSQL 的 <see cref="InboxInsertPG"/>（<c>ON CONFLICT ... RETURNING</c>）消除，生产推荐 PostgreSQL 路径。
    /// SQLite 路径适合单实例/低并发/测试场景，仅依赖 <c>(consumer_name, message_id)</c> 唯一约束避免重复记录，不保证强幂等。
    /// </summary>
    public const string InboxInsertSqlite =
        "INSERT OR IGNORE INTO inbox_messages (consumer_name,message_id,status,received_at,processing_started_at,attempts) VALUES (@c,@m,1,@now,@now,1); SELECT last_insert_rowid() WHERE changes() > 0;";

    // ═══════════════════════════════════════════════════════════
    // 💾 Saga（长事务编排）— 持久化 Saga 状态，支持补偿
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// 查询活跃的 Saga 状态。<br/>
    /// 💡 返回 Active=0 与 AwaitingHumanDecision=5 的 Saga（三十四轮：中断态超时兜底——
    /// 中断态 Saga 配置了步骤 Timeout 且超期时由 SagaTimeoutProcessor 补偿，未配置则显式无限等待）；
    /// Completed、Compensated、CompensationFailed 为终态仍过滤
    ///（v5.0.0 批次 B：DeadLettered(4) 已从枚举移除，4 成为永久空洞——存量 status=4 的行
    /// 会在水合时 fail-fast 而非被静默当作终态跳过，见 SagaStatusGuard）。<br/>
    /// 注：五表状态列均为 INT（v9 勘正：原"与 Outbox 的字符串状态不同"为 int 化前残留——三十八轮已统一）。
    /// Saga 侧另有版本号乐观并发控制（version 列），与状态列编码正交。
    /// </summary>
    public const string SagaActive =
        "SELECT * FROM saga_states WHERE status IN (0, 5) ORDER BY created_at LIMIT @n";

    /// <summary>
    /// 按生命周期状态列举 Saga（批次 B，2026-11-04）——读侧补齐，四栈同一语义
    ///（按 <c>saga_id</c> 排序，ULID 字典序 = 创建序，使跨栈结果可比）。
    /// </summary>
    public const string SagaByStatus =
        "SELECT * FROM saga_states WHERE status = @status ORDER BY saga_id LIMIT @n";

    /// <summary>
    /// 租约获取活跃 Saga，避免多 worker 重复处理。<br/>
    /// 三十四轮（中断态超时兜底）：扫描集扩 AwaitingHumanDecision（status IN (0,5)）——
    /// 是否补偿由 SagaTimeoutProcessor.IsTimedOut 门控（仅配置了步骤 Timeout 且超期者）。<br/>
    /// P2/P3 修复（十七轮）：方言语义声明——
    /// MySQL 变体见 <see cref="SagaLeaseActiveMySql"/>（JOIN 形态；READ COMMITTED 下
    /// UPDATE 与租约回读两步之间存在抢占窗口，由 SagaUpdate 的 version 乐观锁兜底）；
    /// SQLite 单写者（库级串行）无并发抢占。
    /// <para>
    /// ⚠️ <b>R16 勘正（2026-11-24）：本常量与 <see cref="SagaLeaseActivePG"/> 在
    /// <see cref="DapperSagaStateStore"/> 中<b>不可达</b></b>——该 store 的 PG/SQLite 分支
    /// 已分别走 RETURNING 变体（<see cref="SagaLeaseActivePGReturning"/> /
    /// <see cref="SagaLeaseActiveSqliteReturning"/>）并提前 return，余下的 switch 只剩
    /// MySQL 臂与一个同样不可达的 <c>_</c> 兜底臂（<c>DapperDbType</c> 仅三个成员）。
    /// 保留是因为它们属已发布的 v5.0.0 公共 API 面（快照
    /// <c>core-packages-public-api.txt</c> 收录）——删除属破坏性变更，须走 Major。
    /// 修改本常量不改变任何运行时行为；<b>不要</b>把它当作在用 SQL 阅读。
    /// </para>
    /// </summary>
    public const string SagaLeaseActive =
        // v53 P2：租约即换代（version=version+1）——对齐 EFCore BumpVersion/InMemory v25 B1
        //（重租即换代）。旧持有者租约被抢后其内存 version 必然落后，SaveChanges 的
        // version 乐观锁真实拦截（修复前租约不动 version，旧持有者保存可穿透覆盖新租约）
        "UPDATE saga_states SET leased_by=@owner, leased_until=@until, version=version+1 WHERE saga_id IN (SELECT saga_id FROM saga_states WHERE status IN (0, 5) AND (leased_until IS NULL OR leased_until <= @now) ORDER BY (leased_until IS NULL) DESC, leased_until, created_at LIMIT @n)";

    /// <summary>
    /// PG 专用 Saga 租约获取 — 子查询行锁 <c>FOR UPDATE SKIP LOCKED</c>。<br/>
    /// 三十四轮（中断态超时兜底）：扫描集扩 AwaitingHumanDecision（status IN (0,5)）。<br/>
    /// P2/P3 修复（十七轮）：与 Outbox PG 路径（<see cref="OutboxLeaseUpdatePG"/>）同款——
    /// 多 worker 并发租约时，子查询锁定行互相跳过而非阻塞等待，
    /// 各自拿到不相交的 Saga 批次。注意 PG 的 locking clause 位于 LIMIT 之后。
    /// <para>
    /// ⚠️ <b>R16 勘正（2026-11-24）：不可达</b>——理由与 <see cref="SagaLeaseActive"/> 同段
    /// （PG 分支已走 <see cref="SagaLeaseActivePGReturning"/>）。保留原因同：已发布公共 API 面。
    /// </para>
    /// </summary>
    public const string SagaLeaseActivePG =
        // v53 P2：租约即换代（version=version+1），见 SagaLeaseActive 注释
        "UPDATE saga_states SET leased_by=@owner, leased_until=@until, version=version+1 WHERE saga_id IN (SELECT saga_id FROM saga_states WHERE status IN (0, 5) AND (leased_until IS NULL OR leased_until <= @now) ORDER BY leased_until NULLS FIRST, created_at LIMIT @n FOR UPDATE SKIP LOCKED)";

    /// <summary>
    /// PG 专用 Saga 租约获取（RETURNING 单语句形态，EPSL 地毯审计 2026-10-16 B 批 #3）——
    /// <see cref="SagaLeaseActivePG"/> + <c>RETURNING *</c>：UPDATE 与回读收为一次往返，
    /// 且按行锁语义返回刚锁定行（子查询 FOR UPDATE SKIP LOCKED 保证 RETURNING 行集恰好等于
    /// 本 worker 租到的批次），两步回读的 (leased_by, leased_until) 同 tick 混批窗口
    /// （三十八轮 P3 声明，ITM-109 同族）在此形态下不存在。回读的 status IN (0,5) 守卫
    /// （ITM-134）由子查询谓词隐含满足，语义不减。镜像 <see cref="OutboxLeaseUpdatePG"/> 先例。
    /// </summary>
    public const string SagaLeaseActivePGReturning =
        "UPDATE saga_states SET leased_by=@owner, leased_until=@until, version=version+1 WHERE saga_id IN (SELECT saga_id FROM saga_states WHERE status IN (0, 5) AND (leased_until IS NULL OR leased_until <= @now) ORDER BY leased_until NULLS FIRST, created_at LIMIT @n FOR UPDATE SKIP LOCKED) RETURNING *";

    /// <summary>
    /// SQLite 专用 Saga 租约获取（RETURNING 单语句形态，B 批 #3）——<see cref="SagaLeaseActive"/>
    /// + <c>RETURNING *</c>：Microsoft.Data.Sqlite 支持同一引擎能力（3.35+，仓内
    /// OutboxLeaseUpdateSqliteReturning 与 InsertSqlite 单行 RETURNING 均在用）。SQLite 单写者
    /// （库级串行）无并发抢占，混批窗口本就不可达；本形态收益是省一次回读往返并与 PG 路径
    /// 形态对齐（SQLite 是双栈里的漏格）。
    /// </summary>
    public const string SagaLeaseActiveSqliteReturning =
        "UPDATE saga_states SET leased_by=@owner, leased_until=@until, version=version+1 WHERE saga_id IN (SELECT saga_id FROM saga_states WHERE status IN (0, 5) AND (leased_until IS NULL OR leased_until <= @now) ORDER BY (leased_until IS NULL) DESC, leased_until, created_at LIMIT @n) RETURNING *";

    /// <summary>
    /// MySQL 专用 Saga 租约获取 — JOIN 形态。<br/>
    /// 三十四轮（中断态超时兜底）：扫描集扩 AwaitingHumanDecision（status IN (0,5)）。<br/>
    /// P1 修复（十一轮·实测发现）：同 OutboxLeaseUpdateMySql——MySQL 禁止 IN 子查询内 LIMIT，
    /// 与 PalORM 版（PalOrmSagaStateStore MySQL 分支）同款 JOIN 替代，PD17 姊妹同步。<br/>
    /// ⚠️ READ COMMITTED 隔离下 UPDATE 与租约回读两步之间存在抢占窗口（无 SKIP LOCKED 等价物），
    /// 由 <see cref="SagaUpdate"/> 的 version 乐观锁兜底——并发覆盖在保存时检测。
    /// </summary>
    public const string SagaLeaseActiveMySql =
        // v53 P2：租约即换代（version=version+1），见 SagaLeaseActive 注释
        "UPDATE saga_states t JOIN (SELECT saga_id FROM saga_states WHERE status IN (0, 5) AND (leased_until IS NULL OR leased_until <= @now) ORDER BY (leased_until IS NULL) DESC, leased_until, created_at LIMIT @n) AS sub ON t.saga_id = sub.saga_id SET t.leased_by=@owner, t.leased_until=@until, t.version=t.version+1";

    // ── M1（2026-10-19）：NextCheckAt 到期租约变体 ──
    // 活动 Saga 的 next_check_at 恒有值：有带 Timeout 的已开始步骤时为真实到期时刻，
    // 否则为哨兵 9999-12-31（扫描自然跳过）。NULL 只出现在迁移前存量行——按到期处理，
    // 首次扫描后由 SagaProcessor 回填（否则存量行永不进入超时扫描）。
    //
    // ⚠️ R16 勘正（2026-11-24）：下面两个非 RETURNING 变体（SagaLeaseActiveDue /
    // SagaLeaseActiveDuePG）在 DapperSagaStateStore 中**不可达**（PG/SQLite 走 RETURNING
    // 变体提前 return，switch 只剩 MySQL 臂与不可达的 `_` 兜底臂）。保留原因是它们属
    // 已发布的 v5.0.0 公共 API 面（公共 API 快照收录），删除须走 Major。
    // 另注意排序键不一致：不可达的这两个用 `ORDER BY created_at`，在用的三个
    // RETURNING/MySQL 变体用 `ORDER BY next_check_at, created_at`。**在用形态才是权威**——
    // 到期扫描按到期时刻取批（先到期的先租），按创建序会饿死后创建的已到期 Saga。
    // 若未来把某分支改回非 RETURNING 形态，必须同步排序键，否则会静默改变公平性。
    // T0-03（2026-12-12 审计）：PG 的 ASC 默认 NULLS LAST——在用 PG 变体必须显式
    // NULLS FIRST，否则 next_check_at 为 NULL（立即可执行哨兵）的存量行在满批时被
    // 非 NULL 到期行永久挤出。SQLite/MySQL 的 ASC 天然 NULL 最前，句面不动。

    public const string SagaLeaseActiveDue =
        "UPDATE saga_states SET leased_by=@owner, leased_until=@until, version=version+1 WHERE saga_id IN (SELECT saga_id FROM saga_states WHERE status IN (0, 5) AND (leased_until IS NULL OR leased_until <= @now) AND (next_check_at IS NULL OR next_check_at <= @now) ORDER BY created_at LIMIT @n)";

    public const string SagaLeaseActiveDuePG =
        "UPDATE saga_states SET leased_by=@owner, leased_until=@until, version=version+1 WHERE saga_id IN (SELECT saga_id FROM saga_states WHERE status IN (0, 5) AND (leased_until IS NULL OR leased_until <= @now) AND (next_check_at IS NULL OR next_check_at <= @now) ORDER BY created_at LIMIT @n FOR UPDATE SKIP LOCKED)";

    public const string SagaLeaseActiveDuePGReturning =
        "UPDATE saga_states SET leased_by=@owner, leased_until=@until, version=version+1 WHERE saga_id IN (SELECT saga_id FROM saga_states WHERE status IN (0, 5) AND (leased_until IS NULL OR leased_until <= @now) AND (next_check_at IS NULL OR next_check_at <= @now) ORDER BY next_check_at NULLS FIRST, created_at LIMIT @n FOR UPDATE SKIP LOCKED) RETURNING *";

    public const string SagaLeaseActiveDueSqliteReturning =
        "UPDATE saga_states SET leased_by=@owner, leased_until=@until, version=version+1 WHERE saga_id IN (SELECT saga_id FROM saga_states WHERE status IN (0, 5) AND (leased_until IS NULL OR leased_until <= @now) AND (next_check_at IS NULL OR next_check_at <= @now) ORDER BY next_check_at, created_at LIMIT @n) RETURNING *";

    public const string SagaLeaseActiveDueMySql =
        "UPDATE saga_states t JOIN (SELECT saga_id FROM saga_states WHERE status IN (0, 5) AND (leased_until IS NULL OR leased_until <= @now) AND (next_check_at IS NULL OR next_check_at <= @now) ORDER BY next_check_at, created_at LIMIT @n) AS sub ON t.saga_id = sub.saga_id SET t.leased_by=@owner, t.leased_until=@until, t.version=t.version+1";

    /// <summary>
    /// 按本次租约回读刚获取的 Saga。<br/>
    /// ITM-134 修复：补 <c>AND status IN (0, 5)</c> 守卫——对齐 PalORM 回读语义
    /// （<c>PalOrmSagaStateStore.LeaseActiveSagasAsync</c> 回读同样带状态守卫）：
    /// 租约 UPDATE 后行被处理方标记终态（Completed/Compensated 等）时，Dapper worker 不再领回终态 Saga。
    /// </summary>
    public const string SagaSelectByLease =
        "SELECT * FROM saga_states WHERE leased_by=@owner AND leased_until=@until AND status IN (0, 5)";

    /// <summary>按 SagaId 查找指定 Saga</summary>
    public const string SagaById =
        "SELECT * FROM saga_states WHERE saga_id=@id";

    /// <summary>
    /// ADR-041（T1-02）：按 SagaId 定向租约——仅当行未被他人持有（leased_until 为空/已过期）
    /// 或本 owner 重入时可获取；成功换代 version+1（旧持有者 SaveChangesAsync 版本落后返回 0）。
    /// 行不存在或他人持有 → 0 行。
    /// </summary>
    public const string SagaLeaseById =
        "UPDATE saga_states SET leased_by=@owner, leased_until=@until, version=version+1 "
        + "WHERE saga_id=@id AND (leased_until IS NULL OR leased_until <= @now OR leased_by=@owner)";

    /// <summary>
    /// D3（2026-12-15 评审）：PG 单笔租约 UPDATE ... RETURNING * —— 授予与取回合并为一条命令，
    /// 返回行即本语句更新的行（不存在他人回读混入窗口）。
    /// </summary>
    public const string SagaLeaseByIdPGReturning = SagaLeaseById + " RETURNING *";

    /// <summary>D3：SQLite 单笔租约 RETURNING * 变体（方言分离对齐 SagaLeaseActiveSqliteReturning）。</summary>
    public const string SagaLeaseByIdSqliteReturning = SagaLeaseById + " RETURNING *";

    /// <summary>ADR-041（T1-02）：按 SagaId 释放本 owner 的租约（owner 守卫，换代 +1 并清租约列）。</summary>
    public const string SagaReleaseLeaseById =
        "UPDATE saga_states SET leased_by=NULL, leased_until=NULL, version=version+1 "
        + "WHERE saga_id=@id AND leased_by=@owner";

    /// <summary>
    /// D3：按租约代号释放——version 守卫防同 owner 重入换代后旧任务释放新租约。
    /// </summary>
    public const string SagaReleaseLeaseByIdVersioned =
        "UPDATE saga_states SET leased_by=NULL, leased_until=NULL, version=version+1 "
        + "WHERE saga_id=@id AND leased_by=@owner AND version=@v";

    /// <summary>
    /// D3（2026-12-15 评审）：保存业务快照与释放本 owner 租约合并为单条条件 UPDATE——
    /// version=@v 与 leased_by=@owner 双守卫，持久化版本合计 +2（保存 +1、释放 +1，
    /// 与分步 SaveChanges + ReleaseLease 的总效果一致）。
    /// </summary>
    public const string SagaUpdateAndReleaseLease =
        "UPDATE saga_states SET current_state=@cs,status=@st,completed_at=@ca,version=version+2,error=@err,error_at=@ea,saga_data=@data,next_check_at=@nextCheckAt,leased_by=NULL,leased_until=NULL WHERE saga_id=@id AND version=@v AND leased_by=@owner";

    /// <summary>D3：PG 保存并释放合并更新 — saga_data 同 SagaUpdatePG 的 jsonb CAST。</summary>
    public const string SagaUpdateAndReleaseLeasePG =
        "UPDATE saga_states SET current_state=@cs,status=@st,completed_at=@ca,version=version+2,error=@err,error_at=@ea,saga_data=CAST(@data AS jsonb),next_check_at=@nextCheckAt,leased_by=NULL,leased_until=NULL WHERE saga_id=@id AND version=@v AND leased_by=@owner";

    /// <summary>
    /// 更新 Saga 状态（乐观并发控制）。<br/>
    /// 💡 <c>version=version+1</c> + <c>WHERE version=@v</c> 防止并发覆盖。
    /// </summary>
    /// <remarks>v70 P3：本模板 completed_at 用 @ca，姊妹 <see cref="SagaInsert"/> 同列用
    /// @completedAt——两套命名并存各自与调用方匹配（DapperSagaStateStore 两处匿名对象），
    /// 改名必须同轮同步调用方。</remarks>
    public const string SagaUpdate =
        "UPDATE saga_states SET current_state=@cs,status=@st,completed_at=@ca,version=version+1,error=@err,error_at=@ea,saga_data=@data,next_check_at=@nextCheckAt,leased_by=@leasedBy,leased_until=@leasedUntil WHERE saga_id=@id AND version=@v";

    /// <summary>插入新的 Saga 状态。
    /// 💡 三十八轮 P3 声明：不写 version 列——依赖 DB DEFAULT 0 与 state.Version 初始值隐式对齐；
    /// schema 默认值漂移将致首次 UPDATE（version CAS）必冲突。</summary>
    public const string SagaInsert =
        "INSERT INTO saga_states(saga_id,current_state,status,created_at,completed_at,error,error_at,saga_data,next_check_at,leased_by,leased_until) VALUES(@id,@cs,@st,@ca,@completedAt,@err,@ea,@data,@nextCheckAt,@leasedBy,@leasedUntil)";

    /// <summary>
    /// PG 专用 Saga 插入 — saga_data 显式 CAST 为 jsonb。<br/>
    /// P1 修复（十一轮·实测发现）：Npgsql 将 string 参数按 text OID 发送，PG 的
    /// text→jsonb 无赋值转换（42804），实测 INSERT 直接报错。<br/>
    /// R13 F11（P1）：UPSERT 的 UPDATE 0 行 → INSERT 撞主键属常规乐观冲突路径。PG 在
    /// 23505 后把整个事务标记 aborted，即使调用方 catch 也无法继续（下一条语句/commit
    /// 抛 25P02）。用 ON CONFLICT DO NOTHING 把冲突变成 0 行写入，事务保持健康；
    /// RETURNING saga_id 让 ExecuteNonQuery 的受影响行数保持 0/1 契约（守卫族要求
    /// 冲突安全变体带行数信号，见 TechDebtGuard DialectSqlGuardFamilies）。
    /// </summary>
    public const string SagaInsertPG =
        "INSERT INTO saga_states(saga_id,current_state,status,created_at,completed_at,error,error_at,saga_data,next_check_at,leased_by,leased_until) VALUES(@id,@cs,@st,@ca,@completedAt,@err,@ea,CAST(@data AS jsonb),@nextCheckAt,@leasedBy,@leasedUntil) ON CONFLICT (saga_id) DO NOTHING RETURNING saga_id";

    /// <summary>PG 专用 Saga 更新 — saga_data 同 SagaInsertPG 的 jsonb CAST。</summary>
    public const string SagaUpdatePG =
        "UPDATE saga_states SET current_state=@cs,status=@st,completed_at=@ca,version=version+1,error=@err,error_at=@ea,saga_data=CAST(@data AS jsonb),next_check_at=@nextCheckAt,leased_by=@leasedBy,leased_until=@leasedUntil WHERE saga_id=@id AND version=@v";

    /// <summary>
    /// 批量释放本 owner 的 Saga 租约（EPSL 地毯审计 2026-10-11 B-1）——仅租约列 + 换代，
    /// 不写业务字段；<c>leased_by=@owner</c> 守卫防抢占（租约被他实例重租换代或已终态保存时
    /// 该行正确退化为不匹配）。
    /// </summary>
    /// <remarks>
    /// legacy 常量：<c>IN @ids</c> 只适用于经典 Dapper 数组绑定。Dapper.AOT + Npgsql 会把
    /// 数组绑成单个参数并生成 <c>IN $n</c>（PG 42601），因此 <c>DapperSagaStateStore</c>
    /// 自 2026-10-21 起在运行时构造显式 <c>@idN</c> 参数列表。AOT 路径不要直接使用本常量。
    /// </remarks>
    public const string SagaReleaseLeases =
        "UPDATE saga_states SET leased_by=NULL, leased_until=NULL, version=version+1 WHERE leased_by=@owner AND saga_id IN @ids";

    /// <summary>
    /// 扫描轮转释放（2026-10-21 审计 P0）——清持有者，把 <c>leased_until</c> 写成本次扫描时刻
    /// 作为轮转游标；legacy 租约按 <c>leased_until NULLS FIRST</c> 排序，已扫描行退后。
    /// </summary>
    /// <remarks>同 <see cref="SagaReleaseLeases"/>：legacy 常量，AOT 路径不使用。</remarks>
    public const string SagaReleaseLeasesCheckedAt =
        "UPDATE saga_states SET leased_by=NULL, leased_until=@checkedAt, version=version+1 WHERE leased_by=@owner AND saga_id IN @ids";

    /// <summary>
    /// 批量推进 NextCheckAt（2026-10-20 性能轮）——只写到期列 + 换代，不重写业务快照；
    /// <c>leased_by=@owner</c> 与 <c>version=@v</c> 双守卫防抢占/僵尸写。
    /// </summary>
    public const string SagaAdvanceNextCheckAt =
        "UPDATE saga_states SET next_check_at=@nextCheckAt, version=version+1 WHERE saga_id=@id AND version=@v AND leased_by=@owner";

    /// <summary>
    /// Saga 存在性探测（EPSL 地毯审计 2026-10-11 B-3）——SaveChangesAsync 的 UPDATE 先行
    /// 形态下区分「版本冲突」（行在 → 返回 0）与「新行」（INSERT 路径）；COUNT 无数据传输。
    /// </summary>
    public const string SagaExists =
        "SELECT COUNT(1) FROM saga_states WHERE saga_id=@id";
}
