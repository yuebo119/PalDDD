using PalDDD.Core;
using PalDDD.Dapper;
using PalDDD.PalORM.Stores;
using PalDDD.Serialization;
using PalDDD.Serialization.Json;
using PalDDD.Transactions;
using System.Text.Json.Serialization;

// ═══════════════════════════════════════════════════════════════
// PalDDD.Aot 元包 PublishAot 样本（T3-09）
// 只引用元包，验证路线 A 的聚合依赖图在 Native AOT 下可发布、可运行：
// 序列化往返 + Outbox 租约标记 + Inbox 幂等 + PalORM/Dapper 程序集可加载。
// ═══════════════════════════════════════════════════════════════

var failures = 0;
void Check(string name, bool condition)
{
    Console.WriteLine($"{(condition ? "OK" : "FAILED")}: {name}");
    if (!condition)
        failures++;
}

// ── 1. 消息序列化往返（元包聚合 Serialization）──
var catalogBuilder = new MessageCatalogBuilder();
catalogBuilder.Add(AotMetapackageJsonContext.Default.SampleMessage, name: "aot-metapackage-sample");
var catalog = catalogBuilder.Build();
var descriptor = catalog.Find("aot-metapackage-sample")
    ?? throw new InvalidOperationException("aot-metapackage-sample was not registered.");
var serializer = new JsonMessageSerializer(catalog);
var payload = serializer.Serialize(new SampleMessage("metapackage", 7), descriptor);
var restored = serializer.Deserialize(payload.Span, descriptor);
Check("serialize round-trip", restored is SampleMessage { Name: "metapackage", Count: 7 });

// ── 2. Outbox 租约 + 终态（元包聚合 Transactions）──
var outbox = new InMemoryOutboxStore();
await outbox.AddMessageAsync(new OutboxMessage
{
    Type = descriptor.Name,
    Payload = payload.ToArray(),
    ContentType = descriptor.ContentType,
    SchemaVersion = descriptor.SchemaVersion
}).ConfigureAwait(false);
var leased = await outbox.LeasePendingMessagesAsync(
    10, "aot-metapackage-sample", TimeSpan.FromMinutes(2), new OutboxOptions().MaxRetryCount, CancellationToken.None).ConfigureAwait(false);
Check("outbox lease", leased.Count == 1);
if (leased.Count == 1)
    await outbox.MarkProcessedAsync(leased[0], DateTimeOffset.UtcNow).ConfigureAwait(false);
Check("outbox marked processed", leased.Count == 1 && leased[0].Status == OutboxStatus.Processed);

// ── 3. Inbox 幂等（元包聚合 Transactions）──
var inbox = new InMemoryInboxStore();
var first = await inbox.TryStartProcessingAsync(
    "aot-metapackage-consumer", "msg-1", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
var duplicate = await inbox.TryStartProcessingAsync(
    "aot-metapackage-consumer", "msg-1", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
Check("inbox first attempt", first is not null);
Check("inbox deduplication", duplicate is null);

// ── 4. PalORM/Dapper 核心程序集经元包到达且类型可保留（typeof 防裁剪）──
Check("PalORM core assembly reachable", typeof(PalOrmSagaStateStore<,>).Assembly.GetName().Name == "PalDDD.PalORM");
Check("Dapper core assembly reachable", typeof(DapperOutboxStore).Assembly.GetName().Name == "PalDDD.Dapper");

if (failures != 0)
    Environment.Exit(1);

Console.WriteLine("✅ PalDDD.AotMetapackageSample — all checks passed.");

internal sealed record SampleMessage(string Name, int Count);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SampleMessage))]
internal sealed partial class AotMetapackageJsonContext : JsonSerializerContext;
