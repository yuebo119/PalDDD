using PalDDD.Messaging;
using PalDDD.Serialization;
using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.Messaging.Tests;

/// <summary>
/// 批次 A（2026-11-04）消费确认契约的单元锁定。<br/>
/// 覆盖点：无操作确认器不抛（旧重载零变化的前提）、不覆写新重载的 broker 仍为 at-most-once、
/// 批次级确认器的聚合/单次结算/逆序拒绝语义、批量泵的兜底（成功确认 / 异常弃置）。
/// </summary>
public sealed class MessageAckTests
{
    // ── NoOpMessageAck ──

    [Test]
    public async Task NoOpMessageAck_Acknowledge_CompletesSuccessfullyWithoutAsyncState()
    {
        var pending = NoOpMessageAck.Instance.AcknowledgeAsync();

        // 同步成功完成 = 无异步状态机、无捕获上下文：旧重载路径不因确认器多一次调度。
        await Assert.That(pending.IsCompletedSuccessfully).IsTrue();
        await pending;
    }

    [Test]
    public async Task NoOpMessageAck_Reject_CompletesSuccessfullyForBothModes()
    {
        var requeue = NoOpMessageAck.Instance.RejectAsync(requeue: true);
        var discard = NoOpMessageAck.Instance.RejectAsync(requeue: false);

        await Assert.That(requeue.IsCompletedSuccessfully).IsTrue();
        await Assert.That(discard.IsCompletedSuccessfully).IsTrue();
        await requeue;
        await discard;
    }

    /// <summary>
    /// 已取消的 token 下也必须「成功完成」：旧重载路径（二参/三参）经 DIM 转发到确认重载时
    /// 拿到 NoOpMessageAck，若它抛 OCE，handler 成功返回后反而凭空多出一条取消异常。
    /// </summary>
    [Test]
    public async Task NoOpMessageAck_WithCanceledToken_StillCompletesSuccessfully()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var acknowledge = NoOpMessageAck.Instance.AcknowledgeAsync(cts.Token);
        var requeue = NoOpMessageAck.Instance.RejectAsync(requeue: true, cts.Token);
        var discard = NoOpMessageAck.Instance.RejectAsync(requeue: false, cts.Token);

        await Assert.That(acknowledge.IsCompletedSuccessfully).IsTrue();
        await Assert.That(requeue.IsCompletedSuccessfully).IsTrue();
        await Assert.That(discard.IsCompletedSuccessfully).IsTrue();
    }

    [Test]
    public async Task NoOpMessageAck_Instance_IsSharedSingleton()
    {
        var first = NoOpMessageAck.Instance;
        var second = NoOpMessageAck.Instance;

        await Assert.That(ReferenceEquals(first, second)).IsTrue();
    }

    // ── 默认接口实现（不覆写新重载的 broker 仍是 at-most-once）──

    [Test]
    public async Task AckOverload_DefaultImplementation_ForwardsNoOpAckToHandler(CancellationToken cancellationToken)
    {
        // LegacyOnlyBroker 只实现二参重载——四参（含确认器）重载走 DIM。
        var broker = new LegacyOnlyBroker<string>();
        IMessageBroker iface = broker;
        IMessageAck? observed = null;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var subscription = await iface.SubscribeAsync<string>(
            (message, context, ack, token) =>
            {
                _ = message;
                _ = context;
                _ = token;
                observed = ack;
                received.TrySetResult();
                return ValueTask.CompletedTask;
            },
            cancellationToken);

        await broker.PublishIncomingAsync("payload", cancellationToken);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

        await Assert.That(ReferenceEquals(observed, NoOpMessageAck.Instance)).IsTrue();
    }

    // ── MessageBatchAck（internal，IVT）──

    [Test]
    public async Task BatchAck_Acknowledge_DelegatesToEveryDelivery()
    {
        var log = new List<string>();
        var batchAck = new MessageBatchAck([new RecordingAck(0, log), new RecordingAck(1, log), new RecordingAck(2, log)]);

        await batchAck.AcknowledgeAsync();

        await Assert.That(string.Join(",", log)).IsEqualTo("ack-0,ack-1,ack-2");
        await Assert.That(batchAck.IsSettled).IsTrue();
    }

    /// <summary>
    /// 逆序委派是刻意锁定的实现取舍：Kafka 的 <c>Seek</c> 最后一次生效，按批内顺序逐条
    /// reject 会让重投从最后一条开始；逆序后最后一次 seek 落回批内最早一条，整批重放。
    /// </summary>
    [Test]
    public async Task BatchAck_Reject_DelegatesInReverseOrder()
    {
        var log = new List<string>();
        var batchAck = new MessageBatchAck([new RecordingAck(0, log), new RecordingAck(1, log), new RecordingAck(2, log)]);

        await batchAck.RejectAsync(requeue: true);

        await Assert.That(string.Join(",", log)).IsEqualTo("reject-2-True,reject-1-True,reject-0-True");
    }

    [Test]
    public async Task BatchAck_SecondSettlement_IsIgnored()
    {
        var log = new List<string>();
        var batchAck = new MessageBatchAck([new RecordingAck(0, log)]);

        await batchAck.AcknowledgeAsync();
        await batchAck.RejectAsync(requeue: false);

        await Assert.That(string.Join(",", log)).IsEqualTo("ack-0");
    }

    [Test]
    public async Task BatchAck_Empty_IsNoOpAndStaysUnsettled()
    {
        await MessageBatchAck.Empty.AcknowledgeAsync();
        await MessageBatchAck.Empty.RejectAsync(requeue: true);

        await Assert.That(MessageBatchAck.Empty.IsSettled).IsFalse();
    }

    [Test]
    public async Task BatchAck_Acknowledge_ContinuesAfterSingleFailure()
    {
        // T2-08（2026-12-13）：单条结算失败不阻断剩余成员——修前首条失败即早返回，
        // 批内后续 delivery 既不确认也不拒绝（Kafka 靠重启重投、Rabbit 靠 broker
        // 重投兜底，但已成功项也被拖入重投窗口）。首个异常在全部尝试后重抛。
        var log = new List<string>();
        var batchAck = new MessageBatchAck(
            [new RecordingAck(0, log), new ThrowingAck(failOnAck: true), new RecordingAck(2, log)]);

        await Assert.That(async () => await batchAck.AcknowledgeAsync())
            .Throws<InvalidOperationException>();

        await Assert.That(string.Join(",", log)).IsEqualTo("ack-0,ack-2");
        await Assert.That(batchAck.IsSettled).IsTrue();
    }

    [Test]
    public async Task BatchAck_Reject_ContinuesAfterSingleFailure()
    {
        var log = new List<string>();
        var batchAck = new MessageBatchAck(
            [new RecordingAck(0, log), new ThrowingAck(failOnAck: false), new RecordingAck(2, log)]);

        await Assert.That(async () => await batchAck.RejectAsync(requeue: true))
            .Throws<InvalidOperationException>();

        await Assert.That(string.Join(",", log)).IsEqualTo("reject-2-True,reject-0-True");
    }

    // ── 批量泵：确认器装配与兜底 ──

    [Test]
    public async Task SubscribeBatchAsync_WithAckHandler_DefaultSettlementAcknowledgesEveryDelivery(CancellationToken cancellationToken)
    {
        var broker = new AckProbeBroker<string>();
        IMessageBroker iface = broker;
        var log = new List<string>();
        var handedAck = new TaskCompletionSource<IMessageAck>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var subscription = await iface.SubscribeBatchAsync<string>(
            (batch, ack, token) =>
            {
                _ = batch;
                _ = token;
                handedAck.TrySetResult(ack);
                return ValueTask.CompletedTask; // 不显式结算 → 兜底整批确认
            },
            maxBatchSize: 3,
            maxDelay: TimeSpan.FromMilliseconds(10),
            cancellationToken);

        for (var i = 0; i < 3; i++)
            await broker.PushAsync($"m{i}", new RecordingAck(i, log), cancellationToken);

        var ack = await handedAck.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        await WaitUntilAsync(() => log.Count == 3, "兜底确认未在时限内落地");

        await Assert.That(ReferenceEquals(ack, NoOpMessageAck.Instance)).IsFalse();
        await Assert.That(string.Join(",", log)).IsEqualTo("ack-0,ack-1,ack-2");
    }

    [Test]
    public async Task SubscribeBatchAsync_HandlerRejectsWithRequeue_RejectsEveryDeliveryInReverseOrder(CancellationToken cancellationToken)
    {
        var broker = new AckProbeBroker<string>();
        IMessageBroker iface = broker;
        var log = new List<string>();
        var handlerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var subscription = await iface.SubscribeBatchAsync<string>(
            async (batch, ack, token) =>
            {
                _ = batch;
                await ack.RejectAsync(requeue: true, token);
                handlerDone.TrySetResult();
            },
            maxBatchSize: 3,
            maxDelay: TimeSpan.FromMilliseconds(10),
            cancellationToken);

        for (var i = 0; i < 3; i++)
            await broker.PushAsync($"m{i}", new RecordingAck(i, log), cancellationToken);

        await handlerDone.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        await WaitUntilAsync(() => log.Count == 3, "显式拒绝未在时限内落地");

        await Assert.That(string.Join(",", log)).IsEqualTo("reject-2-True,reject-1-True,reject-0-True");
    }

    [Test]
    public async Task SubscribeBatchAsync_HandlerThrows_DiscardsWholeBatchWithoutRequeue(CancellationToken cancellationToken)
    {
        var broker = new AckProbeBroker<string>();
        IMessageBroker iface = broker;
        var log = new List<string>();
        var handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // 经 MessageBrokerBase 覆写才拿到 OnBatchHandlerFailed 的错误回调；此处走 IMessageBroker
        // DIM（静态无操作回调），因此只断言「整批弃置」这一可观测结果。
        await using var subscription = await iface.SubscribeBatchAsync<string>(
            (batch, ack, token) =>
            {
                _ = batch;
                _ = ack;
                _ = token;
                handlerEntered.TrySetResult();
                throw new InvalidOperationException("batch handler failure (test)");
            },
            maxBatchSize: 2,
            maxDelay: TimeSpan.FromMilliseconds(10),
            cancellationToken);

        for (var i = 0; i < 2; i++)
            await broker.PushAsync($"m{i}", new RecordingAck(i, log), cancellationToken);

        await handlerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        await WaitUntilAsync(() => log.Count == 2, "异常后的弃置结算未在时限内落地");

        await Assert.That(string.Join(",", log)).IsEqualTo("reject-1-False,reject-0-False");
    }

    [Test]
    public async Task SubscribeBatchAsync_LegacyOverload_SettlesNothing(CancellationToken cancellationToken)
    {
        // 旧重载路径不收集确认器：兜底动作落在空批次确认器上，因此 broker 侧零结算调用。
        var broker = new AckProbeBroker<string>();
        IMessageBroker iface = broker;
        var log = new List<string>();
        var handlerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var subscription = await iface.SubscribeBatchAsync<string>(
            (batch, token) =>
            {
                _ = batch;
                _ = token;
                handlerDone.TrySetResult();
                return ValueTask.CompletedTask;
            },
            maxBatchSize: 2,
            maxDelay: TimeSpan.FromMilliseconds(10),
            cancellationToken);

        for (var i = 0; i < 2; i++)
            await broker.PushAsync($"m{i}", new RecordingAck(i, log), cancellationToken);

        await handlerDone.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        // 稳定窗口：确认该批的兜底已执行完（无结算动作可观测，只能等泵一轮）。
        await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);

        await Assert.That(log.Count).IsEqualTo(0);
    }

    // ── v4 批 A（B2）：结算移交标记 + 泵关停兜底 ──

    /// <summary>
    /// 标记时序锁定：broker 的 handler（泵的 EnqueueAsync）返回时标记必须已置位。
    /// 若标记挪到 WriteAsync 之后或 reader 侧，broker 的兜底 ACK 判定会漏标 → pre-ACK。
    /// </summary>
    [Test]
    public async Task SubscribeBatchAsync_AckPath_MarksDeferredBeforeBrokerHandlerReturns(CancellationToken cancellationToken)
    {
        var broker = new AckProbeBroker<string>();
        IMessageBroker iface = broker;
        var log = new List<string>();
        var first = new RecordingAck(0, log);
        var second = new RecordingAck(1, log);

        await using var subscription = await iface.SubscribeBatchAsync<string>(
            (batch, ack, token) =>
            {
                _ = batch;
                _ = token;
                _ = ack;
                return ValueTask.CompletedTask;
            },
            maxBatchSize: 2,
            maxDelay: TimeSpan.FromMilliseconds(10),
            cancellationToken);

        await broker.PushAsync("m0", first, cancellationToken);

        // PushAsync 内部 await 了泵的四参 handler；返回即表示 EnqueueAsync 已完成，
        // 此时标记必须已置位（v4 §2.1 顺序硬约束）
        await Assert.That(DeferredAckRegistry.IsDeferred(first)).IsTrue();
        // 未进入泵的确认器不受影响（负向对照）
        await Assert.That(DeferredAckRegistry.IsDeferred(second)).IsFalse();
    }

    /// <summary>
    /// 泵关停兜底：handler 因取消抛 OCE 时，当前批必须补 Reject(requeue:false)，
    /// 否则已入通道的 delivery 恒 unacked（占用 prefetch 名额）。
    /// </summary>
    [Test]
    public async Task SubscribeBatchAsync_ShutdownDuringHandler_RejectsCurrentBatch(CancellationToken cancellationToken)
    {
        var broker = new AckProbeBroker<string>();
        IMessageBroker iface = broker;
        var log = new List<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();

        var subscription = await iface.SubscribeBatchAsync<string>(
            async (batch, ack, token) =>
            {
                _ = batch;
                _ = ack;
                entered.TrySetResult();
                // 等到订阅关停：pump 的 ct 取消 → OCE 从 handler 逃逸 → 关停兜底分支
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            },
            maxBatchSize: 2,
            maxDelay: TimeSpan.FromMilliseconds(10),
            cts.Token);

        await broker.PushAsync("m0", new RecordingAck(0, log), cancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

        await cts.CancelAsync();
        await subscription.DisposeAsync();

        await Assert.That(string.Join(",", log)).IsEqualTo("reject-0-False");
    }

    /// <summary>
    /// 泵关停收口：pendingRead 在关停时已完成并读到一条 item，但它从未进入任何批次——
    /// 其 ack 已 MarkDeferred（broker 成功兜底已跳过），必须由泵补弃置，否则恒 unacked。
    /// 构造：时间界先到 → 泵挂起 pendingRead 并进入 handler（阻塞）→ 第二条到达使
    /// pendingRead 完成 → 取消 → handler 抛 OCE 走内层 Reject → 外层 finally 收 pendingRead。
    /// </summary>
    [Test]
    public async Task SubscribeBatchAsync_ShutdownWithCompletedPendingRead_RejectsLeftoverDelivery(
        CancellationToken cancellationToken)
    {
        var broker = new AckProbeBroker<string>();
        IMessageBroker iface = broker;
        var log = new List<string>();
        var handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();

        var subscription = await iface.SubscribeBatchAsync<string>(
            async (batch, ack, token) =>
            {
                _ = batch;
                _ = ack;
                handlerEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            },
            maxBatchSize: 64,
            maxDelay: TimeSpan.FromMilliseconds(10),
            cts.Token);

        // 第一条：时间界先到 → 泵 break 出内层 while，pendingRead 保留，进入 handler 阻塞
        await broker.PushAsync("m0", new RecordingAck(0, log), cancellationToken);
        await handlerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

        // 第二条：泵此刻在 handler 里，不读通道；这条由保留的 pendingRead 承接并完成
        await broker.PushAsync("m1", new RecordingAck(1, log), cancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);

        await cts.CancelAsync();
        await subscription.DisposeAsync();

        // 两条都必须被弃置：m0 走内层 catch(OCE) 的整批 Reject，m1 走外层 finally 的收口
        var settled = log.OrderBy(static s => s, StringComparer.Ordinal).ToArray();
        await Assert.That(string.Join(",", settled)).IsEqualTo("reject-0-False,reject-1-False");
    }

    /// <summary>
    /// R19（2026-12-15 评审）：组批等待中关停——已从通道取出的当前批与通道余项都必须由泵
    /// 统一结算（requeue:false），不得静默丢失（修前宽度 8 单条输入处理 0/确认 0/拒绝 0）。
    /// </summary>
    [Test]
    public async Task SubscribeBatchAsync_ShutdownWhileWindowWaiting_RejectsTakenAndBufferedItems(
        CancellationToken cancellationToken)
    {
        foreach (var delayMs in new[] { 0, 150 })
        {
            var broker = new AckProbeBroker<string>();
            IMessageBroker iface = broker;
            var log = new List<string>();
            var handlerCalls = 0;
            using var cts = new CancellationTokenSource();
            var subscription = await iface.SubscribeBatchAsync<string>(
                (batch, ack, token) =>
                {
                    _ = batch;
                    _ = ack;
                    _ = token;
                    Interlocked.Increment(ref handlerCalls);
                    return ValueTask.CompletedTask;
                },
                maxBatchSize: 8,
                maxDelay: TimeSpan.FromMinutes(1),
                cts.Token);

            await broker.PushAsync("m0", new RecordingAck(0, log), cancellationToken);
            if (delayMs > 0)
                await Task.Delay(delayMs, cancellationToken);
            await cts.CancelAsync();
            await subscription.DisposeAsync();

            await Assert.That(handlerCalls).IsEqualTo(0);
            await Assert.That(string.Join(",", log)).IsEqualTo("reject-0-False")
                .Because($"delay={delayMs}ms：无论条目仍在通道还是在组批窗口中，关停都必须结算一次");
        }
    }

    /// <summary>
    /// 聚合路由的零副作用回退（2026-11-23 性能轮）：聚合器返回 false 时必须走逐条路径
    /// 且未结算任何成员（IBatchAckAggregator 契约：false = 零副作用）。
    /// </summary>
    [Test]
    public async Task BatchAck_AggregatorDeclines_FallsBackToPerItemSettlement()
    {
        var log = new List<string>();
        var batchAck = new MessageBatchAck(
        [
            new AggregatingAck(aggregate: false, log, tag: 0),
            new AggregatingAck(aggregate: false, log, tag: 1),
            new AggregatingAck(aggregate: false, log, tag: 2),
        ]);

        await batchAck.AcknowledgeAsync();

        // 首成员拒绝（零副作用）→ 逐条 ack-0,ack-1,ack-2；后续成员的聚合器不再被探测。
        await Assert.That(string.Join(",", log)).IsEqualTo("declined,ack-0,ack-1,ack-2");
        await Assert.That(batchAck.IsSettled).IsTrue();
    }

    /// <summary>
    /// 聚合成功路径：单次聚合调用结算整批（成员不再逐条 ack）。
    /// </summary>
    [Test]
    public async Task BatchAck_AggregatorAccepts_SettlesWholeBatchInOneCall()
    {
        var log = new List<string>();
        var batchAck = new MessageBatchAck(
        [
            new AggregatingAck(aggregate: true, log, tag: 0),
            new AggregatingAck(aggregate: false, log, tag: 1),
            new AggregatingAck(aggregate: false, log, tag: 2),
        ]);

        await batchAck.AcknowledgeAsync();

        // 首成员聚合器接管整批（聚合看到 3 个成员），其余成员的 per-item 方法零调用。
        await Assert.That(string.Join(",", log)).IsEqualTo("aggregated-ack:3:0+1+2");
        await Assert.That(batchAck.IsSettled).IsTrue();
    }

    /// <summary>非聚合首成员（Kafka/NoOp 形态）不探测聚合器，行为零变化（负向对照）。</summary>
    [Test]
    public async Task BatchAck_PlainMembers_SkipAggregationEntirely()
    {
        var log = new List<string>();
        var batchAck = new MessageBatchAck([new RecordingAck(0, log), new RecordingAck(1, log)]);

        await batchAck.AcknowledgeAsync();

        await Assert.That(string.Join(",", log)).IsEqualTo("ack-0,ack-1");
    }

    /// <summary>
    /// 聚合拒绝路径的拒绝侧：TryRejectBatchAsync 返回 false 时走逆序逐条。
    /// </summary>
    [Test]
    public async Task BatchAck_AggregatorDeclinesReject_FallsBackToReversePerItem()
    {
        var log = new List<string>();
        var batchAck = new MessageBatchAck(
        [
            new AggregatingAck(aggregate: false, log, tag: 0),
            new AggregatingAck(aggregate: false, log, tag: 1),
            new AggregatingAck(aggregate: false, log, tag: 2),
        ]);

        await batchAck.RejectAsync(requeue: true);

        await Assert.That(string.Join(",", log)).IsEqualTo("declined,reject-2-True,reject-1-True,reject-0-True");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            await Task.Delay(10);
        }

        throw new TimeoutException(message);
    }

    /// <summary>
    /// T0-06（2026-12-12 审计）：聚合器抛非 OCE 异常时必须回退逐条结算（ack 侧）。
    /// 修前异常在 _settled 已置位后逃逸，批量泵的兜底结算因 IsSettled 变 no-op——
    /// 整批既不结算也不重投。
    /// </summary>
    [Test]
    public async Task BatchAck_AggregatorThrows_FallsBackToPerItemSettlement()
    {
        var log = new List<string>();
        var batchAck = new MessageBatchAck(
        [
            new ThrowingAggregatorAck(log),
            new RecordingAck(1, log),
        ]);

        await batchAck.AcknowledgeAsync();

        await Assert.That(string.Join(",", log)).IsEqualTo("ack-0,ack-1")
            .Because("聚合器异常必须回退逐条（修前异常逃逸，整批不结算）");
        await Assert.That(batchAck.IsSettled).IsTrue();
    }

    /// <summary>T0-06：聚合器异常在拒绝侧同样回退逐条（requeue 语义不变）。</summary>
    [Test]
    public async Task BatchAck_AggregatorThrowsOnReject_FallsBackToPerItemReject()
    {
        var log = new List<string>();
        var batchAck = new MessageBatchAck(
        [
            new ThrowingAggregatorAck(log),
            new RecordingAck(1, log),
        ]);

        await batchAck.RejectAsync(requeue: true);

        await Assert.That(string.Join(",", log)).IsEqualTo("reject-1-True,reject-0-True")
            .Because("聚合器异常必须回退逆序逐条拒绝（Kafka Seek 语义：最后一次生效；修前异常逃逸，整批不结算）");
        await Assert.That(batchAck.IsSettled).IsTrue();
    }

    /// <summary>
    /// T0-06：MessageBrokerBase 默认 OnBatchHandlerFailed 必须留下可观测信号。
    /// 修前默认空实现——未覆写的自定义 broker 批量失败完全静默（at-most-once 弃置无信号）。
    /// 行为探针需构造 broker 子类并接 TraceListener；与既有健康位测试同取舍用源码级不变式。
    /// </summary>
    [Test]
    public async Task MessageBrokerBase_DefaultBatchFailureCallback_EmitsTraceWarning()
    {
        var path = Path.Combine(
            FindRepoRoot(), "src", "PalDDD.Messaging", "MessageBrokerBase.cs");
        var text = await File.ReadAllTextAsync(path);

        var methodStart = text.IndexOf(
            "protected virtual void OnBatchHandlerFailed(Exception ex)", StringComparison.Ordinal);
        await Assert.That(methodStart).IsGreaterThan(-1).Because("未定位默认 OnBatchHandlerFailed");
        var methodEnd = text.IndexOf('}', methodStart);
        var body = text[methodStart..methodEnd];

        await Assert.That(body).Contains("Trace.TraceWarning")
            .Because("默认回调必须写 Trace 警告（修前空实现：自定义 broker 批量失败静默）");
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "PalDDD.slnx")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("未定位仓库根（PalDDD.slnx）");
    }

    /// <summary>记录结算动作的确认器（id 用于锁定批内顺序）。</summary>
    private sealed class RecordingAck(int id, List<string> log) : IMessageAck
    {
        public ValueTask AcknowledgeAsync(CancellationToken ct = default)
        {
            lock (log)
                log.Add($"ack-{id}");
            return ValueTask.CompletedTask;
        }

        public ValueTask RejectAsync(bool requeue, CancellationToken ct = default)
        {
            lock (log)
                log.Add($"reject-{id}-{requeue}");
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>T2-08：指定动作抛异常的确认器（验证批量结算不早返回）。</summary>
    private sealed class ThrowingAck(bool failOnAck) : IMessageAck
    {
        public ValueTask AcknowledgeAsync(CancellationToken ct = default)
            => failOnAck
                ? throw new InvalidOperationException("simulated ack failure")
                : ValueTask.CompletedTask;

        public ValueTask RejectAsync(bool requeue, CancellationToken ct = default)
            => failOnAck
                ? ValueTask.CompletedTask
                : throw new InvalidOperationException("simulated reject failure");
    }

    /// <summary>
    /// 聚合器形态的记录确认器（2026-11-23 性能轮）：实现 IBatchAckAggregator，
    /// aggregate=true 时记录一次聚合动作（含看到的全批成员 tag）；false 时记录拒绝并
    /// 返回 false（零副作用），per-item 方法记录逐条结算。
    /// </summary>
    private sealed class AggregatingAck(
        bool aggregate,
        List<string> log,
        int tag) : IMessageAck, IBatchAckAggregator
    {
        internal int Tag => tag;
        public ValueTask AcknowledgeAsync(CancellationToken ct = default)
        {
            lock (log)
                log.Add($"ack-{tag}");
            return ValueTask.CompletedTask;
        }

        public ValueTask RejectAsync(bool requeue, CancellationToken ct = default)
        {
            lock (log)
                log.Add($"reject-{tag}-{requeue}");
            return ValueTask.CompletedTask;
        }

        public ValueTask<bool> TryAcknowledgeBatchAsync(IMessageAck[] batch, CancellationToken ct)
        {
            if (!aggregate)
            {
                lock (log)
                    log.Add("declined");
                return ValueTask.FromResult(false);
            }

            lock (log)
                log.Add($"aggregated-ack:{batch.Length}:{string.Join("+", batch.Select(static a => ((AggregatingAck)a).Tag))}");
            return ValueTask.FromResult(true);
        }

        public ValueTask<bool> TryRejectBatchAsync(IMessageAck[] batch, bool requeue, CancellationToken ct)
        {
            if (!aggregate)
            {
                lock (log)
                    log.Add("declined");
                return ValueTask.FromResult(false);
            }

            lock (log)
                log.Add($"aggregated-reject:{string.Join("+", batch.Select(static a => ((AggregatingAck)a).Tag))}");
            return ValueTask.FromResult(true);
        }
    }

    /// <summary>T0-06：聚合器抛异常的确认器（首成员形态，触发回退路径）。</summary>
    private sealed class ThrowingAggregatorAck(List<string> log) : IMessageAck, IBatchAckAggregator
    {
        public ValueTask AcknowledgeAsync(CancellationToken ct = default)
        {
            lock (log)
                log.Add("ack-0");
            return ValueTask.CompletedTask;
        }

        public ValueTask RejectAsync(bool requeue, CancellationToken ct = default)
        {
            lock (log)
                log.Add($"reject-0-{requeue}");
            return ValueTask.CompletedTask;
        }

        public ValueTask<bool> TryAcknowledgeBatchAsync(IMessageAck[] batch, CancellationToken ct)
            => ValueTask.FromException<bool>(new InvalidOperationException("aggregator boom"));

        public ValueTask<bool> TryRejectBatchAsync(IMessageAck[] batch, bool requeue, CancellationToken ct)
            => ValueTask.FromException<bool>(new InvalidOperationException("aggregator boom"));
    }

    /// <summary>只实现二参重载的 broker——用于证明四参重载的 DIM 兜底传 NoOpMessageAck。</summary>
    private sealed class LegacyOnlyBroker<TMessage> : IMessageBroker
    {
        private Func<TMessage, CancellationToken, ValueTask>? _handler;

        public ValueTask<IAsyncDisposable> SubscribeAsync<T>(
            Func<T, CancellationToken, ValueTask> handler,
            CancellationToken ct = default)
        {
            if (typeof(T) != typeof(TMessage))
                throw new InvalidOperationException($"LegacyOnlyBroker<{typeof(TMessage).Name}> cannot subscribe {typeof(T).Name}.");
            _handler = (Func<TMessage, CancellationToken, ValueTask>)(object)handler;
            return new ValueTask<IAsyncDisposable>(NoopDisposable.Instance);
        }

        public async ValueTask PublishIncomingAsync(TMessage message, CancellationToken ct)
        {
            var handler = _handler ?? throw new InvalidOperationException("No subscription registered.");
            await handler(message, ct).ConfigureAwait(false);
        }

        public ValueTask PublishAsync<T>(T message, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public ValueTask PublishAsync(
            object message,
            MessageDescriptor descriptor,
            PalUlid messageId,
            CancellationToken ct = default)
            => ValueTask.CompletedTask;
    }

    /// <summary>同时支持两条订阅通路的探针 broker：四参（确认）与二参（旧重载）。</summary>
    private sealed class AckProbeBroker<TMessage> : IMessageBroker
    {
        private Func<TMessage, MessageConsumeContext?, IMessageAck, CancellationToken, ValueTask>? _ackHandler;
        private Func<TMessage, MessageConsumeContext?, CancellationToken, ValueTask>? _contextHandler;

        public ValueTask<IAsyncDisposable> SubscribeAsync<T>(
            Func<T, MessageConsumeContext?, IMessageAck, CancellationToken, ValueTask> handler,
            CancellationToken ct = default)
        {
            if (typeof(T) != typeof(TMessage))
                throw new InvalidOperationException($"AckProbeBroker<{typeof(TMessage).Name}> cannot subscribe {typeof(T).Name}.");
            _ackHandler = (Func<TMessage, MessageConsumeContext?, IMessageAck, CancellationToken, ValueTask>)(object)handler;
            return new ValueTask<IAsyncDisposable>(NoopDisposable.Instance);
        }

        public ValueTask<IAsyncDisposable> SubscribeAsync<T>(
            Func<T, MessageConsumeContext?, CancellationToken, ValueTask> handler,
            CancellationToken ct = default)
        {
            if (typeof(T) != typeof(TMessage))
                throw new InvalidOperationException($"AckProbeBroker<{typeof(TMessage).Name}> cannot subscribe {typeof(T).Name}.");
            _contextHandler = (Func<TMessage, MessageConsumeContext?, CancellationToken, ValueTask>)(object)handler;
            return new ValueTask<IAsyncDisposable>(NoopDisposable.Instance);
        }

        public ValueTask<IAsyncDisposable> SubscribeAsync<T>(
            Func<T, CancellationToken, ValueTask> handler,
            CancellationToken ct = default)
            => SubscribeAsync<T>((message, _, token) => handler(message, token), ct);

        public async ValueTask PushAsync(TMessage message, IMessageAck ack, CancellationToken ct)
        {
            var context = MessageConsumeContext.FromHeaders(null, null, $"id-{Guid.NewGuid():N}");
            if (_ackHandler is { } ackHandler)
            {
                await ackHandler(message, context, ack, ct).ConfigureAwait(false);
                return;
            }

            if (_contextHandler is { } contextHandler)
            {
                // 旧重载路径：broker 交付的确认器被丢弃（这正是被测行为）。
                _ = ack;
                await contextHandler(message, context, ct).ConfigureAwait(false);
                return;
            }

            throw new InvalidOperationException("No subscription registered.");
        }

        public ValueTask PublishAsync<T>(T message, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public ValueTask PublishAsync(
            object message,
            MessageDescriptor descriptor,
            PalUlid messageId,
            CancellationToken ct = default)
            => ValueTask.CompletedTask;
    }

    private sealed class NoopDisposable : IAsyncDisposable
    {
        public static readonly NoopDisposable Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
