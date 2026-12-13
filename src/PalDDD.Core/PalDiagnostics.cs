// ─────────────────────────────────────────────────────────────
// 📊 PalDiagnostics — OpenTelemetry Activity/Metrics 定义
// ─────────────────────────────────────────────────────────────
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;

namespace PalDDD.Core.Diagnostics;

// PalDDD 可观测性基础设施 — ActivitySource + Meter
// 预分配常量 + 编译时 Log + 零分配 Tags
// 所有组件设计为 AOT 安全，无运行时反射

// --- ActivitySource ---

/// <summary>分布式追踪源 — 标准 OpenTelemetry 兼容</summary>
public static class PalActivitySource
{
    public const string Name = "PalDDD";

    /// <summary>
    /// 版本号 — 从程序集 AssemblyName.Version 读取，与 NuGet 包版本一致。<br/>
    /// 💡 AOT 安全：Assembly.GetName() 只读程序集清单元数据，不依赖反射。<br/>
    /// 🛡️ 容错：静态构造函数 try-catch 包裹，异常时回退到 "0.0.0"，
    ///    避免元数据异常导致 TypeInitializationException 使整个类型不可用。
    /// </summary>
    public static readonly string Version = ReadAssemblyVersion();

    public static readonly ActivitySource Source = new(Name, Version);

    [SuppressMessage("Design", "CA1031:Do not catch general exception",
        Justification = "启动期读取程序集版本的兜底路径，任何反射异常都应降级为默认版本号而非阻断启动。")]
    private static string ReadAssemblyVersion()
    {
        try
        {
            return typeof(PalActivitySource).Assembly.GetName().Version?.ToString() ?? "0.0.0";
        }
        catch
        {
            return "0.0.0";
        }
    }

    /// <summary>创建命令分派 Activity</summary>
    /// <remarks>ITM-627：当前无内部发射点（`Dispatcher.SendAsync` 未接线），保留供外部集成；
    /// 需命令分发 span 的宿主可自行调用本方法。若后续在框架内接线，请同步 README/architecture 口径。
    /// T2-12：无监听器时短路——通用 <c>Start</c> 的 params 元组数组在实参构造期分配，
    /// 三元运算符的真分支才求值，短路后无监听器零分配。</remarks>
    public static Activity? StartCommandDispatch(string commandName, string handlerName)
        => Source.HasListeners()
            ? Start("Command Dispatch",
                ("pal.command", commandName),
                ("pal.handler", handlerName))
            : null;

    /// <summary>创建事件派发 Activity（T2-12：无监听器短路，同 <see cref="StartCommandDispatch"/>）。</summary>
    public static Activity? StartEventDispatch(string eventName)
        => Source.HasListeners()
            ? Start("Event Dispatch",
                ("pal.event", eventName))
            : null;

    /// <summary>创建 Saga 转换 Activity</summary>
    /// <remarks>ITM-627：当前无内部发射点（`SagaProcessor` 未接线），保留供外部集成；
    /// 需 Saga 转换 span 的宿主可自行调用本方法。若后续在框架内接线，请同步 README/architecture 口径。
    /// T2-12：无监听器短路，同 <see cref="StartCommandDispatch"/>。</remarks>
    public static Activity? StartSagaTransition(string sagaType, string fromState, string toState)
        => Source.HasListeners()
            ? Start("Saga Transition",
                ("pal.saga", sagaType),
                ("pal.saga.from", fromState),
                ("pal.saga.to", toState))
            : null;

    /// <summary>创建发件箱处理 Activity</summary>
    /// <remarks>R1（P1-4，2026-10-14 性能实施轮）：int tag 的装箱发生在实参元组构造（先于
    /// <see cref="Start"/> 调用求值），守卫必须置于本方法内先于实参构造，方能消掉
    /// 遥测关闭时每批 24B 的纯装箱浪费（v8 勘正声明的「listener 关闭也装箱」自此收口）。</remarks>
    public static Activity? StartOutboxProcess(int batchSize)
        => Source.HasListeners()
            ? Start("Outbox Process", ("pal.outbox.batch_size", batchSize))
            : null;

    /// <summary>创建收件箱幂等消费 Activity</summary>
    /// <remarks>P3-SRC-605（R45）：messageId 参数自 ITM-229 移除高基数 tag 后不再产生任何
    /// 遥测输出——保留仅为源兼容；后续破坏性版本将收参。</remarks>
    public static Activity? StartInboxProcess(string consumerName, string messageId)
        => Source.HasListeners()
            ? Start("Inbox Process",
                ("pal.inbox.consumer", consumerName))
            : null;
    // ITM-229：移除 pal.inbox.message_id——高基数（每消息唯一）且可能含业务 ID

    /// <summary>创建幂等执行 Activity</summary>
    /// <remarks>P3-SRC-605（R45）：key 参数自 ITM-229 移除高基数 tag 后不再产生任何
    /// 遥测输出——保留仅为源兼容；后续破坏性版本将收参。T2-12：无监听器短路。</remarks>
    public static Activity? StartIdempotencyExecute(string operationName, string key)
        => Source.HasListeners()
            ? Start("Idempotency Execute",
                ("pal.idempotency.operation", operationName))
            : null;
    // ITM-229：移除 pal.idempotency.key——高基数且可能含敏感业务标识

    /// <summary>创建投影重建 Activity（T2-12：无监听器短路）。</summary>
    public static Activity? StartProjectionRebuild(string projectionName, string sourceName)
        => Source.HasListeners()
            ? Start("Projection Rebuild",
                ("pal.projection.name", projectionName),
                ("pal.projection.source", sourceName))
            : null;

    /// <summary>创建事件回放读取 Activity（T2-12：无监听器短路）。</summary>
    public static Activity? StartEventReplayRead(string sourceName, string eventName, string messageType)
        => Source.HasListeners()
            ? Start("Event Replay Read",
                ("pal.replay.source", sourceName),
                ("pal.replay.event", eventName),
                ("pal.replay.message_type", messageType))
            : null;

    /// <summary>创建事件日志追加 Activity</summary>
    /// <remarks>v25 P3 指标族（D5）：streamName 参数自移除高基数 tag 后不再产生任何
    /// 遥测输出——保留仅为源兼容；后续破坏性版本将收参。
    /// R1（P1-4）：同 <see cref="StartOutboxProcess"/>——eventCount 的装箱守卫前置到实参构造之前。</remarks>
    public static Activity? StartEventLogAppend(string streamName, int eventCount)
        => Source.HasListeners()
            ? Start("EventLog Append", ("pal.eventlog.event_count", eventCount))
            : null;
    // ITM-229 后续（v25 P3 指标族）：移除 pal.eventlog.stream——流名含聚合 ID（如
    // ordering-order-3f9a…），高基数且含业务 ID，命中 ITM-229 清理标准

    /// <summary>创建事件日志单流读取 Activity</summary>
    /// <remarks>v25 P3 指标族（D5）：参数自移除高基数 tag 后不再产生任何遥测输出——
    /// 保留仅为源兼容；后续破坏性版本将收参。</remarks>
    public static Activity? StartEventLogReadStream(string streamName, long fromVersion)
        => Start("EventLog ReadStream");
    // ITM-229 后续（v25 P3 指标族）：移除 pal.eventlog.stream（流名含聚合 ID）与
    // pal.eventlog.from_stream_version（流版本号每事件唯一递增）——均高基数

    /// <summary>创建事件日志全局读取 Activity</summary>
    /// <remarks>v25 P3 指标族（D5）：fromPosition 参数自移除高基数 tag 后不再产生任何
    /// 遥测输出——保留仅为源兼容；后续破坏性版本将收参。</remarks>
    public static Activity? StartEventLogReadAll(long fromPosition)
        => Start("EventLog ReadAll");
    // ITM-229 后续（v25 P3 指标族）：移除 pal.eventlog.from_global_position——
    // 全局位置每事件唯一递增，高基数

    /// <summary>创建流式查询 Activity（ADR-030 流式读，2026-10-18 遥测接入）</summary>
    /// <remarks>
    /// 覆盖端点全枚举期（SSE 头写出后至流终止）。<b>TTFT（首 token 延迟）</b>由本 span 上的
    /// <c>first-item</c> 事件时间戳与 span 起点之差给出——不引入直方图仪器：零 tag 计数器
    /// 纪律下直方图无处放维度，而事件时间戳天然落在 trace 侧（与 ITM-229 高基数列裁决一致）。
    /// <para>tag 取值均为类型名（代码有界基数，同 <c>pal.command</c>/<c>pal.handler</c> 先例），
    /// 不含请求 ID / prompt 等业务数据。</para>
    /// </remarks>
    public static Activity? StartStreamQuery(string queryType, string itemType)
        => Source.HasListeners()
            ? Start("Stream Query",
                ("pal.stream.query", queryType),
                ("pal.stream.item", itemType))
            : null;

    /// <summary>
    /// broker 发布跳（ADR-039 / 审计 A5）：覆盖「消息发出」这一段——traceparent 头虽已传播，
    /// 但发布跳本身此前无 span，跨进程链在 broker 边界断开。
    /// </summary>
    /// <param name="topicOrExchange">Kafka topic 或 RabbitMQ exchange 名（按消息类型名路由，低基数）。</param>
    /// <param name="eventName">消息类型名（低基数；实例级 ID 按 ITM-229 纪律不入 tag）。</param>
    /// <remarks>
    /// <b>不走通用 <c>Start</c> 辅助</b>：通用版形参是 <c>ReadOnlySpan&lt;(string, object?)&gt;</c>，
    /// 调用点会把 string 装箱为 object（v8 已记 int/long 同族问题）。Kafka 发布路径有
    /// 1500B/条 的分配预算（`PublishAsync_SinglePayloadCopy_NoRedundantToArray`），
    /// 装箱会直接推红。本方法用 <c>SetTag(string, string?)</c> 重载 + 无 listener 快速返回，
    /// 无 listener 时零分配。
    /// </remarks>
    public static Activity? StartBrokerPublish(string topicOrExchange, string eventName)
        => StartBrokerHop("Broker Publish", topicOrExchange, eventName);

    /// <summary>
    /// broker 消费跳（ADR-039 / 审计 A5）：覆盖「消息交付到 handler」这一段，
    /// 与 <see cref="StartBrokerPublish"/> 配对，使跨进程链在 broker 两侧连续。
    /// </summary>
    /// <param name="topicOrExchange">Kafka topic 或 RabbitMQ exchange/队列名（低基数）。</param>
    /// <param name="eventName">消息类型名（低基数）。</param>
    public static Activity? StartBrokerConsume(string topicOrExchange, string eventName)
        => StartBrokerHop("Broker Consume", topicOrExchange, eventName);

    /// <summary>broker 两跳共用实现——无 listener 快速返回（零分配），有 listener 也不装箱。</summary>
    private static Activity? StartBrokerHop(string name, string topicOrExchange, string eventName)
    {
        // 无 listener 时直接返回：避免 SetTag 与任何分配（发布路径有分配预算门禁）
        if (!Source.HasListeners())
            return null;

        var activity = Source.StartActivity(name);
        if (activity is null)
            return null;

        activity.SetTag("pal.broker.target", topicOrExchange);
        activity.SetTag("pal.broker.event", eventName);
        return activity;
    }

    // ── 内部辅助 ──
    // 12 个公共 Start* 方法走本辅助（Source.StartActivity → SetTag → return）；
    // 另外 2 个 broker 跳工厂（StartBrokerPublish/Consume）刻意不走本辅助——它们的调用点在
    // Kafka 发布热路径，而本辅助的 `(string, object?)` 元组会把 string 装箱（v8 勘正已记
    // int/long 同族），撞 1500B/条的分配预算；broker 两跳用 `SetTag(string,string?)` 重载 +
    // HasListeners 快速返回实现零装箱（见 StartBrokerHop）。
    // 使用 params ReadOnlySpan<(string,object?)>（C# 13+ / .NET 11）压缩重复代码，
    // 编译器对少量参数生成栈分配 span，消除原 params 数组的堆分配。注（v8 勘正）：int/long
    // tag 经元组构造仍存在装箱（listener 关闭也发生）——本优化消除的是数组分配而非全部 GC。
    // 命名元组 Key/Value 而非 key/value（避免与 System.Collections.Generic.KeyValuePair 混淆）。

    private static Activity? Start(string name, params ReadOnlySpan<(string Key, object? Value)> tags)
    {
        var activity = Source.StartActivity(name);
        if (activity is null) return null;
        foreach (var tag in tags)
            activity.SetTag(tag.Key, tag.Value);
        return activity;
    }
}

// --- Metrics ---

/// <summary>PalDDD 指标 — 标准 OpenTelemetry 兼容</summary>
/// <remarks>
/// ITM-229：移除 7 个无记录路径的死指标（CommandTotal/CommandDuration/EventsPublished/
/// EventsConsumed/OutboxPending/SagaActive/BehaviorDuration）——声明但框架零调用，
/// 误导用户认为会产出数据。需要这些指标时在调用方自行 Meter.CreateCounter 并 Add。
/// <para>
/// 📐 <b>零 tag 设计声明（v25 P3 勘正族 C11 · ITM-229 精神显式化）</b>：全部 36 个活 Counter
/// （计数沿革：v71 增 SagaScanFailed；v72 勘正同步为当时计数；v3.0.0 增
/// <c>paldd.outbox.dead</c> 与 <c>paldd.outbox.persist_failed</c> 后此处计数再次未同步，
/// 2026-09-23 复查修正为 23；2026-10-18 ADR-030 遥测接入增五个 <c>paldd.stream.*</c> 计数器
/// 后为 28；2026-10-21 评审补计 ADR-031 的 <c>paldd.stream.attached</c> /
/// <c>paldd.stream.gap</c> 后为 30；2026-11-07 审计 S3 补计
/// <c>paldd.broker.consume_failed</c> / <c>paldd.broker.publish_failed</c> 后为 32；
/// 2026-12-12 T0-04 增 <c>paldd.entity.event_chain_truncated</c> 后为 33；
/// 2026-12-13 T2-01 增 <c>paldd.eventlog.watermark_skipped</c> 后为 34；
/// 2026-12-14 T4-07 增 <c>paldd.projection.lease_renewal_failed</c> 与
/// <c>paldd.projection.lease_stolen</c> 后为 36）
/// 有意零 tag——框架层零分配纪律（无 tag 的 <c>Add(T)</c> 是零额外分配路径，带 tag 调用引入
/// 键值对构造开销）+ 指标基数安全（事件类型/投影名/流名等维度随业务无界增长，tag 化会造成
/// 时序库基数爆炸）。调用方需要维度时用自身 <c>Meter.CreateCounter</c> 自建带 tag Counter；
/// Activity 侧 <c>pal.event</c> / <c>pal.projection.name</c> 等 tag 已提供 trace 维度。
/// </para>
/// </remarks>
public static class PalMetrics
{
    private static readonly Meter Meter = new(PalActivitySource.Name, PalActivitySource.Version);

    /// <summary>领域事件处理器成功调用总数</summary>
    public static readonly Counter<long> EventHandlersHandled = Meter.CreateCounter<long>(
        "paldd.event_handlers.handled", description: "领域事件处理器成功调用总数");

    /// <summary>
    /// 领域事件链被截断的次数（T0-04，2026-12-12）——RaiseEvent 发现事件已挂在另一条链中
    /// （或本链中部）而将其 Next 清零时计数。非零表示调用方违反「事件不可跨聚合共享」契约，
    /// 原链的后续事件静默不可达。
    /// </summary>
    public static readonly Counter<long> DomainEventChainTruncated = Meter.CreateCounter<long>(
        "paldd.entity.event_chain_truncated", description: "领域事件链截断次数（跨聚合共享事件实例）");

    /// <summary>领域事件处理器失败调用总数</summary>
    public static readonly Counter<long> EventHandlersFailed = Meter.CreateCounter<long>(
        "paldd.event_handlers.failed", description: "领域事件处理器失败调用总数");

    /// <summary>事件日志追加事件数</summary>
    public static readonly Counter<long> EventLogAppended = Meter.CreateCounter<long>(
        "paldd.eventlog.appended", description: "事件日志追加事件数");

    /// <summary>事件日志读取事件数</summary>
    public static readonly Counter<long> EventLogRead = Meter.CreateCounter<long>(
        "paldd.eventlog.read", description: "事件日志读取事件数");

    /// <summary>
    /// 事件日志提交水位被跳过推进的次数（T2-01，ADR-042）。水位表 <c>event_log_watermark</c>
    /// 不存在时写入照常成功，但 <c>ReadAllAsync</c> 不受位置提交序保护。持续增长说明调用方
    /// 未执行建表 DDL。
    /// </summary>
    public static readonly Counter<long> EventLogWatermarkSkipped = Meter.CreateCounter<long>(
        "paldd.eventlog.watermark_skipped", description: "事件日志提交水位因水位表缺失而跳过推进的次数");

    /// <summary>发件箱处理成功数</summary>
    public static readonly Counter<long> OutboxProcessed = Meter.CreateCounter<long>(
        "paldd.outbox.processed", description: "发件箱成功处理数");

    /// <summary>发件箱处理失败数</summary>
    public static readonly Counter<long> OutboxFailed = Meter.CreateCounter<long>(
        "paldd.outbox.failed", description: "发件箱处理失败数");

    /// <summary>发件箱死信数（重试耗尽 + 类型未注册 + 反序列化空）——独立于 failed，
    /// 死信积压可见性（R1，2026-09-19）</summary>
    public static readonly Counter<long> OutboxDead = Meter.CreateCounter<long>(
        "paldd.outbox.dead", description: "发件箱死信数（重试耗尽，停止投递）");

    /// <summary>发件箱状态持久化失败数——Mark 已内存尝试但未落库（R2 指标漂移修正：
    /// processed 计数不再混入此类条目）</summary>
    public static readonly Counter<long> OutboxPersistFailed = Meter.CreateCounter<long>(
        "paldd.outbox.persist_failed", description: "发件箱状态持久化失败数（下轮轮询重试）");

    /// <summary>收件箱处理成功数</summary>
    public static readonly Counter<long> InboxProcessed = Meter.CreateCounter<long>(
        "paldd.inbox.processed", description: "收件箱成功处理数");

    /// <summary>收件箱跳过重复消息数</summary>
    public static readonly Counter<long> InboxSkipped = Meter.CreateCounter<long>(
        "paldd.inbox.skipped", description: "收件箱跳过重复消息数");

    /// <summary>收件箱处理失败数</summary>
    public static readonly Counter<long> InboxFailed = Meter.CreateCounter<long>(
        "paldd.inbox.failed", description: "收件箱处理失败数");

    /// <summary>幂等执行实际执行数</summary>
    public static readonly Counter<long> IdempotencyExecuted = Meter.CreateCounter<long>(
        "paldd.idempotency.executed", description: "幂等请求实际执行数");

    /// <summary>幂等执行缓存命中数</summary>
    public static readonly Counter<long> IdempotencyCached = Meter.CreateCounter<long>(
        "paldd.idempotency.cached", description: "幂等请求缓存命中数");

    /// <summary>幂等执行跳过数</summary>
    public static readonly Counter<long> IdempotencySkipped = Meter.CreateCounter<long>(
        "paldd.idempotency.skipped", description: "幂等请求跳过数");

    /// <summary>幂等执行失败数</summary>
    public static readonly Counter<long> IdempotencyFailed = Meter.CreateCounter<long>(
        "paldd.idempotency.failed", description: "幂等请求失败数");

    /// <summary>投影重建回放事件数</summary>
    public static readonly Counter<long> ProjectionReplayed = Meter.CreateCounter<long>(
        "paldd.projection.replayed", description: "投影重建回放事件数");

    /// <summary>投影重建失败数</summary>
    public static readonly Counter<long> ProjectionFailed = Meter.CreateCounter<long>(
        "paldd.projection.failed", description: "投影重建失败数");

    /// <summary>事件回放读取事件数</summary>
    public static readonly Counter<long> ReplayRead = Meter.CreateCounter<long>(
        "paldd.replay.read", description: "事件回放读取事件数");

    /// <summary>事件回放失败数</summary>
    public static readonly Counter<long> ReplayFailed = Meter.CreateCounter<long>(
        "paldd.replay.failed", description: "事件回放失败数");

    /// <summary>Saga 完成数</summary>
    public static readonly Counter<long> SagaCompleted = Meter.CreateCounter<long>(
        "paldd.saga.completed", description: "Saga 完成总数");

    /// <summary>Saga 补偿数</summary>
    public static readonly Counter<long> SagaCompensated = Meter.CreateCounter<long>(
        "paldd.saga.compensated", description: "Saga 补偿总数");

    /// <summary>Saga 补偿失败数</summary>
    public static readonly Counter<long> SagaCompensationFailed = Meter.CreateCounter<long>(
        "paldd.saga.compensation_failed", description: "Saga 补偿失败总数");

    /// <summary>Saga 扫描/租约获取失败数（v71：独立语义——SagaProcessor 的 Lease 失败
    /// 此前 v70 复用 SagaCompensationFailed 与其"补偿动作失败"doc 语义冲突）</summary>
    public static readonly Counter<long> SagaScanFailed = Meter.CreateCounter<long>(
        "paldd.saga.scan_failed", description: "Saga 扫描/租约获取失败总数");

    // ── 流式读（ADR-030，2026-10-18 遥测接入）──
    // 五个计数器覆盖 agent 流式的四个 SLI（开始/完成/失败/取消）+ 项吞吐。取消独立于
    // 失败：客户端断开是正常生命周期终止，混入 failed 会污染错误率告警。零 tag 纪律同
    // 其余计数器（维度走 Activity tag）。

    /// <summary>流式查询开始数</summary>
    public static readonly Counter<long> StreamStarted = Meter.CreateCounter<long>(
        "paldd.stream.started", description: "流式查询开始总数（通过验证后的实际枚举）");

    /// <summary>流式查询完成数</summary>
    public static readonly Counter<long> StreamCompleted = Meter.CreateCounter<long>(
        "paldd.stream.completed", description: "流式查询正常完成总数（枚举自然结束）");

    /// <summary>流式查询失败数</summary>
    public static readonly Counter<long> StreamFailed = Meter.CreateCounter<long>(
        "paldd.stream.failed", description: "流式查询失败总数（中途异常，含已写出部分帧的流）");

    /// <summary>流式查询取消数（客户端断开，静默收尾）</summary>
    public static readonly Counter<long> StreamCancelled = Meter.CreateCounter<long>(
        "paldd.stream.cancelled", description: "流式查询取消总数（客户端断开，非错误）");

    /// <summary>流式查询产出项总数</summary>
    public static readonly Counter<long> StreamItems = Meter.CreateCounter<long>(
        "paldd.stream.items", description: "流式查询产出项总数（完成与取消路径累计）");

    // ── 断线续跑（ADR-031，2026-10-19 遥测补强）──
    // 复用上方五个流式计数器：run 的 started/completed/failed/cancelled/items 与普通流式读
    // 同口径（取消独立于失败）。本组两个计数器只反映注册表特有行为，普通流式读不产生计数。

    /// <summary>流式查询附着总数（断线续跑：成功附着计一次，含首次附着、重连与接管）</summary>
    /// <remarks>
    /// 与 <see cref="StreamStarted"/> 的差值可区分「run 在跑但无人看」的时段；持续低于
    /// started 说明客户端在 run 结束后不再回看。
    /// </remarks>
    public static readonly Counter<long> StreamAttached = Meter.CreateCounter<long>(
        "paldd.stream.attached", description: "流式查询附着总数（断线续跑：成功附着计数，含首次与重连）");

    /// <summary>流式查询缓冲缺口总数（断线续跑：gap 帧写出次数）</summary>
    /// <remarks>
    /// 附着位置早于环形缓冲最旧可用项时写出 <c>event: gap</c>，客户端据此决定重开整轮或
    /// 接受缺口。该计数持续增长说明 MaxBufferedItems 相对产出速率偏小，或客户端离线过久。
    /// </remarks>
    public static readonly Counter<long> StreamGap = Meter.CreateCounter<long>(
        "paldd.stream.gap", description: "流式查询缓冲缺口总数（断线续跑：gap 帧写出次数）");

    // ── 跨进程 broker（v4 批 D，2026-11-07）──
    // 审计 S3：进程内派发有计数器、跨进程没有——broker 消费/发布失败此前只能靠日志抓取。
    // 两个计数器覆盖两栈的共同故障面（Kafka 消费线程终止与 Rabbit channel 关闭都已由
    // IMessageBrokerHealth 自述，本组补的是「失败发生的量」而非「链路状态」）。

    /// <summary>broker 消费失败总数（handler 抛异常 / 反序列化失败 / 毒消息弃置）</summary>
    /// <remarks>
    /// 两栈共同语义：记录一次「已交付但处理失败」的消息。at-most-once 弃置路径也计入
    /// （弃置是失败的结果，不是成功）；Kafka 手动存储模式下该计数与 offset 前缀推进
    /// 解冻是同一时刻的两面。
    /// </remarks>
    public static readonly Counter<long> BrokerConsumeFailed = Meter.CreateCounter<long>(
        "paldd.broker.consume_failed", description: "broker 消费失败总数（handler 异常/反序列化失败/毒消息弃置）");

    /// <summary>broker 发布失败总数（路由失败 / 连接断 / 确认失败）</summary>
    public static readonly Counter<long> BrokerPublishFailed = Meter.CreateCounter<long>(
        "paldd.broker.publish_failed", description: "broker 发布失败总数（路由失败/连接断/确认失败）");

    /// <summary>投影租约续期失败数（返回 false 或抛异常后停止该条续期）</summary>
    public static readonly Counter<long> ProjectionLeaseRenewalFailed = Meter.CreateCounter<long>(
        "paldd.projection.lease_renewal_failed", description: "投影租约续期失败数");

    /// <summary>投影租约续期时发现租约已被接管而停止续期数</summary>
    public static readonly Counter<long> ProjectionLeaseStolen = Meter.CreateCounter<long>(
        "paldd.projection.lease_stolen", description: "投影租约续期时发现已被接管数");
}
