using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PalDDD.Core.Logging;
using PalDDD.Messaging;
using PalDDD.Serialization;
using PalDDD.Testing;
using System.Diagnostics;
using System.Text.Json.Serialization;
using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.Transactions.Tests;

public sealed class OrderCreatedIntegrationEvent
{
    public Guid OrderId { get; init; }
    public decimal Amount { get; init; }
}

public sealed class OrderCancelledIntegrationEvent
{
    public Guid OrderId { get; init; }
}

[JsonSerializable(typeof(OrderCreatedIntegrationEvent))]
[JsonSerializable(typeof(OrderCancelledIntegrationEvent))]
internal sealed partial class TransactionsJsonContext : JsonSerializerContext;

// OutboxMessage

public sealed class OutboxMessageTests
{
    [Test]
    public async Task NewMessage_HasDefaultValues()
    {
        var msg = new OutboxMessage();

        await Assert.That(msg.Id).IsNotEqualTo(Guid.Empty);
        await Assert.That(msg.Type).IsEqualTo("");
        await Assert.That(msg.Payload).IsEmpty();
        await Assert.That(msg.CreatedAt <= DateTimeOffset.UtcNow).IsTrue();
        await Assert.That(msg.ProcessedAt).IsNull();
        await Assert.That(msg.RetryCount).IsEqualTo(0);
        await Assert.That(msg.Error).IsNull();
    }

    [Test]
    public async Task Message_SetProperties()
    {
        var msg = new OutboxMessage
        {
            Type = "OrderCreated",
            Payload = "{\"orderId\":\"abc\"}"u8.ToArray(),
            RetryCount = 3,
            Error = "Connection timeout",
            ProcessedAt = DateTimeOffset.UtcNow
        };

        await Assert.That(msg.Type).IsEqualTo("OrderCreated");
        await Assert.That(msg.Payload).IsEquivalentTo("{\"orderId\":\"abc\"}"u8.ToArray());
        await Assert.That(msg.RetryCount).IsEqualTo(3);
        await Assert.That(msg.Error).IsEqualTo("Connection timeout");
        await Assert.That(msg.ProcessedAt).IsNotNull();
    }

    [Test]
    public async Task EachMessage_HasUniqueId()
    {
        var ids = new HashSet<Guid>();
        for (int i = 0; i < 100; i++)
            ids.Add(new OutboxMessage().Id);

        await Assert.That(ids.Count).IsEqualTo(100);
    }
}

public sealed class OutboxBatchProcessorTests
{
    [Test]
    public async Task ProcessBatchAsync_EmitsOutboxProcessActivity(CancellationToken cancellationToken)
    {
        using var listener = new RecordingActivityListener();
        var builder = new MessageCatalogBuilder();
        var descriptor = builder.Add(
            TransactionsJsonContext.Default.OrderCreatedIntegrationEvent,
            name: "orders.order-created.v1");
        var catalog = builder.Build();
        var payload = "serialized-order-created-event"u8.ToArray();
        var message = new OutboxMessage
        {
            Type = descriptor.Name,
            Payload = payload,
            ContentType = descriptor.ContentType,
            SchemaVersion = descriptor.SchemaVersion
        };
        var processor = new OutboxBatchProcessor(
            new SingleMessageOutboxStore(message),
            new RecordingMessageBroker(),
            new FixedMessageSerializer(payload, new OrderCreatedIntegrationEvent()),
            catalog,
            new FixedOptionsMonitor<OutboxOptions>(new OutboxOptions()),
            NullPalLogger<OutboxBatchProcessor>.Instance);

        await processor.ProcessBatchAsync(cancellationToken);

        var matching = listener.StoppedActivities.Where(a => a.OperationName == "Outbox Process").ToList();
        await Assert.That(matching).Count().IsGreaterThanOrEqualTo(1);
        var activity = matching.First(a =>
            a.GetTagItem("pal.outbox.batch_size") is int bs && bs == 1 &&
            a.GetTagItem("pal.outbox.processed") is int pr && pr == 1);
        await Assert.That(activity.GetTagItem("pal.outbox.batch_size")).IsEqualTo(1);
        await Assert.That(activity.GetTagItem("pal.outbox.processed")).IsEqualTo(1);
    }

    // 指标断言依赖进程级 Meter 广播——串行运行以独占测量流，精确计数不被并行测试污染
    [Test]
    [NotInParallel]
    public async Task ProcessBatchAsync_RecordsOutboxProcessedMetric(CancellationToken cancellationToken)
    {
        using var listener = new RecordingMeterListener("paldd.outbox.processed");
        var builder = new MessageCatalogBuilder();
        var descriptor = builder.Add(
            TransactionsJsonContext.Default.OrderCreatedIntegrationEvent,
            name: "orders.order-created.v1");
        var catalog = builder.Build();
        var payload = "serialized-order-created-event"u8.ToArray();
        var message = new OutboxMessage
        {
            Type = descriptor.Name,
            Payload = payload,
            ContentType = descriptor.ContentType,
            SchemaVersion = descriptor.SchemaVersion
        };
        var processor = new OutboxBatchProcessor(
            new SingleMessageOutboxStore(message),
            new RecordingMessageBroker(),
            new FixedMessageSerializer(payload, new OrderCreatedIntegrationEvent()),
            catalog,
            new FixedOptionsMonitor<OutboxOptions>(new OutboxOptions()),
            NullPalLogger<OutboxBatchProcessor>.Instance);

        await processor.ProcessBatchAsync(cancellationToken);

        await Assert.That(listener.Measurements).Count().IsEqualTo(1);
    }

    // 指标断言依赖进程级 Meter 广播——串行运行以独占测量流，精确计数不被并行测试污染
    [Test]
    [NotInParallel]
    public async Task ProcessBatchAsync_RecordsOutboxFailedMetricWhenMessageRetries(CancellationToken cancellationToken)
    {
        using var listener = new RecordingMeterListener("paldd.outbox.failed");
        var builder = new MessageCatalogBuilder();
        var descriptor = builder.Add(
            TransactionsJsonContext.Default.OrderCreatedIntegrationEvent,
            name: "orders.order-created.v1");
        var catalog = builder.Build();
        var payload = "serialized-order-created-event"u8.ToArray();
        var message = new OutboxMessage
        {
            Type = descriptor.Name,
            Payload = payload,
            ContentType = descriptor.ContentType,
            SchemaVersion = descriptor.SchemaVersion
        };
        var processor = new OutboxBatchProcessor(
            new SingleMessageOutboxStore(message, allowFailureTransitions: true),
            new ThrowingMessageBroker(),
            new FixedMessageSerializer(payload, new OrderCreatedIntegrationEvent()),
            catalog,
            new FixedOptionsMonitor<OutboxOptions>(new OutboxOptions { MaxRetryCount = 3 }),
            NullPalLogger<OutboxBatchProcessor>.Instance);

        await processor.ProcessBatchAsync(cancellationToken);

        await Assert.That(listener.Measurements).Count().IsEqualTo(1);
    }

    [Test]
    public async Task ProcessBatchAsync_WhenPublishCancels_PropagatesCancellation(CancellationToken cancellationToken)
    {
        var builder = new MessageCatalogBuilder();
        var descriptor = builder.Add(
            TransactionsJsonContext.Default.OrderCreatedIntegrationEvent,
            name: "orders.order-created.v1");
        var catalog = builder.Build();
        var payload = "serialized-order-created-event"u8.ToArray();
        var message = new OutboxMessage
        {
            Type = descriptor.Name,
            Payload = payload,
            ContentType = descriptor.ContentType,
            SchemaVersion = descriptor.SchemaVersion
        };
        var processor = new OutboxBatchProcessor(
            new SingleMessageOutboxStore(message, allowFailureTransitions: true),
            new CancelingMessageBroker(),
            new FixedMessageSerializer(payload, new OrderCreatedIntegrationEvent()),
            catalog,
            new FixedOptionsMonitor<OutboxOptions>(new OutboxOptions { MaxRetryCount = 3 }),
            NullPalLogger<OutboxBatchProcessor>.Instance);

        await Assert.That(async () => await processor.ProcessBatchAsync(cancellationToken)).Throws<OperationCanceledException>();

        await Assert.That(message.RetryCount).IsEqualTo(0);
    }

    [Test]
    public async Task ProcessBatchAsync_WhenPersistenceCancels_PropagatesCancellation(CancellationToken cancellationToken)
    {
        var builder = new MessageCatalogBuilder();
        var descriptor = builder.Add(
            TransactionsJsonContext.Default.OrderCreatedIntegrationEvent,
            name: "orders.order-created.v1");
        var catalog = builder.Build();
        var payload = "serialized-order-created-event"u8.ToArray();
        var message = new OutboxMessage
        {
            Type = descriptor.Name,
            Payload = payload,
            ContentType = descriptor.ContentType,
            SchemaVersion = descriptor.SchemaVersion
        };
        var processor = new OutboxBatchProcessor(
            new SingleMessageOutboxStore(message, cancelSaveChanges: true),
            new RecordingMessageBroker(),
            new FixedMessageSerializer(payload, new OrderCreatedIntegrationEvent()),
            catalog,
            new FixedOptionsMonitor<OutboxOptions>(new OutboxOptions()),
            NullPalLogger<OutboxBatchProcessor>.Instance);

        await Assert.That(async () => await processor.ProcessBatchAsync(cancellationToken)).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task ProcessBatchAsync_PublishesOutboxTraceContext(CancellationToken cancellationToken)
    {
        var builder = new MessageCatalogBuilder();
        var descriptor = builder.Add(
            TransactionsJsonContext.Default.OrderCreatedIntegrationEvent,
            name: "orders.order-created.v1");
        var catalog = builder.Build();
        var integrationEvent = new OrderCreatedIntegrationEvent
        {
            OrderId = Guid.Parse("0199898b-24e7-71d3-bff7-db1b30f7d4d4"),
            Amount = 125m
        };
        var payload = "serialized-order-created-event"u8.ToArray();
        var serializer = new FixedMessageSerializer(payload, integrationEvent);
        var message = new OutboxMessage
        {
            Type = descriptor.Name,
            Payload = payload,
            ContentType = descriptor.ContentType,
            SchemaVersion = descriptor.SchemaVersion,
            CorrelationId = Guid.Parse("66e6b674-fb93-44ac-8cc2-ee55407d7d4c"),
            CausationId = Guid.Parse("0ce9c186-ecc3-4dd3-8c32-afd2e6eba4a9"),
            TraceParent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
            TraceState = "tenant=ordering"
        };
        var store = new SingleMessageOutboxStore(message);
        var broker = new RecordingMessageBroker();
        var processor = new OutboxBatchProcessor(
            store,
            broker,
            serializer,
            catalog,
            new FixedOptionsMonitor<OutboxOptions>(new OutboxOptions()),
            NullPalLogger<OutboxBatchProcessor>.Instance);

        await processor.ProcessBatchAsync(cancellationToken);

        await Assert.That(broker.MessageId).IsEqualTo(message.Id);
        await Assert.That(broker.Context.CorrelationId).IsEqualTo(message.CorrelationId);
        await Assert.That(broker.Context.CausationId).IsEqualTo(message.CausationId);
        await Assert.That(broker.Context.TraceParent).IsEqualTo(message.TraceParent);
        await Assert.That(broker.Context.TraceState).IsEqualTo(message.TraceState);
        await Assert.That(store.MarkProcessedCalled).IsTrue();
    }

    // ─── 毒消息死信路径（审计 2026-09-17 T-1）──────────────────
    // 此前 store.MarkDead 有测，处理器层死信转换无测——回归后消息永久重投且套件全绿。

    [Test]
    public async Task ProcessBatchAsync_TypeNotInCatalog_MarksDead(CancellationToken cancellationToken)
    {
        var payload = "unknown-type-payload"u8.ToArray();
        var message = new OutboxMessage
        {
            Type = "orders.never-registered.v1",
            Payload = payload,
            ContentType = ContentTypes.Json,
            SchemaVersion = 1
        };
        var store = new SingleMessageOutboxStore(message, allowFailureTransitions: true);
        var logger = new CapturingLogger<OutboxBatchProcessor>();
        var processor = new OutboxBatchProcessor(
            store,
            new ThrowingMessageBroker(),
            new FixedMessageSerializer(payload, new OrderCreatedIntegrationEvent()),
            MessageCatalog.Empty,
            new FixedOptionsMonitor<OutboxOptions>(new OutboxOptions()),
            logger);

        await processor.ProcessBatchAsync(cancellationToken);

        await Assert.That(message.Status).IsEqualTo(OutboxStatus.Dead);
        await Assert.That(message.Error).Contains("not registered in MessageCatalog");
        await Assert.That(store.SaveChangesCount).IsEqualTo(1);
    }

    [Test]
    public async Task ProcessBatchAsync_DeserializeReturnsNull_MarksDead(CancellationToken cancellationToken)
    {
        var builder = new MessageCatalogBuilder();
        var descriptor = builder.Add(
            TransactionsJsonContext.Default.OrderCreatedIntegrationEvent,
            name: "orders.order-created.v1");
        var catalog = builder.Build();
        var payload = "serialized-order-created-event"u8.ToArray();
        var message = new OutboxMessage
        {
            Type = descriptor.Name,
            Payload = payload,
            ContentType = descriptor.ContentType,
            SchemaVersion = descriptor.SchemaVersion
        };
        var store = new SingleMessageOutboxStore(message, allowFailureTransitions: true);
        var processor = new OutboxBatchProcessor(
            store,
            new ThrowingMessageBroker(),
            new NullDeserializeSerializer(),
            catalog,
            new FixedOptionsMonitor<OutboxOptions>(new OutboxOptions()),
            NullPalLogger<OutboxBatchProcessor>.Instance);

        await processor.ProcessBatchAsync(cancellationToken);

        await Assert.That(message.Status).IsEqualTo(OutboxStatus.Dead);
        await Assert.That(message.Error).Contains("Deserialization returned null");
        await Assert.That(store.MarkDeadCount).IsEqualTo(1);
    }

    [Test]
    public async Task ProcessBatchAsync_MarkDeadThrows_DoesNotAbortBatch(CancellationToken cancellationToken)
    {
        var builder = new MessageCatalogBuilder();
        var descriptor = builder.Add(
            TransactionsJsonContext.Default.OrderCreatedIntegrationEvent,
            name: "orders.order-created.v1");
        var catalog = builder.Build();
        var poison = new OutboxMessage
        {
            Type = descriptor.Name,
            Payload = "poison"u8.ToArray(),
            ContentType = descriptor.ContentType,
            SchemaVersion = descriptor.SchemaVersion,
            RetryCount = 99
        };
        var healthy = new OutboxMessage
        {
            Type = descriptor.Name,
            Payload = "healthy"u8.ToArray(),
            ContentType = descriptor.ContentType,
            SchemaVersion = descriptor.SchemaVersion
        };
        var store = new PoisonThenHealthyOutboxStore(poison, healthy);
        var logger = new CapturingLogger<OutboxBatchProcessor>();
        var broker = new FirstFailsThenSucceedsBroker();
        var payload = "healthy"u8.ToArray();
        var processor = new OutboxBatchProcessor(
            store,
            broker,
            new FixedMessageSerializer(payload, new OrderCreatedIntegrationEvent()),
            catalog,
            new FixedOptionsMonitor<OutboxOptions>(new OutboxOptions { MaxRetryCount = 1 }),
            logger);

        await processor.ProcessBatchAsync(cancellationToken);

        // 毒消息 MarkDead 自身抛异常：不得中止整批，健康消息仍应发布
        await Assert.That(broker.SuccessCount).IsEqualTo(1);
        await Assert.That(healthy.Status).IsEqualTo(OutboxStatus.Processed);
        await Assert.That(poison.Status).IsNotEqualTo(OutboxStatus.Processed);
    }

    [Test]
    public async Task ProcessBatchAsync_BackoffPolicyThrows_FallsBackToOneSecondAndReleases(CancellationToken cancellationToken)
    {
        var builder = new MessageCatalogBuilder();
        var descriptor = builder.Add(
            TransactionsJsonContext.Default.OrderCreatedIntegrationEvent,
            name: "orders.order-created.v1");
        var catalog = builder.Build();
        var payload = "serialized-order-created-event"u8.ToArray();
        var message = new OutboxMessage
        {
            Type = descriptor.Name,
            Payload = payload,
            ContentType = descriptor.ContentType,
            SchemaVersion = descriptor.SchemaVersion
        };
        var store = new SingleMessageOutboxStore(message, allowFailureTransitions: true);
        var logger = new CapturingLogger<OutboxBatchProcessor>();
        var timeProvider = new FakeTimeProvider(DateTimeOffset.Parse("2026-09-17T12:00:00+00:00"));
        var now = timeProvider.GetUtcNow();
        var processor = new OutboxBatchProcessor(
            store,
            new ThrowingMessageBroker(),
            new FixedMessageSerializer(payload, new OrderCreatedIntegrationEvent()),
            catalog,
            new FixedOptionsMonitor<OutboxOptions>(new OutboxOptions
            {
                MaxRetryCount = 5,
                RetryBackoffPolicy = new ThrowingBackoffPolicy()
            }),
            logger,
            timeProvider);

        await processor.ProcessBatchAsync(cancellationToken);

        await Assert.That(message.Status).IsEqualTo(OutboxStatus.Pending);
        await Assert.That(store.ReleaseForRetryCount).IsEqualTo(1);
        await Assert.That(store.LastNextAttemptAt).IsEqualTo(now + TimeSpan.FromSeconds(1));
        await Assert.That(logger.WarningCount).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task ProcessBatchAsync_ReleaseForRetryThrows_DoesNotAbortBatch(CancellationToken cancellationToken)
    {
        var builder = new MessageCatalogBuilder();
        var descriptor = builder.Add(
            TransactionsJsonContext.Default.OrderCreatedIntegrationEvent,
            name: "orders.order-created.v1");
        var catalog = builder.Build();
        var poison = new OutboxMessage
        {
            Type = descriptor.Name,
            Payload = "poison"u8.ToArray(),
            ContentType = descriptor.ContentType,
            SchemaVersion = descriptor.SchemaVersion,
            RetryCount = 0
        };
        var healthy = new OutboxMessage
        {
            Type = descriptor.Name,
            Payload = "healthy"u8.ToArray(),
            ContentType = descriptor.ContentType,
            SchemaVersion = descriptor.SchemaVersion
        };
        var store = new PoisonThenHealthyOutboxStore(poison, healthy, failRelease: true);
        var broker = new FirstFailsThenSucceedsBroker();
        var payload = "healthy"u8.ToArray();
        var processor = new OutboxBatchProcessor(
            store,
            broker,
            new FixedMessageSerializer(payload, new OrderCreatedIntegrationEvent()),
            catalog,
            new FixedOptionsMonitor<OutboxOptions>(new OutboxOptions { MaxRetryCount = 10 }),
            NullPalLogger<OutboxBatchProcessor>.Instance);

        await processor.ProcessBatchAsync(cancellationToken);

        await Assert.That(broker.SuccessCount).IsEqualTo(1);
        await Assert.That(healthy.Status).IsEqualTo(OutboxStatus.Processed);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S927", Justification = "测试 stub 参数名与接口不一致，避免遮蔽构造函数参数。")]
    private sealed class SingleMessageOutboxStore(
        OutboxMessage message,
        bool allowFailureTransitions = false,
        bool cancelSaveChanges = false) : IPalOutboxStore
    {
        public bool MarkProcessedCalled { get; private set; }
        public int MarkDeadCount { get; private set; }
        public int ReleaseForRetryCount { get; private set; }
        public int SaveChangesCount { get; private set; }
        public DateTimeOffset? LastNextAttemptAt { get; private set; }

        public ValueTask<IReadOnlyList<OutboxMessage>> GetPendingMessagesAsync(int batchSize, int maxRetryCount, CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyList<OutboxMessage>>([message]);

        // 批次 C 读侧方法：单消息替身的状态即该消息的当前状态——如实过滤。
        public ValueTask<IReadOnlyList<OutboxMessage>> GetByStatusAsync(
            OutboxStatus status, int maxCount, CancellationToken ct = default)
            => ValueTask.FromResult<IReadOnlyList<OutboxMessage>>(
                message.Status == status ? [message] : []);

        public ValueTask<IReadOnlyList<OutboxMessage>> LeasePendingMessagesAsync(
            int batchSize,
            string owner,
            TimeSpan leaseDuration,
            int maxRetryCount,
            CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyList<OutboxMessage>>([message]);

        public ValueTask AddMessageAsync(OutboxMessage outboxMessage, CancellationToken ct = default)
            => throw new InvalidOperationException("The test store is read-only.");

        public ValueTask<int> AddMessagesAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken ct = default)
            => throw new InvalidOperationException("The test store is read-only.");

        public ValueTask MarkProcessedAsync(OutboxMessage outboxMessage, DateTimeOffset processedAt, CancellationToken ct = default)
        {
            if (!ReferenceEquals(message, outboxMessage))
                throw new InvalidOperationException("Expected same reference.");
            MarkProcessedCalled = true;
            outboxMessage.Status = OutboxStatus.Processed;
            outboxMessage.ProcessedAt = processedAt;
            return ValueTask.CompletedTask;
        }

        public ValueTask MarkDeadAsync(OutboxMessage outboxMessage, string failureReason, DateTimeOffset deadAt, CancellationToken ct = default)
        {
            if (!allowFailureTransitions)
            {
                throw new InvalidOperationException("The message should publish successfully.");
            }

            MarkDeadCount++;
            outboxMessage.Status = OutboxStatus.Dead;
            outboxMessage.Error = failureReason;
            outboxMessage.ProcessedAt = deadAt;
            return ValueTask.CompletedTask;
        }

        public ValueTask ReleaseForRetryAsync(OutboxMessage outboxMessage, string failureReason, DateTimeOffset nextAttemptAt, CancellationToken ct = default)
        {
            if (!allowFailureTransitions)
            {
                throw new InvalidOperationException("The message should publish successfully.");
            }

            ReleaseForRetryCount++;
            LastNextAttemptAt = nextAttemptAt;
            outboxMessage.Status = OutboxStatus.Pending;
            outboxMessage.Error = failureReason;
            outboxMessage.NextAttemptAt = nextAttemptAt;
            return ValueTask.CompletedTask;
        }

        public ValueTask<int> RequeueDeadAsync(PalUlid messageId, DateTimeOffset nextAttemptAt, string retriedBy, CancellationToken ct)
            => ValueTask.FromResult(0);

        public ValueTask<int> SaveChangesAsync(CancellationToken ct)
        {
            SaveChangesCount++;
            return cancelSaveChanges
                ? throw new OperationCanceledException("Save canceled.", ct)
                : ValueTask.FromResult(1);
        }
    }

    /// <summary>毒消息在前：MarkDead/ReleaseForRetry 按配置抛异常；健康消息在后可正常发布。</summary>
    private sealed class PoisonThenHealthyOutboxStore(
        OutboxMessage poison,
        OutboxMessage healthy,
        bool failRelease = false) : IPalOutboxStore
    {
        public ValueTask<IReadOnlyList<OutboxMessage>> GetPendingMessagesAsync(int batchSize, int maxRetryCount, CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyList<OutboxMessage>>([poison, healthy]);

        // 批次 C 读侧方法：如实按状态过滤内存中的两条消息（非空即实况）。
        public ValueTask<IReadOnlyList<OutboxMessage>> GetByStatusAsync(
            OutboxStatus status, int maxCount, CancellationToken ct = default)
            => ValueTask.FromResult<IReadOnlyList<OutboxMessage>>(
                [.. new[] { poison, healthy }.Where(m => m.Status == status).Take(maxCount)]);

        public ValueTask<IReadOnlyList<OutboxMessage>> LeasePendingMessagesAsync(
            int batchSize, string owner, TimeSpan leaseDuration, int maxRetryCount, CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyList<OutboxMessage>>([poison, healthy]);

        public ValueTask AddMessageAsync(OutboxMessage outboxMessage, CancellationToken ct = default)
            => throw new InvalidOperationException("The test store is read-only.");

        public ValueTask<int> AddMessagesAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken ct = default)
            => throw new InvalidOperationException("The test store is read-only.");

        public ValueTask MarkProcessedAsync(OutboxMessage outboxMessage, DateTimeOffset processedAt, CancellationToken ct = default)
        {
            outboxMessage.Status = OutboxStatus.Processed;
            outboxMessage.ProcessedAt = processedAt;
            return ValueTask.CompletedTask;
        }

        public ValueTask MarkDeadAsync(OutboxMessage outboxMessage, string failureReason, DateTimeOffset deadAt, CancellationToken ct = default)
            => throw new InvalidOperationException("Simulated MarkDead persistence failure.");

        public ValueTask ReleaseForRetryAsync(OutboxMessage outboxMessage, string failureReason, DateTimeOffset nextAttemptAt, CancellationToken ct = default)
        {
            if (failRelease)
                throw new InvalidOperationException("Simulated ReleaseForRetry persistence failure.");
            outboxMessage.Status = OutboxStatus.Pending;
            outboxMessage.Error = failureReason;
            outboxMessage.NextAttemptAt = nextAttemptAt;
            return ValueTask.CompletedTask;
        }

        public ValueTask<int> RequeueDeadAsync(PalUlid messageId, DateTimeOffset nextAttemptAt, string retriedBy, CancellationToken ct)
            => ValueTask.FromResult(0);

        public ValueTask<int> SaveChangesAsync(CancellationToken ct) => ValueTask.FromResult(1);
    }

    private sealed class NullDeserializeSerializer : IMessageSerializer
    {
        public string ContentType => ContentTypes.Json;

        public ReadOnlyMemory<byte> Serialize<TMessage>(TMessage message, MessageDescriptor? descriptor = null) => default;

        public ReadOnlyMemory<byte> Serialize(object message, MessageDescriptor descriptor) => default;

        public object? Deserialize(ReadOnlySpan<byte> payload, MessageDescriptor descriptor) => null;

        public TMessage? Deserialize<TMessage>(ReadOnlySpan<byte> payload, MessageDescriptor descriptor) => default;
    }

    private sealed class ThrowingBackoffPolicy : IRetryBackoffPolicy
    {
        public TimeSpan ComputeDelay(int retryCount)
            => throw new InvalidOperationException("Backoff policy failure.");
    }

    private sealed class CountingMessageBroker : IMessageBroker
    {
        public int PublishCount { get; private set; }

        public ValueTask PublishAsync<TMessage>(TMessage message, CancellationToken ct = default)
            => throw new InvalidOperationException("Outbox should use the descriptor-based publish overload.");

        public ValueTask PublishAsync(object message, MessageDescriptor descriptor, PalUlid messageId, CancellationToken ct = default)
            => throw new InvalidOperationException("Outbox should pass MessagePublishContext.");

        public ValueTask PublishAsync(
            object message,
            MessageDescriptor descriptor,
            PalUlid messageId,
            MessagePublishContext context,
            CancellationToken ct = default)
        {
            PublishCount++;
            return ValueTask.CompletedTask;
        }

        public ValueTask<IAsyncDisposable> SubscribeAsync<TMessage>(
            Func<TMessage, CancellationToken, ValueTask> handler,
            CancellationToken ct = default)
            => throw new InvalidOperationException("Subscribe is not used in this test.");
    }

    /// <summary>首次 Publish 抛异常（毒消息），后续成功（健康消息）。</summary>
    private sealed class FirstFailsThenSucceedsBroker : IMessageBroker
    {
        private int _calls;
        public int SuccessCount { get; private set; }

        public ValueTask PublishAsync<TMessage>(TMessage message, CancellationToken ct = default)
            => throw new InvalidOperationException("Outbox should use the descriptor-based publish overload.");

        public ValueTask PublishAsync(object message, MessageDescriptor descriptor, PalUlid messageId, CancellationToken ct = default)
            => throw new InvalidOperationException("Outbox should pass MessagePublishContext.");

        public ValueTask PublishAsync(
            object message,
            MessageDescriptor descriptor,
            PalUlid messageId,
            MessagePublishContext context,
            CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _calls) == 1)
                throw new InvalidOperationException("Simulated broker failure for poison message.");
            SuccessCount++;
            return ValueTask.CompletedTask;
        }

        public ValueTask<IAsyncDisposable> SubscribeAsync<TMessage>(
            Func<TMessage, CancellationToken, ValueTask> handler,
            CancellationToken ct = default)
            => throw new InvalidOperationException("Subscribe is not used in this test.");
    }

    /// <summary>
    /// 契约盘点 2026-10-21：handler 时长达到 ProcessingTimeout 时必须发出
    /// InboxHandlerLeaseExceeded 告警（默认 5 分钟下的并发重复执行风险不再静默）。
    /// ProcessingTimeout=Zero 让判定确定性成立（任意时长都达到阈值）。
    /// </summary>
    [Test]
    public async Task InboxProcessor_HandlerExceedingProcessingTimeout_EmitsLeaseWarning(CancellationToken cancellationToken)
    {
        var store = new InMemoryInboxStore();
        var options = new InboxOptions { ProcessingTimeout = TimeSpan.Zero };
        var logger = new CapturingLogger<InboxProcessor>();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(options),
            logger,
            TimeProvider.System);

        var handled = 0;
        var processed = await processor.TryProcessAsync(
            "consumer",
            "lease-warning-1",
            (string _, CancellationToken _) => { handled++; return ValueTask.CompletedTask; },
            "payload",
            cancellationToken);

        await Assert.That(processed).IsTrue();
        await Assert.That(handled).IsEqualTo(1);
        await Assert.That(logger.WarningCount).IsEqualTo(1);
    }

    /// <summary>
    /// 契约盘点 R6：批量路径同样必须发出 InboxHandlerLeaseExceeded（1006）。
    /// ProcessingTimeout=Zero 让判定确定性成立；一批两条只聚合一条告警（避免日志放大）。
    /// </summary>
    [Test]
    public async Task InboxProcessor_BatchHandlerExceedingProcessingTimeout_EmitsLeaseWarning(CancellationToken cancellationToken)
    {
        var store = new InMemoryInboxStore();
        var options = new InboxOptions { ProcessingTimeout = TimeSpan.Zero };
        var logger = new EventIdCapturingLogger<InboxProcessor>();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(options),
            logger,
            TimeProvider.System);

        var processed = await processor.TryProcessBatchAsync(
            "consumer",
            [("batch-lease-1", "a"), ("batch-lease-2", "b")],
            static (string _, CancellationToken _) => ValueTask.CompletedTask,
            cancellationToken);

        await Assert.That(processed).IsEqualTo(2);
        await Assert.That(logger.Count(PalLogEventIds.InboxHandlerLeaseExceeded)).IsEqualTo(1);
    }

    /// <summary>
    /// 契约盘点 R6：store 未实现 IBatchInboxStore 时，回落逐条必须在首次批量调用给出一次
    /// Information 提示（此前完全静默，PalORM/EF 消费者无从发现批量优化未生效）；回落语义
    /// 本身保持逐条计数。
    /// </summary>
    [Test]
    public async Task InboxProcessor_BatchStoreWithoutCapability_LogsFallbackOnce(CancellationToken cancellationToken)
    {
        var store = new NonBatchInboxStore(new InMemoryInboxStore());
        var options = new InboxOptions { ProcessingTimeout = TimeSpan.FromMinutes(5) };
        var logger = new EventIdCapturingLogger<InboxProcessor>();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(options),
            logger,
            TimeProvider.System);

        var first = await processor.TryProcessBatchAsync(
            "consumer",
            [("fallback-1", "a"), ("fallback-2", "b")],
            static (string _, CancellationToken _) => ValueTask.CompletedTask,
            cancellationToken);
        var second = await processor.TryProcessBatchAsync(
            "consumer",
            [("fallback-3", "c")],
            static (string _, CancellationToken _) => ValueTask.CompletedTask,
            cancellationToken);

        await Assert.That(first).IsEqualTo(2);
        await Assert.That(second).IsEqualTo(1);
        await Assert.That(logger.Messages.Count(static m => m.Contains("IBatchInboxStore", StringComparison.Ordinal))).IsEqualTo(1);
    }

    /// <summary>
    /// R9 审计 D1：批量路径的标记失败必须与逐条路径同口径——发 1004、span 结果为
    /// processed-pending-confirmation，且不得把该批报告为 InboxBatchProcessed（1005）。
    /// 修复前：Error 无 EventId + 1005 仍发出。
    /// </summary>
    [Test]
    public async Task InboxProcessor_BatchMarkFailed_EmitsMarkFailedEventWithoutBatchProcessed(CancellationToken cancellationToken)
    {
        var logger = new EventIdCapturingLogger<InboxProcessor>();
        using var listener = new RecordingActivityListener();
        var processor = new InboxProcessor(
            new BatchMarkInboxStore(static () => throw new InvalidOperationException("simulated batch mark failure")),
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions()),
            logger,
            TimeProvider.System);

        var processed = await processor.TryProcessBatchAsync(
            "consumer",
            [("mark-fail-1", "a"), ("mark-fail-2", "b")],
            static (string _, CancellationToken _) => ValueTask.CompletedTask,
            cancellationToken);

        await Assert.That(processed).IsEqualTo(2);
        await Assert.That(logger.Count(PalLogEventIds.InboxMessageProcessedMarkFailed)).IsEqualTo(1);
        await Assert.That(logger.Count(PalLogEventIds.InboxBatchProcessed)).IsEqualTo(0);
        var activity = listener.StoppedActivities.First(a =>
            a.OperationName == "Inbox Process" &&
            string.Equals(a.GetTagItem("pal.inbox.result") as string, "processed-pending-confirmation", StringComparison.Ordinal));
        await Assert.That(activity.GetTagItem("pal.inbox.consumer")).IsEqualTo("consumer");
    }

    /// <summary>
    /// R9 审计 D1 的第二分支：部分未命中（租约被抢/令牌不匹配）同样记 1004、
    /// span 结果为 processed-pending-confirmation，且不得报告 1005。修复前该分支是
    /// 无 EventId 的 Warning + 1005。
    /// </summary>
    [Test]
    public async Task InboxProcessor_BatchMarkPartiallyMissed_EmitsMarkFailedEventWithoutBatchProcessed(CancellationToken cancellationToken)
    {
        var logger = new EventIdCapturingLogger<InboxProcessor>();
        using var listener = new RecordingActivityListener();
        var processor = new InboxProcessor(
            new BatchMarkInboxStore(static () => 1),
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions()),
            logger,
            TimeProvider.System);

        var processed = await processor.TryProcessBatchAsync(
            "consumer",
            [("partial-1", "a"), ("partial-2", "b")],
            static (string _, CancellationToken _) => ValueTask.CompletedTask,
            cancellationToken);

        await Assert.That(processed).IsEqualTo(2);
        await Assert.That(logger.Count(PalLogEventIds.InboxMessageProcessedMarkFailed)).IsEqualTo(1);
        await Assert.That(logger.Count(PalLogEventIds.InboxBatchProcessed)).IsEqualTo(0);
        var activity = listener.StoppedActivities.First(a =>
            a.OperationName == "Inbox Process" &&
            string.Equals(a.GetTagItem("pal.inbox.result") as string, "processed-pending-confirmation", StringComparison.Ordinal));
        await Assert.That(activity.GetTagItem("pal.inbox.consumer")).IsEqualTo("consumer");
    }

    /// <summary>
    /// R9 审计 D2：批量 handler 失败必须发 1003（单条路径一直有）；按批聚合成一条，
    /// 与 1006 的批量口径一致，避免每批 N 条日志放大。
    /// </summary>
    [Test]
    public async Task InboxProcessor_BatchHandlerFailure_EmitsInboxMessageFailed(CancellationToken cancellationToken)
    {
        var store = new InMemoryInboxStore();
        var logger = new EventIdCapturingLogger<InboxProcessor>();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions()),
            logger,
            TimeProvider.System);

        await Assert.ThrowsAsync<AggregateException>(async () =>
            await processor.TryProcessBatchAsync(
                "consumer",
                [("handler-fail-1", "a"), ("handler-fail-2", "b")],
                static (string _, CancellationToken _) => throw new InvalidOperationException("boom"),
                cancellationToken));

        await Assert.That(logger.Count(PalLogEventIds.InboxMessageFailed)).IsEqualTo(1);
    }

    /// <summary>
    /// R9 审计附录：skipped 必须按去重后的消息 ID 计算。同一批内重复 MessageId 在
    /// TryStartProcessingManyAsync 前已由 processor 去重，不能计为"被跳过"。
    /// </summary>
    [Test]
    [NotInParallel]
    public async Task InboxProcessor_BatchDuplicateMessageIds_DoesNotCountDuplicatesAsSkipped(CancellationToken cancellationToken)
    {
        using var skipped = new RecordingMeterListener("paldd.inbox.skipped");
        var store = new InMemoryInboxStore();
        var logger = new EventIdCapturingLogger<InboxProcessor>();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions()),
            logger,
            TimeProvider.System);

        var processed = await processor.TryProcessBatchAsync(
            "consumer",
            [("dup-1", "a"), ("dup-1", "a")],
            static (string _, CancellationToken _) => ValueTask.CompletedTask,
            cancellationToken);

        await Assert.That(processed).IsEqualTo(1);
        await Assert.That(skipped.Measurements.IsEmpty).IsTrue();
    }

    /// <summary>
    /// 契约盘点 R7：组件级注册自带 IPalLogger&lt;T&gt; 门面。单独 AddPalOutbox（不调
    /// AddPalCoreStack/AddPalPipelineBehaviors）时，宿主解析 IHostedService 不得抛
    /// 「Unable to resolve service for type IPalLogger&lt;OutboxProcessor&gt;」。
    /// AddLogging 是宿主职责（提供 ILogger&lt;T&gt;）。
    /// </summary>
    [Test]
    public async Task AddPalOutbox_Standalone_ResolvesHostedProcessor()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPalOutbox();
        await using var provider = services.BuildServiceProvider();

        var hosted = provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().ToList();

        await Assert.That(hosted.Any(static h => h.GetType().Name == "OutboxProcessor")).IsTrue();
        await Assert.That(provider.GetService<IPalLogger<OutboxProcessor>>()).IsNotNull();
    }

    /// <summary>
    /// 契约盘点 R7：AddPalInbox 单独使用时 InboxProcessor 可解析（此前缺 IPalLogger&lt;InboxProcessor&gt;）。
    /// </summary>
    [Test]
    public async Task AddPalInbox_Standalone_ResolvesProcessor()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IInboxStore, InMemoryInboxStore>();
        services.AddPalInbox();
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        await Assert.That(scope.ServiceProvider.GetService<InboxProcessor>()).IsNotNull();
    }

    /// <summary>
    /// 契约盘点 R7：AddPalSaga 单独使用时 SagaProcessor&lt;TState&gt; 可解析（此前缺
    /// IPalLogger&lt;SagaProcessor&lt;TState&gt;&gt;）。
    /// </summary>
    [Test]
    public async Task AddPalSaga_Standalone_ResolvesHostedProcessor()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPalSaga<OrderSagaState, OrderFulfillmentSaga>();
        await using var provider = services.BuildServiceProvider();

        var hosted = provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().ToList();

        await Assert.That(hosted.Any(static h => h.GetType().Name.StartsWith("SagaProcessor", StringComparison.Ordinal))).IsTrue();
    }

    /// <summary>
    /// G1（2026-11-06 全量审计 P2）：AddPalSaga 此前只注册编排器单例，不装配
    /// SagaManager（普通读写属性，DI 不自动注入）——ExecuteInterruptStep 的
    /// `is DefaultSagaManager` 判定整体跳过，AWD 永久滞留。
    /// 本用例锁死「DI 解析的 Saga 挂起后 manager 有条目、ResumeAsync 可达」：
    /// 修复前 orchestrator.SagaManager 为 null，ResumeAsync 抛 InvalidOperationException → 转红。
    /// 归属 Transactions.Tests（分母本就含 PalDDD.Transactions 全程序集），不落在
    /// DependencyInjection.Tests——后者的插桩分母窄，新增 Saga 派生类会把单模块覆盖率
    /// 从 24.39% 稀释到 15.54%（CI run 42244424678 实证，降幅 9.05pp > 5pp 容差）。
    /// </summary>
    [Test]
    public async Task AddPalSaga_InjectsSagaManager_InterruptResumeReachable(CancellationToken ct)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPalSaga<DiWiringSagaState, DiWiringSaga>();
        await using var provider = services.BuildServiceProvider();

        var saga = provider.GetRequiredService<Saga<DiWiringSagaState>>();
        await Assert.That(saga.SagaManager).IsNotNull();
        await Assert.That(saga.SagaManager).IsTypeOf<DefaultSagaManager>();

        var state = new DiWiringSagaState();
        var interrupted = await saga.ProcessEventAsync(state, new DiWiringKickoff(), ct);
        await Assert.That(interrupted.Status).IsEqualTo(SagaStatus.AwaitingHumanDecision);

        var manager = (DefaultSagaManager)saga.SagaManager!;
        await manager.ResumeAsync(state.SagaId, "approved", ct);
        await Assert.That(state.Status).IsEqualTo(SagaStatus.Completed);
        await Assert.That(state.CurrentState).IsEqualTo("Approved");
    }

    private sealed class DiWiringSagaState : SagaState;

    private sealed record DiWiringKickoff;

    private sealed class DiWiringSaga : Saga<DiWiringSagaState>
    {
        public DiWiringSaga()
        {
            When<DiWiringKickoff>("Initial",
                new InterruptStep("await-approval", "di-wiring", typeof(string)));
            When<string>("Initial", new SagaStep("apply-decision",
                execute: static (s, _, _) =>
                {
                    s.CurrentState = "Approved";
                    s.Status = SagaStatus.Completed;
                    return new ValueTask<SagaState>(s);
                }));
        }
    }

    /// <summary>只声明 IInboxStore 的转发包装——模拟 PalORM/EF 的批量能力缺口。</summary>
    private sealed class NonBatchInboxStore(IInboxStore inner) : IInboxStore
    {
        public ValueTask<InboxMessage?> TryStartProcessingAsync(
            string consumerName, string messageId, DateTimeOffset now, TimeSpan processingTimeout, CancellationToken ct)
            => inner.TryStartProcessingAsync(consumerName, messageId, now, processingTimeout, ct);

        public ValueTask MarkProcessedAsync(InboxMessage message, DateTimeOffset processedAt, CancellationToken ct)
            => inner.MarkProcessedAsync(message, processedAt, ct);

        public ValueTask MarkFailedAsync(InboxMessage message, string failureReason, CancellationToken ct)
            => inner.MarkFailedAsync(message, failureReason, ct);

        // 批次 C 读侧方法：纯转发包装，读侧同样转发（保持「批量能力缺口」替身的单一职责）。
        public ValueTask<IReadOnlyList<InboxMessage>> GetByStatusAsync(
            InboxStatus status, int maxCount, CancellationToken ct = default)
            => inner.GetByStatusAsync(status, maxCount, ct);
    }

    /// <summary>批量能力齐备、完成标记结果可控——锁定批量标记失败/部分命中的可观测口径（R9 D1）。</summary>
    private sealed class BatchMarkInboxStore(Func<int> markProcessedMany) : IInboxStore, IBatchInboxStore
    {
        public ValueTask<InboxMessage?> TryStartProcessingAsync(
            string consumerName, string messageId, DateTimeOffset now, TimeSpan processingTimeout, CancellationToken ct)
            => ValueTask.FromResult<InboxMessage?>(NewMessage(consumerName, messageId, now));

        public ValueTask MarkProcessedAsync(InboxMessage message, DateTimeOffset processedAt, CancellationToken ct)
            => ValueTask.CompletedTask;

        public ValueTask MarkFailedAsync(InboxMessage message, string failureReason, CancellationToken ct)
            => ValueTask.CompletedTask;

        // 批次 C 读侧方法：本替身不持久化记录（每次认领都新建），无状态可查——返回空即实况。
        public ValueTask<IReadOnlyList<InboxMessage>> GetByStatusAsync(
            InboxStatus status, int maxCount, CancellationToken ct = default)
            => ValueTask.FromResult<IReadOnlyList<InboxMessage>>([]);

        public ValueTask<IReadOnlyList<InboxMessage>> TryStartProcessingManyAsync(
            string consumerName, IReadOnlyList<string> messageIds, DateTimeOffset now,
            TimeSpan processingTimeout, CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyList<InboxMessage>>(
                messageIds.Select(messageId => NewMessage(consumerName, messageId, now)).ToList());

        public ValueTask<int> MarkProcessedManyAsync(
            string consumerName, IReadOnlyList<InboxMessage> messages, DateTimeOffset processedAt, CancellationToken ct)
            => ValueTask.FromResult(markProcessedMany());

        private static InboxMessage NewMessage(string consumerName, string messageId, DateTimeOffset now) => new()
        {
            MessageId = messageId,
            ConsumerName = consumerName,
            Status = InboxStatus.Processing,
            ReceivedAt = now,
            ProcessingStartedAt = now,
        };
    }

    /// <summary>记录 EventId 的日志间谍（结构化重载按 id 记录，普通重载记 0）。</summary>
    private sealed class EventIdCapturingLogger<T> : IPalLogger<T>
    {
        public List<(int EventId, string Message)> Entries { get; } = [];

        public IEnumerable<string> Messages => Entries.Select(static e => e.Message);

        public int Count(int eventId) => Entries.Count(e => e.EventId == eventId);

        public void Debug(string message) => Entries.Add((0, message));
        public void Information(string message) => Entries.Add((0, message));
        public void Warning(string message) => Entries.Add((0, message));
        public void Error(Exception ex, string message) => Entries.Add((0, message));
        public bool IsEnabled(LogLevel level) => true;

        public void Debug(EventId eventId, string message, params object?[] args) => Entries.Add((eventId.Id, message));
        public void Information(EventId eventId, string message, params object?[] args) => Entries.Add((eventId.Id, message));
        public void Warning(EventId eventId, string message, params object?[] args) => Entries.Add((eventId.Id, message));
        public void Error(Exception ex, EventId eventId, string message, params object?[] args) => Entries.Add((eventId.Id, message));
    }

    private sealed class CapturingLogger<T> : IPalLogger<T>
    {
        public int WarningCount { get; private set; }

        public void Debug(string message) { }
        public void Information(string message) { }
        public void Warning(string message) => WarningCount++;
        public void Error(Exception ex, string message) { }
        public bool IsEnabled(LogLevel level) => true;
    }

    private sealed class RecordingMessageBroker : IMessageBroker
    {
        public PalUlid MessageId { get; private set; }
        public MessagePublishContext Context { get; private set; }

        public ValueTask PublishAsync<TMessage>(TMessage message, CancellationToken ct = default)
            => throw new InvalidOperationException("Outbox should use the descriptor-based publish overload.");

        public ValueTask PublishAsync(object message, MessageDescriptor descriptor, PalUlid messageId, CancellationToken ct = default)
            => throw new InvalidOperationException("Outbox should pass MessagePublishContext.");

        public ValueTask PublishAsync(
            object message,
            MessageDescriptor descriptor,
            PalUlid messageId,
            MessagePublishContext context,
            CancellationToken ct = default)
        {
            MessageId = messageId;
            Context = context;
            return ValueTask.CompletedTask;
        }

        public ValueTask<IAsyncDisposable> SubscribeAsync<TMessage>(
            Func<TMessage, CancellationToken, ValueTask> handler,
            CancellationToken ct = default)
            => throw new InvalidOperationException("Subscribe is not used in this test.");
    }

    private sealed class ThrowingMessageBroker : IMessageBroker
    {
        public ValueTask PublishAsync<TMessage>(TMessage message, CancellationToken ct = default)
            => throw new InvalidOperationException("Outbox should use the descriptor-based publish overload.");

        public ValueTask PublishAsync(object message, MessageDescriptor descriptor, PalUlid messageId, CancellationToken ct = default)
            => throw new InvalidOperationException("Broker failed.");

        public ValueTask PublishAsync(
            object message,
            MessageDescriptor descriptor,
            PalUlid messageId,
            MessagePublishContext context,
            CancellationToken ct = default)
            => throw new InvalidOperationException("Broker failed.");

        public ValueTask<IAsyncDisposable> SubscribeAsync<TMessage>(
            Func<TMessage, CancellationToken, ValueTask> handler,
            CancellationToken ct = default)
            => throw new InvalidOperationException("Subscribe is not used in this test.");
    }

    private sealed class CancelingMessageBroker : IMessageBroker
    {
        public ValueTask PublishAsync<TMessage>(TMessage message, CancellationToken ct = default)
            => throw new InvalidOperationException("Outbox should use the descriptor-based publish overload.");

        public ValueTask PublishAsync(object message, MessageDescriptor descriptor, PalUlid messageId, CancellationToken ct = default)
            => throw new InvalidOperationException("Outbox should pass MessagePublishContext.");

        public ValueTask PublishAsync(
            object message,
            MessageDescriptor descriptor,
            PalUlid messageId,
            MessagePublishContext context,
            CancellationToken ct = default)
            => throw new OperationCanceledException("Publish canceled.");

        public ValueTask<IAsyncDisposable> SubscribeAsync<TMessage>(
            Func<TMessage, CancellationToken, ValueTask> handler,
            CancellationToken ct = default)
            => throw new InvalidOperationException("Subscribe is not used in this test.");
    }

    private sealed class FixedMessageSerializer(
        ReadOnlyMemory<byte> serializedPayload,
        object deserializedMessage) : IMessageSerializer
    {
        public string ContentType => ContentTypes.Json;

        public ReadOnlyMemory<byte> Serialize<TMessage>(TMessage message, MessageDescriptor? descriptor = null)
            => serializedPayload;

        public ReadOnlyMemory<byte> Serialize(object message, MessageDescriptor descriptor)
            => serializedPayload;

        public object? Deserialize(ReadOnlySpan<byte> payload, MessageDescriptor descriptor)
            => deserializedMessage;

        public TMessage? Deserialize<TMessage>(ReadOnlySpan<byte> payload, MessageDescriptor descriptor)
            => (TMessage?)deserializedMessage;
    }
}

// MessageCatalog

public sealed class MessageCatalogTests
{
    [Test]
    public async Task Builder_Generic_ThenFind_Succeeds()
    {
        var builder = new MessageCatalogBuilder();
        builder.Add(TransactionsJsonContext.Default.OrderCreatedIntegrationEvent);
        var catalog = builder.Build();

        var descriptor = catalog.Find(nameof(OrderCreatedIntegrationEvent));

        await Assert.That(descriptor).IsNotNull();
        await Assert.That(descriptor.ClrType).IsEqualTo(typeof(OrderCreatedIntegrationEvent));
    }

    [Test]
    public async Task Register_MultipleTypes_AllFound()
    {
        var builder = new MessageCatalogBuilder();
        builder.Add(TransactionsJsonContext.Default.OrderCreatedIntegrationEvent);
        builder.Add(TransactionsJsonContext.Default.OrderCancelledIntegrationEvent);
        var catalog = builder.Build();

        await Assert.That(catalog.Find(nameof(OrderCreatedIntegrationEvent))?.ClrType).IsEqualTo(typeof(OrderCreatedIntegrationEvent));
        await Assert.That(catalog.Find(nameof(OrderCancelledIntegrationEvent))?.ClrType).IsEqualTo(typeof(OrderCancelledIntegrationEvent));
    }

    [Test]
    public async Task Find_Unregistered_ReturnsNull()
    {
        var catalog = MessageCatalog.Empty;

        var descriptor = catalog.Find("NonExistentType");
        await Assert.That(descriptor).IsNull();
    }

    [Test]
    public async Task Add_Descriptors_ThenFind()
    {
        var builder = new MessageCatalogBuilder();

        builder.Add(new MessageDescriptor(
            nameof(OrderCreatedIntegrationEvent),
            typeof(OrderCreatedIntegrationEvent),
            TransactionsJsonContext.Default.OrderCreatedIntegrationEvent));
        builder.Add(new MessageDescriptor(
            nameof(OrderCancelledIntegrationEvent),
            typeof(OrderCancelledIntegrationEvent),
            TransactionsJsonContext.Default.OrderCancelledIntegrationEvent));
        var catalog = builder.Build();

        await Assert.That(catalog.Find(nameof(OrderCreatedIntegrationEvent))).IsNotNull();
        await Assert.That(catalog.Find(nameof(OrderCancelledIntegrationEvent))).IsNotNull();
    }

    [Test]
    public async Task BuiltCatalog_DoesNotChangeWhenBuilderAddsMoreMessages()
    {
        var builder = new MessageCatalogBuilder();
        builder.Add(TransactionsJsonContext.Default.OrderCreatedIntegrationEvent);
        var catalog = builder.Build();

        builder.Add(TransactionsJsonContext.Default.OrderCancelledIntegrationEvent);

        await Assert.That(catalog.Find(nameof(OrderCreatedIntegrationEvent))).IsNotNull();
        await Assert.That(catalog.Find(nameof(OrderCancelledIntegrationEvent))).IsNull();
    }
}

// 活动监听是进程级共享面：批量路径与逐条路径共用 "Inbox Process" 操作名，
// 并行执行会让一个测试的 listener 捕获另一个测试的活动（状态描述串味）。
[TUnit.Core.NotInParallel]
public sealed class InboxProcessorTests
{
    [Test]
    public async Task TryProcessAsync_EmitsInboxProcessActivityWhenProcessed(CancellationToken cancellationToken)
    {
        using var listener = new RecordingActivityListener();
        var store = new RecordingInboxStore();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions
            {
                DefaultConsumerName = "orders",
                ProcessingTimeout = TimeSpan.FromSeconds(7)
            }),
            NullPalLogger<InboxProcessor>.Instance,
            TimeProvider.System);

        var processed = await processor.TryProcessAsync(
            "message-1",
            static (_, _) => ValueTask.CompletedTask,
            "payload",
            cancellationToken);

        var matching = listener.StoppedActivities.Where(a => a.OperationName == "Inbox Process").ToList();
        await Assert.That(matching).Count().IsGreaterThanOrEqualTo(1);
        var activity = matching.First(a =>
            (string?)a.GetTagItem("pal.inbox.result") == "processed" &&
            string.Equals(a.GetTagItem("pal.inbox.consumer") as string, "orders", StringComparison.Ordinal));
        await Assert.That(processed).IsTrue();
        await Assert.That(activity.GetTagItem("pal.inbox.consumer")).IsEqualTo("orders");
        // ITM-229: pal.inbox.message_id removed (high cardinality) — consumer tag already asserted above
        await Assert.That(activity.GetTagItem("pal.inbox.result")).IsEqualTo("processed");
    }

    [Test]
    public async Task TryProcessBatchAsync_ClaimsProcessesAndMarksInBatch(CancellationToken cancellationToken)
    {
        var store = new InMemoryInboxStore();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions
            {
                DefaultConsumerName = "orders",
                ProcessingTimeout = TimeSpan.FromMinutes(5)
            }),
            NullPalLogger<InboxProcessor>.Instance,
            TimeProvider.System);

        var handled = new List<string>();
        List<(string, string)> batch = [("m1", "one"), ("m2", "two"), ("m1", "duplicate")];

        var processed = await processor.TryProcessBatchAsync(
            "orders",
            batch,
            (message, _) =>
            {
                handled.Add(message);
                return ValueTask.CompletedTask;
            },
            cancellationToken);

        await Assert.That(processed).IsEqualTo(2);
        await Assert.That(string.Join(",", handled.OrderBy(static x => x, StringComparer.Ordinal)))
            .IsEqualTo("one,two");

        var again = await store.TryStartProcessingManyAsync(
            "orders", ["m1", "m2"], TimeProvider.System.GetUtcNow(),
            TimeSpan.FromMinutes(5), cancellationToken);
        await Assert.That(again).IsEmpty();
    }

    [Test]
    public async Task TryProcessBatchAsync_EmitsSkippedTagForAlreadyProcessedMessage(CancellationToken cancellationToken)
    {
        // 2026-10-21 R8 锁定：批量路径的 Inbox Process span 在批内存在跳过条目时
        // 带 pal.inbox.skipped（跳过量），与 usage.md 的 span 契约对齐。
        using var listener = new RecordingActivityListener();
        var store = new InMemoryInboxStore();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions
            {
                DefaultConsumerName = "orders",
                ProcessingTimeout = TimeSpan.FromMinutes(5)
            }),
            NullPalLogger<InboxProcessor>.Instance,
            TimeProvider.System);

        await processor.TryProcessAsync(
            "orders",
            "id-a",
            static (_, _) => ValueTask.CompletedTask,
            "payload",
            cancellationToken);

        List<(string, string)> batch = [("id-a", "already"), ("id-b", "fresh")];
        var processed = await processor.TryProcessBatchAsync(
            "orders",
            batch,
            static (_, _) => ValueTask.CompletedTask,
            cancellationToken);

        await Assert.That(processed).IsEqualTo(1);
        var activity = listener.StoppedActivities.First(a =>
            a.OperationName == "Inbox Process" && a.GetTagItem("pal.inbox.skipped") is not null);
        await Assert.That(activity.GetTagItem("pal.inbox.skipped")).IsEqualTo(1);
        await Assert.That(activity.GetTagItem("pal.inbox.result")).IsEqualTo("processed");
    }

    [Test]
    public async Task TryProcessAsync_MarkProcessedFailure_EmitsPendingConfirmationValue(CancellationToken cancellationToken)
    {
        // 2026-10-21 R8 锁定：handler 已成功但完成标记失败时，结果值固定为
        // processed-pending-confirmation（ITM-180：不得降级为可重试失败，否则重试
        // 会重放副作用），usage.md 的 span 契约必须包含该值。
        using var listener = new RecordingActivityListener();
        var store = new MarkProcessedFailingInboxStore();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions
            {
                DefaultConsumerName = "orders",
                ProcessingTimeout = TimeSpan.FromMinutes(5)
            }),
            NullPalLogger<InboxProcessor>.Instance,
            TimeProvider.System);

        var processed = await processor.TryProcessAsync(
            "orders",
            "message-1",
            static (_, _) => ValueTask.CompletedTask,
            "payload",
            cancellationToken);

        await Assert.That(processed).IsTrue();
        var activity = listener.StoppedActivities.First(a =>
            a.OperationName == "Inbox Process" &&
            string.Equals(a.GetTagItem("pal.inbox.result") as string, "processed-pending-confirmation", StringComparison.Ordinal));
        await Assert.That(activity.GetTagItem("pal.inbox.consumer")).IsEqualTo("orders");
    }

    [Test]
    public async Task TryProcessBatchAsync_HandlerFailureMarksFailedAndContinues(CancellationToken cancellationToken)
    {
        var store = new InMemoryInboxStore();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions
            {
                DefaultConsumerName = "orders",
                ProcessingTimeout = TimeSpan.FromMinutes(5)
            }),
            NullPalLogger<InboxProcessor>.Instance,
            TimeProvider.System);

        var attempted = new List<string>();
        List<(string, string)> batch = [("f1", "fail"), ("f2", "ok")];

        await Assert.That(async () => await processor.TryProcessBatchAsync(
            "orders",
            batch,
            (message, _) =>
            {
                attempted.Add(message);
                if (string.Equals(message, "fail", StringComparison.Ordinal))
                    throw new InvalidOperationException("boom");
                return ValueTask.CompletedTask;
            },
            cancellationToken)).Throws<AggregateException>();

        await Assert.That(string.Join(",", attempted)).IsEqualTo("fail,ok");

        var again = await store.TryStartProcessingManyAsync(
            "orders", ["f1", "f2"], TimeProvider.System.GetUtcNow(),
            TimeSpan.FromMinutes(5), cancellationToken);
        await Assert.That(again).Count().IsEqualTo(1);
        await Assert.That(again[0].MessageId).IsEqualTo("f1");
    }

    [Test]
    public async Task TryProcessBatchAsync_CancellationMarksAlreadySucceededMessages(CancellationToken cancellationToken)
    {
        // R11 F6 回归锁：批内后段 handler 抛 OCE 时，前段成功项必须在抛出前批量落库；
        // 原实现直接 throw，成功项滞留 Processing 至租约到期并再次执行副作用。
        var store = new InMemoryInboxStore();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions
            {
                DefaultConsumerName = "orders",
                ProcessingTimeout = TimeSpan.FromMinutes(5)
            }),
            NullPalLogger<InboxProcessor>.Instance,
            TimeProvider.System);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        List<(string, string)> batch = [("ok", "ok"), ("cancel", "cancel")];
        var calls = new List<string>();

        await Assert.That(async () => await processor.TryProcessBatchAsync(
            "orders",
            batch,
            (message, ct) =>
            {
                calls.Add(message);
                if (string.Equals(message, "cancel", StringComparison.Ordinal))
                {
                    cts.Cancel();
                    ct.ThrowIfCancellationRequested();
                }
                return ValueTask.CompletedTask;
            },
            cts.Token)).Throws<OperationCanceledException>();

        await Assert.That(string.Join(",", calls)).IsEqualTo("ok,cancel");

        // 成功项已标 Processed：再次处理必须幂等返回 false 且不再调用 handler。
        var replayed = false;
        var again = await processor.TryProcessAsync(
            "orders", "ok",
            (_, _) => { replayed = true; return ValueTask.CompletedTask; },
            "ok",
            CancellationToken.None);
        await Assert.That(again).IsFalse();
        await Assert.That(replayed).IsFalse();
    }

    [Test]
    public async Task InboxBatchConsumer_ProcessesBrokerBatchAndSkipsReplays(CancellationToken cancellationToken)
    {
        var store = new InMemoryInboxStore();
        var options = new InboxOptions
        {
            DefaultConsumerName = "orders",
            ProcessingTimeout = TimeSpan.FromMinutes(5)
        };
        var services = new ServiceCollection();
        services.AddSingleton<IInboxStore>(store);
        services.AddSingleton<IOptionsMonitor<InboxOptions>>(new FixedOptionsMonitor<InboxOptions>(options));
        services.AddSingleton<IPalLogger<InboxProcessor>>(NullPalLogger<InboxProcessor>.Instance);
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<InboxProcessor>();
        using var provider = services.BuildServiceProvider();

        var broker = new BatchingProbeBroker();
        var consumer = new InboxBatchConsumer<string>(
            broker,
            provider.GetRequiredService<IServiceScopeFactory>(),
            new FixedOptionsMonitor<InboxOptions>(options));

        var handled = new List<string>();
        var handledGate = new object();
        var firstThree = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fourth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var subscription = await consumer.StartAsync(
            (message, _) =>
            {
                lock (handledGate)
                {
                    handled.Add(message);
                    if (handled.Count == 3)
                        firstThree.TrySetResult();
                    if (string.Equals(message, "four", StringComparison.Ordinal))
                        fourth.TrySetResult();
                }
                return ValueTask.CompletedTask;
            },
            maxBatchSize: 8,
            maxDelay: TimeSpan.FromMilliseconds(20),
            ct: cancellationToken);

        await broker.PushAsync("one", "id-1", cancellationToken);
        await broker.PushAsync("two", "id-2", cancellationToken);
        await broker.PushAsync("three", "id-3", cancellationToken);
        await firstThree.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

        // 重投前三条 + 一条新消息：同一批内前三条被 Inbox 认领拒绝，只有新消息进入 handler。
        await broker.PushAsync("one", "id-1", cancellationToken);
        await broker.PushAsync("two", "id-2", cancellationToken);
        await broker.PushAsync("three", "id-3", cancellationToken);
        await broker.PushAsync("four", "id-4", cancellationToken);
        await fourth.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

        string joined;
        lock (handledGate)
        {
            joined = string.Join(",", handled.OrderBy(static x => x, StringComparer.Ordinal));
        }
        await Assert.That(joined).IsEqualTo("four,one,three,two");

        var replay = await store.TryStartProcessingManyAsync(
            "orders", ["id-1", "id-2", "id-3", "id-4"], TimeProvider.System.GetUtcNow(),
            TimeSpan.FromMinutes(5), cancellationToken);
        await Assert.That(replay).IsEmpty();
    }

    [Test]
    public async Task TryProcessAsync_EmitsInboxProcessActivityWhenSkipped(CancellationToken cancellationToken)
    {
        using var listener = new RecordingActivityListener();
        var store = new DuplicateAwareInboxStore();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions()),
            NullPalLogger<InboxProcessor>.Instance,
            TimeProvider.System);
        await processor.TryProcessAsync(
            "orders",
            "message-1",
            static (_, _) => ValueTask.CompletedTask,
            "payload",
            cancellationToken);

        var skipped = await processor.TryProcessAsync(
            "orders",
            "message-1",
            static (_, _) => ValueTask.CompletedTask,
            "payload",
            cancellationToken);

        var matching = listener.StoppedActivities.Where(a =>
            a.OperationName == "Inbox Process" &&
            string.Equals(a.GetTagItem("pal.inbox.result") as string, "skipped", StringComparison.Ordinal) &&
            string.Equals(a.GetTagItem("pal.inbox.consumer") as string, "orders", StringComparison.Ordinal)).ToList();
        await Assert.That(matching).Count().IsGreaterThanOrEqualTo(1);
        var activity = matching.First();
        await Assert.That(skipped).IsFalse();
        await Assert.That(activity.GetTagItem("pal.inbox.consumer")).IsEqualTo("orders");
        // ITM-229: pal.inbox.message_id removed (high cardinality) — consumer tag already asserted above
    }

    // 指标断言依赖进程级 Meter 广播——串行运行以独占测量流，精确计数不被并行测试污染
    [Test]
    [NotInParallel]
    public async Task TryProcessAsync_RecordsInboxProcessedMetric(CancellationToken cancellationToken)
    {
        using var listener = new RecordingMeterListener("paldd.inbox.processed");
        var store = new RecordingInboxStore();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions()),
            NullPalLogger<InboxProcessor>.Instance,
            TimeProvider.System);

        await processor.TryProcessAsync(
            "orders",
            "message-1",
            static (_, _) => ValueTask.CompletedTask,
            "payload",
            cancellationToken);

        await Assert.That(listener.Measurements).Count().IsEqualTo(1);
    }

    // 指标断言依赖进程级 Meter 广播——串行运行以独占测量流，精确计数不被并行测试污染
    [Test]
    [NotInParallel]
    public async Task TryProcessAsync_RecordsInboxSkippedMetric(CancellationToken cancellationToken)
    {
        using var listener = new RecordingMeterListener("paldd.inbox.skipped");
        var store = new DuplicateAwareInboxStore();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions()),
            NullPalLogger<InboxProcessor>.Instance,
            TimeProvider.System);
        await processor.TryProcessAsync(
            "orders",
            "message-1",
            static (_, _) => ValueTask.CompletedTask,
            "payload",
            cancellationToken);

        await processor.TryProcessAsync(
            "orders",
            "message-1",
            static (_, _) => ValueTask.CompletedTask,
            "payload",
            cancellationToken);

        await Assert.That(listener.Measurements).Count().IsEqualTo(1);
    }

    // 指标断言依赖进程级 Meter 广播——串行运行以独占测量流，精确计数不被并行测试污染
    [Test]
    [NotInParallel]
    public async Task TryProcessAsync_RecordsInboxFailedMetric(CancellationToken cancellationToken)
    {
        using var listener = new RecordingMeterListener("paldd.inbox.failed");
        var store = new FailingAwareInboxStore();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions()),
            NullPalLogger<InboxProcessor>.Instance,
            TimeProvider.System);

        await Assert.That(async () => await processor.TryProcessAsync(
                "orders",
                "message-1",
                static (_, _) => throw new InvalidOperationException("handler failed"),
                "payload",
                cancellationToken)).Throws<InvalidOperationException>();

        await Assert.That(listener.Measurements).Count().IsEqualTo(1);
    }

    [Test]
    public async Task TryProcessAsync_WhenHandlerFails_MarksActivityAsError(CancellationToken cancellationToken)
    {
        using var listener = new RecordingActivityListener();
        var store = new FailingAwareInboxStore();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions()),
            NullPalLogger<InboxProcessor>.Instance,
            TimeProvider.System);

        var exception = await Assert.That(async () => await processor.TryProcessAsync(
                "orders",
                "message-1",
                static (_, _) => throw new InvalidOperationException("handler failed"),
                "payload",
                cancellationToken)).Throws<InvalidOperationException>();

        var matching = listener.StoppedActivities.Where(a => a.OperationName == "Inbox Process").ToList();
        await Assert.That(matching).Count().IsGreaterThanOrEqualTo(1);
        var activity = matching.First(a =>
            (string?)a.GetTagItem("pal.inbox.result") == "failed" &&
            string.Equals(a.GetTagItem("pal.inbox.consumer") as string, "orders", StringComparison.Ordinal));
        await Assert.That(exception!.Message).IsEqualTo("handler failed");
        await Assert.That(activity.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(activity.StatusDescription).Contains("handler failed");
        await Assert.That(activity.GetTagItem("pal.inbox.result")).IsEqualTo("failed");
    }

    [Test]
    public async Task TryProcessAsync_UsesConfiguredDefaultConsumerAndProcessingTimeout()
    {
        var store = new RecordingInboxStore();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions
            {
                DefaultConsumerName = "orders",
                ProcessingTimeout = TimeSpan.FromSeconds(7)
            }),
            NullPalLogger<InboxProcessor>.Instance,
            TimeProvider.System);

        var handled = false;
        var processed = await processor.TryProcessAsync(
            "message-1",
            (string message, CancellationToken _) =>
            {
                handled = message == "payload";
                return ValueTask.CompletedTask;
            },
            "payload");

        await Assert.That(processed).IsTrue();
        await Assert.That(handled).IsTrue();
        await Assert.That(store.ConsumerName).IsEqualTo("orders");
        await Assert.That(store.MessageId).IsEqualTo("message-1");
        await Assert.That(store.ProcessingTimeout).IsEqualTo(TimeSpan.FromSeconds(7));
        await Assert.That(store.MarkProcessedCalled).IsTrue();
    }

    [Test]
    public async Task IdempotentMessageConsumer_SkipsDuplicateMessage(CancellationToken cancellationToken)
    {
        var store = new DuplicateAwareInboxStore();
        var inbox = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions()),
            NullPalLogger<InboxProcessor>.Instance,
            TimeProvider.System);
        var calls = 0;

        var first = await inbox.TryProcessAsync(
            "order-projection",
            "message-1",
            (string payload, CancellationToken _) =>
            {
                calls++;
                return ValueTask.CompletedTask;
            },
            "payload",
            cancellationToken);

        var second = await inbox.TryProcessAsync(
            "order-projection",
            "message-1",
            (string payload, CancellationToken _) =>
            {
                calls++;
                return ValueTask.CompletedTask;
            },
            "payload",
            cancellationToken);

        await Assert.That(first).IsTrue();
        await Assert.That(second).IsFalse();
        await Assert.That(calls).IsEqualTo(1);
    }

    // EPSL 地毯审计 2026-10-11 A-2：逐消息日志关闭时，成功/跳过两条消费热路径
    // 不得调用日志方法（调用点插值字符串在调用前已求值，禁用态也挡不住每消息
    // ~150-250B 分配）——锁定 IsEnabled 守卫（旧码无守卫，本测试红）。
    // 2026-11-26 性能轮：两条逐消息日志由 Information 降为 Debug（每条实测省 0.8~1.4 µs
    // 与约 500 B）。本测试随之锁定 Debug 级守卫，并同步断言 Information 计数为零
    // （降级后热路径不得再用 Information）。
    [Test]
    public async Task TryProcessAsync_DisabledPerMessageLog_SkipsLogCallsOnHotPaths()
    {
        var logger = new LevelGatedLogger(informationEnabled: false, debugEnabled: false);
        var store = new DuplicateAwareInboxStore();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions()),
            logger,
            TimeProvider.System);

        // 成功路径（首投）+ 跳过路径（重复投递）各一条
        await processor.TryProcessAsync("orders", "message-1", static (_, _) => ValueTask.CompletedTask, "payload", CancellationToken.None);
        await processor.TryProcessAsync("orders", "message-1", static (_, _) => ValueTask.CompletedTask, "payload", CancellationToken.None);

        await Assert.That(logger.DebugCount).IsEqualTo(0);
        await Assert.That(logger.InformationCount).IsEqualTo(0);
    }

    [Test]
    public async Task TryProcessAsync_EnabledDebugLog_StillLogsBothPaths()
    {
        // 行为锁定对照（2026-11-26）：逐消息日志降为 Debug 后，启用态仍成功与跳过各一条
        // ——IsEnabled(Debug) 守卫不得吞掉启用态日志。
        var logger = new LevelGatedLogger(debugEnabled: true);
        var store = new DuplicateAwareInboxStore();
        var processor = new InboxProcessor(
            store,
            new FixedOptionsMonitor<InboxOptions>(new InboxOptions()),
            logger,
            TimeProvider.System);

        await processor.TryProcessAsync("orders", "message-1", static (_, _) => ValueTask.CompletedTask, "payload", CancellationToken.None);
        await processor.TryProcessAsync("orders", "message-1", static (_, _) => ValueTask.CompletedTask, "payload", CancellationToken.None);

        await Assert.That(logger.DebugCount).IsEqualTo(2);
    }

    private sealed class RecordingInboxStore : IInboxStore
    {
        private InboxMessage? _message;

        public string? ConsumerName { get; private set; }
        public string? MessageId { get; private set; }
        public TimeSpan ProcessingTimeout { get; private set; }
        public bool MarkProcessedCalled { get; private set; }

        public ValueTask<InboxMessage?> TryStartProcessingAsync(
            string consumerName,
            string messageId,
            DateTimeOffset now,
            TimeSpan processingTimeout,
            CancellationToken ct)
        {
            ConsumerName = consumerName;
            MessageId = messageId;
            ProcessingTimeout = processingTimeout;
            _message = new InboxMessage
            {
                ConsumerName = consumerName,
                MessageId = messageId,
                Status = InboxStatus.Processing,
                ProcessingStartedAt = now,
                Attempts = 1
            };
            return ValueTask.FromResult<InboxMessage?>(_message);
        }

        public async ValueTask MarkProcessedAsync(InboxMessage message, DateTimeOffset processedAt, CancellationToken ct)
        {
            await Assert.That(message).IsSameReferenceAs(_message);
            MarkProcessedCalled = true;
            message.Status = InboxStatus.Processed;
            message.ProcessedAt = processedAt;
        }

        public ValueTask MarkFailedAsync(InboxMessage message, string failureReason, CancellationToken ct)
            => throw new InvalidOperationException("The handler should not fail in this test.");

        // 批次 C 读侧方法：单消息录制替身，状态即该消息的当前状态——如实过滤。
        public ValueTask<IReadOnlyList<InboxMessage>> GetByStatusAsync(
            InboxStatus status, int maxCount, CancellationToken ct = default)
            => ValueTask.FromResult<IReadOnlyList<InboxMessage>>(
                _message is not null && _message.Status == status ? [_message] : []);
    }

    private sealed class DuplicateAwareInboxStore : IInboxStore
    {
        private readonly HashSet<(string ConsumerName, string MessageId)> _processed = [];

        public ValueTask<InboxMessage?> TryStartProcessingAsync(
            string consumerName,
            string messageId,
            DateTimeOffset now,
            TimeSpan processingTimeout,
            CancellationToken ct)
        {
            if (_processed.Contains((consumerName, messageId)))
                return ValueTask.FromResult<InboxMessage?>(null);

            return ValueTask.FromResult<InboxMessage?>(new InboxMessage
            {
                ConsumerName = consumerName,
                MessageId = messageId,
                Status = InboxStatus.Processing,
                ReceivedAt = now,
                ProcessingStartedAt = now,
                Attempts = 1
            });
        }

        public ValueTask MarkProcessedAsync(InboxMessage message, DateTimeOffset processedAt, CancellationToken ct)
        {
            _processed.Add((message.ConsumerName, message.MessageId));
            message.Status = InboxStatus.Processed;
            message.ProcessedAt = processedAt;
            return ValueTask.CompletedTask;
        }

        public ValueTask MarkFailedAsync(InboxMessage message, string failureReason, CancellationToken ct)
            => throw new InvalidOperationException("The handler should not fail in this test.");

        // 批次 C 读侧方法：本替身只保留「已处理」的键集合、不保留消息对象，
        // 无法按状态列举——返回空即实况（非静默假数据：本就不持有可列举的行）。
        public ValueTask<IReadOnlyList<InboxMessage>> GetByStatusAsync(
            InboxStatus status, int maxCount, CancellationToken ct = default)
            => ValueTask.FromResult<IReadOnlyList<InboxMessage>>([]);
    }

    /// <summary>handler 成功但 MarkProcessed 失败的存储——驱动 pending-confirmation 路径。</summary>
    private sealed class MarkProcessedFailingInboxStore : IInboxStore
    {
        public ValueTask<InboxMessage?> TryStartProcessingAsync(
            string consumerName,
            string messageId,
            DateTimeOffset now,
            TimeSpan processingTimeout,
            CancellationToken ct)
            => ValueTask.FromResult<InboxMessage?>(new InboxMessage
            {
                ConsumerName = consumerName,
                MessageId = messageId,
                Status = InboxStatus.Processing,
                ReceivedAt = now,
                ProcessingStartedAt = now,
                Attempts = 1
            });

        public ValueTask MarkProcessedAsync(InboxMessage message, DateTimeOffset processedAt, CancellationToken ct)
            => throw new InvalidOperationException("MarkProcessed failed after a successful handler.");

        public ValueTask MarkFailedAsync(InboxMessage message, string failureReason, CancellationToken ct)
            => throw new InvalidOperationException("The handler succeeded; MarkFailed must not be called.");

        // 批次 C 读侧方法：本替身不持久化（每次认领新建），无状态可查——返回空即实况。
        public ValueTask<IReadOnlyList<InboxMessage>> GetByStatusAsync(
            InboxStatus status, int maxCount, CancellationToken ct = default)
            => ValueTask.FromResult<IReadOnlyList<InboxMessage>>([]);
    }

    private sealed class FailingAwareInboxStore : IInboxStore
    {
        private InboxMessage? _message;

        public ValueTask<InboxMessage?> TryStartProcessingAsync(
            string consumerName,
            string messageId,
            DateTimeOffset now,
            TimeSpan processingTimeout,
            CancellationToken ct)
        {
            _message = new InboxMessage
            {
                ConsumerName = consumerName,
                MessageId = messageId,
                Status = InboxStatus.Processing,
                ReceivedAt = now,
                ProcessingStartedAt = now,
                Attempts = 1
            };
            return ValueTask.FromResult<InboxMessage?>(_message);
        }

        public ValueTask MarkProcessedAsync(InboxMessage message, DateTimeOffset processedAt, CancellationToken ct)
            => throw new InvalidOperationException("The handler should fail in this test.");

        public async ValueTask MarkFailedAsync(InboxMessage message, string failureReason, CancellationToken ct)
        {
            await Assert.That(message).IsSameReferenceAs(_message);
            message.Status = InboxStatus.Failed;
            message.LastError = failureReason;
        }

        // 批次 C 读侧方法：单消息替身，状态即该消息的当前状态——如实过滤。
        public ValueTask<IReadOnlyList<InboxMessage>> GetByStatusAsync(
            InboxStatus status, int maxCount, CancellationToken ct = default)
            => ValueTask.FromResult<IReadOnlyList<InboxMessage>>(
                _message is not null && _message.Status == status ? [_message] : []);
    }

    /// <summary>级别可开关的间谍日志器——逐消息日志守卫测试专用（未显式关闭的级别恒启用）。</summary>
    private sealed class LevelGatedLogger(bool informationEnabled = true, bool debugEnabled = true) : IPalLogger<InboxProcessor>
    {
        public int InformationCount { get; private set; }

        public int DebugCount { get; private set; }

        public void Debug(string message) => DebugCount++;
        public void Information(string message) => InformationCount++;
        public void Warning(string message) { }
        public void Error(Exception ex, string message) { }
        public bool IsEnabled(LogLevel level) => level switch
        {
            LogLevel.Information => informationEnabled,
            LogLevel.Debug => debugEnabled,
            _ => true,
        };
    }

    /// <summary>可推送带消息 ID 的订阅探针——驱动 InboxBatchConsumer 的真实组批泵路径。</summary>
    private sealed class BatchingProbeBroker : IMessageBroker
    {
        private Func<string, MessageConsumeContext?, CancellationToken, ValueTask>? _handler;

        public ValueTask<IAsyncDisposable> SubscribeAsync<T>(
            Func<T, MessageConsumeContext?, CancellationToken, ValueTask> handler,
            CancellationToken ct = default)
        {
            if (typeof(T) != typeof(string))
                throw new InvalidOperationException($"BatchingProbeBroker cannot subscribe {typeof(T).Name}.");
            _handler = (Func<string, MessageConsumeContext?, CancellationToken, ValueTask>)(object)handler;
            return new ValueTask<IAsyncDisposable>(NoopSubscription.Instance);
        }

        public ValueTask<IAsyncDisposable> SubscribeAsync<T>(
            Func<T, CancellationToken, ValueTask> handler,
            CancellationToken ct = default)
            => SubscribeAsync<T>((message, _, token) => handler(message, token), ct);

        public async ValueTask PushAsync(string message, string messageId, CancellationToken ct)
        {
            var handler = _handler ?? throw new InvalidOperationException("No subscription registered.");
            await handler(
                message,
                MessageConsumeContext.FromHeaders(null, null, messageId),
                ct).ConfigureAwait(false);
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

    private sealed class NoopSubscription : IAsyncDisposable
    {
        public static readonly NoopSubscription Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

// SagaState

public sealed class OrderSagaState : SagaState
{
    public Guid OrderId { get; set; }
    public decimal Amount { get; set; }
}

public sealed class SagaStateTests
{
    [Test]
    public async Task NewState_HasDefaultValues()
    {
        var state = new OrderSagaState();

        await Assert.That(state.SagaId).IsNotEqualTo(Guid.Empty);
        await Assert.That(state.CurrentState).IsEqualTo("Initial");
        await Assert.That(state.Status).IsEqualTo(SagaStatus.Active);
        await Assert.That(state.CompletedAt).IsNull();
        await Assert.That(state.Version).IsEqualTo(0);
        await Assert.That(state.Error).IsNull();
        await Assert.That(state.ExecutedStepKeys).IsEmpty();
    }

    [Test]
    public async Task State_CanTransition()
    {
        var state = new OrderSagaState();
        state.CurrentState = "Processing";
        state.Version = 1;

        await Assert.That(state.CurrentState).IsEqualTo("Processing");
        await Assert.That(state.Version).IsEqualTo(1);
    }

    [Test]
    public async Task State_CanBeCompleted()
    {
        var state = new OrderSagaState
        {
            Status = SagaStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow
        };

        await Assert.That(state.Status).IsEqualTo(SagaStatus.Completed);
        await Assert.That(state.CompletedAt).IsNotNull();
    }
}

public sealed class SagaTimeoutProcessorTests
{
    [Test]
    public async Task CheckTimeoutsAsync_UsesConfiguredBatchSize()
    {
        var store = new RecordingSagaStateStore();
        var processor = new SagaTimeoutProcessor<OrderSagaState>(
            store,
            new OrderFulfillmentSaga(),
            NullPalLogger<SagaTimeoutProcessor<OrderSagaState>>.Instance,
            new FixedOptionsMonitor<SagaProcessorOptions>(new SagaProcessorOptions
            {
                TimeoutScanBatchSize = 17
            }),
            TimeProvider.System);

        await processor.CheckTimeoutsAsync(CancellationToken.None);

        await Assert.That(store.BatchSize).IsEqualTo(17);
    }

    // 指标断言依赖进程级 Meter 广播——串行运行以独占测量流，精确计数不被并行测试污染
    [Test]
    [NotInParallel]
    public async Task CheckTimeoutsAsync_RecordsSagaCompensatedMetric()
    {
        using var listener = new RecordingMeterListener("paldd.saga.compensated");
        var state = new OrderSagaState
        {
            CurrentState = "Waiting"
        };
        state.StepStartedAt["Waiting|OrderPlacedSagaEvent"] = DateTimeOffset.UnixEpoch;
        // 2026-11-07 审计 P2-A：补偿必须有已执行步骤才落 RunAsync 计数点。原 state 无
        // ExecutedStepKeys（targets 为空，RunAsync 直接返回），修复前靠 LogTerminalResult
        // 的补偿成功分支兜底计数 1；该分支移除后此处补步骤键，由 RunAsync 单一发射。
        state.ExecutedStepKeys.Add("Waiting|OrderPlacedSagaEvent");
        var store = new RecordingSagaStateStore([state]);
        var processor = new SagaTimeoutProcessor<OrderSagaState>(
            store,
            new TimedOutSaga(),
            NullPalLogger<SagaTimeoutProcessor<OrderSagaState>>.Instance,
            new FixedOptionsMonitor<SagaProcessorOptions>(new SagaProcessorOptions()),
            TimeProvider.System);

        await processor.CheckTimeoutsAsync(CancellationToken.None);

        await Assert.That(listener.Measurements).Count().IsEqualTo(1);
    }

    [Test]
    public async Task CheckTimeoutsAsync_RecordsCompensationFailedStatus()
    {
        var state = new OrderSagaState
        {
            CurrentState = "Waiting"
        };
        state.StepStartedAt["Waiting|OrderPlacedSagaEvent"] = DateTimeOffset.UnixEpoch;
        state.ExecutedStepKeys.Add("Waiting|OrderPlacedSagaEvent");
        var store = new RecordingSagaStateStore([state]);
        var processor = new SagaTimeoutProcessor<OrderSagaState>(
            store,
            new CompensationFailureSaga(),
            NullPalLogger<SagaTimeoutProcessor<OrderSagaState>>.Instance,
            new FixedOptionsMonitor<SagaProcessorOptions>(new SagaProcessorOptions()),
            TimeProvider.System);

        await processor.CheckTimeoutsAsync(CancellationToken.None);

        await Assert.That(state.Status).IsEqualTo(SagaStatus.CompensationFailed);
        await Assert.That(state.CurrentState).IsEqualTo("CompensationFailed");
        await Assert.That(state.Error).IsNotNull();
        await Assert.That(state.ErrorAt).IsNotNull();
    }

    // v43 P2 语义矩阵测试：E1-P2 场景——AWD 中断态 + 同状态已成功普通步骤的残留
    // 时间戳超期，不得触发兜底补偿（中断态显式无限等待契约；修复前 IsTimedOut 命中
    // "早已成功"的步骤 A 导致中断被回滚）
    [Test]
    public async Task CheckTimeoutsAsync_AwdWithCompletedStepResidualTimestamp_NotCompensated()
    {
        var state = new OrderSagaState
        {
            CurrentState = "Waiting",
            Status = SagaStatus.AwaitingHumanDecision
        };
        // 步骤 A 已成功执行（ExecutedStepKeys 在案）+ 残留时间戳超期
        state.StepStartedAt["Waiting|OrderPlacedSagaEvent"] = DateTimeOffset.UnixEpoch;
        state.ExecutedStepKeys.Add("Waiting|OrderPlacedSagaEvent");
        var store = new RecordingSagaStateStore([state]);
        var processor = new SagaTimeoutProcessor<OrderSagaState>(
            store,
            new TimedOutSaga(), // 步骤 A 配 Timeout=1s（超期）
            NullPalLogger<SagaTimeoutProcessor<OrderSagaState>>.Instance,
            new FixedOptionsMonitor<SagaProcessorOptions>(new SagaProcessorOptions()),
            TimeProvider.System);

        await processor.CheckTimeoutsAsync(CancellationToken.None);

        // AWD 显式无限等待：残留时间戳不触发兜底补偿
        await Assert.That(state.Status).IsEqualTo(SagaStatus.AwaitingHumanDecision);
    }

    // v44 P3：测试矩阵第三条件固化——AWD 态 + InterruptStep 自带 Timeout + 时间戳已记录
    // （但未进 ExecutedStepKeys——中断步骤无成功完成）→ 排除判据第三条件（非 Interrupt）
    // 为真 → 仍触发超时补偿（三十四轮"人工决策失踪由 Timeout 兜底回滚"设计场景）。
    // 若未来判据被误简化为两条件（去掉 DispatchKind 腿），本测试红——防 HITL 决策失踪
    // 不再被超时回滚的回归
    [Test]
    public async Task CheckTimeoutsAsync_AwdInterruptStepWithTimeout_StillCompensated_EvenAfterRecording()
    {
        var state = new OrderSagaState
        {
            CurrentState = "Waiting",
            Status = SagaStatus.AwaitingHumanDecision
        };
        state.StepStartedAt["Waiting|OrderPlacedSagaEvent"] = DateTimeOffset.UnixEpoch;
        state.ExecutedStepKeys.Add("Waiting|OrderPlacedSagaEvent"); // 与 v43 排除判据交互：AWD+已记录
        var store = new RecordingSagaStateStore([state]);
        var processor = new SagaTimeoutProcessor<OrderSagaState>(
            store,
            new TimedOutInterruptSaga(),
            NullPalLogger<SagaTimeoutProcessor<OrderSagaState>>.Instance,
            new FixedOptionsMonitor<SagaProcessorOptions>(new SagaProcessorOptions()),
            TimeProvider.System);

        await processor.CheckTimeoutsAsync(CancellationToken.None);

        await Assert.That(state.Status).IsEqualTo(SagaStatus.Compensated);
        // InterruptStep 无自定义补偿委托——CurrentState 由 SagaCompensation 默认置 "Compensated"
        await Assert.That(state.CurrentState).IsEqualTo("Compensated");
    }

    [Test]
    public async Task CheckTimeoutsAsync_InterruptedSaga_WithExpiredStepTimeout_IsCompensated()
    {
        // 回归（三十四轮）：AwaitingHumanDecision 中断态 + 已配置步骤 Timeout 且超期时，
        // CheckTimeoutsAsync 扫描应命中 IsTimedOut 并补偿——此前扫描集只含 Active，
        // 中断态永不超时，人工决策失踪即永久滞留。
        var state = new OrderSagaState
        {
            CurrentState = "Waiting",
            Status = SagaStatus.AwaitingHumanDecision
        };
        state.StepStartedAt["Waiting|OrderPlacedSagaEvent"] = DateTimeOffset.UnixEpoch;
        var store = new RecordingSagaStateStore([state]);
        var processor = new SagaTimeoutProcessor<OrderSagaState>(
            store,
            new TimedOutSaga(),
            NullPalLogger<SagaTimeoutProcessor<OrderSagaState>>.Instance,
            new FixedOptionsMonitor<SagaProcessorOptions>(new SagaProcessorOptions()),
            TimeProvider.System);

        await processor.CheckTimeoutsAsync(CancellationToken.None);

        await Assert.That(state.Status).IsEqualTo(SagaStatus.Compensated);
        await Assert.That(state.CurrentState).IsEqualTo("Compensated");
    }

    [Test]
    public async Task CheckTimeoutsAsync_InterruptedSaga_WithoutStepTimeout_StaysInterrupted()
    {
        // 契约回归（三十四轮）：未配置步骤 Timeout 的中断态 = 显式无限等待——
        // 纳入扫描（租约获取/释放）但 IsTimedOut 不命中，状态不变
        var state = new OrderSagaState
        {
            CurrentState = "Waiting",
            Status = SagaStatus.AwaitingHumanDecision
        };
        var store = new RecordingSagaStateStore([state]);
        var processor = new SagaTimeoutProcessor<OrderSagaState>(
            store,
            new OrderFulfillmentSaga(), // 无 Timeout 配置的 Saga（IsTimedOut 恒 false）
            NullPalLogger<SagaTimeoutProcessor<OrderSagaState>>.Instance,
            new FixedOptionsMonitor<SagaProcessorOptions>(new SagaProcessorOptions()),
            TimeProvider.System);

        await processor.CheckTimeoutsAsync(CancellationToken.None);

        await Assert.That(state.Status).IsEqualTo(SagaStatus.AwaitingHumanDecision);
    }

    [Test]
    public async Task CheckTimeoutsAsync_CancellationDuringBatch_FlushesEarlierCompensatedTerminal()
    {
        // R11 F7 回归锁：批内第二个 saga 补偿抛 OCE 时，第一个已补偿 saga 的终态必须
        // 在抛出前落库；原实现直接 throw，循环后的 flush 不可达。
        // T0-02（2026-12-12 审计）语义变更：OCE 来自补偿动作自身而外部令牌未取消，
        // 不再当关停逃逸——现在按补偿失败收集（AggregateException 落单条 Saga 失败日志），
        // CheckTimeoutsAsync 正常完成。本用例的「第一个终态必须落库」断言保持不变。
        var first = new OrderSagaState { CurrentState = "Waiting" };
        first.StepStartedAt["Waiting|OrderPlacedSagaEvent"] = DateTimeOffset.UnixEpoch;
        first.ExecutedStepKeys.Add("Waiting|OrderPlacedSagaEvent");
        var second = new OrderSagaState { CurrentState = "Waiting", Error = "cancel" };
        second.StepStartedAt["Waiting|OrderPlacedSagaEvent"] = DateTimeOffset.UnixEpoch;
        second.ExecutedStepKeys.Add("Waiting|OrderPlacedSagaEvent");
        var store = new RecordingSagaStateStore([first, second]);
        var processor = new SagaTimeoutProcessor<OrderSagaState>(
            store,
            new CancelOnSecondCompensationSaga(),
            NullPalLogger<SagaTimeoutProcessor<OrderSagaState>>.Instance,
            new FixedOptionsMonitor<SagaProcessorOptions>(new SagaProcessorOptions()),
            TimeProvider.System);

        await processor.CheckTimeoutsAsync(CancellationToken.None);

        await Assert.That(store.SavedTerminals.Any(s => s.SagaId == first.SagaId && s.Status == SagaStatus.Compensated)).IsTrue();
        // 第二个 saga 的 OCE 路径只落租约释放（Active），不得被误标补偿终态。
        await Assert.That(store.SavedTerminals.Any(s => s.SagaId == second.SagaId && s.Status == SagaStatus.Compensated)).IsFalse();
    }

    [Test]
    public async Task ProcessEventAsync_TimeoutMaxValue_DoesNotOverflowAndWritesSentinel()
    {
        // R13 F2 回归锁：Timeout=TimeSpan.MaxValue（"永不过期"写法）通过注册期校验，
        // 但 startedAt + Timeout 溢出会抛 AOOR，步骤永不执行；修复后按"永不到期"处理，
        // NextCheckAt 写哨兵（MySQL DATETIME(6) 可存）。
        var state = new OrderSagaState { CurrentState = "Waiting" };

        var result = await new MaxValueTimeoutSaga().ProcessEventAsync(state, new OrderPlacedSagaEvent());

        await Assert.That(result.ExecutedStepKeys).Contains("Waiting|OrderPlacedSagaEvent");
        await Assert.That(result.NextCheckAt).IsEqualTo(SagaState.NoPendingTimeout);
    }

    private sealed class MaxValueTimeoutSaga : Saga<OrderSagaState>
    {
        public MaxValueTimeoutSaga()
        {
            When("Waiting", typeof(OrderPlacedSagaEvent), new SagaStep(
                "WaitForPayment",
                (state, evt, ct) => ValueTask.FromResult(state),
                null,
                TimeSpan.MaxValue));
        }
    }

    [Test]
    public async Task CheckTimeoutsAsync_BackfillSaveThrowsOce_StillFlushesCompensatedTerminal()
    {
        // R13 F3 回归锁：回填 SaveManyAsync 抛 OCE（DB 超时映射）时，已补偿 saga 的终态
        // 与租约释放必须仍然落库；原实现让 OCE 从 FlushBackfillAsync 逃逸，跳过后置冲刷。
        var state = new OrderSagaState { CurrentState = "Waiting" };
        state.StepStartedAt["Waiting|OrderPlacedSagaEvent"] = DateTimeOffset.UnixEpoch;
        state.ExecutedStepKeys.Add("Waiting|OrderPlacedSagaEvent");
        var store = new BackfillOceSagaStateStore([state]);
        var processor = new SagaTimeoutProcessor<OrderSagaState>(
            store,
            new TimedOutSaga(),
            NullPalLogger<SagaTimeoutProcessor<OrderSagaState>>.Instance,
            new FixedOptionsMonitor<SagaProcessorOptions>(new SagaProcessorOptions()),
            TimeProvider.System);

        await processor.CheckTimeoutsAsync(CancellationToken.None);

        await Assert.That(store.SavedTerminals.Any(s => s.SagaId == state.SagaId && s.Status == SagaStatus.Compensated)).IsTrue();
    }

    /// <summary>R13 F3：带到期过滤与批量能力的存储；SaveManyAsync 首次（回填）抛 OCE。</summary>
    private sealed class BackfillOceSagaStateStore(IReadOnlyList<OrderSagaState> states)
        : ISagaBatchStateStore<OrderSagaState>, IDueTimeSagaStore<OrderSagaState>, ISagaLeaseBatchStore<OrderSagaState>
    {
        private bool _thrown;

        public List<(PalUlid SagaId, SagaStatus Status)> SavedTerminals { get; } = [];

        public ValueTask<IReadOnlyList<OrderSagaState>> GetActiveSagasAsync(int batchSize, CancellationToken ct)
            => ValueTask.FromResult(states);

        public ValueTask<IReadOnlyList<OrderSagaState>> LeaseActiveSagasAsync(
            string owner, TimeSpan leaseDuration, int batchSize, CancellationToken ct)
            => ValueTask.FromResult(states);

        public ValueTask<IReadOnlyList<OrderSagaState>> LeaseDueSagasAsync(
            string owner, TimeSpan leaseDuration, int batchSize, DateTimeOffset now, CancellationToken ct)
            => ValueTask.FromResult(states);

        public ValueTask<OrderSagaState?> GetByIdAsync(PalUlid sagaId, CancellationToken ct)
            => ValueTask.FromResult<OrderSagaState?>(null);

        // 批次 B：读侧方法，本组用例不消费——按状态过滤返回空。
        public ValueTask<IReadOnlyList<OrderSagaState>> GetByStatusAsync(
            SagaStatus status, int maxCount, CancellationToken ct = default)
            => ValueTask.FromResult<IReadOnlyList<OrderSagaState>>([]);

        public ValueTask<int> SaveChangesAsync(OrderSagaState state, CancellationToken ct)
        {
            SavedTerminals.Add((state.SagaId, state.Status));
            return ValueTask.FromResult(1);
        }

        public ValueTask<int> AdvanceNextCheckAtAsync(string owner, IReadOnlyList<OrderSagaState> sagas, CancellationToken ct)
            => ValueTask.FromResult(sagas.Count);

        public ValueTask<IReadOnlyList<int>> SaveManyAsync(IReadOnlyList<OrderSagaState> sagas, CancellationToken ct)
        {
            if (!_thrown)
            {
                _thrown = true;
                throw new OperationCanceledException("simulated DB timeout mapped to OCE");
            }

            foreach (var saga in sagas)
                SavedTerminals.Add((saga.SagaId, saga.Status));
            return ValueTask.FromResult<IReadOnlyList<int>>(sagas.Select(static _ => 1).ToArray());
        }

        public ValueTask<int> ReleaseLeasesAsync(string owner, IReadOnlyList<OrderSagaState> sagas, CancellationToken ct)
            => ValueTask.FromResult(sagas.Count);
    }

    internal sealed class RecordingSagaStateStore(IReadOnlyList<OrderSagaState>? states = null)
        : ISagaStateStore<OrderSagaState>
    {
        public int BatchSize { get; private set; }

        /// <summary>R11 F7：落库时刻的终态快照（对象后续会被复用，不能只存引用）。</summary>
        public List<(PalUlid SagaId, SagaStatus Status)> SavedTerminals { get; } = [];

        public ValueTask<IReadOnlyList<OrderSagaState>> GetActiveSagasAsync(int batchSize, CancellationToken ct)
        {
            BatchSize = batchSize;
            return ValueTask.FromResult(states ?? Array.Empty<OrderSagaState>());
        }

        public ValueTask<IReadOnlyList<OrderSagaState>> LeaseActiveSagasAsync(
            string owner,
            TimeSpan leaseDuration,
            int batchSize,
            CancellationToken ct)
        {
            BatchSize = batchSize;
            return ValueTask.FromResult(states ?? Array.Empty<OrderSagaState>());
        }

        public ValueTask<OrderSagaState?> GetByIdAsync(PalUlid sagaId, CancellationToken ct)
            => ValueTask.FromResult<OrderSagaState?>(null);

        // 批次 B：读侧方法，本组用例不消费——按状态过滤返回空。
        public ValueTask<IReadOnlyList<OrderSagaState>> GetByStatusAsync(
            SagaStatus status, int maxCount, CancellationToken ct = default)
            => ValueTask.FromResult<IReadOnlyList<OrderSagaState>>([]);

        public ValueTask<int> SaveChangesAsync(OrderSagaState state, CancellationToken ct)
        {
            lock (SavedTerminals)
                SavedTerminals.Add((state.SagaId, state.Status));
            // P3 对齐八轮：SaveChangesAsync 返回受影响行数——录制替身模拟"保存成功"返回 1；
            // 返回 0 会被 SagaProcessor 解释为乐观锁冲突，只记 Warning 并跳过指标
            return ValueTask.FromResult(1);
        }
    }

    /// <summary>R11 F7：第二个 saga（Error=="cancel"）补偿时抛 OCE，第一个正常补偿。</summary>
    private sealed class CancelOnSecondCompensationSaga : Saga<OrderSagaState>
    {
        public CancelOnSecondCompensationSaga()
        {
            When("Waiting", typeof(OrderPlacedSagaEvent), new SagaStep(
                "WaitForPayment",
                (state, evt, ct) => ValueTask.FromResult(state),
                (state, ct) =>
                {
                    if (state.Error == "cancel")
                        throw new OperationCanceledException("shutdown during compensation");
                    state.CurrentState = "Compensated_First";
                    return ValueTask.CompletedTask;
                },
                TimeSpan.FromSeconds(1)));
        }
    }

    internal sealed class TimedOutSaga : Saga<OrderSagaState>
    {
        public TimedOutSaga()
        {
            When("Waiting", typeof(OrderPlacedSagaEvent), new SagaStep(
                "WaitForPayment",
                (state, evt, ct) => ValueTask.FromResult(state),
                (state, ct) =>
                {
                    state.CurrentState = "Compensated_WaitForPayment";
                    return ValueTask.CompletedTask;
                },
                TimeSpan.FromSeconds(1)));
        }
    }

    // v44 P3：InterruptStep 自带 Timeout 装置（第三条件固化——中断步骤超期仍触发补偿）
    private sealed class TimedOutInterruptSaga : Saga<OrderSagaState>
    {
        public TimedOutInterruptSaga()
        {
            When("Waiting", typeof(OrderPlacedSagaEvent), new InterruptStep(
                "WaitForPayment",
                "human decision missing",
                typeof(string))
            { Timeout = TimeSpan.FromSeconds(1) });
        }
    }

    private sealed class CompensationFailureSaga : Saga<OrderSagaState>
    {
        public CompensationFailureSaga()
        {
            When("Waiting", typeof(OrderPlacedSagaEvent), new SagaStep(
                "WaitForPayment",
                (state, evt, ct) => ValueTask.FromResult(state),
                (_, _) => throw new InvalidOperationException("Compensation failed"),
                TimeSpan.FromSeconds(1)));
        }
    }
}

// SagaStep

public sealed class SagaStepTests
{
    // v69 守卫锁定：负值 Timeout fail-fast（v62 加守卫无测试——对齐 MaxRetries ITM-186 家族）
    [Test]
    public async Task SagaStep_NegativeTimeout_ThrowsArgumentOutOfRange()
    {
        await Assert.That(() => new SagaStep(
            "step-1",
            static (state, evt, ct) => ValueTask.FromResult(state),
            timeout: TimeSpan.FromSeconds(-1))).Throws<ArgumentOutOfRangeException>();
    }

    // 全仓扫描修复：负值守卫原先只在构造器里，而 Timeout 是 public init——对象初始化器
    // 可绕过它。校验下沉到访问器后此路径同样被拒（对齐下方 FanOutStep.PerItemTimeout 的
    // 访问器校验先例）。
    [Test]
    public async Task SagaStep_NegativeTimeoutViaInitializer_ThrowsArgumentOutOfRange()
    {
        await Assert.That(() => new SagaStep(
            "step-init",
            static (state, evt, ct) => ValueTask.FromResult(state))
        {
            Timeout = TimeSpan.FromSeconds(-1),
        }).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task FanOutStep_NegativePerItemTimeout_ThrowsArgumentOutOfRange()
    {
        var ex = await Assert.That(() =>
        {
            var step = new FanOutStep<string, object?>(
                "fan-1",
                static state => [],
                static (item, ct) => ValueTask.FromResult<object?>(null))
            {
                PerItemTimeout = TimeSpan.FromSeconds(-1),
            };
            return step.PerItemTimeout;
        }).Throws<ArgumentOutOfRangeException>();
        await Assert.That(ex!.Message).Contains("PerItemTimeout");
    }

    [Test]
    public async Task Ctor_SetsProperties()
    {
        var step = new SagaStep(
            "CreateOrder",
            (state, evt, ct) => ValueTask.FromResult(state),
            (state, ct) => ValueTask.CompletedTask,
            TimeSpan.FromMinutes(5));

        await Assert.That(step.Name).IsEqualTo("CreateOrder");
        await Assert.That((object?)step.ExecuteAsync).IsNotNull();
        await Assert.That((object?)step.CompensateAsync).IsNotNull();
        await Assert.That(step.Timeout).IsEqualTo(TimeSpan.FromMinutes(5));
    }

    [Test]
    public async Task Ctor_WithoutCompensation()
    {
        var step = new SagaStep(
            "ShipOrder",
            (state, evt, ct) => ValueTask.FromResult(state));

        await Assert.That(step.Name).IsEqualTo("ShipOrder");
        await Assert.That((object?)step.CompensateAsync).IsNull();
        await Assert.That(step.Timeout).IsNull();
    }
}

// Saga

public sealed class OrderFulfillmentSaga : Saga<OrderSagaState>
{
    public OrderFulfillmentSaga()
    {
        When("Initial", typeof(OrderPlacedSagaEvent), new SagaStep(
            "ValidateOrder",
            async (state, evt, ct) =>
            {
                state.CurrentState = "Validated";
                state.Version++;
                return state;
            },
            compensate: async (state, ct) =>
            {
                state.CurrentState = "Compensated_Validate";
            }));

        When("Validated", typeof(PaymentProcessedEvent), new SagaStep(
            "ProcessPayment",
            async (state, evt, ct) =>
            {
                state.CurrentState = "Paid";
                state.Version++;
                return state;
            },
            compensate: async (state, ct) =>
            {
                state.CurrentState = "Compensated_Payment";
            }));

        When("Paid", new SagaStep(
            "CompleteOrder",
            async (state, evt, ct) =>
            {
                state.CurrentState = "Completed";
                state.Status = SagaStatus.Completed;
                state.CompletedAt = DateTimeOffset.UtcNow;
                state.Version++;
                return state;
            }));
    }
}

public sealed class OrderPlacedSagaEvent
{
    public Guid OrderId { get; init; }
    public decimal Amount { get; init; }
}

public sealed class PaymentProcessedEvent
{
    public Guid OrderId { get; init; }
}

public sealed class SagaTests
{
    [Test]
    public async Task HandleEvent_ExactMatch_Transitions()
    {
        var saga = new OrderFulfillmentSaga();
        var state = new OrderSagaState();

        var result = await saga.HandleEventAsync(state, new OrderPlacedSagaEvent(), CancellationToken.None);

        await Assert.That(result.CurrentState).IsEqualTo("Validated");
        await Assert.That(result.Version).IsEqualTo(1);
    }

    [Test]
    public async Task HandleEvent_NoMatch_ReturnsCurrentState()
    {
        var saga = new OrderFulfillmentSaga();
        var state = new OrderSagaState { CurrentState = "Initial" };

        // 用不匹配的事件类型调用
        var result = await saga.HandleEventAsync(state, new PaymentProcessedEvent(), CancellationToken.None);

        // 应回保持 "Initial"（没有匹配的转换）
        await Assert.That(result.CurrentState).IsEqualTo("Initial");
        await Assert.That(result).IsSameReferenceAs(state);
    }

    [Test]
    public async Task HandleEvent_FullWorkflow()
    {
        var saga = new OrderFulfillmentSaga();
        var state = new OrderSagaState();

        // 第一步：ValidateOrder
        state = await saga.HandleEventAsync(state, new OrderPlacedSagaEvent(), CancellationToken.None);
        await Assert.That(state.CurrentState).IsEqualTo("Validated");

        // 第二步：ProcessPayment
        state = await saga.HandleEventAsync(state, new PaymentProcessedEvent(), CancellationToken.None);
        await Assert.That(state.CurrentState).IsEqualTo("Paid");

        // 第三步：CompleteOrder
        state = await saga.HandleEventAsync(state, new OrderPlacedSagaEvent(), CancellationToken.None);
        await Assert.That(state.CurrentState).IsEqualTo("Completed");
        await Assert.That(state.Status).IsEqualTo(SagaStatus.Completed);
    }

    [Test]
    public async Task Compensate_WithExecutedSteps_RunsCompensationHandlers()
    {
        var saga = new OrderFulfillmentSaga();
        var state = new OrderSagaState();
        state.ExecutedStepKeys.Add("Initial|OrderPlacedSagaEvent");

        await saga.CompensateAsync(state, CancellationToken.None);

        // 不拦截已注册的拦截器——ValidateOrder 的 compensate 设置 CurrentState
        await Assert.That(state.CurrentState).IsEqualTo("Compensated_Validate");
    }

    [Test]
    public async Task IsTimedOut_WithinTimeout_ReturnsFalse()
    {
        var saga = new OrderFulfillmentSaga();
        var state = new OrderSagaState();
        var now = state.CreatedAt.AddMinutes(1);

        var isTimedOut = saga.IsTimedOut(state, now, out var steps);

        await Assert.That(isTimedOut).IsFalse();
        await Assert.That(steps).IsEmpty();
    }

    [Test]
    public async Task CompensateAsync_NoCompensationHandlers_Succeeds()
    {
        // 步骤无 compensate 委托时，即使已执行过（ExecutedStepKeys 有记录），
        // CompensateAsync 也应静默跳过该步骤而非抛异常（SagaCompensation 只收集有补偿的步骤）
        var saga = new NoCompensationSaga();
        var state = new OrderSagaState();
        state.ExecutedStepKeys.Add("Initial"); // 通配步骤 key（eventType=null → key 即状态名）

        await saga.CompensateAsync(state);

        // 补偿为 no-op：状态机状态与执行记录保持原样——无补偿可执行，记录也不得误清
        await Assert.That(state.CurrentState).IsEqualTo("Initial");
        await Assert.That(state.Status).IsEqualTo(SagaStatus.Active);
        await Assert.That(state.ExecutedStepKeys.Count).IsEqualTo(1);
    }

    /// <summary>验证 ProcessEventAsync 补偿所有已执行步骤而非仅当前步骤</summary>
    [Test]
    public async Task ProcessEventAsync_CompensatesAllExecutedSteps()
    {
        // FailingSaga 的第三个步骤 FailingStep 会失败
        var failingSaga = new FailingSaga();
        var failingState = new OrderSagaState();
        // 手动模拟已执行步骤 Validated 和 Paid
        failingState.ExecutedStepKeys.Add("Initial|OrderPlacedSagaEvent");
        failingState.ExecutedStepKeys.Add("Validated|PaymentProcessedEvent");
        failingState.CurrentState = "Paid";

        // 验证失败时会补偿已执行步骤，且抛 AggregateException 包含所有重试失败
        var aggEx = await Assert.That(async () =>
        {
            await failingSaga.ProcessEventAsync(failingState, new OrderPlacedSagaEvent { OrderId = Guid.NewGuid(), Amount = 100 });
        }).Throws<AggregateException>();
        foreach (var ex in aggEx!.InnerExceptions)
        {
            await Assert.That(ex).IsTypeOf<InvalidOperationException>();
        }

        // 补偿覆盖全部已执行步骤 + 失败步骤，且按 Backward 策略逆序执行
        await Assert.That(failingState.CurrentState).IsEqualTo("Compensated_Validate");
        await Assert.That(failingSaga.CompensationLog).Count().IsEqualTo(3);
        await Assert.That(failingSaga.CompensationLog[0]).IsEqualTo("FailingStep");
        await Assert.That(failingSaga.CompensationLog[1]).IsEqualTo("ProcessPayment");
        await Assert.That(failingSaga.CompensationLog[2]).IsEqualTo("ValidateOrder");
    }
    // 指标断言依赖进程级 Meter 广播——串行运行以独占测量流，精确计数不被并行测试污染
    [Test]
    [NotInParallel]
    public async Task ProcessEventAsync_RecordsSagaCompletedMetric()
    {
        using var listener = new RecordingMeterListener("paldd.saga.completed");
        var saga = new OrderFulfillmentSaga();
        var state = new OrderSagaState { CurrentState = "Paid" };

        await saga.ProcessEventAsync(state, new OrderPlacedSagaEvent(), CancellationToken.None);

        await Assert.That(listener.Measurements).Count().IsEqualTo(1);
    }

    private sealed class NoCompensationSaga : Saga<OrderSagaState>
    {
        public NoCompensationSaga()
        {
            When("Initial", new SagaStep(
                "SimpleStep",
                (s, e, ct) => ValueTask.FromResult(s)));
        }
    }

    private sealed class FailingSaga : Saga<OrderSagaState>
    {
        public List<string> CompensationLog { get; } = [];

        public FailingSaga()
        {
            // ITM-285（R45）：MaxRetries=0——默认 3 次重试 + FixedBackoffPolicy(1s) 使本夹具
            // 每次运行阻塞约 3 秒真实 Task.Delay；设 0 后首败即落终态，断言无需变化
            MaxRetries = 0;
            When("Initial", typeof(OrderPlacedSagaEvent), new SagaStep(
                "ValidateOrder",
                (state, evt, ct) =>
                {
                    state.CurrentState = "Validated";
                    return ValueTask.FromResult(state);
                },
                compensate: (state, ct) =>
                {
                    CompensationLog.Add("ValidateOrder");
                    state.CurrentState = "Compensated_Validate";
                    return ValueTask.CompletedTask;
                }));

            When("Validated", typeof(PaymentProcessedEvent), new SagaStep(
                "ProcessPayment",
                (state, evt, ct) =>
                {
                    state.CurrentState = "Paid";
                    return ValueTask.FromResult(state);
                },
                compensate: (state, ct) =>
                {
                    CompensationLog.Add("ProcessPayment");
                    state.CurrentState = "Compensated_Payment";
                    return ValueTask.CompletedTask;
                }));

            When("Paid", new SagaStep(
                "FailingStep",
                (state, evt, ct) => throw new InvalidOperationException("Step failed"),
                compensate: (state, ct) =>
                {
                    CompensationLog.Add("FailingStep");
                    state.CurrentState = "Compensated_Failing";
                    return ValueTask.CompletedTask;
                }));
        }
    }
}

// InboxMessage

public sealed class InboxMessageTests
{
    [Test]
    public async Task NewMessage_HasDefaultValues()
    {
        var msg = new InboxMessage();

        await Assert.That(msg.Id).IsEqualTo(0);
        await Assert.That(msg.MessageId).IsEqualTo("");
        await Assert.That(msg.Status).IsEqualTo(InboxStatus.Pending);
        await Assert.That(msg.ProcessedAt).IsNull();
        await Assert.That(msg.ProcessingStartedAt).IsNull();
    }

    [Test]
    public async Task Message_SetProperties()
    {
        var msg = new InboxMessage
        {
            MessageId = "msg-001",
            ProcessedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
        };

        await Assert.That(msg.MessageId).IsEqualTo("msg-001");
        await Assert.That(msg.ProcessedAt).IsNotNull();
        await Assert.That(msg.ProcessedAt!.Value.Year).IsEqualTo(2026);
    }
}

/// <summary>R13 F17：轮询基类的间隔上限（Task.Delay 约 49.7 天）。</summary>
public sealed class PeriodicBackgroundProcessorTests
{
    [Test]
    public async Task PollIntervalBeyondTimerLimit_DoesNotFaultTheService()
    {
        // Task.Delay(TimeSpan) 的计时器上限约 uint.MaxValue-1 毫秒（49.7 天）；
        // PollInterval=60 天时旧实现抛 AOOR，位于仅 catch OCE 的 try 外，ExecuteTask
        // fault——.NET 6+ BackgroundService 默认 StopHost 会停掉整个宿主。
        var services = new ServiceCollection();
        services.AddLogging();
        await using var provider = services.BuildServiceProvider();
        var processor = new ProbeProcessor(
            provider.GetRequiredService<IServiceScopeFactory>(), TimeSpan.FromDays(60));

        await processor.StartAsync(CancellationToken.None);
        using var timeoutCts = new CancellationTokenSource();
        var completed = await Task.WhenAny(
            processor.ExecuteTask!, Task.Delay(TimeSpan.FromMilliseconds(300), timeoutCts.Token));
        await timeoutCts.CancelAsync();

        await Assert.That(ReferenceEquals(completed, processor.ExecuteTask)).IsFalse();
        await Assert.That(processor.ExecuteTask!.IsFaulted).IsFalse();

        await processor.StopAsync(CancellationToken.None);
        processor.Dispose();
    }

    private sealed class ProbeProcessor(IServiceScopeFactory scopeFactory, TimeSpan interval)
        : PeriodicBackgroundProcessor(scopeFactory, interval)
    {
        protected override ValueTask ExecuteTickAsync(CancellationToken ct) => ValueTask.CompletedTask;

        protected override void OnTickFailed(Exception ex) => throw new InvalidOperationException("tick failed", ex);
    }
}
