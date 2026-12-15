// ─────────────────────────────────────────────────────────────
// 📽️ ProjectionProcessor — Checkpoint 幂等投影处理
// ─────────────────────────────────────────────────────────────
using PalDDD.Core.Diagnostics;
using PalDDD.Core.Logging;
using System.Diagnostics.CodeAnalysis;

namespace PalDDD.Projections;

// ─────────────────────────────────────────────────────────────
// 投影处理器 — 逐事件处理并记录检查点
// ─────────────────────────────────────────────────────────────

[SuppressMessage("Design", "CA1031:Do not catch general exception types",
    Justification = "投影处理器需在重新抛出前持久化任意用户投影失败信息，需捕获 Exception 基类。")]
public sealed class ProjectionProcessor<TMessage>
{
    // ITM-167 修复：失败原因入库截断（Core.FailureReason.Normalize，2000 上限——与
    // InboxProcessor/OutboxBatchProcessor 同口径）——checkpoint.error
    // 列上限 2048，超长 ex.Message 会让 MarkFailedAsync 的持久化本身失败，掩盖原始投影失败。

    /// <summary>
    /// R13（2026-12-15 评审）：处理器已为 handler 失败计过 ProjectionFailed 时在异常
    /// <see cref="Exception.Data"/> 上留下的标记键——重建器据此避免二次计数。
    /// </summary>
    internal const string HandlerFailedDataKey = "pal.projection.handler-failed";

    private readonly IProjectionHandler<TMessage> _handler;

    /// <summary>投影显示名称 — handler 契约成员的透传（Rebuilder 名称一致性守卫的比对源）。</summary>
    public string ProjectionName => _handler.ProjectionName;
    private readonly IProjectionCheckpointStore _checkpointStore;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _processingTimeout;
    // v25 P3 行为族 B7：pending-confirmation 信号补日志通道（原仅 Activity 事件，无 Trace
    // listener 时静默）；可选参数默认 null 向后兼容，DI 注册处无需改动
    private readonly IPalLogger<ProjectionProcessor<TMessage>>? _logger;

    private int _checkpointBatchSize = 1000;

    /// <summary>
    /// 检查点批量大小：默认 1000（2026-10-22 性能轮由 100 提升）表示回放按 1000 条一组提交
    /// （在线逐消息路径不受影响）；设为 1 恢复逐事件检查点。N&gt;1 时由
    /// <see cref="ProjectionRebuilder{TMessage}"/> 按 N 条一组调用 <see cref="ProcessBatchAsync"/>，
    /// 组内只在组首/组末做一次租约/完成写。
    /// <para>
    /// <b>为什么提默认值</b>：回放吞吐上限 = 批宽 ÷（每批往返数 × RTT）。每批固定 4 次
    /// 检查点往返，批宽 100 时 10ms RTT 下每事件要付约 600μs 的往返延迟，把 handler 成本
    /// 完全淹没；批宽 1000 后同一 RTT 下摊到约 60μs，回放吞吐提升一个数量级。
    /// </para>
    /// <para>
    /// 崩溃后最多重放 N 条（因此 N 也是 at-least-once 的重复窗口；投影 handler 必须幂等，
    /// 既有契约不变）。组内处理时长由租约心跳（1/3 租约周期续期）兜底，不受批宽影响。
    /// </para>
    /// </summary>
    public int CheckpointBatchSize
    {
        get => _checkpointBatchSize;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _checkpointBatchSize = value;
        }
    }

    /// <summary>投影租约时长（R12 C-31：供 Rebuilder 校验冲刷间隔上界）。</summary>
    internal TimeSpan ProcessingTimeout => _processingTimeout;

    public ProjectionProcessor(
        IProjectionHandler<TMessage> handler,
        IProjectionCheckpointStore checkpointStore,
        TimeProvider? timeProvider = null,
        TimeSpan processingTimeout = default,
        IPalLogger<ProjectionProcessor<TMessage>>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(checkpointStore);
        // ITM-166 修复：checkpoint 租约时长（processingTimeout）负值集中校验——负值使
        // LeaseUntil = startedAt + timeout < startedAt（租约即刻过期，僵尸抢占语义失效）。
        // Projection 无独立 Options 类，构造函数是进程内配置入口（Options 层等价物）
        // （对齐 DapperProjectionCheckpointStore.TryStartAsync 同款非负约束）。
        // v27 P3 勘正：原注释"允许 TimeSpan.Zero：租约即刻过期"与实现矛盾——
        // default(TimeSpan) == Zero，下方 `processingTimeout == default ? 5min : ...`
        // 把显式 Zero 替换为 5 分钟默认，"即刻过期"语义当前不可达；如需支持须改用
        // nullable 参数（TimeSpan?，破坏性变更留 v4.0）。仅勘正注释，不改行为。
        if (processingTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(processingTimeout), "processingTimeout must not be negative.");

        _handler = handler;
        _checkpointStore = checkpointStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _processingTimeout = processingTimeout == default ? TimeSpan.FromMinutes(5) : processingTimeout;
        _logger = logger;
    }

    public async ValueTask<bool> ProcessAsync(
        TMessage message,
        ProjectionContext context,
        CancellationToken ct = default)
    {
        // v33 P3 补落 v31 承诺的入口 null 校验（仅 message 半边成立）：引用类型消息
        // 实例化可为 null，原实现直通 ProjectAsync，失败点远离入口。不校验 context——
        // ProjectionContext 是 readonly record struct（值类型不可能为 null，除非调用方
        // 传 Nullable<T>，而那在非 nullable 形参处过不了 NRT 警告，本项目 warnaserror
        // 编译不过），ThrowIfNull(context) 是死代码且触发 CA2264（v31 的"入口 null
        // 校验"承诺里 context 半边本就无法成立）。
        if (message is null)
            throw new ArgumentNullException(nameof(message));

        // v4 批 D（S5）：在线投影路径接入遥测——此前全文件零 PalActivitySource/PalMetrics，
        // 重建路径有而稳态路径无，与 features.md「贯穿全部处理器」的宣称不对称。
        // 刻意**不新建同名 span**（`StartProjectionRebuild` 的 activity 名是 "Projection Rebuild"，
        // 在线处理常在重建的 span 内运行，同名子 span 会让按名筛选的监听器拿到错的 span，
        // 实测 `RebuildAsync_EmitsProjectionRebuildActivity` 因此转红）。改为在**当前 span**
        // 上打事件与状态——零新增工厂、零计数联动。
        System.Diagnostics.Activity.Current?.AddEvent(new("projection.online-processed"));

        var checkpoint = await _checkpointStore.TryStartAsync(
            _handler.ProjectionName,
            context.SourceName,
            context.Position,
            _timeProvider.GetUtcNow(),
            _processingTimeout,
            ct).ConfigureAwait(false);

        if (checkpoint is null)
            return false;

        // R12 C-02：handler 执行期间心跳续租，避免慢 handler 超过 processingTimeout 后
        // 被另一 worker 重租并并发投影。
        var heartbeat = StartLeaseHeartbeat(checkpoint);
        try
        {
            await _handler.ProjectAsync(message, context, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            StopLeaseHeartbeat(heartbeat);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StopLeaseHeartbeat(heartbeat);
            // v4 批 D（S5）：失败计数 + 当前 span 状态（复用既有 ProjectionFailed 计数器）
            System.Diagnostics.Activity.Current?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.Message);
            PalMetrics.ProjectionFailed.Add(1);
            ex.Data[HandlerFailedDataKey] = true; // R13：重建器据此避免重复计数
            // ITM-092 修复：MarkFailedAsync 本身失败不得掩盖主异常——内层捕获挂 Data 后仍以主异常优先。
            try
            {
                // ITM-167 修复：ex.Message 截断再入库（FailureReason.Normalize，2000 上限）
                var failureReason = PalDDD.Core.FailureReason.Normalize(ex.Message);
                await _checkpointStore.MarkFailedAsync(checkpoint, failureReason, _timeProvider.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception markEx)
            {
                ex.Data["MarkFailedError"] = markEx.Message;
            }
            throw;
        }

        StopLeaseHeartbeat(heartbeat);

        // ITM-211 修复：handler 已成功——MarkCompletedAsync 失败不得进入 MarkFailedAsync
        // （那会把"已成功投影"降级为"可重试失败"→同一位置重放副作用）。
        // 镜像 ITM-191（IdempotencyProcessor）/ ITM-180（InboxProcessor）的管线孪生修复。
        try
        {
            await _checkpointStore.MarkCompletedAsync(checkpoint, _timeProvider.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception markEx)
        {
            // 副作用已发生，按 at-least-once 语义返回成功；区分性事件供运维介入。
            // v25 P3 行为族 B7：补日志通道——原仅 Activity.Current?.AddEvent，无 Trace
            // listener 时该信号完全静默；可选 logger 补 Warning（默认 null 不启用）。
            // ITM-653（v66 镜像 InboxProcessor）：移除原 `when (markEx is not
            // OperationCanceledException)` 过滤，对齐 ITM-092 口径——MarkCompletedAsync 以
            // CancellationToken.None 调用，其抛 OCE 属存储异常形态（而非请求级取消传播），
            // 原过滤让 OCE 逃逸给调用方，而投影 handler 实际已成功——调用方按取消处理
            // 触发重试重放路径；捕获后统一按 completed-pending-confirmation 处理（与上方
            // MarkFailedAsync 内层 catch 的不过滤口径对称）。
            System.Diagnostics.Activity.Current?.AddEvent(new(
                "projection.completed-pending-confirmation",
                tags: new System.Diagnostics.ActivityTagsCollection { ["error"] = markEx.Message }));
            _logger?.Warning(
                $"Projection '{_handler.ProjectionName}' handler succeeded but checkpoint completion could not be persisted (pending confirmation); error: {markEx.Message}");
        }
        // v4 批 D（S5）：在线投影成功计数（复用既有 ProjectionReplayed，与重建路径同口径）
        PalMetrics.ProjectionReplayed.Add(1);
        return true;
    }

    /// <summary>
    /// 批量处理一组事件（M2）：组首位置在处理器执行<b>之前</b>取得租约并作为续读锚点，
    /// 组末位置记录组完成；组内事件交给 handler。handler 实现
    /// <see cref="IProjectionBatchHandler{TMessage}"/> 时整组一次调用 <c>ProjectBatchAsync</c>
    ///（可批量写），否则逐条 <c>ProjectAsync</c>。
    /// </summary>
    /// <remarks>
    /// 2026-10-21 评审 F7：原实现在组末 TryStart 之后、处理失败时才补写组首 Failed——
    /// 组首写入失败时只剩组末 Failed，续读从组末之后开始，组内前 N-1 条永久跳过。
    /// 现改为「先锚点、后处理」：组首行（Processing/Failed）在任何事件处理前就存在，
    /// 因此处理器崩溃或组首标记失败时续读位置最小也为组首；代价是每组多一次
    /// TryStart + MarkCompleted（默认 100 条一组，约 2% 检查点调用增量）。
    /// <para>
    /// 返回 0 表示该组已被其他 worker 租用，调用方应停止本轮回放并在下次调用重试
    ///（不得跳过该组）。崩溃后最多重放一整组（<paramref name="batch"/>.Count 条）。
    /// </para>
    /// </remarks>
    public async ValueTask<int> ProcessBatchAsync(
        IReadOnlyList<(TMessage Message, ProjectionContext Context)> batch,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.Count == 0)
            return 0;
        foreach (var (message, _) in batch)
        {
            if (message is null)
                throw new ArgumentNullException(nameof(batch));
        }

        var first = batch[0];
        var last = batch[^1];
        var isSinglePosition = string.Equals(first.Context.Position, last.Context.Position, StringComparison.Ordinal);

        // F7 修复：组首锚点在组末租约与 handler 执行之前取得。顺序不可交换——
        // 先取组末会创建「推进续读位置」的行；若随后组首获取失败，组内前面的事件从未处理，
        // 续读却会从组末继续（原缺陷的窄窗口）。组首先取失败时没有任何行被创建，
        // 续读位置保持在上一个已完成组，安全。
        ProjectionCheckpoint? anchor = null;
        if (!isSinglePosition)
        {
            // T1-06：组首三态启动——已完成/被持有的区分交回处理器语义（旧 null 两态合并）。
            var start = await TryStartThreeStateAsync(
                first.Context.SourceName,
                first.Context.Position,
                _timeProvider.GetUtcNow(),
                ct).ConfigureAwait(false);

            if (start.Outcome != ProjectionStartOutcome.Started)
                return 0; // 组首已完成/被持有/不可区分：本组不处理，下一轮重试
            anchor = start.Checkpoint;
        }

        ProjectionStartResult endStart;
        try
        {
            endStart = await TryStartThreeStateAsync(
                last.Context.SourceName,
                last.Context.Position,
                _timeProvider.GetUtcNow(),
                ct).ConfigureAwait(false);
        }
        catch (Exception leaseEx) when (leaseEx is not OperationCanceledException)
        {
            // 尚未处理任何事件：锚点标 Failed 把续读固定在组首（不标则滞留 Processing，
            // 租约到期后同样从组首重试），再抛原始异常。
            if (anchor is not null)
            {
                await TryMarkFailedAsync(
                    anchor,
                    PalDDD.Core.FailureReason.Normalize(leaseEx.Message),
                    "MarkFirstError",
                    leaseEx).ConfigureAwait(false);
            }
            throw;
        }

        if (endStart.Outcome == ProjectionStartOutcome.HeldByOther)
        {
            // T1-06：组末被他人持有——**不**把锚点标 Failed（修前标 Failed 使下一轮从组首
            // 重试并再次撞上持有者，形成 Failed 翻转与重试风暴的活锁）。持有者的租约到期
            // 机制负责回收；本组直接放弃，锚点保留 Processing 由租约自然过期。
            System.Diagnostics.Activity.Current?.AddEvent(new("projection.batch-end-held-by-other"));
            return 0;
        }

        if (endStart.Outcome != ProjectionStartOutcome.Started)
        {
            // 已完成/不可区分：保留旧语义（锚点标 Failed 让下一轮从组首重试）。
            if (anchor is not null)
            {
                await TryMarkFailedAsync(
                    anchor,
                    "Projection batch end position is not startable; batch was not processed.",
                    "MarkFirstError",
                    primary: null).ConfigureAwait(false);
            }
            return 0;
        }

        var checkpoint = endStart.Checkpoint!;

        // R12 C-02：整组 handler 执行期间续租组首/组末租约；慢 handler 不再被重租并发投影。
        var heartbeat = StartLeaseHeartbeat(anchor, checkpoint);
        try
        {
            if (_handler is IProjectionBatchHandler<TMessage> batchHandler)
            {
                await batchHandler.ProjectBatchAsync(batch, ct).ConfigureAwait(false);
            }
            else
            {
                for (var i = 0; i < batch.Count; i++)
                    await _handler.ProjectAsync(batch[i].Message, batch[i].Context, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            StopLeaseHeartbeat(heartbeat);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StopLeaseHeartbeat(heartbeat);
            // R13：批处理 handler 失败由处理器计数（重建器见 HandlerFailedDataKey 不重复计）。
            PalMetrics.ProjectionFailed.Add(1);
            ex.Data[HandlerFailedDataKey] = true;
            var failureReason = PalDDD.Core.FailureReason.Normalize(ex.Message);
            // 组首锚点先标 Failed（它是续读位置的唯一保证），组末 Failed 仅作诊断。
            if (anchor is not null)
                await TryMarkFailedAsync(anchor, failureReason, "MarkFirstError", ex).ConfigureAwait(false);
            await TryMarkFailedAsync(checkpoint, failureReason, "MarkFailedError", ex).ConfigureAwait(false);
            throw;
        }

        StopLeaseHeartbeat(heartbeat);

        // 成功：组首与组末都标 Completed。组首完成写失败时保持 Processing → 续读回到组首
        // （重放整组，at-least-once）；组末完成写失败时最多重放最后一条。
        if (anchor is not null)
        {
            try
            {
                await _checkpointStore.MarkCompletedAsync(
                    anchor, _timeProvider.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception markEx)
            {
                System.Diagnostics.Activity.Current?.AddEvent(new(
                    "projection.anchor-completion-pending-confirmation",
                    tags: new System.Diagnostics.ActivityTagsCollection { ["error"] = markEx.Message }));
                _logger?.Warning(
                    $"Projection '{_handler.ProjectionName}' group anchor completion could not be persisted; the group may be replayed (at-least-once); error: {markEx.Message}");
            }
        }

        try
        {
            await _checkpointStore.MarkCompletedAsync(
                checkpoint, _timeProvider.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception markEx)
        {
            // 与逐事件路径同语义：handler 已成功，检查点未确认按 at-least-once 返回成功
            System.Diagnostics.Activity.Current?.AddEvent(new(
                "projection.completed-pending-confirmation",
                tags: new System.Diagnostics.ActivityTagsCollection { ["error"] = markEx.Message }));
            _logger?.Warning(
                $"Projection '{_handler.ProjectionName}' batch handler succeeded but checkpoint completion could not be persisted (pending confirmation); error: {markEx.Message}");
        }
        // R13：批量成功按实际条数计一次（重建器不再累加，批宽 1/2/1000 总量同口径）。
        PalMetrics.ProjectionReplayed.Add(batch.Count);
        return batch.Count;
    }

    /// <summary>失败标记 best-effort：标记失败不得替换主异常，挂 Data 或日志供诊断。</summary>
    private async ValueTask TryMarkFailedAsync(
        ProjectionCheckpoint checkpoint,
        string failureReason,
        string dataKey,
        Exception? primary)
    {
        try
        {
            await _checkpointStore.MarkFailedAsync(
                checkpoint, failureReason, _timeProvider.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception markEx)
        {
            if (primary is not null)
                primary.Data[dataKey] = markEx.Message;
            else
                _logger?.Warning(
                    $"Projection '{_handler.ProjectionName}' checkpoint failure mark could not be persisted; error: {markEx.Message}");
        }
    }

    /// <summary>
    /// T1-06：三态启动——store 实现 <see cref="IProjectionStartStateStore"/> 时返回区分的三态，
    /// 否则回落 <see cref="IProjectionCheckpointStore.TryStartAsync"/> 的 null 语义
    /// （null → NotReady，处理器按旧路径处理，行为不变）。
    /// </summary>
    private async ValueTask<ProjectionStartResult> TryStartThreeStateAsync(
        string sourceName,
        string position,
        DateTimeOffset startedAt,
        CancellationToken ct)
    {
        if (_checkpointStore is IProjectionStartStateStore threeState)
        {
            return await threeState.TryStartWithOutcomeAsync(
                _handler.ProjectionName, sourceName, position, startedAt, _processingTimeout, ct).ConfigureAwait(false);
        }

        var checkpoint = await _checkpointStore.TryStartAsync(
            _handler.ProjectionName, sourceName, position, startedAt, _processingTimeout, ct).ConfigureAwait(false);
        return checkpoint is null
            ? new ProjectionStartResult(ProjectionStartOutcome.NotReady, null)
            : new ProjectionStartResult(ProjectionStartOutcome.Started, checkpoint);
    }

    /// <summary>
    /// R12 C-02：handler 期间的租约心跳（store 未实现续期能力时返回 null）。
    /// </summary>
    /// <remarks>
    /// 2026-11-26 性能轮：改为向进程级 <see cref="ProjectionLeaseRenewalScheduler"/> 注册。
    /// 修前每事件建 CTS + PeriodicTimer + LINQ 去重（实测 50.8 µs/条、13.9 KB/条），
    /// 修后逐事件只付一次注册/注销。续期节奏与失败语义不变（见调度器类头）。
    /// </remarks>
    private IDisposable? StartLeaseHeartbeat(ProjectionCheckpoint checkpoint)
        => StartLeaseHeartbeatCore(checkpoint, second: null);

    /// <summary>批路径形态：组首锚点（可空）+ 组末检查点。</summary>
    private IDisposable? StartLeaseHeartbeat(ProjectionCheckpoint? anchor, ProjectionCheckpoint checkpoint)
        => StartLeaseHeartbeatCore(anchor, checkpoint);

    private IDisposable? StartLeaseHeartbeatCore(ProjectionCheckpoint? first, ProjectionCheckpoint? second)
    {
        if (_checkpointStore is not IProjectionLeaseRenewalStore renewal)
            return null;

        // 去重前提：批路径的组首/组末可能是同一位置（单元素批），此时只登记一条。
        ProjectionCheckpoint[] checkpoints;
        if (first is null)
        {
            if (second is null)
                return null;
            checkpoints = [second];
        }
        else if (second is null
            || (string.Equals(first.ProjectionName, second.ProjectionName, StringComparison.Ordinal)
                && string.Equals(first.SourceName, second.SourceName, StringComparison.Ordinal)
                && string.Equals(first.Position, second.Position, StringComparison.Ordinal)))
        {
            checkpoints = [first];
        }
        else
        {
            checkpoints = [first, second];
        }

        return ProjectionLeaseRenewalScheduler.Register(
            renewal,
            checkpoints,
            _processingTimeout,
            _handler.ProjectionName,
            _logger is null ? null : m => _logger.Warning(m),
            _timeProvider);
    }

    private static void StopLeaseHeartbeat(IDisposable? heartbeat) => heartbeat?.Dispose();
}
