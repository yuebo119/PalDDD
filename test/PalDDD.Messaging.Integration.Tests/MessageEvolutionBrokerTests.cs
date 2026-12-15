using Confluent.Kafka;
using PalDDD.Core.Logging;
using PalDDD.Messaging.Kafka;
using PalDDD.Messaging.RabbitMQ;
using PalDDD.Serialization;
using PalDDD.Serialization.Evolution;
using PalDDD.Serialization.Json;
using System.Text.Json.Serialization;
using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.Messaging.Integration.Tests;

public sealed class EvolutionMessageV1
{
    public string Name { get; set; } = "";
}

public sealed class EvolutionMessageV2
{
    public string Name { get; set; } = "";
    public int Version { get; set; }
}

[JsonSerializable(typeof(EvolutionMessageV1))]
[JsonSerializable(typeof(EvolutionMessageV2))]
public sealed partial class EvolutionMessageJsonContext : JsonSerializerContext;

/// <summary>
/// 2026-12-15 评审跨组件条件：对象发布与 raw 发布写入同一套版本头/格式头，
/// 消费端按版本头选源描述符并显式走演进链完成 v1→v2 回环。
/// </summary>
public sealed partial class BrokerIntegrationTests
{
    private static (MessageCatalog Catalog, JsonMessageSerializer Serializer, MessageEvolutionPipeline Pipeline,
        MessageDescriptor V1, MessageDescriptor V2) BuildEvolution(string messageName)
    {
        var v1 = MessageDescriptor.Create(EvolutionMessageJsonContext.Default.EvolutionMessageV1, messageName, schemaVersion: 1);
        var v2 = MessageDescriptor.Create(EvolutionMessageJsonContext.Default.EvolutionMessageV2, messageName, schemaVersion: 2);
        var catalogBuilder = new MessageCatalogBuilder();
        catalogBuilder.Add(v1);
        catalogBuilder.Add(v2);
        var catalog = catalogBuilder.Build();
        var serializer = new JsonMessageSerializer(catalog);
        var pipeline = new MessageEvolutionBuilder()
            .Add<EvolutionMessageV1, EvolutionMessageV2>(v1, v2, source => new EvolutionMessageV2
            {
                Name = source.Name,
                Version = 2
            })
            .Build();
        return (catalog, serializer, pipeline, v1, v2);
    }

    private static async Task WaitForBothMessagesAsync(
        HashSet<string> received,
        SemaphoreSlim gate,
        Func<string, CancellationToken, ValueTask> resend,
        CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            var done = false;
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                done = received.Count >= 2;
            }
            finally
            {
                gate.Release();
            }
            if (done)
                return;
            await resend("warmup", ct).ConfigureAwait(false);
        }
        throw new TimeoutException("等待 Kafka/Rabbit 演进消息超时。");
    }

    [Test]
    [NotInParallel("broker-integration")]
    public async Task Kafka_ObjectAndRawPublish_EvolveV1ToV2(CancellationToken cancellationToken)
    {
        SkipIfKafkaUnavailable();

        var messageName = $"evolution-kafka-{Guid.NewGuid():N}"[..40];
        var setup = BuildEvolution(messageName);
        var producerConfig = new ProducerConfig
        {
            BootstrapServers = Fixture.KafkaBootstrap,
            AllowAutoCreateTopics = true,
            MessageTimeoutMs = 5000,
            BrokerAddressFamily = BrokerAddressFamily.V4
        };
        var consumerConfig = new ConsumerConfig
        {
            BootstrapServers = Fixture.KafkaBootstrap,
            GroupId = $"paldd-evolution-{Guid.NewGuid():N}",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            AllowAutoCreateTopics = true,
            BrokerAddressFamily = BrokerAddressFamily.V4
        };

        await using var broker = new KafkaBroker(
            producerConfig,
            consumerConfig,
            NullPalLogger<KafkaBroker>.Instance,
            setup.Serializer,
            setup.Catalog,
            evolution: setup.Pipeline);

        var received = new HashSet<string>(StringComparer.Ordinal);
        using var gate = new SemaphoreSlim(1, 1);

        await using var sub = await broker.SubscribeAsync<EvolutionMessageV2>(async (message, _, _, ct) =>
        {
            if (message.Version != 2 || message.Name.StartsWith("warmup", StringComparison.Ordinal))
                return;
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                received.Add(message.Name);
            }
            finally
            {
                gate.Release();
            }
        }, cancellationToken);

        var objectName = $"object-{Guid.NewGuid():N}";
        var rawName = $"raw-{Guid.NewGuid():N}";
        await broker.PublishAsync(new EvolutionMessageV1 { Name = objectName }, setup.V1, PalUlid.New(), MessagePublishContext.Empty, cancellationToken);
        var rawPayload = setup.Serializer.Serialize(new EvolutionMessageV1 { Name = rawName }, setup.V1);
        await broker.PublishRawAsync(rawPayload, setup.V1, PalUlid.New(), MessagePublishContext.Empty, cancellationToken);

        await WaitForBothMessagesAsync(
            received, gate,
            async (_, ct) =>
            {
                await broker.PublishAsync(new EvolutionMessageV1 { Name = "warmup" }, setup.V1, PalUlid.New(), MessagePublishContext.Empty, ct).ConfigureAwait(false);
            },
            cancellationToken);

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Assert.That(received.Contains(objectName)).IsTrue();
            await Assert.That(received.Contains(rawName)).IsTrue();
        }
        finally
        {
            gate.Release();
        }
    }

    [Test]
    [NotInParallel("broker-integration")]
    public async Task RabbitMq_ObjectAndRawPublish_EvolveV1ToV2(CancellationToken cancellationToken)
    {
        SkipIfRabbitUnavailable();

        var messageName = $"evolution-rabbit-{Guid.NewGuid():N}"[..40];
        var setup = BuildEvolution(messageName);

        await using var connection = await Fixture.CreateRabbitConnectionAsync();
        await using var broker = await RabbitMqBroker.CreateAsync(
            connection,
            NullPalLogger<RabbitMqBroker>.Instance,
            setup.Serializer,
            setup.Catalog,
            prefetchCount: 10,
            evolution: setup.Pipeline,
            ct: cancellationToken);

        var received = new HashSet<string>(StringComparer.Ordinal);
        using var gate = new SemaphoreSlim(1, 1);
        var bothReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var sub = await broker.SubscribeAsync<EvolutionMessageV2>(async (message, _, _, ct) =>
        {
            if (message.Version != 2 || message.Name.StartsWith("warmup", StringComparison.Ordinal))
                return;
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                received.Add(message.Name);
                if (received.Count >= 2)
                    bothReceived.TrySetResult();
            }
            finally
            {
                gate.Release();
            }
        }, cancellationToken);

        var objectName = $"object-{Guid.NewGuid():N}";
        var rawName = $"raw-{Guid.NewGuid():N}";
        await broker.PublishAsync(new EvolutionMessageV1 { Name = objectName }, setup.V1, PalUlid.New(), MessagePublishContext.Empty, cancellationToken);
        var rawPayload = setup.Serializer.Serialize(new EvolutionMessageV1 { Name = rawName }, setup.V1);
        await broker.PublishRawAsync(rawPayload, setup.V1, PalUlid.New(), MessagePublishContext.Empty, cancellationToken);

        await bothReceived.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Assert.That(received.Contains(objectName)).IsTrue();
            await Assert.That(received.Contains(rawName)).IsTrue();
        }
        finally
        {
            gate.Release();
        }
    }
}
