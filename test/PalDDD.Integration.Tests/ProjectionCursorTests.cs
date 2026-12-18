using System.Data.Common;
using PalDDD.PalORM.Sqlite;
using PalDDD.Projections;
using PalORM;
using PalORM.Sqlite;

namespace PalDDD.Integration.Tests;

// ─────────────────────────────────────────────────────────────
// 2026-12-16 评审 D1/D2：投影持久化连续完成游标
//   · 完成游标按投影+源主键读取，无新增数据时不扫描历史检查点；
//   · 未完成区间单独记录，组首/组末冲突与确认失败均不跨缺口；
//   · 非数值位置回退旧聚合路径；Reset 清空游标。
// ─────────────────────────────────────────────────────────────

public sealed class ProjectionCursorTests
{
    private const string Ddl =
        "CREATE TABLE projection_checkpoints (" +
        "projection_name TEXT NOT NULL, source_name TEXT NOT NULL, position TEXT NOT NULL, " +
        "status INTEGER NOT NULL, updated_at TEXT NOT NULL, lease_until TEXT NOT NULL, " +
        "revision INTEGER NOT NULL DEFAULT 0, error TEXT, PRIMARY KEY (projection_name, source_name, position));" +
        "CREATE TABLE projection_checkpoint_epochs (" +
        "projection_name TEXT NOT NULL, source_name TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, " +
        "PRIMARY KEY (projection_name, source_name));" +
        "CREATE TABLE projection_checkpoint_cursors (" +
        "projection_name TEXT NOT NULL, source_name TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, " +
        "next_position INTEGER, min_incomplete INTEGER, incomplete_count INTEGER NOT NULL DEFAULT 0, " +
        "fallback INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (projection_name, source_name));" +
        "CREATE TABLE projection_checkpoint_incomplete_ranges (" +
        "projection_name TEXT NOT NULL, source_name TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, " +
        "start_position INTEGER NOT NULL, end_position INTEGER NOT NULL, " +
        "PRIMARY KEY (projection_name, source_name, generation, start_position));";

    [Test]
    public async Task InMemory_Cursor_ReadsFrontier_FallbackAndReset(CancellationToken ct)
    {
        var store = new InMemoryProjectionCheckpointStore();
        await CompleteAsync(store, "cursor", "s", "0", ct);
        await CompleteAsync(store, "cursor", "s", "1", ct);
        await Assert.That(await store.GetResumePositionAsync("cursor", "s", ct)).IsEqualTo("2");

        // 位置 2 失败成为洞：续读停在 2，后面位置完成不得跨过洞。
        var hole = await store.TryStartAsync("cursor", "s", "2", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), ct);
        await store.MarkFailedAsync(hole!, "boom", DateTimeOffset.UtcNow, ct);
        await CompleteAsync(store, "cursor", "s", "3", ct);
        await Assert.That(await store.GetResumePositionAsync("cursor", "s", ct)).IsEqualTo("2");

        // 洞补完成后推进到 max+1。
        var retry = await store.TryStartAsync("cursor", "s", "2", DateTimeOffset.UtcNow.AddMinutes(1), TimeSpan.FromMinutes(1), ct);
        await store.MarkCompletedAsync(retry!, DateTimeOffset.UtcNow, ct);
        await Assert.That(await store.GetResumePositionAsync("cursor", "s", ct)).IsEqualTo("4");

        await store.ResetAsync("cursor", "s", ct);
        await Assert.That(await store.GetResumePositionAsync("cursor", "s", ct)).IsNull();

        // 非数值位置保留旧路径（返回 null 回退全量）。
        await CompleteAsync(store, "fallback", "s", "0", ct);
        await CompleteAsync(store, "fallback", "s", "not-a-number", ct);
        await Assert.That(await store.GetResumePositionAsync("fallback", "s", ct)).IsNull();
    }

    [Test]
    public async Task PalOrm_Cursor_CoreBehaviorAndGapSafety(CancellationToken ct)
    {
        await using var session = await DataSession<SqliteProvider>.CreateAsync(
            DbOptions.Development("Data Source=:memory:"), ct);
        var conn = session.GetRawConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync(ct);
        await ExecuteSqlAsync(conn, Ddl, ct);
        var store = new SqliteProjectionCheckpointStore(session);

        await CompleteAsync(store, "p", "s", "0", ct);
        await CompleteAsync(store, "p", "s", "1", ct);
        await Assert.That(await store.GetResumePositionAsync("p", "s", ct)).IsEqualTo("2");

        var heldEnd = await store.TryStartAsync("edge", "s", "9", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), ct);
        var anchor = await store.TryStartAsync("edge", "s", "0", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), ct);
        await Assert.That(heldEnd is null).IsFalse();
        await Assert.That(anchor is null).IsFalse();
        await Assert.That(await store.GetResumePositionAsync("edge", "s", ct)).IsEqualTo("0");
        await store.MarkCompletedAsync(anchor!, DateTimeOffset.UtcNow, ct);
        await Assert.That(await store.GetResumePositionAsync("edge", "s", ct)).IsEqualTo("9");

        await store.ResetAsync("p", "s", ct);
        await Assert.That(await store.GetResumePositionAsync("p", "s", ct)).IsNull();

        await CompleteAsync(store, "bad", "s", "0", ct);
        await CompleteAsync(store, "bad", "s", "bad-position", ct);
        await Assert.That(await store.GetResumePositionAsync("bad", "s", ct)).IsNull();
    }

    private static async Task CompleteAsync(
        IProjectionCheckpointStore store, string projection, string source, string position, CancellationToken ct)
    {
        var checkpoint = await store.TryStartAsync(
            projection, source, position, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), ct)
            ?? throw new InvalidOperationException($"TryStart returned null for {projection}/{position}");
        await store.MarkCompletedAsync(checkpoint, DateTimeOffset.UtcNow, ct);
    }

    private static async Task ExecuteSqlAsync(DbConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }

    private sealed record CursorEvent;

    private sealed class CursorHandler(string projectionName) : IProjectionHandler<CursorEvent>
    {
        public string ProjectionName => projectionName;

        public ValueTask ProjectAsync(CursorEvent message, ProjectionContext context, CancellationToken ct = default)
            => ValueTask.CompletedTask;
    }

    /// <summary>模拟检查点确认失败（读模型已写、MarkCompleted 抛异常）的存储装饰器。</summary>
    private sealed class ThrowingMarkCompletedStore(IProjectionCheckpointStore inner) : IProjectionCheckpointStore
    {
        public ValueTask<ProjectionCheckpoint?> GetAsync(
            string projectionName, string sourceName, string position, CancellationToken ct = default)
            => inner.GetAsync(projectionName, sourceName, position, ct);

        public ValueTask<ProjectionCheckpoint?> TryStartAsync(
            string projectionName, string sourceName, string position,
            DateTimeOffset startedAt, TimeSpan processingTimeout, CancellationToken ct = default)
            => inner.TryStartAsync(projectionName, sourceName, position, startedAt, processingTimeout, ct);

        public ValueTask MarkCompletedAsync(
            ProjectionCheckpoint checkpoint, DateTimeOffset completedAt, CancellationToken ct = default)
            => throw new InvalidOperationException("simulated confirmation failure");

        public ValueTask MarkFailedAsync(
            ProjectionCheckpoint checkpoint, string failureReason, DateTimeOffset failedAt, CancellationToken ct = default)
            => inner.MarkFailedAsync(checkpoint, failureReason, failedAt, ct);

        public ValueTask ResetAsync(string projectionName, string sourceName, CancellationToken ct = default)
            => inner.ResetAsync(projectionName, sourceName, ct);
    }

}