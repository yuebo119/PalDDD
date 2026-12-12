using Confluent.Kafka;
using PalDDD.Core.Logging;
using PalDDD.Messaging.Kafka;
using PalDDD.Serialization;
using PalDDD.Serialization.Json;
using PalDDD.Testing;

namespace PalDDD.Messaging.Integration.Tests;

// ─────────────────────────────────────────────────────────────
// T0-01（2026-12-12 全量审计 P0）：自动存储模式下 Reject(true) 的存储位点回退
// ─────────────────────────────────────────────────────────────
//
// 修前：默认配置（EnableAutoOffsetStore 未显式关闭）下，librdkafka 在 Consume 返回
// 消息时即自动存储 offset+1；RejectAsync(requeue:true) 只做 Seek，不回退存储位点。
// Seek 与重新消费之间进程崩溃（或 auto.commit 周期先行提交），重启后从 offset+1
// 继续——声称的重投被静默吞掉。修后：Seek 分支在非 manualStore 模式下先
// StoreOffset(本条)，自动提交落地的是可重投位点。
//
// 观测口径：group committed offset。第一次交付立即 Reject(true)；第二次交付阻塞
// 不结算（并发 1 时消费线程 await handler、不再 poll，auto commit 冻结）后读
// committed——修复后为 0（回退值），修复前为 1（消息位点+1）。

/// <summary>自动存储模式下的 Kafka 重投存储位点语义（T0-01 锁定）。</summary>
public sealed class KafkaAutoStoreRequeueTests
{
    [ClassDataSource<BrokerFixture>(Shared = SharedType.PerTestSession)]
    public required BrokerFixture Fixture { get; init; }

    [Before(Test)]
    public async Task Setup()
    {
        await Fixture.InitializeAsync();
        if (!Fixture.DockerAvailable)
            Skip.Test("Docker is not available — broker integration tests are skipped.");
        if (!Fixture.KafkaAvailable)
            Skip.Test("Kafka broker 预检失败（GetMetadata 不可达）——环境问题，非代码失败。");
    }

    /// <summary>
    /// 默认自动存储模式下，Reject(true) 后 committed offset 必须回退到本条消息位点，
    /// 使崩溃重启后仍能重投；修复前 committed 保持消息位点+1（重投丢失）。
    /// </summary>
    [Test]
    [NotInParallel("broker-integration")]
    public async Task RequeueWithAutoOffsetStore_RollsBackStoredOffset(CancellationToken cancellationToken)
    {
        var groupId = $"paldd-autostore-requeue-{Guid.NewGuid():N}";
        var topic = $"kafka-autostore-requeue-{Guid.NewGuid():N}";
        var logger = new CapturingLogger<KafkaBroker>();

        var secondDelivery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveries = 0;

        var builder = new MessageCatalogBuilder();
        builder.Add(MessageDescriptor.Create(TestJsonContext.Default.TestMessage, topic));
        var catalog = builder.Build();
        var serializer = new JsonMessageSerializer(catalog);

        var broker = new KafkaBroker(
            new ProducerConfig
            {
                BootstrapServers = Fixture.KafkaBootstrap,
                AllowAutoCreateTopics = true,
                MessageTimeoutMs = 60_000,
                BrokerAddressFamily = BrokerAddressFamily.V4
            },
            new ConsumerConfig
            {
                BootstrapServers = Fixture.KafkaBootstrap,
                GroupId = groupId,
                AutoOffsetReset = AutoOffsetReset.Earliest,
                AllowAutoCreateTopics = true,
                BrokerAddressFamily = BrokerAddressFamily.V4,
                // 本轮刻意不设 EnableAutoOffsetStore：验证默认（自动存储）配置，
                // 即 T0-01 报告的生产默认形态。
                AutoCommitIntervalMs = 100
            },
            logger,
            serializer,
            catalog);

        await using var _ = broker;
        await using var sub = await broker.SubscribeAsync<TestMessage>(
            async (_, _, ack, ct) =>
            {
                if (Interlocked.Increment(ref deliveries) == 1)
                {
                    await ack.RejectAsync(requeue: true, ct);
                    return;
                }

                secondDelivery.TrySetResult();
                // 第二次交付阻塞且不结算：并发 1 时消费线程停在 handler 上不再 poll，
                // auto commit 冻结，committed offset 稳定可读。
                await releaseSecond.Task.WaitAsync(ct);
                await ack.RejectAsync(requeue: false, ct);
            },
            cancellationToken);

        await broker.PublishAsync(new TestMessage($"autostore-requeue-{Guid.NewGuid():N}"), cancellationToken);
        try
        {
            await secondDelivery.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }
        catch (TimeoutException)
        {
            // 诊断：把 broker 侧告警（Seek 失败/重复确认等）带进失败信息。
            throw new TimeoutException(
                $"Reject(true) 后 30s 未重投。Broker warnings: {logger.RecentWarningsSummary}");
        }

        var committed = await QueryMaxCommittedOffsetAsync(topic, groupId, cancellationToken);
        await Assert.That(committed).IsLessThan(1)
            .Because($"Reject(true) 后已提交位点不得越过本条 offset 0（0=已提交回退位点，"
                + $"-1001=尚未提交）；实际 {committed}：位点已越过本条，崩溃重启将跳过该消息（T0-01 丢消息）");

        releaseSecond.TrySetResult();
    }

    /// <summary>查询 group 在 topic 所有分区上的最大 committed offset；无提交时返回 -1001。</summary>
    private async Task<long> QueryMaxCommittedOffsetAsync(string topic, string groupId, CancellationToken cancellationToken)
    {
        using var admin = new AdminClientBuilder(
            new AdminClientConfig
            {
                BootstrapServers = Fixture.KafkaBootstrap,
                BrokerAddressFamily = BrokerAddressFamily.V4,
            }).Build();
        var metadata = admin.GetMetadata(topic, TimeSpan.FromSeconds(10));
        var topicPartitions = metadata.Topics
            .Single(t => t.Topic == topic)
            .Partitions
            .Select(p => new TopicPartition(topic, p.PartitionId))
            .ToList();

        using var consumer = new ConsumerBuilder<Ignore, Ignore>(
            new ConsumerConfig
            {
                BootstrapServers = Fixture.KafkaBootstrap,
                GroupId = groupId,
                BrokerAddressFamily = BrokerAddressFamily.V4,
            }).Build();
        consumer.Assign(topicPartitions);

        var committed = consumer.Committed(topicPartitions, TimeSpan.FromSeconds(10));
        return committed.Count == 0 ? -1001 : committed.Max(static c => c.Offset);
    }
}
