using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using PalDDD.Core.Logging;
using PalDDD.Messaging;
using PalDDD.Serialization;
using PalDDD.Serialization.Json;
using PalDDD.Testing;
using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.Transactions.Tests;

// ─────────────────────────────────────────────────────────────
// 2026-12-15 评审回归锁：R14 / R15 / R17 / R18
// ─────────────────────────────────────────────────────────────

/// <summary>2026-12-15 评审 Outbox 回归锁定。</summary>
public sealed partial class Review20261215OutboxRegressionTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);

    /// <summary>R14：Auto 并发路径中间一条反序列化异常不得中断整批——有效消息继续发布、错误条目单独计次。</summary>
    [Test]
    public async Task R14_OutboxAuto_MiddleBadPayload_IsolatedToOwnMessage(CancellationToken ct)
    {
        var store = new InMemoryOutboxStore();
        var broker = new ConcurrentCountingBroker();
        var descriptor = MessageDescriptor.Create(R14Json.Default.String, "item");
        var catalog = new MessageCatalogBuilder().Add(descriptor).Build();
        var options = new FixedOptionsMonitor<OutboxOptions>(new OutboxOptions
        {
            DeliveryMode = OutboxDeliveryMode.Auto,
            BatchSize = 3,
            MaxRetryCount = 3,
        });
        var processor = new OutboxBatchProcessor(
            store, broker, new JsonMessageSerializer(catalog), catalog, options,
            NullPalLogger<OutboxBatchProcessor>.Instance);
        for (var j = 0; j < 3; j++)
        {
            await store.AddMessageAsync(new OutboxMessage
            {
                Type = "item",
                CreatedAt = Start.AddSeconds(j),
                NextAttemptAt = Start,
                Payload = j == 1 ? "1"u8.ToArray() : "\"ok\""u8.ToArray(),
            }, ct);
        }

        await processor.ProcessBatchAsync(ct);

        await Assert.That(broker.PublishCount).IsEqualTo(2)
            .Because("中间坏数据只影响自身，前后两条有效消息照常发布（修前整批中断，仅发布 1 条）");
        var pending = await store.GetByStatusAsync(OutboxStatus.Pending, 10, ct);
        await Assert.That(pending.Count).IsEqualTo(1);
        await Assert.That(pending[0].RetryCount).IsEqualTo(1)
            .Because("反序列化失败条目走统一退避释放计一次重试");
        await Assert.That(pending[0].LockedBy).IsNull();
    }

    /// <summary>R15：批量确认失败且重试预算耗尽时转 Dead（终态可查），不再留下不可租的 Pending。</summary>
    [Test]
    public async Task R15_BatchMarkFailureAtRetryLimit_MarksDeadInsteadOfStuckPending(CancellationToken ct)
    {
        var store = new FailingBatchMarkOutboxStore();
        var broker = new ConcurrentCountingBroker();
        var descriptor = MessageDescriptor.Create(R14Json.Default.String, "item");
        var catalog = new MessageCatalogBuilder().Add(descriptor).Build();
        var options = new FixedOptionsMonitor<OutboxOptions>(new OutboxOptions
        {
            DeliveryMode = OutboxDeliveryMode.Auto,
            BatchSize = 1,
            MaxRetryCount = 1,
            BatchMarkThreshold = 2,
        });
        var processor = new OutboxBatchProcessor(
            store, broker, new JsonMessageSerializer(catalog), catalog, options,
            NullPalLogger<OutboxBatchProcessor>.Instance);

        await processor.ProcessBatchAsync(ct);

        await Assert.That(broker.PublishCount).IsEqualTo(1);
        await Assert.That(store.MarkDeadCount).IsEqualTo(1)
            .Because("确认失败 + 重试次数到达上限必须转 Dead（终态查询可见、可人工重排），不得滞留 Pending");
        await Assert.That(store.ReleaseForRetryCount).IsEqualTo(0);
    }

    /// <summary>R17：失败重排到 30 秒后，第 2 秒不得被旧队列项提前租出。</summary>
    [Test]
    public async Task R17_InMemoryOutbox_ReleaseForRetry_OldQueueEntryCannotLeaseEarly(CancellationToken ct)
    {
        var clock = new FakeTimeProvider(Start);
        var store = new InMemoryOutboxStore(clock);
        await store.AddMessageAsync(new OutboxMessage(), ct);
        var leased = (await store.LeasePendingMessagesAsync(1, "a", TimeSpan.FromSeconds(1), 3, ct))[0];
        await store.ReleaseForRetryAsync(leased, "retry", Start.AddSeconds(30), ct);

        clock.Advance(TimeSpan.FromSeconds(2));
        var pending = await store.GetPendingMessagesAsync(1, 3, ct);
        var releasable = await store.LeasePendingMessagesAsync(1, "b", TimeSpan.FromMinutes(5), 3, ct);

        await Assert.That(pending.Count).IsEqualTo(0);
        await Assert.That(releasable.Count).IsEqualTo(0)
            .Because("旧队列项已被调度代号作废——不得用 1 秒租期时的到期键提前租出 30 秒后才到期的消息");
    }

    /// <summary>R18：上限 2 时被挡下的消息，调到 3 后可租（无需队列压缩）。</summary>
    [Test]
    public async Task R18_InMemoryOutbox_RaisingRetryLimit_RequeuesBlockedMessage(CancellationToken ct)
    {
        var clock = new FakeTimeProvider(Start);
        var store = new InMemoryOutboxStore(clock);
        await store.AddMessageAsync(new OutboxMessage { RetryCount = 2 }, ct);

        var atLimit2 = await store.LeasePendingMessagesAsync(1, "a", TimeSpan.FromMinutes(1), 2, ct);
        await Assert.That(atLimit2.Count).IsEqualTo(0);

        var atLimit3 = await store.LeasePendingMessagesAsync(1, "a", TimeSpan.FromMinutes(1), 3, ct);
        await Assert.That(atLimit3.Count).IsEqualTo(1)
            .Because("受配置限制的消息单独索引——上限调高后直接重排恢复（修前队列项已弹出丢弃，租到 0 条）");
    }

    [JsonSerializable(typeof(string))]
    private sealed partial class R14Json : JsonSerializerContext;

    private sealed class ConcurrentCountingBroker : IMessageBroker
    {
        private int _publishCount;

        public int PublishCount => Volatile.Read(ref _publishCount);

        public bool SupportsConcurrentPublish => true;

        public ValueTask PublishAsync<TMessage>(TMessage message, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _publishCount);
            return ValueTask.CompletedTask;
        }

        public ValueTask PublishAsync(object message, MessageDescriptor descriptor, PalUlid messageId, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _publishCount);
            return ValueTask.CompletedTask;
        }

        public ValueTask PublishAsync(
            object message, MessageDescriptor descriptor, PalUlid messageId, MessagePublishContext context, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _publishCount);
            return ValueTask.CompletedTask;
        }

        public ValueTask<IAsyncDisposable> SubscribeAsync<TMessage>(
            Func<TMessage, CancellationToken, ValueTask> handler, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    /// <summary>R15 桩：批量标记恒失败；记录 MarkDead / ReleaseForRetry 调用。</summary>
    private sealed class FailingBatchMarkOutboxStore : IPalOutboxStore, IBatchMarkOutboxStore
    {
        private OutboxMessage? _message;

        public int MarkDeadCount { get; private set; }
        public int ReleaseForRetryCount { get; private set; }

        public bool RequiresSaveAfterMark => false;

        public ValueTask<IReadOnlyList<OutboxMessage>> GetPendingMessagesAsync(int batchSize, int maxRetryCount, CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyList<OutboxMessage>>([]);

        public ValueTask<IReadOnlyList<OutboxMessage>> GetByStatusAsync(OutboxStatus status, int maxCount, CancellationToken ct = default)
            => ValueTask.FromResult<IReadOnlyList<OutboxMessage>>([]);

        public ValueTask<IReadOnlyList<OutboxMessage>> LeasePendingMessagesAsync(
            int batchSize, string owner, TimeSpan leaseDuration, int maxRetryCount, CancellationToken ct)
        {
            if (_message is not null)
                return ValueTask.FromResult<IReadOnlyList<OutboxMessage>>([]);
            _message = new OutboxMessage
            {
                Type = "item",
                Payload = "\"ok\""u8.ToArray(),
                CreatedAt = Start,
                NextAttemptAt = Start,
                LockedBy = owner,
                LockedUntil = Start.AddMinutes(5),
            };
            return ValueTask.FromResult<IReadOnlyList<OutboxMessage>>([_message]);
        }

        public ValueTask AddMessageAsync(OutboxMessage message, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public ValueTask<int> AddMessagesAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken ct = default)
            => ValueTask.FromResult(messages.Count);

        public ValueTask MarkProcessedAsync(OutboxMessage message, DateTimeOffset processedAt, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public ValueTask MarkDeadAsync(OutboxMessage message, string failureReason, DateTimeOffset deadAt, CancellationToken ct = default)
        {
            MarkDeadCount++;
            return ValueTask.CompletedTask;
        }

        public ValueTask ReleaseForRetryAsync(OutboxMessage message, string failureReason, DateTimeOffset nextAttemptAt, CancellationToken ct = default)
        {
            ReleaseForRetryCount++;
            return ValueTask.CompletedTask;
        }

        public ValueTask<int> RequeueDeadAsync(PalUlid messageId, DateTimeOffset nextAttemptAt, string retriedBy, CancellationToken ct)
            => ValueTask.FromResult(0);

        public ValueTask<int> SaveChangesAsync(CancellationToken ct)
            => ValueTask.FromResult(0);

        public ValueTask<int> MarkProcessedBatchAsync(IReadOnlyList<OutboxMessage> messages, DateTimeOffset processedAt, CancellationToken ct = default)
            => throw new InvalidOperationException("simulated batch mark failure");
    }
}
