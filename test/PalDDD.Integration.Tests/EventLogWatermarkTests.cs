using Microsoft.Data.Sqlite;
using PalDDD.Core.Diagnostics;
using PalDDD.Dapper;
using PalDDD.EventLog;
using PalDDD.Testing;
using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.Integration.Tests;

// ─────────────────────────────────────────────────────────────
// T2-01（2026-12-12 优化方案，ADR-042 勘正版）：事件日志提交水位
// ─────────────────────────────────────────────────────────────
// global_position 按取号顺序分配，提交顺序由数据库决定。读者在号 6 已可见而 5 尚未
// 提交时读到 6 并推进游标，位置 5 永久漏读。修后：每次成功追加后把水位推进到本批最大
// 位置（GREATEST），ReadAllAsync 只返回水位以内的行。
// 前置条件由调用方保证：水位行不存在时读写行为与实施前一致（见 MissingWatermarkRow 用例）。
// 锁定条款：水位随追加推进、读侧以水位为上界、水位不回退、水位行缺失时不限制。

[TUnit.Core.NotInParallel("dapper-global")]
public sealed class EventLogWatermarkTests
{
    private const string EventsDdl =
        "CREATE TABLE events (global_position INTEGER PRIMARY KEY AUTOINCREMENT, event_id TEXT NOT NULL, event_id_bin BLOB, event_name TEXT NOT NULL, stream_name TEXT NOT NULL, stream_version INTEGER NOT NULL, schema_version INTEGER NOT NULL DEFAULT 1, content_type TEXT NOT NULL DEFAULT 'application/json', payload BLOB NOT NULL, metadata BLOB, recorded_at TEXT NOT NULL, actor_id TEXT, reason TEXT, correlation_id TEXT, causation_id TEXT, trace_parent TEXT, trace_state TEXT)";

    private const string WatermarkDdl =
        "CREATE TABLE event_log_watermark (id TEXT PRIMARY KEY, watermark BIGINT NOT NULL)";

    /// <summary>追加 3 条后水位等于末位全局位置，读侧返回全部 3 条。</summary>
    [Test]
    public async Task Append_ThenRead_ReturnsAllRowsWithinWatermark(CancellationToken ct)
    {
        await using var conn = await OpenAsync(withWatermark: true, ct);
        var log = new DapperEventLog(conn, transaction: null, dbType: DapperDbType.Sqlite);

        var result = await log.AppendAsync("wm-stream", ExpectedStreamVersion.NoStream, [NewEvent("a"), NewEvent("b"), NewEvent("c")], ct);

        var watermark = await ScalarAsync<long>(conn, "SELECT watermark FROM event_log_watermark WHERE id = 'default'", ct);
        await Assert.That(watermark).IsEqualTo(result.LastGlobalPosition)
            .Because("追加提交后水位必须覆盖本批最大位置");

        var all = await ReadAllAsync(log, ct);
        await Assert.That(all.Select(e => e.EventName)).IsEquivalentTo(["a", "b", "c"]);
    }

    /// <summary>水位行被外部回拨后，追加只能把它抬高，不能让它降低。</summary>
    [Test]
    public async Task Watermark_NeverMovesBackwards(CancellationToken ct)
    {
        await using var conn = await OpenAsync(withWatermark: true, ct);
        var log = new DapperEventLog(conn, transaction: null, dbType: DapperDbType.Sqlite);

        await log.AppendAsync("wm-stream", ExpectedStreamVersion.NoStream, [NewEvent("a"), NewEvent("b")], ct);
        // 模拟回拨：水位落后于已提交行
        await ExecuteAsync(conn, "UPDATE event_log_watermark SET watermark = 0 WHERE id = 'default'", ct);

        var second = await log.AppendAsync("wm-stream", ExpectedStreamVersion.Any, [NewEvent("c")], ct);

        var watermark = await ScalarAsync<long>(conn, "SELECT watermark FROM event_log_watermark WHERE id = 'default'", ct);
        await Assert.That(watermark).IsEqualTo(second.LastGlobalPosition)
            .Because("回拨后的水位必须被下一次追加抬回到本批最大位置");
    }

    /// <summary>水位行缺失时读侧不限制上界，写侧跳过水位推进且写入成功（存量库零迁移）。</summary>
    [Test]
    public async Task MissingWatermarkRow_ReadIsUnrestrictedAndWriteStillSucceeds(CancellationToken ct)
    {
        await using var conn = await OpenAsync(withWatermark: false, ct);
        var log = new DapperEventLog(conn, transaction: null, dbType: DapperDbType.Sqlite);

        await log.AppendAsync("wm-stream", ExpectedStreamVersion.NoStream, [NewEvent("a"), NewEvent("b")], ct);

        var all = await ReadAllAsync(log, ct);
        await Assert.That(all.Count).IsEqualTo(2)
            .Because("水位表缺失时读侧必须回落旧行为");
        await Assert.That(await ScalarAsync<long>(conn, "SELECT COUNT(*) FROM events", ct)).IsEqualTo(2)
            .Because("水位表缺失不得影响写入");
    }

    /// <summary>水位行存在但落后于已提交行：读侧只返回水位以内的行（在途写者的号段不可见）。</summary>
    [Test]
    public async Task Read_ReturnsOnlyRowsWithinWatermark(CancellationToken ct)
    {
        await using var conn = await OpenAsync(withWatermark: true, ct);
        var log = new DapperEventLog(conn, transaction: null, dbType: DapperDbType.Sqlite);
        await log.AppendAsync("wm-stream", ExpectedStreamVersion.NoStream, [NewEvent("a"), NewEvent("b"), NewEvent("c")], ct);

        // 模拟：位置 3 的写者已提交但水位推进语句尚未执行，或位置 2、3 仍在途。
        await ExecuteAsync(conn, "UPDATE event_log_watermark SET watermark = 1 WHERE id = 'default'", ct);

        var all = await ReadAllAsync(log, ct);
        await Assert.That(all.Count).IsEqualTo(1)
            .Because("读侧必须以水位为上界，水位之外的行不得返回");
        await Assert.That(all[0].EventName).IsEqualTo("a")
            .Because("水位以内的首行必须返回");
        await Assert.That(all[0].GlobalPosition).IsEqualTo(1)
            .Because("返回的必须是水位以内的位置");

        // 水位推进后，从上次读到的位置续读，必须补上此前被挡住的行（延迟可见而非漏读）。
        await ExecuteAsync(conn, "UPDATE event_log_watermark SET watermark = 3 WHERE id = 'default'", ct);
        var resumed = await ReadAllAsync(log, ct, fromPosition: all[^1].GlobalPosition + 1);
        await Assert.That(resumed.Count).IsEqualTo(2)
            .Because("续读必须补上水位推进前被挡住的行");
        await Assert.That(resumed[0].EventName).IsEqualTo("b");
        await Assert.That(resumed[1].EventName).IsEqualTo("c");
    }

    /// <summary>水位表存在但无 default 行：首次追加必须自动建行，读侧按水位限制。</summary>
    [Test]
    public async Task EmptyWatermarkTable_FirstAppendCreatesRow(CancellationToken ct)
    {
        await using var conn = await OpenAsync(withWatermark: true, ct);
        await ExecuteAsync(conn, "DELETE FROM event_log_watermark", ct);
        var log = new DapperEventLog(conn, transaction: null, dbType: DapperDbType.Sqlite);

        await log.AppendAsync("wm-stream", ExpectedStreamVersion.NoStream, [NewEvent("a")], ct);

        var watermark = await ScalarAsync<long>(conn, "SELECT watermark FROM event_log_watermark WHERE id = 'default'", ct);
        await Assert.That(watermark).IsEqualTo(1)
            .Because("水位表存在而无行时，首次追加必须建行并写入本批最大位置");
    }

    private static EventData NewEvent(string name)
        => new(PalUlid.New(), name, 1, "application/json", new ReadOnlyMemory<byte>([1]), ReadOnlyMemory<byte>.Empty, EventAuditMetadata.Empty);

    private static async Task<SqliteConnection> OpenAsync(bool withWatermark, CancellationToken ct)
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        await ExecuteAsync(conn, EventsDdl, ct);
        if (withWatermark)
            await ExecuteAsync(conn, WatermarkDdl, ct);
        return conn;
    }

    private static async Task ExecuteAsync(SqliteConnection conn, string sql, CancellationToken ct)
    {
        await using var command = conn.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<T> ScalarAsync<T>(SqliteConnection conn, string sql, CancellationToken ct)
    {
        await using var command = conn.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync(ct);
        return (T)value!;
    }

    private static async Task<List<RecordedEvent>> ReadAllAsync(DapperEventLog log, CancellationToken ct, long fromPosition = 0)
    {
        var list = new List<RecordedEvent>();
        await foreach (var recorded in log.ReadAllAsync(fromPosition, int.MaxValue, ct))
            list.Add(recorded);
        return list;
    }
}
