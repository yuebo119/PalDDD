using System.Data.Common;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PalDDD.Dapper;
using PalDDD.EventLog;
using PalDDD.PalORM.Sqlite;
using PalDDD.Projections;
using PalDDD.Serialization;
using PalDDD.Serialization.Evolution;
using PalDDD.Serialization.Json;
using PalDDD.Transactions;
using PalORM;
using PalORM.Sqlite;
using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.Integration.Tests;

// ─────────────────────────────────────────────────────────────
// 2026-12-15 评审回归锁（R01 / R05 / R06 / R07 / R10）
// ─────────────────────────────────────────────────────────────

/// <summary>2026-12-15 评审 P0/P1 的跨栈回归锁定。</summary>
public sealed partial class Review20261215RegressionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    // ═══════════════════════════════════════════════════════════════
    // R01：EF 全局游标不再越过后续提交（关系型 = 序号行 + 同事务提交）
    // ═══════════════════════════════════════════════════════════════

    /// <summary>R01：A→B→A 串行交替追加（修前 Hi/Lo 两段预留读到 0、2、1 且游标漏读版本 2）。</summary>
    [Test]
    public async Task R01_EfEventLog_AlternatingAppenders_PositionFollowsCommitOrder_NoMissedEvents(CancellationToken ct)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<RegEventLogContext>().UseSqlite(conn).Options;
        await using var a = new RegEventLogContext(options);
        await using var b = new RegEventLogContext(options);
        await a.Database.EnsureCreatedAsync(ct);

        var r0 = await a.AppendAsync("s", ExpectedStreamVersion.NoStream, [Event(0)], ct);
        var r1 = await b.AppendAsync("s", ExpectedStreamVersion.Exact(0), [Event(1)], ct);
        var cursor = r1.LastGlobalPosition + 1;
        var r2 = await a.AppendAsync("s", ExpectedStreamVersion.Exact(1), [Event(2)], ct);

        await Assert.That(r0.FirstGlobalPosition).IsEqualTo(0);
        await Assert.That(r1.FirstGlobalPosition).IsEqualTo(1)
            .Because("位置必须按提交序连续分配（修前 Hi/Lo 第二写者从 1000 起）");
        await Assert.That(r2.FirstGlobalPosition).IsEqualTo(2);

        var resumed = await ReadAsync(a.ReadAllAsync(cursor), ct);
        await Assert.That(resumed).IsEqualTo("2@2")
            .Because("从游标续读必须看到后续提交的最低号事件（修前为空——版本 2 被永久漏读）");

        var all = await ReadAsync(a.ReadAllAsync(), ct);
        await Assert.That(all).IsEqualTo("0@0,1@1,2@2");
    }

    /// <summary>R01：分配后回滚——位置分配随事务回滚，下一追加不出现间隙。</summary>
    [Test]
    public async Task R01_EfEventLog_RolledBackAppend_ReusesPositionNoGap(CancellationToken ct)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<RegEventLogContext>().UseSqlite(conn).Options;
        await using var db = new RegEventLogContext(options);
        await db.Database.EnsureCreatedAsync(ct);

        await db.AppendAsync("a", ExpectedStreamVersion.NoStream, [Event(0)], ct);
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await db.AppendAsync("b", ExpectedStreamVersion.NoStream, [Event(1)], ct);
            await tx.RollbackAsync(ct);
        }

        var next = await db.AppendAsync("b", ExpectedStreamVersion.NoStream, [Event(2)], ct);
        await Assert.That(next.FirstGlobalPosition).IsEqualTo(1)
            .Because("分配与事件同事务——回滚后位置回退，下一次追加复用该位置");
        var all = await ReadAsync(db.ReadAllAsync(), ct);
        await Assert.That(all).IsEqualTo("0@0,0@1");
    }

    // ═══════════════════════════════════════════════════════════════
    // R02：EF 追加取消后的统一清理边界
    // ═══════════════════════════════════════════════════════════════

    /// <summary>R02：保存阶段取消后不得残留 Added 跟踪条目，后续无关保存写入 0 行。</summary>
    [Test]
    public async Task R02_EfAppend_CancelledSave_CleansTrackedEntries(CancellationToken ct)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<CancelOnceEventLogContext>().UseSqlite(conn).Options;
        await using var db = new CancelOnceEventLogContext(options);
        await db.Database.EnsureCreatedAsync(ct);

        await Assert.That(async () => await db.AppendAsync(
                "S", ExpectedStreamVersion.NoStream, [Event(0)], ct))
            .Throws<OperationCanceledException>();

        var pendingAdded = db.ChangeTracker.Entries<StoredEvent>().Count(e => e.State == EntityState.Added);
        await Assert.That(pendingAdded).IsEqualTo(0)
            .Because("取消异常逃逸前必须精确分离本批新增 Entry（修前残留 Added 1 条）");

        await db.SaveChangesAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM \"Events\"";
        await Assert.That(Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture))
            .IsEqualTo(0)
            .Because("后续无关保存不得把取消批次幽灵写入");
    }

    // ═══════════════════════════════════════════════════════════════
    // R03 / R04：Dapper EventLog 批量原子性与取消令牌
    // ═══════════════════════════════════════════════════════════════

    /// <summary>R03：Dapper SQLite 超过批宽（64）的失败追加必须整体回滚（0 行残留）。</summary>
    [Test]
    public async Task R03_DapperEventLog_LargeBatchFailure_RollsBackAllRows(CancellationToken ct)
    {
        foreach (var n in new[] { 65, 128 })
        {
            await using var conn = new SqliteConnection("Data Source=:memory:");
            await conn.OpenAsync(ct);
            await ExecuteDdlAsync(conn, EventLogDdl, ct);
            var log = new DapperEventLog(conn);

            var events = new EventData[n];
            for (var i = 0; i < n; i++)
                events[i] = Event(i);
            events[^1] = events[0]; // 最后一条复用首条 EventId → 唯一索引失败

            await Assert.That(async () => await log.AppendAsync(
                    "s", ExpectedStreamVersion.NoStream, events, ct))
                .Throws<Exception>();

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM events";
            await Assert.That(Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture))
                .IsEqualTo(0)
                .Because($"n={n} 多次公开调用才共享事务的旧形态失败后会留下部分行；一次逻辑追加默认必须原子");
        }
    }

    /// <summary>R03 对照：大批判追加成功时整批落库（SQLite 超过 64 条走分块多行插入）。</summary>
    [Test]
    public async Task R03_DapperEventLog_LargeBatchSuccess_WritesAllRows(CancellationToken ct)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        await ExecuteDdlAsync(conn, EventLogDdl, ct);
        var log = new DapperEventLog(conn);

        var events = new EventData[128];
        for (var i = 0; i < events.Length; i++)
            events[i] = Event(i);

        var result = await log.AppendAsync("s", ExpectedStreamVersion.NoStream, events, ct);

        await Assert.That(result.FirstStreamVersion).IsEqualTo(0);
        await Assert.That(result.LastStreamVersion).IsEqualTo(127);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM events";
        await Assert.That(Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture))
            .IsEqualTo(128);
    }

    /// <summary>R04：入口传已取消令牌时不得写入任何行。</summary>
    [Test]
    public async Task R04_DapperEventLog_PreCancelledToken_WritesNothing(CancellationToken ct)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        await ExecuteDdlAsync(conn, EventLogDdl, ct);
        var log = new DapperEventLog(conn);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.That(async () => await log.AppendAsync(
                "x", ExpectedStreamVersion.NoStream, [Event(0)], cts.Token))
            .Throws<OperationCanceledException>();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM events";
        await Assert.That(Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture))
            .IsEqualTo(0)
            .Because("已取消令牌在入口即被检出，不得写入 1 行");
    }

    // ═══════════════════════════════════════════════════════════════
    // R05：EF Saga 单笔租用路径正常保存
    // ═══════════════════════════════════════════════════════════════

    /// <summary>R05：EF TryLeaseAsync 返回跟踪实体——业务推进后 SaveChangesAsync 真正落库并释放租约。</summary>
    [Test]
    public async Task R05_EfSaga_ExecuteLeased_SavesBusinessStateAndReleasesLease(CancellationToken ct)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<RegSagaContext>().UseSqlite(conn).Options;
        var state = new RegSagaState { CurrentState = "Start", Status = SagaStatus.Active };
        await using (var seed = new RegSagaContext(options))
        {
            await seed.Database.EnsureCreatedAsync(ct);
            seed.SagaStates.Add(state);
            await seed.SaveChangesAsync(ct);
        }

        await using (var ctx = new RegSagaContext(options))
        {
            var saga = new SimpleRegSaga();
            var result = await saga.ExecuteLeasedAsync(
                state, new object(), ctx, "owner-a", TimeSpan.FromMinutes(1), ct);

            await Assert.That(result.CurrentState).IsEqualTo("Done");
            await Assert.That(saga.Executions).IsEqualTo(1);
        }

        await using var verify = new RegSagaContext(options);
        var row = await verify.SagaStates.AsNoTracking().SingleAsync(ct);
        await Assert.That(row.CurrentState).IsEqualTo("Done")
            .Because("EF 单笔租用路径的业务推进必须落库（修前返回 Detached → 误报 saga 租约丢失且状态未保存）");
        await Assert.That(row.LeasedBy).IsNull();
    }

    // ═══════════════════════════════════════════════════════════════
    // R06：替换实例保留租用身份；推进不回退成新增
    // ═══════════════════════════════════════════════════════════════

    /// <summary>R06：步骤返回新实例时沿用租用 ID/版本，库中不出现重复行。</summary>
    [Test]
    public async Task R06_DapperSaga_ReplacementInstance_PreservesLeasedIdentity_CreatesNoDuplicateRow(CancellationToken ct)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        await ExecuteDdlAsync(conn, SagaDdl, ct);
        var store = new DapperSagaStateStore<RegSagaState>(
            conn, jsonTypeInfo: RegSagaJsonContext.Default.RegSagaState, dbType: DapperDbType.Sqlite);

        var state = new RegSagaState { CurrentState = "Start", Status = SagaStatus.Active };
        await Assert.That(await store.SaveChangesAsync(state, ct)).IsEqualTo(1);

        var saga = new ReplacingRegSaga();
        var changed = await saga.ExecuteLeasedAsync(
            state, new object(), store, "owner-a", TimeSpan.FromMinutes(1), ct);

        await Assert.That(changed.SagaId).IsEqualTo(state.SagaId);
        await Assert.That(changed.CurrentState).IsEqualTo("Done");

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM saga_states";
        await Assert.That(Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture))
            .IsEqualTo(1)
            .Because("替换实例不得被存储层当成新 Saga 插入（修前产生原行 + 新行两行）");
    }

    /// <summary>R06：替换实例携带不同 SagaId 是步骤契约错误——显式拒绝且不落库。</summary>
    [Test]
    public async Task R06_DapperSaga_ReplacementWithDifferentSagaId_ThrowsAndDoesNotWrite(CancellationToken ct)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        await ExecuteDdlAsync(conn, SagaDdl, ct);
        var store = new DapperSagaStateStore<RegSagaState>(
            conn, jsonTypeInfo: RegSagaJsonContext.Default.RegSagaState, dbType: DapperDbType.Sqlite);

        var state = new RegSagaState { CurrentState = "Start", Status = SagaStatus.Active };
        await store.SaveChangesAsync(state, ct);

        await Assert.That(async () => await new MismatchedIdRegSaga().ExecuteLeasedAsync(
                state, new object(), store, "owner-a", TimeSpan.FromMinutes(1), ct))
            .Throws<InvalidOperationException>();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM saga_states";
        await Assert.That(Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture))
            .IsEqualTo(1);
    }

    /// <summary>R06：Version&gt;0 的推进 UPDATE 未命中时返回 0，不回退 INSERT。</summary>
    [Test]
    public async Task R06_DapperSaga_AdvanceMiss_ReturnsZero_DoesNotInsert(CancellationToken ct)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        await ExecuteDdlAsync(conn, SagaDdl, ct);
        var store = new DapperSagaStateStore<RegSagaState>(
            conn, jsonTypeInfo: RegSagaJsonContext.Default.RegSagaState, dbType: DapperDbType.Sqlite);

        var ghost = new RegSagaState { CurrentState = "Done", Version = 1 };
        var written = await store.SaveChangesAsync(ghost, ct);

        await Assert.That(written).IsEqualTo(0);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM saga_states";
        await Assert.That(Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture))
            .IsEqualTo(0);
    }

    // ═══════════════════════════════════════════════════════════════
    // R07：SaveMany 部分命中按行返回 [1,0]
    // ═══════════════════════════════════════════════════════════════

    /// <summary>R07：Dapper SaveMany 部分命中——只推进命中行，逐项返回 [1,0] 且仅成功行推进内存版本。</summary>
    [Test]
    public async Task R07_DapperSaga_SaveMany_PartialHit_ReturnsPerRowResultsAndUpdatesOnlySucceeded(CancellationToken ct)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        await ExecuteDdlAsync(conn, SagaDdl, ct);
        var store = new DapperSagaStateStore<RegSagaState>(
            conn, jsonTypeInfo: RegSagaJsonContext.Default.RegSagaState, dbType: DapperDbType.Sqlite);

        var a = new RegSagaState { CurrentState = "A" };
        var b = new RegSagaState { CurrentState = "B" };
        await store.SaveChangesAsync(a, ct);
        await store.SaveChangesAsync(b, ct);
        // 把两行推到版本 1（第二次保存走 UPDATE）
        await store.SaveChangesAsync(a, ct);
        await store.SaveChangesAsync(b, ct);
        // 模拟 B 被外部推进：DB 版本变 2，调用方内存仍为 1
        await using (var bump = conn.CreateCommand())
        {
            bump.CommandText = $"UPDATE saga_states SET version = version + 1 WHERE saga_id = '{b.SagaId}'";
            await bump.ExecuteNonQueryAsync(ct);
        }

        a.CurrentState = "A2";
        b.CurrentState = "B2";
        var written = await store.SaveManyAsync([a, b], ct);

        await Assert.That(written.Count).IsEqualTo(2);
        await Assert.That(written[0]).IsEqualTo(1)
            .Because("命中的 A 必须报告成功（修前部分命中整块报 0 而 DB 已落库）");
        await Assert.That(written[1]).IsEqualTo(0)
            .Because("版本不匹配的 B 必须报告失败");
        await Assert.That(a.Version).IsEqualTo(2);
        await Assert.That(b.Version).IsEqualTo(1)
            .Because("未成功的行不得推进内存版本");
    }

    // ═══════════════════════════════════════════════════════════════
    // R10：投影重置后旧代完成请求不得确认新代工作
    // ═══════════════════════════════════════════════════════════════

    /// <summary>R10：InMemory/Dapper/PalORM/EF 四栈——Reset 后旧租约对象的 MarkCompleted 必须静默失效。</summary>
    [Test]
    public async Task R10_ProjectionReset_StaleCompletion_IsIgnored_AcrossFourStacks(CancellationToken ct)
    {
        await AssertStaleCompletionIgnoredAsync(new InMemoryProjectionCheckpointStore(), ct);

        await using (var conn = new SqliteConnection("Data Source=:memory:"))
        {
            await conn.OpenAsync(ct);
            await ExecuteDdlAsync(conn, ProjectionDdl, ct);
            await AssertStaleCompletionIgnoredAsync(
                new DapperProjectionCheckpointStore(conn, DapperDbType.Sqlite), ct);
        }

        await using (var session = await DataSession<SqliteProvider>.CreateAsync(
            DbOptions.Development("Data Source=:memory:"), ct))
        {
            var conn = session.GetRawConnection();
            if (conn.State != System.Data.ConnectionState.Open)
                await conn.OpenAsync(ct);
            await ExecuteDdlAsync(conn, ProjectionDdl, ct);
            await AssertStaleCompletionIgnoredAsync(new SqliteProjectionCheckpointStore(session), ct);
        }

        await using (var conn = new SqliteConnection("Data Source=:memory:"))
        {
            await conn.OpenAsync(ct);
            var options = new DbContextOptionsBuilder<RegProjectionContext>().UseSqlite(conn).Options;
            await using var ctx = new RegProjectionContext(options);
            await ctx.Database.EnsureCreatedAsync(ct);
            await AssertStaleCompletionIgnoredAsync(ctx, ct);
        }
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

    private static readonly string[] SagaDdl =
    [
        "CREATE TABLE saga_states (saga_id TEXT PRIMARY KEY, current_state TEXT NOT NULL, status INTEGER NOT NULL DEFAULT 0, created_at TEXT NOT NULL, completed_at TEXT, error TEXT, error_at TEXT, version INTEGER NOT NULL DEFAULT 0, saga_data TEXT, next_check_at TEXT, leased_by TEXT, leased_until TEXT)",
    ];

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

    private static EventData Event(int i) => new(
        PalUlid.New(), $"e{i}", 1, "application/json", new byte[] { (byte)i }, ReadOnlyMemory<byte>.Empty, EventAuditMetadata.Empty);

    private static async Task<string> ReadAsync(IAsyncEnumerable<RecordedEvent> rows, CancellationToken ct)
    {
        var parts = new List<string>();
        await foreach (var row in rows.WithCancellation(ct))
            parts.Add($"{row.StreamVersion}@{row.GlobalPosition}");
        return string.Join(",", parts);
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

    private static readonly string[] EventLogDdl =
    [
        """CREATE TABLE events (global_position INTEGER PRIMARY KEY AUTOINCREMENT, event_id TEXT NOT NULL, event_id_bin BLOB, event_name TEXT NOT NULL, stream_name TEXT NOT NULL, stream_version INTEGER NOT NULL, schema_version INTEGER NOT NULL DEFAULT 1, content_type TEXT NOT NULL DEFAULT 'application/json', payload BLOB NOT NULL, metadata BLOB, recorded_at TEXT NOT NULL, actor_id TEXT, reason TEXT, correlation_id TEXT, causation_id TEXT, trace_parent TEXT, trace_state TEXT)""",
        "CREATE UNIQUE INDEX idx_events_stream ON events(stream_name, stream_version)",
        "CREATE UNIQUE INDEX idx_events_event_id ON events(event_id)",
    ];

    private sealed class RegEventLogContext(DbContextOptions options) : EventLogDbContext(options);

    private sealed class CancelOnceEventLogContext(DbContextOptions options) : EventLogDbContext(options)
    {
        private bool _once;

        public override Task<int> SaveChangesAsync(CancellationToken ct = default)
        {
            if (!_once && ChangeTracker.Entries<StoredEvent>().Any(e => e.State == EntityState.Added))
            {
                _once = true;
                throw new OperationCanceledException();
            }
            return base.SaveChangesAsync(ct);
        }
    }

    public sealed class RegSagaState : SagaState;

    [JsonSerializable(typeof(RegSagaState))]
    private sealed partial class RegSagaJsonContext : JsonSerializerContext;

    [JsonSerializable(typeof(string))]
    [JsonSerializable(typeof(int))]
    private sealed partial class R24Json : JsonSerializerContext;

    private sealed class RegSagaContext(DbContextOptions options) : SagaStateDbContext<RegSagaState>(options);

    private sealed class RegProjectionContext(DbContextOptions options) : ProjectionCheckpointDbContext(options);

    private sealed class SimpleRegSaga : Saga<RegSagaState>
    {
        public int Executions;

        public SimpleRegSaga()
        {
            MaxRetries = 0;
            When("Start", new SagaStep("Step",
                execute: (s, _, _) =>
                {
                    Executions++;
                    s.CurrentState = "Done";
                    return ValueTask.FromResult(s);
                },
                compensate: (_, _) => ValueTask.CompletedTask));
        }
    }

    private sealed class ReplacingRegSaga : Saga<RegSagaState>
    {
        public ReplacingRegSaga()
        {
            MaxRetries = 0;
            When("Start", new SagaStep("Step",
                // R06：替换业务快照（新实例）但保留租用的 SagaId（Version 默认 0，由框架归一为租用版本）
                execute: (s, _, _) => ValueTask.FromResult<SagaState>(
                    new RegSagaState { SagaId = s.SagaId, CurrentState = "Done" }),
                compensate: (_, _) => ValueTask.CompletedTask));
        }
    }

    private sealed class MismatchedIdRegSaga : Saga<RegSagaState>
    {
        public MismatchedIdRegSaga()
        {
            MaxRetries = 0;
            When("Start", new SagaStep("Step",
                execute: (_, _, _) => ValueTask.FromResult<SagaState>(new RegSagaState { CurrentState = "Done" }),
                compensate: (_, _) => ValueTask.CompletedTask));
        }
    }
}
