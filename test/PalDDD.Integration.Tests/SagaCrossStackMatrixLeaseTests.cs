using PalDDD.PalORM.Sqlite;
using PalDDD.Transactions;
using PalORM;
using PalORM.Sqlite;

namespace PalDDD.Integration.Tests;

// ─────────────────────────────────────────────────────────────
// ADR-041 / T1-02（2026-12-12）：单 Saga 定向租约的跨栈契约（PalORM SQLite）
// ─────────────────────────────────────────────────────────────
// 与 SagaCrossStackMatrixTests 共享 partial 类与 MatrixSagaState/DDL：
//  · TryLease 成功即持有（LeasedBy=owner 且换代）；
//  · 他人持有时返回 null 且不改变版本（不会抢占）；
//  · Release 的 owner 守卫（非持有者 false，持有者 true 且清租约列）。

public sealed partial class SagaCrossStackMatrixTests
{
    /// <summary>PalORM SQLite：单 Saga 定向租约的授予/占用/owner 守卫释放。</summary>
    [Test]
    public async Task PalOrm_SingleLease_GrantHeldAndOwnerGuardedRelease(CancellationToken ct)
    {
        await using var session = await DataSession<SqliteProvider>.CreateAsync(
            DbOptions.Development("Data Source=:memory:"), ct);
        var conn = session.GetRawConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync(ct);
        await ExecuteAsync(conn, ct);
        var store = new SqliteSagaStateStore<MatrixSagaState>(
            session, MatrixSagaJsonContext.Default.MatrixSagaState);

        var state = new MatrixSagaState { CurrentState = "Started" };
        await Assert.That(await store.SaveChangesAsync(state, ct)).IsEqualTo(1);

        var now = DateTimeOffset.UtcNow;
        var leased = await store.TryLeaseAsync(state.SagaId, "owner-a", TimeSpan.FromMinutes(1), now, ct);
        await Assert.That(leased is null).IsFalse().Because("未被持有的 Saga 必须可租约");
        await Assert.That(leased!.LeasedBy).IsEqualTo("owner-a");

        var before = (await store.GetByIdAsync(state.SagaId, ct))!.Version;
        var stolen = await store.TryLeaseAsync(state.SagaId, "owner-b", TimeSpan.FromMinutes(1), now, ct);
        await Assert.That(stolen).IsNull();
        var after = (await store.GetByIdAsync(state.SagaId, ct))!.Version;
        await Assert.That(after).IsEqualTo(before)
            .Because("租约失败不得产生任何写入（版本保持不变）");

        await Assert.That(await store.ReleaseLeaseAsync("owner-b", state.SagaId, ct)).IsFalse();
        await Assert.That(await store.ReleaseLeaseAsync("owner-a", state.SagaId, ct)).IsTrue();
        var released = await store.GetByIdAsync(state.SagaId, ct);
        await Assert.That(released!.LeasedBy).IsNull();
        await Assert.That(released.LeasedUntil).IsNull();
    }
}
