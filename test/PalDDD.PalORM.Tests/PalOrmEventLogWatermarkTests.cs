using PalDDD.EventLog;
using PalDDD.PalORM.Sqlite;
using PalORM;
using PalORM.Sqlite;
using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.PalORM.Tests;

// ─────────────────────────────────────────────────────────────
// T2-01（2026-12-12 优化方案，ADR-042 勘正版）：PalORM 栈事件日志提交水位
// ─────────────────────────────────────────────────────────────
// 与 Dapper 栈同语义：每次成功追加后把水位推进到本批最大位置（GREATEST），
// ReadAllAsync 只返回水位以内的行。水位表由调用方建表，缺失时读写行为与实施前一致。
// 锁定条款：水位随追加推进、水位不回退、水位行缺失时首次追加建行、读侧以水位为上界、
// 水位表缺失时读不受限且写入成功。

/// <summary>PalORM 栈提交水位（T2-01 锁定）。</summary>
public sealed class PalOrmEventLogWatermarkTests
{
    private const string EventsDdl =
        "CREATE TABLE events (global_position INTEGER PRIMARY KEY AUTOINCREMENT, event_id TEXT NOT NULL, event_id_bin BLOB, event_name TEXT NOT NULL, stream_name TEXT NOT NULL, stream_version INTEGER NOT NULL, schema_version INTEGER NOT NULL DEFAULT 1, content_type TEXT NOT NULL DEFAULT 'application/json', payload BLOB NOT NULL, metadata BLOB, recorded_at TEXT NOT NULL, actor_id TEXT, reason TEXT, correlation_id TEXT, causation_id TEXT, trace_parent TEXT, trace_state TEXT)";

    private const string WatermarkDdl =
        "CREATE TABLE event_log_watermark (id TEXT PRIMARY KEY, watermark INTEGER NOT NULL)";

    /// <summary>追加后水位等于末位全局位置，读侧返回全部行。</summary>
    [Test]
    public async Task Append_ThenRead_ReturnsAllRowsWithinWatermark(CancellationToken ct)
    {
        var (session, log) = await CreateAsync(withWatermark: true, ct);
        await using var _ = session;

        var result = await log.AppendAsync("wm", ExpectedStreamVersion.NoStream, [NewEvent("a"), NewEvent("b"), NewEvent("c")], ct);

        var watermark = await session.ScalarAsync<long?>($"SELECT watermark FROM event_log_watermark WHERE id = {"default"}", ct: ct);
        await Assert.That(watermark).IsEqualTo(result.LastGlobalPosition)
            .Because("追加提交后水位必须覆盖本批最大位置");

        var all = await ReadAllAsync(log, ct);
        await Assert.That(all.Count).IsEqualTo(3);
        await Assert.That(all[0].EventName).IsEqualTo("a");
        await Assert.That(all[2].EventName).IsEqualTo("c");
    }

    /// <summary>水位行被外部回拨后，追加只能把它抬高。</summary>
    [Test]
    public async Task Watermark_NeverMovesBackwards(CancellationToken ct)
    {
        var (session, log) = await CreateAsync(withWatermark: true, ct);
        await using var _ = session;

        await log.AppendAsync("wm", ExpectedStreamVersion.NoStream, [NewEvent("a"), NewEvent("b")], ct);
        await session.ExecuteAsync($"UPDATE event_log_watermark SET watermark = {0L} WHERE id = {"default"}", ct);

        var second = await log.AppendAsync("wm", ExpectedStreamVersion.Any, [NewEvent("c")], ct);

        var watermark = await session.ScalarAsync<long?>($"SELECT watermark FROM event_log_watermark WHERE id = {"default"}", ct: ct);
        await Assert.That(watermark).IsEqualTo(second.LastGlobalPosition)
            .Because("回拨后的水位必须被下一次追加抬回到本批最大位置");
    }

    /// <summary>水位表缺失时读侧不限制上界，写侧跳过推进且写入成功。</summary>
    [Test]
    public async Task MissingWatermarkTable_ReadIsUnrestrictedAndWriteSucceeds(CancellationToken ct)
    {
        var (session, log) = await CreateAsync(withWatermark: false, ct);
        await using var _ = session;

        await log.AppendAsync("wm", ExpectedStreamVersion.NoStream, [NewEvent("a"), NewEvent("b")], ct);

        var all = await ReadAllAsync(log, ct);
        await Assert.That(all.Count).IsEqualTo(2)
            .Because("水位表缺失时读侧必须回落旧行为");
    }

    /// <summary>水位表存在但无行：首次追加建行并写入本批最大位置。</summary>
    [Test]
    public async Task EmptyWatermarkTable_FirstAppendCreatesRow(CancellationToken ct)
    {
        var (session, log) = await CreateAsync(withWatermark: true, ct);
        await using var _ = session;

        var result = await log.AppendAsync("wm", ExpectedStreamVersion.NoStream, [NewEvent("a")], ct);

        var watermark = await session.ScalarAsync<long?>($"SELECT watermark FROM event_log_watermark WHERE id = {"default"}", ct: ct);
        await Assert.That(watermark).IsEqualTo(result.LastGlobalPosition)
            .Because("水位表存在而无行时，首次追加必须建行");
    }

    /// <summary>水位落后于已提交行时，读侧只返回水位以内的行，续读补上其余行。</summary>
    [Test]
    public async Task Read_ReturnsOnlyRowsWithinWatermark(CancellationToken ct)
    {
        var (session, log) = await CreateAsync(withWatermark: true, ct);
        await using var _ = session;

        await log.AppendAsync("wm", ExpectedStreamVersion.NoStream, [NewEvent("a"), NewEvent("b"), NewEvent("c")], ct);
        await session.ExecuteAsync($"UPDATE event_log_watermark SET watermark = {1L} WHERE id = {"default"}", ct);

        var within = await ReadAllAsync(log, ct);
        await Assert.That(within.Count).IsEqualTo(1)
            .Because("读侧必须以水位为上界，水位之外的行不得返回");
        await Assert.That(within[0].EventName).IsEqualTo("a");

        await session.ExecuteAsync($"UPDATE event_log_watermark SET watermark = {3L} WHERE id = {"default"}", ct);
        var resumed = await ReadAllAsync(log, ct, fromPosition: within[0].GlobalPosition + 1);
        await Assert.That(resumed.Count).IsEqualTo(2)
            .Because("续读必须补上水位推进前被挡住的行");
        await Assert.That(resumed[0].EventName).IsEqualTo("b");
        await Assert.That(resumed[1].EventName).IsEqualTo("c");
    }

    private static async Task<(DataSession<SqliteProvider> Session, SqliteEventLog Log)> CreateAsync(bool withWatermark, CancellationToken ct)
    {
        var session = await DataSession<SqliteProvider>.CreateAsync(
            DbOptions.Development("Data Source=:memory:"), ct);
        var connection = session.GetRawConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(ct);
        await MultiDialectFixture.ApplySchemaAsync(
            session, withWatermark ? [EventsDdl, WatermarkDdl] : [EventsDdl], ct);
        return (session, new SqliteEventLog(session));
    }

    private static EventData NewEvent(string name)
        => new(PalUlid.New(), name, 1, "application/json", new ReadOnlyMemory<byte>([1]), ReadOnlyMemory<byte>.Empty, EventAuditMetadata.Empty);

    private static async Task<List<RecordedEvent>> ReadAllAsync(SqliteEventLog log, CancellationToken ct, long fromPosition = 0)
    {
        var list = new List<RecordedEvent>();
        await foreach (var recorded in log.ReadAllAsync(fromPosition, int.MaxValue, ct))
            list.Add(recorded);
        return list;
    }
}
