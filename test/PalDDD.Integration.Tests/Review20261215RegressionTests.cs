using System.Data.Common;
using System.Text.Json.Serialization;
using PalDDD.PalORM.Sqlite;
using PalDDD.Projections;
using PalDDD.Serialization;
using PalDDD.Serialization.Evolution;
using PalDDD.Serialization.Json;
using PalORM;
using PalORM.Sqlite;
using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.Integration.Tests;

// ─────────────────────────────────────────────────────────────
// 2026-12-15 评审回归锁（R10 / R11 / R12 / R24；InMemory / PalORM）
// ─────────────────────────────────────────────────────────────

/// <summary>2026-12-15 评审 P0/P1 的跨栈回归锁定（6.0.0 起为 InMemory / PalORM 双栈）。</summary>
public sealed partial class Review20261215RegressionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    // ═══════════════════════════════════════════════════════════════
    // R10：投影重置后旧代完成请求不得确认新代工作
    // ═══════════════════════════════════════════════════════════════

    /// <summary>R10：InMemory/PalORM 双栈——Reset 后旧租约对象的 MarkCompleted 必须静默失效。</summary>
    [Test]
    public async Task R10_ProjectionReset_StaleCompletion_IsIgnored_AcrossTwoStacks(CancellationToken ct)
    {
        await AssertStaleCompletionIgnoredAsync(new InMemoryProjectionCheckpointStore(), ct);

        await using var session = await DataSession<SqliteProvider>.CreateAsync(
            DbOptions.Development("Data Source=:memory:"), ct);
        var conn = session.GetRawConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync(ct);
        await ExecuteDdlAsync(conn, ProjectionDdl, ct);
        await AssertStaleCompletionIgnoredAsync(new SqliteProjectionCheckpointStore(session), ct);
    }

    private static async Task AssertStaleCompletionIgnoredAsync(IProjectionCheckpointStore store, CancellationToken ct)
    {
        var a = await store.TryStartAsync("P", "S", "0", Now, Timeout, ct)
            ?? throw new InvalidOperationException("首次 TryStart 必须成功");
        await store.ResetAsync("P", "S", ct);
        var b = await store.TryStartAsync("P", "S", "0", Now, Timeout, ct)
            ?? throw new InvalidOperationException("Reset 后 TryStart 必须成功");
        await Assert.That(b.Revision).IsEqualTo(a.Revision)
            .Because("复位后新租约 Revision 数值与旧代相同（重置只删行——R10 根因）");

        await store.MarkCompletedAsync(a, Now.AddSeconds(1), ct);

        var after = await store.GetAsync("P", "S", "0", ct);
        await Assert.That(after!.Status).IsEqualTo(ProjectionCheckpointStatus.Processing)
            .Because("重置前的完成请求必须被代号守卫拒绝，新代租约保持 Processing");

        await store.MarkCompletedAsync(b, Now.AddSeconds(2), ct);
        var completed = await store.GetAsync("P", "S", "0", ct);
        await Assert.That(completed!.Status).IsEqualTo(ProjectionCheckpointStatus.Completed)
            .Because("新代租约的正常完成不受影响");
    }

    // ═══════════════════════════════════════════════════════════════
    // R11 / R12：投影重建尾批停止标记与先校验后重置
    // ═══════════════════════════════════════════════════════════════

    /// <summary>R11：尾批被他人持有（未满批）时 ReplayDetailedAsync 必须报告 StoppedForLease。</summary>
    [Test]
    public async Task R11_TailBatchHeldByOther_ReportsStoppedForLease(CancellationToken ct)
    {
        foreach (var width in new[] { 2, 1000 })
        {
            var store = new InMemoryProjectionCheckpointStore();
            _ = await store.TryStartAsync("P", "S", "0", DateTimeOffset.UtcNow, Timeout, ct)
                ?? throw new InvalidOperationException("持有租约的 TryStart 必须成功");

            var processor = new ProjectionProcessor<int>(new NoopPHandler(), store) { CheckpointBatchSize = width };
            var rebuilder = new ProjectionRebuilder<int>("P", "S", new SingleEventSource(), store, processor);

            var result = await rebuilder.ReplayDetailedAsync(ct);

            await Assert.That(result.Processed).IsEqualTo(0);
            await Assert.That(result.StoppedForLease).IsTrue()
                .Because($"批宽 {width} 的持有中尾批必须返回 StoppedForLease（修前尾批遗漏停止标记，误报已追平）");
        }
    }

    /// <summary>R11 对照：尾批全已完成时不得误报 StoppedForLease。</summary>
    [Test]
    public async Task R11_AllCompleted_DoesNotReportStoppedForLease(CancellationToken ct)
    {
        var store = new InMemoryProjectionCheckpointStore();
        var done = await store.TryStartAsync("P", "S", "0", Now, Timeout, ct);
        await store.MarkCompletedAsync(done!, Now, ct);

        var processor = new ProjectionProcessor<int>(new NoopPHandler(), store) { CheckpointBatchSize = 1000 };
        var rebuilder = new ProjectionRebuilder<int>("P", "S", new SingleEventSource(), store, processor);

        var result = await rebuilder.ReplayDetailedAsync(ct);

        await Assert.That(result.Processed).IsEqualTo(0);
        await Assert.That(result.StoppedForLease).IsFalse();
    }

    /// <summary>R12：非法批配置必须在 Reset 之前拒绝，旧检查点保持原样。</summary>
    [Test]
    public async Task R12_RebuildInvalidConfig_KeepsExistingCheckpoint(CancellationToken ct)
    {
        var store = new InMemoryProjectionCheckpointStore();
        var lease = await store.TryStartAsync("P", "S", "0", Now, Timeout, ct);
        await store.MarkCompletedAsync(lease!, Now, ct);

        var processor = new ProjectionProcessor<int>(new NoopPHandler(), store) { CheckpointBatchSize = 1000 };
        var rebuilder = new ProjectionRebuilder<int>("P", "S", new SingleEventSource(), store, processor)
        {
            CheckpointFlushInterval = Timeout, // == 默认处理超时 5 分钟：非法
        };

        await Assert.That(async () => await rebuilder.RebuildAsync(ct))
            .Throws<InvalidOperationException>();

        var after = await store.GetAsync("P", "S", "0", ct)
            ?? throw new InvalidOperationException("旧检查点不得被删除");
        await Assert.That(after.Status).IsEqualTo(ProjectionCheckpointStatus.Completed)
            .Because("配置校验必须先于 Reset——修前 Reset 已把旧检查点删掉");
    }

    // ═══════════════════════════════════════════════════════════════
    // R24：非泛型升级步骤返回错误类型必须被拒绝
    // ═══════════════════════════════════════════════════════════════

    /// <summary>R24：非泛型 MessageUpgradeStep 返回错误 CLR 类型时必须抛 MessageEvolutionException。</summary>
    [Test]
    public async Task R24_UpgradeStepReturningWrongClrType_Throws(CancellationToken ct)
    {
        _ = ct;
        var d1 = MessageDescriptor.Create(R24Json.Default.String, "wire", 1);
        var d2 = MessageDescriptor.Create(R24Json.Default.Int32, "wire", 2);
        var pipe = new MessageEvolutionBuilder()
            .Add(new MessageUpgradeStep(d1, d2, x => x))
            .Build();
        var serializer = new JsonMessageSerializer(MessageCatalog.Empty);

        await Assert.That(() => pipe.Upgrade("\"1\""u8, d1, d2, serializer))
            .Throws<MessageEvolutionException>();
    }

    // ── 共享 DDL / 类型 / 辅助 ──

    private static readonly string[] ProjectionDdl =
    [
        "CREATE TABLE projection_checkpoints (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, position TEXT NOT NULL, status INTEGER NOT NULL, updated_at TEXT NOT NULL, lease_until TEXT NOT NULL, revision INTEGER NOT NULL DEFAULT 0, error TEXT, PRIMARY KEY (projection_name, source_name, position))",
        "CREATE TABLE projection_checkpoint_epochs (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (projection_name, source_name))",
        "CREATE TABLE projection_checkpoint_cursors (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, next_position INTEGER, min_incomplete INTEGER, incomplete_count INTEGER NOT NULL DEFAULT 0, fallback INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (projection_name, source_name))",
        "CREATE TABLE projection_checkpoint_incomplete_ranges (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, start_position INTEGER NOT NULL, end_position INTEGER NOT NULL, PRIMARY KEY (projection_name, source_name, generation, start_position))",
    ];

    private static async Task ExecuteDdlAsync(DbConnection connection, string[] statements, CancellationToken ct)
    {
        foreach (var sql in statements)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    private sealed class NoopPHandler : IProjectionHandler<int>
    {
        public string ProjectionName => "P";

        public ValueTask ProjectAsync(int v, ProjectionContext ctx, CancellationToken ct = default)
            => ValueTask.CompletedTask;
    }

    private sealed class SingleEventSource : IEventReplaySource<int>
    {
        public async IAsyncEnumerable<ReplayEvent<int>> ReadAsync(
            string sourceName,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield return new(sourceName, "0", Now, 123);
        }
    }

    [JsonSerializable(typeof(string))]
    [JsonSerializable(typeof(int))]
    private sealed partial class R24Json : JsonSerializerContext;
}
