using Microsoft.Data.Sqlite;
using PalDDD.Dapper;
using PalDDD.PalORM.Sqlite;
using PalDDD.Transactions;
using PalORM;
using PalORM.Sqlite;

namespace PalDDD.Integration.Tests;

// ─────────────────────────────────────────────────────────────
// 2026-12-15 评审 D3：单笔 Saga 租约命令合并（Dapper / PalORM SQLite）
//   · 成功路径：TryLease RETURNING 单命令 + 保存并释放合并单命令 = 2 条主要命令；
//   · 同 owner 重入：旧任务保存/释放均版本守卫拒绝，不清新租约；
//   · 租期过期被他人接管：旧任务不执行业务覆盖且释放失败，新租约保持。
// ─────────────────────────────────────────────────────────────

public sealed partial class SagaCrossStackMatrixTests
{
    [Test]
    public async Task Dapper_ExecuteLeased_MergedPath_TwoCommandsAndReleasesLease(CancellationToken ct)
    {
        await using var inner = new SqliteConnection("Data Source=:memory:");
        await inner.OpenAsync(ct);
        await using var conn = new CountingDbConnection(inner);
        await ExecuteAsync(conn, ct);
        var store = new DapperSagaStateStore<MatrixSagaState>(
            conn,
            jsonTypeInfo: MatrixSagaJsonContext.Default.MatrixSagaState,
            dbType: DapperDbType.Sqlite);

        var state = new MatrixSagaState { CurrentState = "Started" };
        await Assert.That(await store.SaveChangesAsync(state, ct)).IsEqualTo(1);
        conn.Reset();
        var saga = new MergeProbeSaga();

        var result = await saga.ExecuteLeasedAsync(
            state, new object(), store, "owner-a", TimeSpan.FromMinutes(1), ct);

        await Assert.That(conn.CommandCount).IsEqualTo(2)
            .Because("D3：TryLease RETURNING 单命令 + 保存并释放合并单命令，共 2 条主要命令");
        await Assert.That(result.CurrentState).IsEqualTo("Merged");
        await Assert.That(saga.Executions).IsEqualTo(1);
        var stored = await store.GetByIdAsync(state.SagaId, ct);
        await Assert.That(stored!.CurrentState).IsEqualTo("Merged");
        await Assert.That(stored.LeasedBy).IsNull();
        await Assert.That(stored.Version).IsEqualTo(3)
            .Because("租约 +1、保存 +1、释放 +1 合计 3（合并命令内部 version+2 保持等价）");
    }

    [Test]
    public async Task Dapper_ExecuteLeased_SameOwnerReentry_OldReleaseDoesNotClearNewLease(CancellationToken ct)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        await ExecuteAsync(conn, ct);
        var store = new DapperSagaStateStore<MatrixSagaState>(
            conn,
            jsonTypeInfo: MatrixSagaJsonContext.Default.MatrixSagaState,
            dbType: DapperDbType.Sqlite);

        var state = new MatrixSagaState { CurrentState = "Started" };
        await store.SaveChangesAsync(state, ct);
        MatrixSagaState? secondLease = null;
        var saga = new MergeProbeSaga
        {
            OnExecute = async token =>
            {
                secondLease = await store.TryLeaseAsync(
                    state.SagaId, "owner-a", TimeSpan.FromMinutes(1), DateTimeOffset.UtcNow, token);
            }
        };

        await Assert.That(async () => await saga.ExecuteLeasedAsync(
                state, new object(), store, "owner-a", TimeSpan.FromMinutes(1), ct))
            .Throws<SagaFenceLostException>();

        await Assert.That(secondLease is null).IsFalse().Because("同 owner 重入续租应成功");
        var stored = await store.GetByIdAsync(state.SagaId, ct);
        await Assert.That(stored!.LeasedBy).IsEqualTo("owner-a")
            .Because("旧任务保存失败的释放不得清掉同 owner 新租约");
        await Assert.That(stored.Version).IsEqualTo(secondLease!.Version);
    }

    [Test]
    public async Task Dapper_ExecuteLeased_ExpiredLeaseTakenOver_OldReleaseDoesNotStealNewLease(CancellationToken ct)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        await ExecuteAsync(conn, ct);
        var store = new DapperSagaStateStore<MatrixSagaState>(
            conn,
            jsonTypeInfo: MatrixSagaJsonContext.Default.MatrixSagaState,
            dbType: DapperDbType.Sqlite);

        var state = new MatrixSagaState { CurrentState = "Started" };
        await store.SaveChangesAsync(state, ct);
        MatrixSagaState? takeover = null;
        var saga = new MergeProbeSaga
        {
            OnExecute = async token =>
            {
                takeover = await store.TryLeaseAsync(
                    state.SagaId, "owner-b", TimeSpan.FromMinutes(1), DateTimeOffset.UtcNow.AddMinutes(2), token);
            }
        };

        await Assert.That(async () => await saga.ExecuteLeasedAsync(
                state, new object(), store, "owner-a", TimeSpan.FromMinutes(1), ct))
            .Throws<SagaFenceLostException>();

        await Assert.That(takeover is null).IsFalse().Because("租期过期后他人应能接管");
        var stored = await store.GetByIdAsync(state.SagaId, ct);
        await Assert.That(stored!.LeasedBy).IsEqualTo("owner-b")
            .Because("旧持有者的保存与释放均被版本守卫拒绝，继任者租约保持");
        await Assert.That(stored.CurrentState).IsEqualTo("Started")
            .Because("fence lost 的内存结果不得覆盖新持有者视图");
    }

    [Test]
    public async Task PalOrm_ExecuteLeased_MergedPath_PersistsAndReleasesLease(CancellationToken ct)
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
        var saga = new MergeProbeSaga();

        var result = await saga.ExecuteLeasedAsync(
            state, new object(), store, "owner-a", TimeSpan.FromMinutes(1), ct);

        await Assert.That(result.CurrentState).IsEqualTo("Merged");
        await Assert.That(saga.Executions).IsEqualTo(1);
        var stored = await store.GetByIdAsync(state.SagaId, ct);
        await Assert.That(stored!.CurrentState).IsEqualTo("Merged");
        await Assert.That(stored.LeasedBy).IsNull();
        await Assert.That(stored.Version).IsEqualTo(3);
    }

    [Test]
    public async Task PalOrm_ExecuteLeased_SameOwnerReentry_OldReleaseDoesNotClearNewLease(CancellationToken ct)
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
        await store.SaveChangesAsync(state, ct);
        MatrixSagaState? secondLease = null;
        var saga = new MergeProbeSaga
        {
            OnExecute = async token =>
            {
                secondLease = await store.TryLeaseAsync(
                    state.SagaId, "owner-a", TimeSpan.FromMinutes(1), DateTimeOffset.UtcNow, token);
            }
        };

        await Assert.That(async () => await saga.ExecuteLeasedAsync(
                state, new object(), store, "owner-a", TimeSpan.FromMinutes(1), ct))
            .Throws<SagaFenceLostException>();

        await Assert.That(secondLease is null).IsFalse();
        var stored = await store.GetByIdAsync(state.SagaId, ct);
        await Assert.That(stored!.LeasedBy).IsEqualTo("owner-a");
        await Assert.That(stored.Version).IsEqualTo(secondLease!.Version);
    }

    [Test]
    public async Task PalOrm_ExecuteLeased_ExpiredLeaseTakenOver_OldReleaseDoesNotStealNewLease(CancellationToken ct)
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
        await store.SaveChangesAsync(state, ct);
        MatrixSagaState? takeover = null;
        var saga = new MergeProbeSaga
        {
            OnExecute = async token =>
            {
                takeover = await store.TryLeaseAsync(
                    state.SagaId, "owner-b", TimeSpan.FromMinutes(1), DateTimeOffset.UtcNow.AddMinutes(2), token);
            }
        };

        await Assert.That(async () => await saga.ExecuteLeasedAsync(
                state, new object(), store, "owner-a", TimeSpan.FromMinutes(1), ct))
            .Throws<SagaFenceLostException>();

        await Assert.That(takeover is null).IsFalse();
        var stored = await store.GetByIdAsync(state.SagaId, ct);
        await Assert.That(stored!.LeasedBy).IsEqualTo("owner-b");
        await Assert.That(stored.CurrentState).IsEqualTo("Started");
    }

    private sealed class MergeProbeSaga : Saga<MatrixSagaState>
    {
        public int Executions { get; private set; }
        public Func<CancellationToken, Task>? OnExecute { get; init; }

        public MergeProbeSaga()
        {
            MaxRetries = 0;
            When("Started", new SagaStep("MergeStep",
                execute: async (state, _, ct) =>
                {
                    Executions++;
                    if (OnExecute is not null)
                        await OnExecute(ct);
                    state.CurrentState = "Merged";
                    return state;
                },
                compensate: (_, _) => ValueTask.CompletedTask));
        }
    }
}
