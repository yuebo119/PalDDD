using PalDDD.PalORM.Sqlite;
using PalDDD.Projections;
using PalORM;
using PalORM.Sqlite;

namespace PalDDD.PalORM.Tests;

// ─────────────────────────────────────────────────────────────
// T1-08（2026-12-12 全量审计 P1）：PalORM 续租独立会话
// ─────────────────────────────────────────────────────────────
// 修前 RenewLeaseAsync 直接走注入的 DataSession——与 handler 业务写共享同一连接/环境事务，
// 并发命令冲突使续租失败、租约到期被抢（抵消 R12 C-02 心跳修复）。修后构造可注入
// IDataSessionFactory（会话池），续租在独立会话上执行；未注入时回落旧行为。
// 本用例以计数工厂锁定「注入即走独立会话」的接线，并在共享缓存内存库上验证续租生效。

/// <summary>PalORM 续租会话归属（T1-08 锁定）。</summary>
public sealed class ProjectionLeaseRenewalSessionTests
{
    private const string Ddl =
        "CREATE TABLE projection_checkpoints (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, position TEXT NOT NULL, status INTEGER NOT NULL, updated_at TEXT NOT NULL, lease_until TEXT NOT NULL, revision INTEGER NOT NULL DEFAULT 0, error TEXT, PRIMARY KEY (projection_name, source_name, position))";

    private const string EpochDdl =
        "CREATE TABLE projection_checkpoint_epochs (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (projection_name, source_name))";

    private const string CursorDdl =
        "CREATE TABLE projection_checkpoint_cursors (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, next_position INTEGER, min_incomplete INTEGER, incomplete_count INTEGER NOT NULL DEFAULT 0, fallback INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (projection_name, source_name))";

    private const string IncompleteDdl =
        "CREATE TABLE projection_checkpoint_incomplete_ranges (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, start_position INTEGER NOT NULL, end_position INTEGER NOT NULL, PRIMARY KEY (projection_name, source_name, generation, start_position))";

    /// <summary>注入会话工厂：续租必须经 RentAsync 的独立会话执行。</summary>
    [Test]
    public async Task RenewLease_WithFactory_UsesIndependentSession()
    {
        var options = DbOptions.Development("Data Source=file:pal108a?mode=memory&cache=shared");
        await using var session = await DataSession<SqliteProvider>.CreateAsync(options, CancellationToken.None);
        await EnsureOpenAsync(session);
        await MultiDialectFixture.ApplySchemaAsync(session, [Ddl, EpochDdl, CursorDdl, IncompleteDdl], CancellationToken.None);

        var factory = new CountingFactory(options);
        var store = new SqliteProjectionCheckpointStore(session, factory);
        var now = DateTimeOffset.UtcNow;
        var checkpoint = await store.TryStartAsync(
            "p", "s", "1", now, TimeSpan.FromMinutes(5), CancellationToken.None);
        await Assert.That(checkpoint is null).IsFalse();

        var renewed = await store.RenewLeaseAsync(
            checkpoint!, now.AddSeconds(1), TimeSpan.FromMinutes(5), CancellationToken.None);

        await Assert.That(renewed).IsTrue();
        await Assert.That(factory.RentCount).IsEqualTo(1)
            .Because("注入工厂后续租必须走独立会话（RentAsync），不得复用 handler 的 DataSession");
    }

    /// <summary>未注入工厂：回落共享 Session 的旧行为（RentAsync 零调用）。</summary>
    [Test]
    public async Task RenewLease_WithoutFactory_FallsBackToSharedSession()
    {
        var options = DbOptions.Development("Data Source=file:pal108b?mode=memory&cache=shared");
        await using var session = await DataSession<SqliteProvider>.CreateAsync(options, CancellationToken.None);
        await EnsureOpenAsync(session);
        await MultiDialectFixture.ApplySchemaAsync(session, [Ddl, EpochDdl, CursorDdl, IncompleteDdl], CancellationToken.None);

        var factory = new CountingFactory(options);
        var store = new SqliteProjectionCheckpointStore(session);
        var now = DateTimeOffset.UtcNow;
        var checkpoint = await store.TryStartAsync(
            "p", "s", "1", now, TimeSpan.FromMinutes(5), CancellationToken.None);

        var renewed = await store.RenewLeaseAsync(
            checkpoint!, now.AddSeconds(1), TimeSpan.FromMinutes(5), CancellationToken.None);

        await Assert.That(renewed).IsTrue();
        await Assert.That(factory.RentCount).IsEqualTo(0)
            .Because("未注入工厂时保持旧行为（共享 Session），不触碰会话池");
    }

    private static async Task EnsureOpenAsync(DataSession<SqliteProvider> session)
    {
        var connection = session.GetRawConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(CancellationToken.None);
    }

    /// <summary>记录 RentAsync 次数的会话工厂（每次租出新建共享库会话）。</summary>
    private sealed class CountingFactory(DbOptions options) : IDataSessionFactory<SqliteProvider>
    {
        private int _rentCount;

        public int RentCount => Volatile.Read(ref _rentCount);

        public int IdleCount => 0;

        public async ValueTask<DataSession<SqliteProvider>> RentAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _rentCount);
            return await DataSession<SqliteProvider>.CreateAsync(options, ct);
        }
    }
}
