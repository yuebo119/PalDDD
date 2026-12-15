using System.Text;

namespace PalDDD.Messaging.Tests;

// ─────────────────────────────────────────────────────────────
// MessageConsumeContext — 消费侧追踪头提取测试（八轮评审：追踪头消费端断链）
// 覆盖 FromHeaders 工厂：字节/字符串解码、键名映射、兜底 correlation、null 语义。
// ─────────────────────────────────────────────────────────────

public sealed class MessageConsumeContextTests
{
    [Test]
    public async Task FromHeaders_ByteValues_ExtractsAllTracingFields()
    {
        // 两个 Broker 写侧 AddHeader 均以 UTF-8 字节写入
        var headers = new Dictionary<string, object?>
        {
            ["traceparent"] = Encoding.UTF8.GetBytes("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"),
            ["tracestate"] = Encoding.UTF8.GetBytes("acme=orange,rig=honey"),
            ["x-correlation-id"] = Encoding.UTF8.GetBytes("01ARZ3NDEKTSV4RRFFQ69G5FAV"),
            ["x-causation-id"] = Encoding.UTF8.GetBytes("01ARZ3NDRQZ7QTNSK4DD3F9A5N"),
        };

        var context = MessageConsumeContext.FromHeaders(headers);

        await Assert.That(context!.TraceParent).IsEqualTo("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
        await Assert.That(context.TraceState).IsEqualTo("acme=orange,rig=honey");
        await Assert.That(context.CorrelationId).IsEqualTo("01ARZ3NDEKTSV4RRFFQ69G5FAV");
        await Assert.That(context.CausationId).IsEqualTo("01ARZ3NDRQZ7QTNSK4DD3F9A5N");
    }

    [Test]
    public async Task FromHeaders_StringValues_PassThrough()
    {
        // 宽容非本框架写入的字符串头（写侧为字节，但消费端不因表示不同而丢头）
        var headers = new Dictionary<string, object?>
        {
            ["traceparent"] = "00-abc-def-01",
            ["x-causation-id"] = "01ARZ3NDKK9Q3VQ7Z7V1F2K6FA",
        };

        var context = MessageConsumeContext.FromHeaders(headers);

        await Assert.That(context!.TraceParent).IsEqualTo("00-abc-def-01");
        await Assert.That(context.CausationId).IsEqualTo("01ARZ3NDKK9Q3VQ7Z7V1F2K6FA");
        await Assert.That(context.TraceState).IsNull();
        await Assert.That(context.CorrelationId).IsNull();
    }

    [Test]
    public async Task FromHeaders_NullHeadersAndNoFallback_ReturnsNull()
    {
        var context = MessageConsumeContext.FromHeaders(headers: null);

        await Assert.That(context).IsNull();
    }

    [Test]
    public async Task FromHeaders_EmptyHeadersWithFallback_ReturnsContextWithFallbackCorrelation()
    {
        // RabbitMQ 路径：correlation 写入 BasicProperties 而非 header，兜底参数生效
        var context = MessageConsumeContext.FromHeaders(
            headers: new Dictionary<string, object?>(),
            correlationId: "01ARZ3NFF4G5H6J7K8L9M0N1O2");

        await Assert.That(context!.CorrelationId).IsEqualTo("01ARZ3NFF4G5H6J7K8L9M0N1O2");
        await Assert.That(context.CausationId).IsNull();
        await Assert.That(context.Headers.Count).IsEqualTo(0);
    }

    [Test]
    public async Task FromHeaders_HeaderCorrelationTakesPrecedenceOverFallback()
    {
        var headers = new Dictionary<string, object?>
        {
            ["x-correlation-id"] = Encoding.UTF8.GetBytes("from-header"),
        };

        var context = MessageConsumeContext.FromHeaders(headers, correlationId: "from-fallback");

        await Assert.That(context!.CorrelationId).IsEqualTo("from-header");
    }

    // ═══════════════════════════════════════════════════════════════
    // ⚡ EPSL 地毯审计 2026-10-16 A 批 #14：无头 + 兜底 correlation 免字典构造
    // 旧码该形态（RabbitMQ 主流消费形态：correlation 走 BasicProperties 不走 header）
    // 每条消息白付一个空 Dictionary（~80B）+ 四次 TryGetValue。A-1（2026-10-11）补的是
    // 「无头且无兜底」格，本格是其姊妹漏格。行为契约不变（Headers 仍为空视图）。
    // ═══════════════════════════════════════════════════════════════

    [Test]
    public async Task FromHeaders_NullHeadersWithFallback_ReturnsCorrelationOnlyContext()
    {
        var context = MessageConsumeContext.FromHeaders(headers: null, correlationId: "01ARZ3NDEKTSV4RRFFQ69G5FAV");

        // 行为断言直取属性（context 为 null 时 NRE 即红，不用 IsNotNull 弱断言——
        // AssertionStrengthGateTests 棘轮口径）
        await Assert.That(context!.CorrelationId).IsEqualTo("01ARZ3NDEKTSV4RRFFQ69G5FAV");
        await Assert.That(context.CausationId).IsNull();
        await Assert.That(context.TraceParent).IsNull();
        await Assert.That(context.Headers.Count).IsEqualTo(0);
    }

    [Test]
    public async Task FromHeaders_NullHeadersWithFallback_NoDictionaryAllocation()
    {
        // 预热（JIT 成型 + 静态单例初始化）
        _ = MessageConsumeContext.FromHeaders(null, "corr-warmup");
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var baseline = GC.GetAllocatedBytesForCurrentThread();
        const int iterations = 10_000;
        for (var i = 0; i < iterations; i++)
            _ = MessageConsumeContext.FromHeaders(null, "01ARZ3NDEKTSV4RRFFQ69G5FAV");

        var alloc = GC.GetAllocatedBytesForCurrentThread() - baseline;

        // 预算构成（新码实测标定，2026-10-21）：单上下文对象 6 个引用字段（含 MessageId）
        // ≈ 72B/迭代。旧码（+ 空 Dictionary ≈ 80B ≈ 136B/迭代）仍在本预算下红——锁定的
        // 回归敏感点即相关消息消费路径空字典构造的重引入。
        await Assert.That(alloc).IsLessThanOrEqualTo(76L * iterations);
    }

    [Test]
    public async Task FromHeaders_UnknownValueType_DecodesAsNullButKeyRetainedInHeadersView()
    {
        // 未知头值类型（如 AMQP 非字符串标量）不猜测编码：追踪字段按缺失，Headers 视图保留键
        var headers = new Dictionary<string, object?>
        {
            ["traceparent"] = 12345L,
        };

        var context = MessageConsumeContext.FromHeaders(headers);

        await Assert.That(context!.TraceParent).IsNull();
        await Assert.That(context.Headers.ContainsKey("traceparent")).IsTrue();
        await Assert.That(context.Headers["traceparent"]).IsNull();
    }

    [Test]
    public async Task FromHeaders_EmptyByteArray_DecodesAsNull()
    {
        var headers = new Dictionary<string, object?>
        {
            ["tracestate"] = Array.Empty<byte>(),
        };

        var context = MessageConsumeContext.FromHeaders(headers);

        await Assert.That(context!.TraceState).IsNull();
    }

    [Test]
    public async Task FromHeaders_UnknownHeaders_PreservedInHeadersView()
    {
        var headers = new Dictionary<string, object?>
        {
            ["x-custom"] = Encoding.UTF8.GetBytes("value"),
        };

        var context = MessageConsumeContext.FromHeaders(headers);

        await Assert.That(context!.CorrelationId).IsNull();
        await Assert.That(context.Headers["x-custom"]).IsEqualTo("value");
    }

    [Test]
    public async Task HeaderNames_MatchWriteSideHeaderKeys()
    {
        // 锁读写两侧键名一致——写侧 CreateHeaders 与消费端 FromHeaders 共用这些常量
        await Assert.That(MessageConsumeContext.HeaderNames.TraceParent).IsEqualTo("traceparent");
        await Assert.That(MessageConsumeContext.HeaderNames.TraceState).IsEqualTo("tracestate");
        await Assert.That(MessageConsumeContext.HeaderNames.CorrelationId).IsEqualTo("x-correlation-id");
        await Assert.That(MessageConsumeContext.HeaderNames.CausationId).IsEqualTo("x-causation-id");
        await Assert.That(MessageConsumeContext.HeaderNames.SchemaVersion).IsEqualTo("x-schema-version");
        await Assert.That(MessageConsumeContext.HeaderNames.ContentType).IsEqualTo("x-content-type");
    }

    // ═══════════════════════════════════════════════════════════════
    // ⚡ 分配契约（EPSL 地毯审计 2026-10-11 A-1）
    // FromHeaders(null) 是本框架默认消费路径——KafkaBroker.FromKafkaHeaders 无表/空表直返 null、
    // RabbitMQ 无头消息同样落到 null 入参——每条消费消息一次调用，空入参必须零分配。
    // 旧码形态：字典构造在空判短路之前，每调用 ~80B（本测试在该形态下红）。
    // ═══════════════════════════════════════════════════════════════

    private const int AllocationIterations = 10_000;

    private static long MeasureAllocation(Action action)
    {
        action();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var baseline = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < AllocationIterations; i++)
            action();
        return GC.GetAllocatedBytesForCurrentThread() - baseline;
    }

    // 逃生槽（CI run 38149487218 实证，2026-10-11）：`_ = new byte[64]` 的丢弃分配在 Linux
    // Release + 分层 PGO 下可被 JIT 死存储消除——对照组测得 0 触发下限断言红（Windows 不消，
    // 本地绿 CI 红的平台分叉）。静态槽写入强制分配可观测，两处对照组（本文件与 Core.Tests
    // AllocationContractTests 先例）同款修复。
    private static byte[]? s_allocSink;

    [Test]
    public async Task MeasureAllocation_PositiveControl_ReportsNonZero()
    {
        // 仪器自证（对齐 Core.Tests AllocationContractTests 先例）：裁判先证明能测出分配，
        // 否则下方零分配断言可能恒真
        var alloc = MeasureAllocation(static () => s_allocSink = new byte[64]);
        await Assert.That(alloc >= 32L * AllocationIterations).IsTrue();
    }

    [Test]
    public async Task FromHeaders_NullHeadersZeroFallback_ZeroAllocation()
    {
        var alloc = MeasureAllocation(static () => _ = MessageConsumeContext.FromHeaders(headers: null));

        // 允许微量 GC 噪声（< 100B 总计）；旧码的空 Dictionary ~80B × 10k 迭代在此预算下红
        await Assert.That(alloc).IsLessThanOrEqualTo(100);
    }
}
