using Microsoft.Extensions.Logging;
using PalDDD.Core.Logging;
using PalDDD.Messaging.Kafka;
using PalDDD.Messaging.RabbitMQ;
using PalDDD.Serialization;
using PalDDD.Serialization.Json;
using PalDDD.Testing;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using System.Text.Json.Serialization;
using Testcontainers.Kafka;
using Testcontainers.RabbitMq;

namespace PalDDD.Messaging.Integration.Tests;

public sealed class TestMessage
{
    public string Name { get; set; } = "";

    public TestMessage()
    { }

    [JsonConstructor]
    public TestMessage(string name) => Name = name;
}

[JsonSerializable(typeof(TestMessage))]
public sealed partial class TestJsonContext : JsonSerializerContext;

public sealed class BrokerFixture : IAsyncDisposable
{
    public bool DockerAvailable { get; private set; }

    /// <summary>
    /// 三十轮重设计：Kafka broker 预检结果——AdminClient GetMetadata 探测失败时为 false，
    /// Kafka 测试显式 Skip（环境不可达 ≠ 代码失败，CI/本地排查不再产生 120s 假失败）。
    /// 注意：预检通过不保证消费链路健康（断连型故障 metadata 可正常而 join 失败）——
    /// 那类"半坏"由 CapturingLogger 诊断输出兜底。
    /// </summary>
    public bool KafkaAvailable { get; private set; } = true;

    /// <summary>RabbitMQ 预检结果（unified v2.0 2026-08-20，对称 KafkaAvailable；ITM-676 起为 AMQP 协议级握手探测）——远程路径完整握手，Testcontainers 路径恒 true。</summary>
    public bool RabbitAvailable { get; private set; } = true;
    private KafkaContainer? _kafka;
    private RabbitMqContainer? _rabbitMq;
    private readonly CatalogAndSerializer _catalogAndSerializer = CreateCatalogAndSerializer();

    // 远程连接字段（环境变量设置时使用，跳过 Testcontainers）
    private string? _remoteKafkaBootstrap;
    private string? _remoteRabbitHost;
    private int _remoteRabbitPort;
    // Rabbit 凭据（unified v2.0 2026-08-20）：Testcontainers 路径用容器建置凭据——
    // Testcontainers.RabbitMq 默认 rabbitmq/rabbitmq ≠ TestEnvironment 默认 guest/guest（CI 实测
    // ACCESS_REFUSED 根因）；guest 亦被 broker 拒绝非 localhost 来源，故容器显式专用账号。
    private string _rabbitUser = TestEnvironment.RabbitMqUsername;
    private string _rabbitPassword = TestEnvironment.RabbitMqPassword;
    public async ValueTask InitializeAsync()
    {
        // 统一配置：环境变量 > appsettings.test*.json > Testcontainers（默认）
        // CI 环境（无 appsettings.test*.json）→ Testcontainers 自动启动容器
        // 本地开发 → appsettings.test.local.json 配置远程连接

        var kafkaBootstrap = TestEnvironment.KafkaBootstrapServers;
        var rabbitHost = TestEnvironment.RabbitMqHost;

        // 如果配置指向 localhost（默认值/Testcontainers 模式），尝试用 Testcontainers 启动。
        // 混合配置（一轴 localhost 一轴远程）走下方远程分支——localhost 轴预检将判不可达而
        // Skip，属保守方向（宁可跳过不误连远程轴）。
        if (kafkaBootstrap.Contains("localhost") && rabbitHost.Contains("localhost"))
        {
            // ITM-264：异步锁防并行双启容器（[NotInParallel] 序列化是第一道防线，此为夹具级兜底——
            // 双测试并行进入时第二实例覆盖第一容器引用导致泄漏 + DockerAvailable 竞态）
            await _initializeLock.WaitAsync();
            try
            {
                if (DockerAvailable || _triedTestcontainers) return;
                _triedTestcontainers = true;
                try
                {
                    _kafka = new KafkaBuilder("confluentinc/cp-kafka:7.9.0").Build();
                    await _kafka.StartAsync();
                    _rabbitMq = new RabbitMqBuilder("rabbitmq:4.1.0-alpine")
                        .WithUsername("palddd-test")
                        .WithPassword("palddd-test")
                        .Build();
                    await _rabbitMq.StartAsync();
                    _remoteKafkaBootstrap = _kafka.GetBootstrapAddress();
                    _remoteRabbitHost = _rabbitMq!.Hostname;
                    _remoteRabbitPort = _rabbitMq!.GetMappedPublicPort(5672);
                    _rabbitUser = "palddd-test";
                    _rabbitPassword = "palddd-test";
                    DockerAvailable = true;
                    return;
                }
#pragma warning disable CA1031 // Intentionally broad: detect Docker presence
                catch
#pragma warning restore CA1031
                {
                    DockerAvailable = false;
                    return;
                }
            }
            finally { _initializeLock.Release(); }
        }

        // 远程配置（非 localhost）→ 直接用配置的连接串。
        // 2026-12-17：预检串行化——此前 `_kafkaProbed` 先置位、结果后写，并发进入 Setup 的测试
        // 读到 `_kafkaProbed == true` 且 `KafkaAvailable` 仍为默认 true 就推进到用例发起连接，
        // 远程 broker 不可达时随机产生 1 个失败（本地 3 连跑 2 次复现）；与 Testcontainers 分支
        // 共用 `_initializeLock` 后，后续调用者等到探测完成再读结果。
        await _initializeLock.WaitAsync();
        try
        {
            if (_kafkaProbed && _rabbitProbed) return;

            _remoteKafkaBootstrap = kafkaBootstrap;
            _remoteRabbitHost = rabbitHost;
            _remoteRabbitPort = TestEnvironment.RabbitMqPort;
            DockerAvailable = true;

            // 三十轮重设计：远程 Kafka 预检——AdminClient 元数据探测（8s 超时）。
            // 服务器断连型故障（TCP 通但建连 1ms 被 RST）时 GetMetadata 也会失败，
            // 此时标记不可用让 Kafka 测试显式 Skip 而非 120s 假失败。
            // TST-206：预检结果缓存——Fixture 每测试共享（PerTestSession），首次探测后
            // 跳过重复预检（每测试重付 8s+5s 探测开销是纯浪费；环境状态会话内视为稳定）。
            if (!_kafkaProbed)
            {
                _kafkaProbed = true;
                try
                {
                    using var admin = new Confluent.Kafka.AdminClientBuilder(
                        new Confluent.Kafka.AdminClientConfig { BootstrapServers = _remoteKafkaBootstrap }).Build();
                    var metadata = admin.GetMetadata(TimeSpan.FromSeconds(8));
                    KafkaAvailable = metadata.Brokers.Count > 0;
                }
#pragma warning disable CA1031 // Intentionally broad: 环境探测任意失败均视为不可用
                catch
#pragma warning restore CA1031
                {
                    KafkaAvailable = false;
                }
            }

            // unified v2.0（2026-08-20）：RabbitMQ 预检，对称 Kafka 预检。
            // broker 不可达时显式 Skip 而非假失败（本地实测 41s 假失败签名；T-DDD-6 四层防线在 Rabbit 轴的补全）。
            // ITM-676（2026-09-14 升级）：原实现只做 TCP 探活，对"TCP 通、AMQP 死"故障模式误判为
            // 可用——实测某内网测试主机 AMQP 端口 12ms 可达但 connection.start 帧永不到达，预检
            // 判 true 致 5 测试各 18.9s 假失败（D2 记录该故障模式两度出现）。升级为 AMQP 协议级
            // 探测：完整走一次握手（含凭据），与 Kafka 轴 GetMetadata 深度对称——半坏环境同样
            // 落入 Skip 而非假失败。
            // 审计 2026-09-20 S2：原注释含真实内网 IP 与端口（拓扑泄露面），已按
            // verify-conventions V12 建议泛化为 <INTERNAL_TEST_HOST> 形态。
            if (!_rabbitProbed)
            {
                _rabbitProbed = true;
                try
                {
                    var probeFactory = new ConnectionFactory
                    {
                        HostName = _remoteRabbitHost!,
                        Port = _remoteRabbitPort,
                        UserName = _rabbitUser,
                        Password = _rabbitPassword,
                        AutomaticRecoveryEnabled = false,
                        RequestedConnectionTimeout = TimeSpan.FromSeconds(5)
                    };
                    // 双层超时：RequestedConnectionTimeout 管 socket 层；CTS 兜住握手阶段的等待
                    using var probeCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await using var probe = await probeFactory.CreateConnectionAsync(probeCts.Token);
                    RabbitAvailable = probe.IsOpen;
                }
#pragma warning disable CA1031 // Intentionally broad: 环境探测任意失败均视为不可用
                catch
#pragma warning restore CA1031
                {
                    RabbitAvailable = false;
                }
            }
        }
        finally { _initializeLock.Release(); }
    }

    // TST-206：预检缓存标志——false 表示尚未探测（KafkaAvailable/RabbitAvailable 默认 true
    // 仅是"未探测前不阻断"的占位，探测后由真实结果覆盖）
    private bool _kafkaProbed;
    private bool _rabbitProbed;

    private bool _triedTestcontainers;
    private readonly SemaphoreSlim _initializeLock = new(1, 1);

    /// <summary>
    /// Kafka BootstrapServers（批次 A 消费确认测试自建 catalog/producer 时需要）。
    /// Testcontainers 路径取已启动容器地址，远程路径取配置值。
    /// </summary>
    public string KafkaBootstrap => _remoteKafkaBootstrap ?? _kafka!.GetBootstrapAddress();

    public (KafkaBroker, JsonMessageSerializer) CreateKafkaBroker()
        => CreateKafkaBroker(NullPalLogger<KafkaBroker>.Instance);

    public (KafkaBroker, JsonMessageSerializer) CreateKafkaBroker(IPalLogger<KafkaBroker> logger)
    {
        var bootstrap = _remoteKafkaBootstrap ?? _kafka!.GetBootstrapAddress();
        var producerConfig = new Confluent.Kafka.ProducerConfig
        {
            BootstrapServers = bootstrap,
            AllowAutoCreateTopics = true,
            // 二十八轮修复：broker 不可达时 ProduceAsync 默认 5 分钟才抛
            // ProduceException（MessageTimeoutMs 默认 300000）——3 条测试各白等
            // 5 分钟，套件无谓耗时 15 分钟。5s 快速失败让环境故障立即可见。
            MessageTimeoutMs = 5000,
            // 2026-11-04 批次 A：容器把 broker 通告为 "localhost:9092"，rdkafka 先解析到
            // IPv6 ::1（本机 ::1:9092 不可达）再回落到 127.0.0.1；回落期间 producer 会进入
            // 「1/1 brokers are down」，与上面的 5s 快速失败叠加成随机
            // 「Local: Message timed out」——同一二进制连跑两次，一次 5/5 一次 2 失败，
            // 属既有环境随机性（与消费侧改动无关）。显式限定 IPv4 消除解析分支。
            BrokerAddressFamily = Confluent.Kafka.BrokerAddressFamily.V4
        };
        var consumerConfig = new Confluent.Kafka.ConsumerConfig
        {
            BootstrapServers = bootstrap,
            GroupId = $"paldd-test-{Guid.NewGuid():N}",
            AutoOffsetReset = Confluent.Kafka.AutoOffsetReset.Earliest,  // Earliest 确保 consumer join 后能读到已发消息
            AllowAutoCreateTopics = true,
            BrokerAddressFamily = Confluent.Kafka.BrokerAddressFamily.V4
        };
        var broker = new KafkaBroker(producerConfig, consumerConfig,
            logger,
            _catalogAndSerializer.Serializer,
            _catalogAndSerializer.Catalog);
        return (broker, _catalogAndSerializer.Serializer);
    }

    public async ValueTask<(RabbitMqBroker, JsonMessageSerializer)> CreateRabbitMqBrokerAsync()
        => await CreateRabbitMqBrokerAsync(NullPalLogger<RabbitMqBroker>.Instance);

    /// <summary>
    /// 创建 RabbitMQ 连接（ITM-651 提取）——默认 broker 工厂与 PublishException 测试的
    /// 自定义 catalog 构造共用同一套连接参数；连接生命周期由调用方管理。
    /// </summary>
    public async ValueTask<IConnection> CreateRabbitConnectionAsync()
    {
        var host = _remoteRabbitHost ?? _rabbitMq!.Hostname;
        var port = _remoteRabbitHost is not null ? _remoteRabbitPort : _rabbitMq!.GetMappedPublicPort(5672);
        var factory = new ConnectionFactory
        {
            HostName = host,
            Port = port,
            UserName = _rabbitUser,
            Password = _rabbitPassword,
            AutomaticRecoveryEnabled = false
        };
        return await factory.CreateConnectionAsync();
    }

    public async ValueTask<(RabbitMqBroker, JsonMessageSerializer)> CreateRabbitMqBrokerAsync(IPalLogger<RabbitMqBroker> logger)
        => await CreateRabbitMqBrokerAsync(logger, prefetchCount: 10);

    /// <summary>
    /// v4 批 A 锁定测试用：可控 prefetch 的 broker 工厂。prefetch=1 时「批次 handler
    /// 成功前 delivery 恒 unacked」可直接由「第二条不投递」观测（v4 §3 批 A 验收）。
    /// </summary>
    public async ValueTask<(RabbitMqBroker, JsonMessageSerializer)> CreateRabbitMqBrokerAsync(
        IPalLogger<RabbitMqBroker> logger, ushort prefetchCount)
        => await CreateRabbitMqBrokerAsync(logger, prefetchCount, await CreateRabbitConnectionAsync());

    /// <summary>
    /// v4 批 C 锁定测试用：调用方自持 connection 的 broker 工厂——健康态测试需要主动
    /// 关闭连接来制造「channel 级不可恢复故障」（v4 §2.3 置位判据）。
    /// </summary>
    public async ValueTask<(RabbitMqBroker, JsonMessageSerializer)> CreateRabbitMqBrokerAsync(
        IPalLogger<RabbitMqBroker> logger, ushort prefetchCount, IConnection connection)
    {
        // ITM-651：改走 CreateAsync 工厂——channel 启用 publisher confirms + confirmation
        // tracking（原裸 CreateChannelAsync() 的 channel 无 confirms，mandatory:true 的
        // basic.return 不会被客户端转成 PublishException，集成面从未覆盖 confirms 路径）。
        // 现有 Rabbit 测试均"先订阅后发布"（exchange 有绑定队列，mandatory 路由必成功），
        // 无依赖无 confirms 行为的用例，故不保留旧的无 confirms 构造分支。
        var broker = await RabbitMqBroker.CreateAsync(
            connection,
            logger,
            _catalogAndSerializer.Serializer,
            _catalogAndSerializer.Catalog,
            prefetchCount);
        return (broker, _catalogAndSerializer.Serializer);
    }

    public async ValueTask DisposeAsync()
    {
        if (_kafka is not null) await _kafka.DisposeAsync();
        if (_rabbitMq is not null) await _rabbitMq.DisposeAsync();
        _initializeLock.Dispose();
    }

    private static CatalogAndSerializer CreateCatalogAndSerializer()
    {
        var builder = new MessageCatalogBuilder();
        builder.Add(MessageDescriptor.Create(TestJsonContext.Default.TestMessage, "test-message"));
        var catalog = builder.Build();
        var serializer = new JsonMessageSerializer(catalog);
        return new(catalog, serializer);
    }

    private sealed record CatalogAndSerializer(IMessageCatalog Catalog, JsonMessageSerializer Serializer);
}

internal sealed class CapturingLogger<T> : IPalLogger<T>
{
    public int ErrorCount;
    public int WarningCount;

    // 三十轮重设计：诊断黑盒修复——原实现只计数不记文本，Kafka 消费循环失败时
    // 测试只能报裸 TimeoutException，无法区分"broker 断连/join 卡死/业务异常"。
    // 环形保留最近 5 条错误全文，失败时随断言输出。
    // 2026-11-05 增 Warning 文本环形（批次 A 显式 Commit 路径排障）：Commit 失败走
    // broker 的 Warning 安全包装，只有计数无文本时无法定位根因。
    private readonly Queue<string> _recentErrors = new();
    private readonly Queue<string> _recentWarnings = new();
    private readonly Lock _lock = new();

    public string RecentErrorsSummary
    {
        get
        {
            lock (_lock) return _recentErrors.Count == 0 ? "（无）" : string.Join(" | ", _recentErrors);
        }
    }

    public string RecentWarningsSummary
    {
        get
        {
            lock (_lock) return _recentWarnings.Count == 0 ? "（无）" : string.Join(" | ", _recentWarnings);
        }
    }

    public void Debug(string message) { }
    public void Information(string message) { }
    public void Warning(string message)
    {
        Interlocked.Increment(ref WarningCount);
        lock (_lock)
        {
            _recentWarnings.Enqueue(message);
            while (_recentWarnings.Count > 5) _recentWarnings.Dequeue();
        }
    }
    public void Error(Exception ex, string message)
    {
        Interlocked.Increment(ref ErrorCount);
        lock (_lock)
        {
            _recentErrors.Enqueue($"{ex.GetType().Name}: {ex.Message}");
            while (_recentErrors.Count > 5) _recentErrors.Dequeue();
        }
    }
    public bool IsEnabled(LogLevel level) => true;
}

public sealed partial class BrokerIntegrationTests
{
    [ClassDataSource<BrokerFixture>(Shared = SharedType.PerTestSession)]
    public required BrokerFixture Fixture { get; init; }

    [Before(Test)]
    public async Task Setup()
    {
        await Fixture.InitializeAsync();
        if (!Fixture.DockerAvailable)
            Skip.Test("Docker is not available — broker integration tests are skipped.");
    }

    // ── 三十轮重设计：Kafka 等待基建 ──
    // 原设计四个缺陷（诊断实战暴露）：① NullLogger 吞掉消费循环全部错误，120s 裸超时
    // 无从排查；② broker 完全不可达时报"测试失败"而非"环境不可用"；③ warmup 单发，
    // consumer join 慢于发送时消息白发；④ TimeoutException 无上下文。
    // 新设计：① CapturingLogger 记最近错误；② 预检 Skip（Fixture.KafkaAvailable）；
    // ③ WaitForSignalAsync 周期重发 warmup（幂等触发器：join 后任一条即就绪）；
    // ④ 超时异常携带消费侧错误摘要。

    /// <summary>Kafka broker 预检守卫——预检失败（broker 完全不可达）时显式 Skip。</summary>
    private void SkipIfKafkaUnavailable()
    {
        if (!Fixture.KafkaAvailable)
            Skip.Test("Kafka broker 预检失败（GetMetadata 不可达）——环境问题，非代码失败。检查服务器 Kafka 服务/网络后重试。");
    }

    /// <summary>RabbitMQ broker 预检守卫（unified v2.0 2026-08-20，对称 SkipIfKafkaUnavailable）——预检失败时显式 Skip。</summary>
    private void SkipIfRabbitUnavailable()
    {
        if (!Fixture.RabbitAvailable)
            Skip.Test("RabbitMQ broker 预检失败（AMQP 握手不可达）——环境问题，非代码失败。检查服务器 RabbitMQ 服务/网络后重试。（若为远程环境请检查 PALDDD_TEST_RABBIT_* 凭据配置）");
    }

    /// <summary>
    /// 等待信号（TCS Task）就绪，未就绪时每 15s 重发 warmup（幂等：consumer join 完成
    /// 后收到的任意一条 warmup 都会触发信号），总时限内未就绪抛带诊断的 TimeoutException。
    /// brokerAxis 参数化 broker 名（"Kafka"/"RabbitMQ"），供 Kafka/Rabbit 两轴共用（F22）。
    /// </summary>
    private static async Task WaitForSignalAsync<TBroker>(
        Task signal,
        Func<CancellationToken, ValueTask> resendWarmup,
        CapturingLogger<TBroker> logger,
        string brokerAxis,
        string signalName,
        TimeSpan total,
        CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.Add(total);
        while (DateTime.UtcNow < deadline)
        {
            var remaining = deadline - DateTime.UtcNow;
            var slice = TimeSpan.FromSeconds(15);
            if (slice > remaining) slice = remaining;

            var delay = Task.Delay(slice, ct);
            var completed = await Task.WhenAny(signal, delay).ConfigureAwait(false);
            if (completed == signal)
                return; // 信号已就绪
            // 15s 未就绪 → 重发 warmup（join 前的消息白发不浪费——Earliest 会追，且任一条即触发）
            await resendWarmup(ct).ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"{brokerAxis} 等待 {signalName} 超时（{total.TotalSeconds:0}s）。消费侧最近错误：{logger.RecentErrorsSummary}。" +
            $"若为空则 {brokerAxis} consumer 可能从未完成就绪（服务器断连型故障的特征：TCP 通但建连后被 RST）。");
    }

    [Test]
    [NotInParallel("broker-integration")]
    public async Task Kafka_PublishAndSubscribe_RoundTripsMessage(CancellationToken cancellationToken)
    {
        SkipIfKafkaUnavailable();
        var logger = new CapturingLogger<KafkaBroker>();
        var created = Fixture.CreateKafkaBroker(logger);
        await using var broker = created.Item1;
        var tag = Guid.NewGuid().ToString("N")[..8];
        var received = new TaskCompletionSource<TestMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var consumerReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var sub = await broker.SubscribeAsync<TestMessage>((msg, ct) =>
        {
            consumerReady.TrySetResult(); // handler 首次回调 = consumer join group + 消费链路通
            if (msg.Name == $"kafka-rt-{tag}") received.TrySetResult(msg);
            return ValueTask.CompletedTask;
        }, cancellationToken);

        // warmup + 周期重发（三十轮重设计：join 延迟/断连重试下单发会白发）
        await broker.PublishAsync(new TestMessage($"kafka-ready-{tag}"), cancellationToken);
        await WaitForSignalAsync(consumerReady.Task,
            ct => broker.PublishAsync(new TestMessage($"kafka-ready-{tag}"), ct),
            logger, "Kafka", "consumer join（warmup 回调）", TimeSpan.FromSeconds(120), cancellationToken);

        // consumer ready 后再发测试消息
        await broker.PublishAsync(new TestMessage($"kafka-rt-{tag}"), cancellationToken);

        var got = await received.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        await Assert.That(got.Name).IsEqualTo($"kafka-rt-{tag}");
    }

    [Test]
    [NotInParallel("broker-integration")]
    public async Task Kafka_ConsumerDispatchConcurrency_RunsHandlersInParallel(CancellationToken cancellationToken)
    {
        SkipIfKafkaUnavailable();
        var logger = new CapturingLogger<KafkaBroker>();
        var created = Fixture.CreateKafkaBroker(logger);
        await using var broker = created.Item1;
        broker.ConsumerDispatchConcurrency = 4;

        var tag = Guid.NewGuid().ToString("N")[..8];
        var prefix = $"kafka-conc-{tag}-";
        const int expected = 4;
        using var entered = new CountdownEvent(expected);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var sub = await broker.SubscribeAsync<TestMessage>(async (msg, ct) =>
        {
            ready.TrySetResult();
            if (!msg.Name.StartsWith(prefix, StringComparison.Ordinal))
                return;
            entered.Signal();
            if (entered.CurrentCount == 0)
                allEntered.TrySetResult();
            // 全部 handler 先停在屏障上：并发度 1 时只有首个能进入，allEntered 永不完成。
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        }, cancellationToken);

        var warmupName = $"kafka-conc-warmup-{tag}";
        await broker.PublishAsync(new TestMessage(warmupName), cancellationToken);
        await WaitForSignalAsync(ready.Task,
            ct => broker.PublishAsync(new TestMessage(warmupName), ct),
            logger, "Kafka", "consumer join（warmup 回调）", TimeSpan.FromSeconds(120), cancellationToken);

        for (var i = 0; i < expected; i++)
            await broker.PublishAsync(new TestMessage($"{prefix}{i}"), cancellationToken);

        await allEntered.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
        release.TrySetResult();
        await Assert.That(entered.CurrentCount).IsEqualTo(0);
    }

    [Test]
    [NotInParallel("broker-integration")]
    public async Task Kafka_HandlerCancellation_DoesNotLogHandlerFailure(CancellationToken cancellationToken)
    {
        SkipIfKafkaUnavailable();
        var logger = new CapturingLogger<KafkaBroker>();
        var kafka = Fixture.CreateKafkaBroker(logger);
        await using var broker = kafka.Item1;
        var tag = Guid.NewGuid().ToString("N")[..8];
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerEntered = false;

        var sub = await broker.SubscribeAsync<TestMessage>(async (msg, ct) =>
        {
            // 第一条消息：consumer 已 join group，确认消费链路通
            if (msg.Name == $"kafka-ready-{tag}")
            {
                ready.TrySetResult();
                return;
            }
            // 第二条消息：触发 cancel handler 测试
            if (msg.Name == $"kafka-cancel-{tag}" && !handlerEntered)
            {
                handlerEntered = true;
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
        }, cancellationToken);

        // warmup + 周期重发（三十轮重设计）
        await broker.PublishAsync(new TestMessage($"kafka-ready-{tag}"), cancellationToken);
        await WaitForSignalAsync(ready.Task,
            ct => broker.PublishAsync(new TestMessage($"kafka-ready-{tag}"), ct),
            logger, "Kafka", "consumer join（warmup 回调）", TimeSpan.FromSeconds(120), cancellationToken);

        // consumer ready 后发 cancel 测试消息
        await broker.PublishAsync(new TestMessage($"kafka-cancel-{tag}"), cancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        // ITM-286（R45）：稳定窗口——若 requeue:true 回归存在，重投需在消费者存活时落地
        // 才能使 handlerEntered 计数 >1（cancel 抢先则消息留队列、无消费者——假阴性）
        await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        await sub.DisposeAsync();

        await Assert.That(logger.ErrorCount).IsEqualTo(0);
    }

    [Test]
    [NotInParallel("broker-integration")]
    public async Task Kafka_MultipleMessages_AllReceived(CancellationToken cancellationToken)
    {
        SkipIfKafkaUnavailable();
        var logger = new CapturingLogger<KafkaBroker>();
        var created = Fixture.CreateKafkaBroker(logger);
        await using var broker = created.Item1;
        var received = new List<TestMessage>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prefix = $"kafka-multi-{Guid.NewGuid():N}".Substring(0, 20);
        var consumerReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var sub = await broker.SubscribeAsync<TestMessage>((msg, ct) =>
        {
            consumerReady.TrySetResult(); // handler 首次回调 = consumer join group + 消费链路通
            if (!msg.Name.StartsWith(prefix, StringComparison.Ordinal)) return ValueTask.CompletedTask;
            // P3#18：done 门限改按去重集合计数（原 received.Count >= 5 总计数）——重投递
            // 副本恰为第 5 个到达时总计数先到 5 而唯一消息不足 5 条，done 提前触发使下方
            // Distinct 断言假红（非消息缺失）。去重计数并入写锁计算（原 Count 读取在锁外，
            // 与写侧 List 构成读写竞态，一并收敛）；到 5 才触发保证 done 后 5 条唯一消息必齐。
            int uniqueCount;
            lock (received)
            {
                received.Add(msg);
                uniqueCount = received.Select(m => m.Name).Distinct().Count();
            }
            if (uniqueCount >= 5) done.TrySetResult();
            return ValueTask.CompletedTask;
        }, cancellationToken);

        // warmup + 周期重发（三十轮重设计）
        await broker.PublishAsync(new TestMessage($"kafka-ready-{prefix}"), cancellationToken);
        await WaitForSignalAsync(consumerReady.Task,
            ct => broker.PublishAsync(new TestMessage($"kafka-ready-{prefix}"), ct),
            logger, "Kafka", "consumer join（warmup 回调）", TimeSpan.FromSeconds(120), cancellationToken);

        for (var i = 0; i < 5; i++)
            await broker.PublishAsync(new TestMessage($"{prefix}-{i}"), cancellationToken);

        await done.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        // ITM-278（R43）：读侧同 lock 取快照——handler 线程持 lock 写 List，测试线程无锁读
        // Count 在 at-least-once 重投递并发到达时构成读写竞态（撕裂读/瞬时 6 假失败）
        // ITM-646：at-least-once 语义下重投递使精确 5 成为不稳定断言——改为 >= 5
        //（5 条唯一消息全部到达即满足"全部收到"，多出的重投递副本不构成本测试失败）。
        List<TestMessage> snapshot;
        lock (received) snapshot = [.. received];
        await Assert.That(snapshot.Count).IsGreaterThanOrEqualTo(5);
        await Assert.That(snapshot.Select(m => m.Name).Distinct().Count()).IsGreaterThanOrEqualTo(5);
    }

    // ── ITM-708（2026-10-27 清零轮）：Kafka 错误路径补齐（对齐 RabbitMQ 的死信/失败覆盖密度）──
    // 取消传播路径已有（Kafka_HandlerCancellation_DoesNotLogHandlerFailure）；此处补
    // ①投毒消息（handler 抛异常）不中止消费、失败被日志捕获；②后续消息继续到达。

    [Test]
    [NotInParallel("broker-integration")]
    public async Task Kafka_PoisonMessage_HandlerThrows_LoggedAndSubsequentMessagesConsumed(CancellationToken cancellationToken)
    {
        SkipIfKafkaUnavailable();
        var logger = new CapturingLogger<KafkaBroker>();
        var created = Fixture.CreateKafkaBroker(logger);
        await using var broker = created.Item1;
        var tag = Guid.NewGuid().ToString("N")[..8];
        var consumerReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var followUpReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var poisonSeen = false;

        await using var sub = await broker.SubscribeAsync<TestMessage>((msg, ct) =>
        {
            if (msg.Name == $"kafka-ready-{tag}")
            {
                consumerReady.TrySetResult();
                return ValueTask.CompletedTask;
            }
            // 投毒消息：handler 抛异常（模拟业务故障）——broker 适配器须记录失败而非崩溃消费循环
            if (msg.Name == $"kafka-poison-{tag}")
            {
                poisonSeen = true;
                throw new InvalidOperationException("poison handler failure (test)");
            }
            if (msg.Name == $"kafka-after-{tag}")
                followUpReceived.TrySetResult();
            return ValueTask.CompletedTask;
        }, cancellationToken);

        await broker.PublishAsync(new TestMessage($"kafka-ready-{tag}"), cancellationToken);
        await WaitForSignalAsync(consumerReady.Task,
            ct => broker.PublishAsync(new TestMessage($"kafka-ready-{tag}"), ct),
            logger, "Kafka", "consumer join（warmup 回调）", TimeSpan.FromSeconds(120), cancellationToken);

        await broker.PublishAsync(new TestMessage($"kafka-poison-{tag}"), cancellationToken);
        await broker.PublishAsync(new TestMessage($"kafka-after-{tag}"), cancellationToken);

        // 投毒后消费循环存活：后续消息继续被消费（30s 上限）
        await followUpReceived.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        await Assert.That(poisonSeen).IsTrue();
        // 失败被日志捕获（错误路径可观测——适配器不得吞异常）
        await Assert.That(logger.ErrorCount).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    [NotInParallel("broker-integration")]
    public async Task RabbitMq_PublishAndSubscribe_RoundTripsMessage(CancellationToken cancellationToken)
    {
        SkipIfRabbitUnavailable();
        // F22（T-DDD-6 四层防线 Rabbit 轴补全）：对称 Kafka 轴——CapturingLogger 记消费侧
        // 错误 + warmup-ready 信号重发 + 超时带诊断摘要（原 NullLogger + 固定 Delay(2) +
        // 裸 120s 超时，失败时无从排查且 queue 声明慢于发送时消息白发）
        var logger = new CapturingLogger<RabbitMqBroker>();
        var created = await Fixture.CreateRabbitMqBrokerAsync(logger);
        await using var broker = created.Item1;
        var tag = Guid.NewGuid().ToString("N")[..8];
        var received = new TaskCompletionSource<TestMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var consumerReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var sub = await broker.SubscribeAsync<TestMessage>((msg, ct) =>
        {
            consumerReady.TrySetResult(); // handler 首次回调 = queue 声明 + BasicConsume 链路通
            if (msg.Name == $"rmq-rt-{tag}") received.TrySetResult(msg);
            return ValueTask.CompletedTask;
        }, cancellationToken);

        // warmup + 周期重发（订阅启动慢于发送时消息无人消费——ready 前发的任一条 warmup 都会触发信号）
        await broker.PublishAsync(new TestMessage($"rmq-ready-{tag}"), cancellationToken);
        await WaitForSignalAsync(consumerReady.Task,
            ct => broker.PublishAsync(new TestMessage($"rmq-ready-{tag}"), ct),
            logger, "RabbitMQ", "consumer 就绪（warmup 回调）", TimeSpan.FromSeconds(120), cancellationToken);

        // consumer ready 后再发测试消息
        await broker.PublishAsync(new TestMessage($"rmq-rt-{tag}"), cancellationToken);

        var got = await received.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        await Assert.That(got.Name).IsEqualTo($"rmq-rt-{tag}");
    }

    [Test]
    [NotInParallel("broker-integration")]
    public async Task RabbitMq_ConsumerDispatchConcurrency_AllowsConcurrentHandlers(CancellationToken cancellationToken)
    {
        SkipIfRabbitUnavailable();
        var logger = new CapturingLogger<RabbitMqBroker>();
        var created = await Fixture.CreateRabbitMqBrokerAsync(logger);
        await using var broker = created.Item1;
        broker.ConsumerDispatchConcurrency = 2;

        var tag = Guid.NewGuid().ToString("N")[..8];
        var readyName = $"rmq-conc-ready-{tag}";
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothActive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;

        await using var sub = await broker.SubscribeAsync<TestMessage>(async (msg, ct) =>
        {
            if (msg.Name == readyName)
            {
                ready.TrySetResult();
                return;
            }
            if (!msg.Name.StartsWith("rmq-conc-", StringComparison.Ordinal)
                || !msg.Name.EndsWith(tag, StringComparison.Ordinal))
                return;

            if (Interlocked.Increment(ref active) == 2)
                bothActive.TrySetResult();
            try
            {
                await release.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }, cancellationToken);

        await broker.PublishAsync(new TestMessage(readyName), cancellationToken);
        await WaitForSignalAsync(ready.Task,
            ct => broker.PublishAsync(new TestMessage(readyName), ct),
            logger, "RabbitMQ", "并发消费就绪", TimeSpan.FromSeconds(120), cancellationToken);

        await broker.PublishAsync(new TestMessage($"rmq-conc-a-{tag}"), cancellationToken);
        await broker.PublishAsync(new TestMessage($"rmq-conc-b-{tag}"), cancellationToken);

        try
        {
            await bothActive.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            await Assert.That(Volatile.Read(ref active)).IsEqualTo(2);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Test]
    [NotInParallel("broker-integration")]
    public async Task RabbitMq_HandlerCancellation_DoesNotLogHandlerFailure(CancellationToken cancellationToken)
    {
        SkipIfRabbitUnavailable();
        var logger = new CapturingLogger<RabbitMqBroker>();
        var rabbit = await Fixture.CreateRabbitMqBrokerAsync(logger);
        await using var broker = rabbit.Item1;
        var tag = Guid.NewGuid().ToString("N")[..8];
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerEntered = false;

        var sub = await broker.SubscribeAsync<TestMessage>(async (msg, ct) =>
        {
            // warmup 消息确认 consumer ready
            if (msg.Name == $"rmq-ready-{tag}")
            {
                ready.TrySetResult();
                return;
            }
            // 测试消息触发 cancel handler
            if (msg.Name == $"rmq-cancel-{tag}" && !handlerEntered)
            {
                handlerEntered = true;
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
        }, cancellationToken);

        // 先发 warmup 确认 consumer 链路通畅 + 周期重发（F22：对称 Kafka 轴，裸 120s 等待无诊断）
        await broker.PublishAsync(new TestMessage($"rmq-ready-{tag}"), cancellationToken);
        await WaitForSignalAsync(ready.Task,
            ct => broker.PublishAsync(new TestMessage($"rmq-ready-{tag}"), ct),
            logger, "RabbitMQ", "consumer 就绪（warmup 回调）", TimeSpan.FromSeconds(120), cancellationToken);

        // consumer 已 ready，发测试消息
        await broker.PublishAsync(new TestMessage($"rmq-cancel-{tag}"), cancellationToken);
        // ITM-264：对齐 Kafka 同型测试的 30s——consumer 已 ready 信号确认，120s 是复制疏漏
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        // ITM-286（R45）：稳定窗口——若 requeue:true 回归存在，重投需在消费者存活时落地
        // 才能使 handlerEntered 计数 >1（cancel 抢先则消息留队列、无消费者——假阴性）
        await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        await sub.DisposeAsync();

        await Assert.That(logger.ErrorCount).IsEqualTo(0);
    }

    /// <summary>
    /// TST-121：Rabbit at-most-once 的非 OCE 失败半边——handler 抛 InvalidOperationException 时
    /// 应记一条 Error 日志并弃置（nack requeue:false），不重投（区别于 OCE 取消路径的零 Error）。
    /// 断言前留 200ms 稳定窗口：消费循环异步记日志，Dispose 后立即断言 ErrorCount 存在竞态。
    /// </summary>
    [Test]
    [NotInParallel("broker-integration")]
    public async Task RabbitMq_HandlerNonOceFailure_DeadLettersWithoutRequeue(CancellationToken cancellationToken)
    {
        SkipIfRabbitUnavailable();
        var logger = new CapturingLogger<RabbitMqBroker>();
        var rabbit = await Fixture.CreateRabbitMqBrokerAsync(logger);
        await using var broker = rabbit.Item1;
        var tag = Guid.NewGuid().ToString("N")[..8];
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerEntered = 0;

        await using var sub = await broker.SubscribeAsync<TestMessage>((msg, ct) =>
        {
            // warmup 消息确认 consumer ready
            if (msg.Name == $"rmq-ready-{tag}")
            {
                ready.TrySetResult();
                return ValueTask.CompletedTask;
            }
            // 测试消息抛非 OCE 异常。ITM-279（R44）：计数用 Increment——原 CompareExchange==0 才抛
            // 的形态下，requeue:true 回归时第二次进入 CAS 失败直接 return（被 ACK 不抛不计数），
            // handlerEntered 恒 1 断言对目标回归失明。Increment==1 时抛：首次进入抛异常（触发
            // nack requeue:false 路径），后续任何进入（重投回归）都会使计数 >1 → 断言必红。
            if (msg.Name == $"rmq-fail-{tag}" && Interlocked.Increment(ref handlerEntered) == 1)
            {
                entered.TrySetResult();
                throw new InvalidOperationException("simulated non-OCE handler failure");
            }
            return ValueTask.CompletedTask;
        }, cancellationToken);

        // 先发 warmup 确认 consumer 链路通畅 + 周期重发
        await broker.PublishAsync(new TestMessage($"rmq-ready-{tag}"), cancellationToken);
        await WaitForSignalAsync(ready.Task,
            ct => broker.PublishAsync(new TestMessage($"rmq-ready-{tag}"), ct),
            logger, "RabbitMQ", "consumer 就绪（warmup 回调）", TimeSpan.FromSeconds(120), cancellationToken);

        // consumer 已 ready，发测试消息
        await broker.PublishAsync(new TestMessage($"rmq-fail-{tag}"), cancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        // ITM-286（R45）：稳定窗口——若 requeue:true 回归存在，重投需在消费者存活时落地
        // 才能使 handlerEntered 计数 >1（cancel 抢先则消息留队列、无消费者——假阴性）
        await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        await sub.DisposeAsync();

        // 稳定窗口：Error 日志在消费循环线程异步写入，Dispose 后立即断言有竞态
        await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);

        // 弃置路径记恰好一条 Error（RabbitMqBroker 非 OCE catch 分支）；handler 仅进入一次 = 无重投
        await Assert.That(logger.ErrorCount).IsEqualTo(1);
        await Assert.That(Volatile.Read(ref handlerEntered)).IsEqualTo(1);
    }

    [Test]
    [NotInParallel("broker-integration")]
    public async Task RabbitMq_MultipleMessages_AllReceived(CancellationToken cancellationToken)
    {
        SkipIfRabbitUnavailable();
        // F22（T-DDD-6 四层防线 Rabbit 轴补全）：对称 Kafka 轴——CapturingLogger + warmup-ready
        // 信号重发 + 超时带诊断（原 NullLogger + 固定 Delay(2) + 裸 120s 超时）
        var logger = new CapturingLogger<RabbitMqBroker>();
        var created = await Fixture.CreateRabbitMqBrokerAsync(logger);
        await using var broker = created.Item1;
        var received = new List<TestMessage>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prefix = $"rmq-multi-{Guid.NewGuid():N}".Substring(0, 20);
        var consumerReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var sub = await broker.SubscribeAsync<TestMessage>((msg, ct) =>
        {
            consumerReady.TrySetResult(); // handler 首次回调 = queue 声明 + BasicConsume 链路通
            if (!msg.Name.StartsWith(prefix, StringComparison.Ordinal)) return ValueTask.CompletedTask;
            // P3#18：done 门限改按去重集合计数（原 received.Count >= 5 总计数）——重投递
            // 副本恰为第 5 个到达时总计数先到 5 而唯一消息不足 5 条，done 提前触发使下方
            // Distinct 断言假红（非消息缺失）。去重计数并入写锁计算（原 Count 读取在锁外，
            // 与写侧 List 构成读写竞态，一并收敛）；到 5 才触发保证 done 后 5 条唯一消息必齐。
            int uniqueCount;
            lock (received)
            {
                received.Add(msg);
                uniqueCount = received.Select(m => m.Name).Distinct().Count();
            }
            if (uniqueCount >= 5) done.TrySetResult();
            return ValueTask.CompletedTask;
        }, cancellationToken);

        // warmup + 周期重发（订阅启动慢于发送时消息无人消费——ready 信号触发后才开始发测试消息）
        var warmupName = $"rmq-ready-{Guid.NewGuid():N}"[..24];
        await broker.PublishAsync(new TestMessage(warmupName), cancellationToken);
        await WaitForSignalAsync(consumerReady.Task,
            ct => broker.PublishAsync(new TestMessage(warmupName), ct),
            logger, "RabbitMQ", "consumer 就绪（warmup 回调）", TimeSpan.FromSeconds(120), cancellationToken);

        for (var i = 0; i < 5; i++)
            await broker.PublishAsync(new TestMessage($"{prefix}-{i}"), cancellationToken);

        await done.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        // ITM-278（R43）：读侧同 lock 取快照——handler 线程持 lock 写 List，测试线程无锁读
        // Count 在 at-least-once 重投递并发到达时构成读写竞态（撕裂读/瞬时 6 假失败）
        // ITM-646：同 Kafka 轴——at-least-once 重投递下改 >= 5，唯一消息集仍须覆盖 5 条。
        List<TestMessage> snapshot;
        lock (received) snapshot = [.. received];
        await Assert.That(snapshot.Count).IsGreaterThanOrEqualTo(5);
        await Assert.That(snapshot.Select(m => m.Name).Distinct().Count()).IsGreaterThanOrEqualTo(5);
    }

    /// <summary>
    /// ITM-651：锁定 ITM-213+639 联合语义——publisher confirms 启用（fixture 改走
    /// RabbitMqBroker.CreateAsync）+ mandatory:true 下，发布到无绑定队列的 exchange 时
    /// broker 的 basic.return 必须被客户端转成 <see cref="PublishException"/> 而非静默
    /// "成功"（后者会使 Outbox 误标 Processed → 消息实际丢失）。此前该联合语义零集成锁定。
    /// 专用 exchange 恒无绑定：固定名 + durable 声明幂等（远程长期 broker 上残留恒为一个
    /// 空 exchange），且任何测试/并发会话都不会向它绑定队列，不受测试顺序影响。
    /// </summary>
    [Test]
    [NotInParallel("broker-integration")]
    public async Task RabbitMq_PublishUnroutableMessage_ThrowsPublishException(CancellationToken cancellationToken)
    {
        SkipIfRabbitUnavailable();

        // 专用 catalog：TestMessage 映射到恒无绑定的 exchange——fixture 默认 catalog 的
        // "test-message" 会被其余 Rabbit 测试的订阅队列绑定（并发会话亦然），重用会因
        // 路由成功而不抛异常 → 假失败
        const string unroutableExchange = "test-message-unroutable";
        var builder = new MessageCatalogBuilder();
        builder.Add(MessageDescriptor.Create(TestJsonContext.Default.TestMessage, unroutableExchange));
        var catalog = builder.Build();
        var serializer = new JsonMessageSerializer(catalog);

        // 自管连接：RabbitMqBroker.DisposeAsync 只释放 channel（所有权契约），连接由本
        // 测试持有并释放（await using 声明顺序保证 channel 先于连接释放）
        await using var connection = await Fixture.CreateRabbitConnectionAsync();
        await using var broker = await RabbitMqBroker.CreateAsync(
            connection, NullPalLogger<RabbitMqBroker>.Instance, serializer, catalog,
            ct: cancellationToken);

        // 无绑定 exchange + mandatory:true + confirms 启用 → broker 回 basic.return →
        // 客户端转 PublishException（先捕获再断言——ThrowsAsync 成功即已证明异常非空）
        var exception = await Assert.ThrowsAsync<PublishException>(
            () => broker.PublishAsync(new TestMessage("rmq-unroutable"), cancellationToken).AsTask());
        // IsReturn=true 锁定异常确因 basic.return（mandatory 路由失败）而非 confirm nack
        await Assert.That(exception!.IsReturn).IsTrue();
    }
}
