// ─────────────────────────────────────────────────────────────
// 📦 MessageBatchPump — 批量订阅的组批泵（数量界 + 时间界）
// ─────────────────────────────────────────────────────────────
//
// 💡 2026-11-04（批次 A）：新增「批次级确认」通路。逐条订阅时把 broker 交付的
//   ｜ IMessageAck 随批携带，flush 时聚合成一个批次级确认器交给 handler；
//   ｜ handler 未显式结算时按 at-most-once 默认收尾（成功确认、异常弃置）。
//   ｜ 无 ack 的旧重载走同一泵但收集到的确认器为空，兜底为纯无操作——行为零变化。
// ─────────────────────────────────────────────────────────────
using System.Diagnostics;
using System.Threading.Channels;

namespace PalDDD.Messaging;

/// <summary>泵内单条项——消息 + 消费上下文 + 该次交付的确认器（旧重载路径为 <c>null</c>）。</summary>
internal readonly record struct PumpItem<TMessage>(
    TMessage Message,
    MessageConsumeContext? Context,
    IMessageAck? Ack);

/// <summary>
/// 批量订阅的组批泵 — 复用逐条 <see cref="IMessageBroker.SubscribeAsync{TMessage}(Func{TMessage, MessageConsumeContext?, CancellationToken, ValueTask}, CancellationToken)"/>，
/// 按数量或时间界组批后交给批量 handler。批内消息按到达顺序；批列表在 flush 后清空复用。
/// </summary>
internal static class MessageBatchPump
{
    /// <summary>无 ack 的批量订阅（旧重载）——不收集确认器，兜底动作全部为无操作。</summary>
    public static ValueTask<IAsyncDisposable> StartAsync<TMessage>(
        IMessageBroker broker,
        Func<IReadOnlyList<ConsumedMessage<TMessage>>, CancellationToken, ValueTask> handler,
        int maxBatchSize,
        TimeSpan? maxDelay,
        Action<Exception> onHandlerError,
        CancellationToken ct)
        => StartCoreAsync<TMessage>(
            broker,
            (batch, _, token) => handler(batch, token),
            propagateAcks: false,
            maxBatchSize,
            maxDelay,
            onHandlerError,
            ct);

    /// <summary>
    /// 无 ack 的批量订阅（订阅工厂重载，2026-11-26）——让 broker 把批宽透传到订阅参数
    /// （如 RabbitMQ prefetch）后再建订阅，同时保持「不收集确认器」的原语义。
    /// </summary>
    public static ValueTask<IAsyncDisposable> StartAsync<TMessage>(
        IMessageBroker broker,
        Func<Func<TMessage, MessageConsumeContext?, CancellationToken, ValueTask>, CancellationToken, ValueTask<IAsyncDisposable>> subscribeWithoutAck,
        Func<IReadOnlyList<ConsumedMessage<TMessage>>, CancellationToken, ValueTask> handler,
        int maxBatchSize,
        TimeSpan? maxDelay,
        Action<Exception> onHandlerError,
        CancellationToken ct)
        => StartCoreAsync<TMessage>(
            broker,
            (batch, _, token) => handler(batch, token),
            propagateAcks: false,
            maxBatchSize,
            maxDelay,
            onHandlerError,
            ct,
            subscribeWithoutAck: subscribeWithoutAck);

    /// <summary>含批次级确认器的批量订阅（批次 A 重载）。</summary>
    public static ValueTask<IAsyncDisposable> StartAsync<TMessage>(
        IMessageBroker broker,
        Func<IReadOnlyList<ConsumedMessage<TMessage>>, IMessageAck, CancellationToken, ValueTask> handler,
        int maxBatchSize,
        TimeSpan? maxDelay,
        Action<Exception> onHandlerError,
        CancellationToken ct)
        => StartCoreAsync(broker, handler, propagateAcks: true, maxBatchSize, maxDelay, onHandlerError, ct);

    /// <summary>
    /// 含批次级确认器的批量订阅（订阅工厂重载，2026-11-26 性能轮）——让 broker 能把批宽
    /// 透传到自己的订阅参数（如 RabbitMQ 的 prefetch）后再建订阅。
    /// </summary>
    /// <remarks>
    /// P0-2：RabbitMQ 的 prefetch 默认 10，而泵的批宽默认 64——批永远凑不满，只能等满
    /// 50ms 时间界，吞吐被钉在「每 50ms 至多 10 条」。经本重载由 broker 把批宽映射为
    /// prefetch 后，批能在时间界内凑满。默认实现（<see cref="MessageBrokerBase"/>）仍走
    /// 原路径，行为不变。
    /// </remarks>
    public static ValueTask<IAsyncDisposable> StartAsync<TMessage>(
        IMessageBroker broker,
        Func<Func<TMessage, MessageConsumeContext?, IMessageAck, CancellationToken, ValueTask>, CancellationToken, ValueTask<IAsyncDisposable>> subscribeWithAck,
        Func<IReadOnlyList<ConsumedMessage<TMessage>>, IMessageAck, CancellationToken, ValueTask> handler,
        int maxBatchSize,
        TimeSpan? maxDelay,
        Action<Exception> onHandlerError,
        CancellationToken ct)
        => StartCoreAsync(
            broker, handler, propagateAcks: true, maxBatchSize, maxDelay, onHandlerError, ct, subscribeWithAck);

    private static async ValueTask<IAsyncDisposable> StartCoreAsync<TMessage>(
        IMessageBroker broker,
        Func<IReadOnlyList<ConsumedMessage<TMessage>>, IMessageAck, CancellationToken, ValueTask> handler,
        bool propagateAcks,
        int maxBatchSize,
        TimeSpan? maxDelay,
        Action<Exception> onHandlerError,
        CancellationToken ct,
        Func<Func<TMessage, MessageConsumeContext?, IMessageAck, CancellationToken, ValueTask>, CancellationToken, ValueTask<IAsyncDisposable>>? subscribeWithAck = null,
        Func<Func<TMessage, MessageConsumeContext?, CancellationToken, ValueTask>, CancellationToken, ValueTask<IAsyncDisposable>>? subscribeWithoutAck = null)
    {
        ArgumentNullException.ThrowIfNull(broker);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(onHandlerError);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBatchSize, 1);
        // R14：通道容量按 maxBatchSize*4 计算——超 int 上限会在 BoundedChannelOptions 抛
        // 无指向性 AOOR；与 Outbox BatchSize 同口径给单批上界。
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxBatchSize, 10_000, nameof(maxBatchSize));
        var delay = maxDelay ?? TimeSpan.FromMilliseconds(50);
        if (delay <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maxDelay), "maxDelay must be greater than zero.");
        // R14：Task.Delay 上限约 49.7 天（uint.MaxValue-1 毫秒）。超限的 AOOR 原本发生在
        // PumpAsync 的 try 之外：订阅已建立、泵直接 fault，broker 继续投递到满通道后
        // 消费静默停摆（无日志、无健康信号）。
        if (delay > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(maxDelay),
                "maxDelay must not exceed the Task.Delay limit (uint.MaxValue-1 milliseconds, about 49.7 days).");

        var channel = Channel.CreateBounded<PumpItem<TMessage>>(
            new BoundedChannelOptions(Math.Max(maxBatchSize * 4, 16))
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });

        // 逐条订阅：ack 通路走四参重载把 broker 的真实确认器带进通道；旧通路仍走三参重载，
        // 传 null 表示「本次交付无需结算」——两条通路的收件逻辑因此只差 Ack 字段。
        // v4 批 A（B2）：标记必须在 WriteAsync 之前同步置位。broker 的 await handler(...) 返回
        // 后立刻判定兜底 ACK，且泵在独立 Task.Run 上跑；标记若落在 WriteAsync 之后或 reader
        // 侧，关停竞态会漏标，pre-ACK 与批次结算冲突（v4 §2.1 顺序硬约束）。
        ValueTask EnqueueAsync(TMessage message, MessageConsumeContext? context, IMessageAck? ack, CancellationToken token)
        {
            if (ack is not null)
                DeferredAckRegistry.MarkDeferred(ack);
            return channel.Writer.WriteAsync(new PumpItem<TMessage>(message, context, ack), token);
        }

        var inner = propagateAcks
            ? subscribeWithAck is not null
                ? await subscribeWithAck(
                    (message, context, ack, token) => EnqueueAsync(message, context, ack, token), ct).ConfigureAwait(false)
                : await broker.SubscribeAsync<TMessage>(
                    (message, context, ack, token) => EnqueueAsync(message, context, ack, token),
                    ct).ConfigureAwait(false)
            : subscribeWithoutAck is not null
                ? await subscribeWithoutAck(
                    (message, context, token) => EnqueueAsync(message, context, null, token), ct).ConfigureAwait(false)
                : await broker.SubscribeAsync<TMessage>(
                    (message, context, token) => EnqueueAsync(message, context, null, token),
                    ct).ConfigureAwait(false);

        var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // R19（2026-12-15 评审）：不把取消令牌传给 Task.Run——若订阅在泵尚未调度前就被
        // 取消/释放，带令牌的 Task.Run 会直接以 Canceled 结束而不执行 PumpAsync，其
        // finally 的通道余项结算永不运行（条目静默不确认）。PumpAsync 自身观察令牌。
        var pump = Task.Run(
            () => PumpAsync(channel.Reader, handler, maxBatchSize, delay, onHandlerError, pumpCts.Token),
            CancellationToken.None);
        return new BatchSubscription(inner, () => channel.Writer.TryComplete(), pumpCts, pump);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031",
        Justification = "批量 handler 的任意异常由 onHandlerError 记录后继续后续批次，与逐条 broker 消费循环的异常隔离契约一致。")]
    private static async Task PumpAsync<TMessage>(
        ChannelReader<PumpItem<TMessage>> reader,
        Func<IReadOnlyList<ConsumedMessage<TMessage>>, IMessageAck, CancellationToken, ValueTask> handler,
        int maxBatchSize,
        TimeSpan maxDelay,
        Action<Exception> onHandlerError,
        CancellationToken ct)
    {
        // batch 是暴露给 handler 的视图，batchAcks 与之同序（用于聚合批次级确认器）。
        // 两者在每轮 finally 中清空复用，不随批数增长。
        var batch = new List<ConsumedMessage<TMessage>>(maxBatchSize);
        var batchAcks = new List<IMessageAck>(maxBatchSize);
        // 窗口长度换算成 Stopwatch tick（每批一次，不进消息循环）。
        var windowTicks = (long)(maxDelay.TotalSeconds * Stopwatch.Frequency);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                PumpItem<TMessage> first;
                try
                {
                    // P2-4（2026-11-26 性能轮）：WaitToReadAsync 替代「ReadAsync + WhenAny 竞速」。
                    // 修前每条经等待到达的消息新建 Task.Delay + WhenAny 承诺 + AsTask 包装
                    // （约 5 个堆对象 + 1 次定时器注册）；修后每批只有一个窗口 CTS。
                    // 关键差别：超时时数据留在通道、不取走，因此不再需要 pendingRead 悬空读。
                    if (!await reader.WaitToReadAsync(ct).ConfigureAwait(false))
                        break; // 通道已关闭：正常收尾
                    if (!reader.TryRead(out first))
                        continue;
                }
                catch (ChannelClosedException)
                {
                    break;
                }

                Add(first, batch, batchAcks);
                // 单调时间戳而非墙钟：组批窗口只度量相对间隔，不受系统时钟调整影响。
                var deadline = Stopwatch.GetTimestamp() + windowTicks;
                var stopForCancellation = false;
                using (var windowCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    windowCts.CancelAfter(maxDelay);
                    while (batch.Count < maxBatchSize)
                    {
                        if (ct.IsCancellationRequested)
                        {
                            stopForCancellation = true;
                            break;
                        }
                        if (reader.TryRead(out var next))
                        {
                            Add(next, batch, batchAcks);
                            continue;
                        }

                        if (deadline - Stopwatch.GetTimestamp() <= 0)
                            break;

                        bool readable;
                        try
                        {
                            readable = await reader.WaitToReadAsync(windowCts.Token).ConfigureAwait(false);
                        }
                        catch (ChannelClosedException)
                        {
                            readable = false;
                        }
                        catch (OperationCanceledException)
                        {
                            // R19（2026-12-15 评审）：窗口到期或关停取消——已从通道取出的当前批
                            // 不得静默丢失。取消时由下方统一结算（requeue:false，与通道余项同口径）。
                            if (ct.IsCancellationRequested)
                                stopForCancellation = true;
                            break;
                        }

                        if (!readable)
                        {
                            // 通道关闭：本批照常结算，外层循环下一轮退出。
#pragma warning disable S907 // 嵌套读取循环的提前退出，等价 break 标志位但少一层状态变量
                            goto BatchReady;
#pragma warning restore S907
                        }
                    }
                }

                if (stopForCancellation)
                {
                    // R19：停止接收后由泵统一结算当前列表（handler 未接手）与通道余项（finally）。
                    await RejectBatchAcksAsync(batchAcks).ConfigureAwait(false);
                    break;
                }

            BatchReady:

                var batchAck = batchAcks.Count == 0
                    ? MessageBatchAck.Empty
                    : new MessageBatchAck([.. batchAcks]);
                try
                {
                    await handler(batch, batchAck, ct).ConfigureAwait(false);
                    // 兜底（批次 A）：handler 未显式结算时整批确认。空确认器（旧重载路径）
                    // 下这是无操作，因此旧行为逐字不变。
                    if (!batchAck.IsSettled)
                        await batchAck.AcknowledgeAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // v4 批 A（B2）：关停时当前批已组好但 handler 未被结算，直接 break 会让
                    // 整批 delivery 恒 unacked 占用 prefetch 名额（重造 RabbitMqBroker
                    // :547-553 注释所记缺陷，且 broker 侧的 OCE 分支在「结算已移交」时
                    // 不再兜底 Nack）。补一次整批弃置：requeue:false 与逐条关停语义一致，
                    // F1 勘正（2026-11-08）：CancellationToken.None 只保证取消窗口内仍会发起结算；
                    // Kafka manualStore 下 inner 已先释放（消费线程退出、排空者已死）时，该结算
                    // 由 broker 的 drainer 放弃分支收尾——不存储 offset、记 Warning，重启按
                    // at-least-once 重放。IsSettled 门控避免覆盖 handler 已显式作出的结算决定。
                    if (!batchAck.IsSettled)
                        await batchAck.RejectAsync(requeue: false, ct: CancellationToken.None).ConfigureAwait(false);
                    break;
                }
                catch (Exception ex)
                {
                    onHandlerError(ex);
                    // 兜底：整批弃置，与逐条路径的 at-most-once 默认一致；需要重投须由
                    // handler 自己 catch 后显式 RejectAsync(requeue: true)。
                    try
                    {
                        if (!batchAck.IsSettled)
                            await batchAck.RejectAsync(requeue: false, ct: CancellationToken.None).ConfigureAwait(false);
                    }
#pragma warning disable CA1031 // 弃置动作的失败不得掩盖原始 handler 异常
#pragma warning disable RCS1075 // 空 catch 是有意设计：原始 handler 异常已交给 onHandlerError，此处吞掉结算失败
                    catch (Exception)
#pragma warning restore RCS1075
#pragma warning restore CA1031
                    {
                        // 结算失败（channel 已关/连接断开）由 broker 侧自身日志记录，
                        // 此处不得再抛——原始 handler 异常已交给 onHandlerError。
                    }
                }
                finally
                {
                    batch.Clear();
                    batchAcks.Clear();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 正常关停。
        }
        catch (ChannelClosedException)
        {
            // 订阅先于取消结束通道：正常收尾。
        }
        finally
        {
            // FIX-010（2026-11-08）：关停时通道内可能有多条 item 未结算——全部排空并弃置，
            // 与逐条关停语义一致（requeue:false）。
            // P2-4（2026-11-26）：WaitToReadAsync 形态下不会有「已取走但未入批」的悬空读，
            // 通道内未消费的条目就是全部剩余，原 pendingRead 补偿分支随之删除。
            while (reader.TryRead(out var item))
            {
                if (item.Ack is null)
                    continue;
                try
                {
                    await item.Ack.RejectAsync(requeue: false, ct: CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException or ObjectDisposedException)
                {
                    // 关停路径：结算失败不阻止订阅释放。
                }
            }
        }
    }

    /// <summary>
    /// R19：关停时结算已取出但未交给 handler 的当前批（逐条确认器聚合后统一 requeue:false，
    /// 与 finally 通道余项口径一致；结算失败不阻止退出）。
    /// </summary>
    private static async ValueTask RejectBatchAcksAsync(List<IMessageAck> batchAcks)
    {
        if (batchAcks.Count == 0)
            return;
        var batchAck = new MessageBatchAck([.. batchAcks]);
        try
        {
            if (!batchAck.IsSettled)
                await batchAck.RejectAsync(requeue: false, ct: CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException or ObjectDisposedException)
        {
            // 关停路径：结算失败不阻止订阅释放（与 finally 通道余项同口径）。
        }
        batchAcks.Clear();
    }

    private static void Add<TMessage>(
        PumpItem<TMessage> item,
        List<ConsumedMessage<TMessage>> batch,
        List<IMessageAck> batchAcks)
    {
        batch.Add(new ConsumedMessage<TMessage>(item.Message, item.Context));
        if (item.Ack is not null)
            batchAcks.Add(item.Ack);
    }

    private sealed class BatchSubscription(
        IAsyncDisposable inner,
        Action completeWriter,
        CancellationTokenSource pumpCts,
        Task pump) : IAsyncDisposable
    {
        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            // 先停止逐条订阅（不再有新消息），再取消泵并完成通道，最后等待泵收尾。
            await inner.DisposeAsync().ConfigureAwait(false);
            await pumpCts.CancelAsync().ConfigureAwait(false);
            completeWriter();
            try
            {
                await pump.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 泵在启动前被取消：正常关停。
            }
            pumpCts.Dispose();
        }
    }
}
