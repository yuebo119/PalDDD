using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using PalDDD.Dapper;
using PalDDD.EventLog;
using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.Integration.Tests;

// ─────────────────────────────────────────────────────────────
// 性能 A / R03 验收（2026-12-16）：Dapper 事件日志 SQLite 分块追加
//   · 1/2/63/64/65/127/128/256 及大载荷：命令数、B/批、提交次数与原子性；
//   · 中间段重复、末段重复、版本冲突、外部事务回滚与取消令牌。
// ─────────────────────────────────────────────────────────────

public sealed class DapperEventLogChunkingTests
{
    private const string Ddl = """
        CREATE TABLE events (
            global_position INTEGER PRIMARY KEY AUTOINCREMENT,
            event_id        TEXT NOT NULL,
            event_id_bin    BLOB,
            event_name      TEXT NOT NULL,
            stream_name     TEXT NOT NULL,
            stream_version  INTEGER NOT NULL,
            schema_version  INTEGER NOT NULL DEFAULT 1,
            content_type    TEXT NOT NULL DEFAULT 'application/json',
            payload         BLOB NOT NULL,
            metadata        BLOB,
            recorded_at     TEXT NOT NULL,
            actor_id        TEXT,
            reason          TEXT,
            correlation_id  TEXT,
            causation_id    TEXT,
            trace_parent    TEXT,
            trace_state     TEXT
        );
        CREATE UNIQUE INDEX idx_events_stream ON events(stream_name, stream_version);
        CREATE UNIQUE INDEX idx_events_event_id ON events(event_id);
        """;

    private static EventData[] MakeEvents(int count, int payloadBytes = 2)
    {
        var payload = new byte[payloadBytes];
        var metadata = Array.Empty<byte>();
        var events = new EventData[count];
        for (var i = 0; i < count; i++)
        {
            events[i] = new EventData(
                PalUlid.New(),
                "chunk.event.v1",
                1,
                "application/json",
                payload,
                metadata,
                EventAuditMetadata.Empty);
        }
        return events;
    }

    [Test]
    public async Task AppendAsync_ChunkMatrix_CommandCountsCommitsAndAllocation(CancellationToken ct)
    {
        foreach (var n in new[] { 1, 2, 63, 64, 65, 127, 128, 256 })
        {
            await using var inner = new SqliteConnection("Data Source=:memory:");
            await inner.OpenAsync(ct);
            await using var conn = new CountingDbConnection(inner);
            await ExecuteSqlAsync(conn, Ddl, ct);
            var log = new DapperEventLog(conn, dbType: DapperDbType.Sqlite);
            var events = MakeEvents(n);

            conn.Reset();
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            var result = await log.AppendAsync("chunk-matrix", ExpectedStreamVersion.NoStream, events, ct);
            sw.Stop();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

            await Assert.That(result.FirstStreamVersion).IsEqualTo(0);
            await Assert.That(result.LastStreamVersion).IsEqualTo(n - 1);

            var chunks = n > 64 ? (n + 63) / 64 : 1;
            // 命令口径：1 次版本预检 + chunks 条批量 INSERT + 1 次水位推进（新实例首次追加探测）。
            await Assert.That(conn.CommandCount).IsEqualTo(2 + chunks)
                .Because($"n={n}: 1 次版本预检 + {chunks} 条批量 INSERT + 1 次水位推进；实际命令: {string.Join(" || ", conn.Commands)}");
            await Assert.That(conn.BeginCount).IsEqualTo(n > 64 ? 1 : 0)
                .Because("n>64 分块路径自建单个事务；单语句原子路径不需要额外事务");
            await Assert.That(conn.CommitCount).IsEqualTo(n > 64 ? 1 : 0);
            await Assert.That(conn.RollbackCount).IsEqualTo(0);
            await Assert.That(await ScalarLongAsync(conn, "SELECT COUNT(*) FROM events", ct)).IsEqualTo(n);

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"perf-A n={n} commands={conn.CommandCount} commits={conn.CommitCount} alloc={allocated}B allocPerEvent={allocated / (double)n:F1}B elapsedMs={sw.Elapsed.TotalMilliseconds:F2}"));
        }
    }

    [Test]
    public async Task AppendAsync_LargePayload_ChunkedAndPersisted(CancellationToken ct)
    {
        const int count = 128;
        const int payloadBytes = 64 * 1024;
        await using var inner = new SqliteConnection("Data Source=:memory:");
        await inner.OpenAsync(ct);
        await using var conn = new CountingDbConnection(inner);
        await ExecuteSqlAsync(conn, Ddl, ct);
        var log = new DapperEventLog(conn, dbType: DapperDbType.Sqlite);
        var events = MakeEvents(count, payloadBytes);

        conn.Reset();
        var result = await log.AppendAsync("chunk-large", ExpectedStreamVersion.NoStream, events, ct);

        await Assert.That(result.LastStreamVersion).IsEqualTo(count - 1);
        await Assert.That(conn.CommandCount).IsEqualTo(4)
            .Because("128 条 / SQLite 64 行分块 = 1 次版本预检 + 2 条批量 INSERT + 1 次水位推进");
        await Assert.That(await ScalarLongAsync(conn, "SELECT COUNT(*) FROM events", ct)).IsEqualTo(count);
        await Assert.That(await ScalarLongAsync(conn, "SELECT MAX(length(payload)) FROM events", ct))
            .IsEqualTo(payloadBytes);
        await Assert.That(await ScalarLongAsync(conn, "SELECT MAX(stream_version) FROM events", ct))
            .IsEqualTo(count - 1);
    }

    [Test]
    public async Task AppendAsync_MiddleOrLastChunkDuplicate_RollsBackAllRows(CancellationToken ct)
    {
        foreach (var duplicateIndex in new[] { 70, 129 })
        {
            await using var inner = new SqliteConnection("Data Source=:memory:");
            await inner.OpenAsync(ct);
            await using var conn = new CountingDbConnection(inner);
            await ExecuteSqlAsync(conn, Ddl, ct);
            var log = new DapperEventLog(conn, dbType: DapperDbType.Sqlite);
            var events = MakeEvents(130);
            events[duplicateIndex] = events[0]; // 中间段（第二块）或末段重复首事件 EventId

            await Assert.That(async () => await log.AppendAsync(
                    "chunk-dup", ExpectedStreamVersion.NoStream, events, ct))
                .Throws<Exception>();

            await Assert.That(await ScalarLongAsync(conn, "SELECT COUNT(*) FROM events", ct)).IsEqualTo(0)
                .Because($"duplicateIndex={duplicateIndex}: 自建事务必须整体回滚，前序块不得残留");
            await Assert.That(conn.RollbackCount).IsEqualTo(1);
        }
    }

    [Test]
    public async Task AppendAsync_VersionConflict_ThrowsWithoutPartialRows(CancellationToken ct)
    {
        await using var inner = new SqliteConnection("Data Source=:memory:");
        await inner.OpenAsync(ct);
        await using var conn = new CountingDbConnection(inner);
        await ExecuteSqlAsync(conn, Ddl, ct);
        var log = new DapperEventLog(conn, dbType: DapperDbType.Sqlite);

        await log.AppendAsync("chunk-conflict", ExpectedStreamVersion.NoStream, MakeEvents(2), ct);

        await Assert.That(async () => await log.AppendAsync(
                "chunk-conflict", ExpectedStreamVersion.Exact(0), MakeEvents(70), ct))
            .Throws<EventStreamConcurrencyException>();
        await Assert.That(await ScalarLongAsync(conn, "SELECT COUNT(*) FROM events", ct)).IsEqualTo(2);

        // 正确版本的分块追加（>64）成功续接。
        var appended = await log.AppendAsync("chunk-conflict", ExpectedStreamVersion.Exact(1), MakeEvents(70), ct);
        await Assert.That(appended.FirstStreamVersion).IsEqualTo(2);
        await Assert.That(appended.LastStreamVersion).IsEqualTo(71);
        await Assert.That(await ScalarLongAsync(conn, "SELECT COUNT(*) FROM events", ct)).IsEqualTo(72);
    }

    [Test]
    public async Task AppendAsync_ExternalTransactionRollbackAndCancellation_LeaveNoRows(CancellationToken ct)
    {
        await using (var inner = new SqliteConnection("Data Source=:memory:"))
        {
            await inner.OpenAsync(ct);
            await using var conn = new CountingDbConnection(inner);
            await ExecuteSqlAsync(conn, Ddl, ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            var log = new DapperEventLog(conn, tx, DapperDbType.Sqlite);

            await log.AppendAsync("chunk-ext-tx", ExpectedStreamVersion.NoStream, MakeEvents(130), ct);
            await Assert.That(await ScalarLongAsync(conn, "SELECT COUNT(*) FROM events", ct)).IsEqualTo(130);

            await tx.RollbackAsync(ct);
            await Assert.That(await ScalarLongAsync(conn, "SELECT COUNT(*) FROM events", ct)).IsEqualTo(0);
        }

        await using (var inner = new SqliteConnection("Data Source=:memory:"))
        {
            await inner.OpenAsync(ct);
            await using var conn = new CountingDbConnection(inner);
            await ExecuteSqlAsync(conn, Ddl, ct);
            var log = new DapperEventLog(conn, dbType: DapperDbType.Sqlite);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.That(async () => await log.AppendAsync(
                    "chunk-cancel", ExpectedStreamVersion.NoStream, MakeEvents(130), cts.Token))
                .Throws<OperationCanceledException>();
            await Assert.That(await ScalarLongAsync(conn, "SELECT COUNT(*) FROM events", ct)).IsEqualTo(0);
        }
    }

    private static async Task ExecuteSqlAsync(CountingDbConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<long> ScalarLongAsync(CountingDbConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }
}
