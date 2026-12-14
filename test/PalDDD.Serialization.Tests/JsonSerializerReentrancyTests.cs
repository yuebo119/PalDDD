using PalDDD.Serialization.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PalDDD.Serialization.Tests;

// ─────────────────────────────────────────────────────────────
// T3-18（2026-12-14 全量重读审计）：线程本地序列化池的重入防线
// ─────────────────────────────────────────────────────────────
// JsonMessageSerializer 的 ThreadStatic Writer/Buffer 池不可重入：自定义
// JsonConverter.Write 内同线程回调 Serialize 会 Clear 外层缓冲并 Reset writer，
// 外层已写字节被丢弃，产出截断 JSON——无异常、无日志，只在消费端报 JsonException。
// 修前只有注释声明，没有机械防线；修后深度 > 1 立即抛 InvalidOperationException。

public sealed record ReentrantMessage(string Payload);

/// <summary>在 Write 内同线程回调同一序列化器的 converter（重入探针）。</summary>
public sealed class ReentrantConverter : JsonConverter<ReentrantMessage>
{
    private static JsonMessageSerializer? _serializer;
    private static MessageDescriptor? _inner;

    /// <summary>注入重入目标（测试夹具一次性配置）。</summary>
    public static void Configure(JsonMessageSerializer serializer, MessageDescriptor inner)
    {
        _serializer = serializer;
        _inner = inner;
    }

    public override ReentrantMessage Read(
        ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => throw new NotSupportedException();

    public override void Write(
        Utf8JsonWriter writer, ReentrantMessage value, JsonSerializerOptions options)
    {
        // 同线程嵌套序列化另一条消息：复用同一 TLS 池，修前会清空外层缓冲。
        _serializer!.Serialize(new TestMessage("nested", 1), _inner!);
        writer.WriteStringValue(value.Payload);
    }
}

[JsonSerializable(typeof(ReentrantMessage))]
internal sealed partial class ReentrancyJsonContext : JsonSerializerContext;

/// <summary>序列化池重入防线（T3-18 锁定）。</summary>
public sealed class JsonSerializerReentrancyTests
{
    /// <summary>converter 内同线程回调序列化：显式失败而非产出截断 JSON。</summary>
    [Test]
    public async Task Serialize_ConverterReentersSameThread_ThrowsInsteadOfTruncating()
    {
        var options = new JsonSerializerOptions { Converters = { new ReentrantConverter() } };
        var context = new ReentrancyJsonContext(options);
        var builder = new MessageCatalogBuilder();
        var reentrant = builder.Add(context.ReentrantMessage, name: "reentrant-message");
        var inner = builder.Add(TestJsonContext.Default.TestMessage, name: "test-message");
        var serializer = new JsonMessageSerializer(builder.Build());

        ReentrantConverter.Configure(serializer, inner);

        var exception = await Assert.That(() =>
                serializer.Serialize(new ReentrantMessage("x"), reentrant))
            .Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("不可重入")
            .Because("修前静默产出截断 JSON（无异常），修后必须以可定位异常失败");
    }

    /// <summary>无嵌套的正常序列化不受守卫影响（不误伤，守卫深度归零）。</summary>
    [Test]
    public async Task Serialize_NoReentrancy_StillProducesPayload()
    {
        var builder = new MessageCatalogBuilder();
        var descriptor = builder.Add(TestJsonContext.Default.TestMessage, name: "test-message");
        var serializer = new JsonMessageSerializer(builder.Build());

        var first = serializer.Serialize(new TestMessage("a", 1), descriptor);
        var second = serializer.Serialize(new TestMessage("b", 2), descriptor);

        using var doc = JsonDocument.Parse(second);
        var id = doc.RootElement.GetProperty("Id").GetString();

        await Assert.That(id).IsEqualTo("b")
            .Because("连续两次正常序列化都必须成功（守卫在 Dispose 中归零）");
        await Assert.That(first.Length).IsGreaterThan(0);
    }
}
