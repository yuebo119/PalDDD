using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PalDDD.EventLog;
using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.Integration.Tests;

// ─────────────────────────────────────────────────────────────
// T2-01（2026-12-12 优化方案，ADR-042 勘正版）：EF Core 栈事件日志提交水位
// ─────────────────────────────────────────────────────────────
// 与 Dapper/PalORM 栈同语义：每次成功追加后把水位推进到本批最大位置（GREATEST），
// ReadAllAsync 只返回水位以内的行。EF 的水位表由模型定义，EnsureCreated 或迁移建表；
// 已部署未迁移的库表缺失时读写行为与实施前一致。
// 锁定条款：水位随追加推进、水位不回退、水位行缺失时首次追加建行、读侧以水位为上界、
// 水位表缺失时读不受限且写入成功。

/// <summary>EF Core 栈提交水位（T2-01 锁定）。</summary>
public sealed class EventLogWatermarkEfTests
{
    // EF 栈的物理契约是 PascalCase（表名 = DbSet 名，列名 = 属性名），与 Dapper/PalORM
    // 的 snake_case 契约不同；手工建表必须按 EF 形态，否则列名不匹配。
    private const string EventsDdl =
        "CREATE TABLE \"Events\" (\"GlobalPosition\" INTEGER NOT NULL CONSTRAINT \"PK_Events\" PRIMARY KEY AUTOINCREMENT, \"EventId\" TEXT NOT NULL, \"EventIdBin\" BLOB NULL, \"EventName\" TEXT NOT NULL, \"StreamName\" TEXT NOT NULL, \"StreamVersion\" INTEGER NOT NULL, \"SchemaVersion\" INTEGER NOT NULL, \"ContentType\" TEXT NOT NULL, \"Payload\" BLOB NOT NULL, \"Metadata\" BLOB NOT NULL, \"RecordedAt\" TEXT NOT NULL, \"ActorId\" TEXT NULL, \"Reason\" TEXT NULL, \"CorrelationId\" TEXT NULL, \"CausationId\" TEXT NULL, \"TraceParent\" TEXT NULL, \"TraceState\" TEXT NULL)";

    // EF 栈的位置由 Hi/Lo 分配器表分配（从 0 起），与 SQLite 自增的 1 起不同。
    private const string AllocatorDdl =
        "CREATE TABLE \"GlobalPositionAllocators\" (\"Id\" TEXT NOT NULL CONSTRAINT \"PK_GlobalPositionAllocators\" PRIMARY KEY, \"NextGlobalPosition\" INTEGER NOT NULL, \"Revision\" INTEGER NOT NULL)";

    /// <summary>追加后水位等于末位全局位置，读侧返回全部行。</summary>
    [Test]
    public async Task Append_ThenRead_ReturnsAllRowsWithinWatermark(CancellationToken ct)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        await using var context = CreateContext(conn);
        await context.Database.EnsureCreatedAsync(ct);

        var result = await context.AppendAsync("wm", ExpectedStreamVersion.NoStream, [NewEvent("a"), NewEvent("b"), NewEvent("c")], ct);

        var watermark = await context.Watermarks.AsNoTracking()
            .Where(x => x.Id == EventLogWatermark.SingletonId)
            .Select(x => (long?)x.Watermark)
            .FirstOrDefaultAsync(ct);
        await Assert.That(watermark).IsEqualTo(result.LastGlobalPosition)
            .Because("追加提交后水位必须覆盖本批最大位置");

        var all = await ReadAllAsync(context, ct);
        await Assert.That(all.Count).IsEqualTo(3);
        await Assert.That(all[0].EventName).IsEqualTo("a");
        await Assert.That(all[2].EventName).IsEqualTo("c");
    }

    /// <summary>水位行被外部回拨后，追加只能把它抬高。</summary>
    [Test]
    public async Task Watermark_NeverMovesBackwards(CancellationToken ct)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        await using var context = CreateContext(conn);
        await context.Database.EnsureCreatedAsync(ct);

        await context.AppendAsync("wm", ExpectedStreamVersion.NoStream, [NewEvent("a"), NewEvent("b")], ct);
        await context.Database.ExecuteSqlRawAsync(
            "UPDATE event_log_watermark SET watermark = 0 WHERE id = 'default'", ct);

        var second = await context.AppendAsync("wm", ExpectedStreamVersion.Any, [NewEvent("c")], ct);

        var watermark = await context.Watermarks.AsNoTracking()
            .Where(x => x.Id == EventLogWatermark.SingletonId)
            .Select(x => (long?)x.Watermark)
            .FirstOrDefaultAsync(ct);
        await Assert.That(watermark).IsEqualTo(second.LastGlobalPosition)
            .Because("回拨后的水位必须被下一次追加抬回到本批最大位置");
    }

    /// <summary>水位表缺失（已部署未迁移）：读侧不限制上界，写侧跳过推进且写入成功。</summary>
    [Test]
    public async Task MissingWatermarkTable_ReadIsUnrestrictedAndWriteSucceeds(CancellationToken ct)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        // 手工建 events 与分配器表而不建水位表，模拟已部署未迁移的库
        await using (var ddl = conn.CreateCommand())
        {
            ddl.CommandText = EventsDdl + ";" + AllocatorDdl;
            await ddl.ExecuteNonQueryAsync(ct);
        }
        await using var context = CreateContext(conn);

        await context.AppendAsync("wm", ExpectedStreamVersion.NoStream, [NewEvent("a"), NewEvent("b")], ct);

        var all = await ReadAllAsync(context, ct);
        await Assert.That(all.Count).IsEqualTo(2)
            .Because("水位表缺失时读侧必须回落旧行为");
    }

    /// <summary>水位表存在但无行：首次追加建行并写入本批最大位置。</summary>
    [Test]
    public async Task EmptyWatermarkTable_FirstAppendCreatesRow(CancellationToken ct)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        await using var context = CreateContext(conn);
        await context.Database.EnsureCreatedAsync(ct);

        var result = await context.AppendAsync("wm", ExpectedStreamVersion.NoStream, [NewEvent("a")], ct);

        var watermark = await context.Watermarks.AsNoTracking()
            .Where(x => x.Id == EventLogWatermark.SingletonId)
            .Select(x => (long?)x.Watermark)
            .FirstOrDefaultAsync(ct);
        await Assert.That(watermark).IsEqualTo(result.LastGlobalPosition)
            .Because("水位表存在而无行时，首次追加必须建行");
    }

    /// <summary>水位落后于已提交行时，读侧只返回水位以内的行，续读补上其余行。</summary>
    [Test]
    public async Task Read_ReturnsOnlyRowsWithinWatermark(CancellationToken ct)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        await using var context = CreateContext(conn);
        await context.Database.EnsureCreatedAsync(ct);

        var appended = await context.AppendAsync("wm", ExpectedStreamVersion.NoStream, [NewEvent("a"), NewEvent("b"), NewEvent("c")], ct);
        // EF 栈位置由 Hi/Lo 分配（从 0 起），用实际首末位置而非硬编码值。
        await context.Database.ExecuteSqlRawAsync(
            "UPDATE event_log_watermark SET watermark = {0} WHERE id = 'default'", [appended.FirstGlobalPosition], ct);

        var within = await ReadAllAsync(context, ct);
        await Assert.That(within.Count).IsEqualTo(1)
            .Because("读侧必须以水位为上界，水位之外的行不得返回");
        await Assert.That(within[0].EventName).IsEqualTo("a");

        await context.Database.ExecuteSqlRawAsync(
            "UPDATE event_log_watermark SET watermark = {0} WHERE id = 'default'", [appended.LastGlobalPosition], ct);
        var resumed = await ReadAllAsync(context, ct, fromPosition: within[0].GlobalPosition + 1);
        await Assert.That(resumed.Count).IsEqualTo(2)
            .Because("续读必须补上水位推进前被挡住的行");
        await Assert.That(resumed[0].EventName).IsEqualTo("b");
        await Assert.That(resumed[1].EventName).IsEqualTo("c");
    }

    private static ProbeEventLogContext CreateContext(SqliteConnection conn)
        => new(new DbContextOptionsBuilder<ProbeEventLogContext>().UseSqlite(conn).Options);

    private static EventData NewEvent(string name)
        => new(PalUlid.New(), name, 1, "application/json", new ReadOnlyMemory<byte>([1]), ReadOnlyMemory<byte>.Empty, EventAuditMetadata.Empty);

    private static async Task<List<RecordedEvent>> ReadAllAsync(EventLogDbContext context, CancellationToken ct, long fromPosition = 0)
    {
        var list = new List<RecordedEvent>();
        await foreach (var recorded in context.ReadAllAsync(fromPosition, int.MaxValue, ct))
            list.Add(recorded);
        return list;
    }

    private sealed class ProbeEventLogContext(DbContextOptions options) : EventLogDbContext(options);
}
