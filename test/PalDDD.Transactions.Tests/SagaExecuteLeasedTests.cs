using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.Transactions.Tests;

// ─────────────────────────────────────────────────────────────
// ADR-041 / T1-02（2026-12-12）：Saga 事件驱动执行的租约与 fencing
// ─────────────────────────────────────────────────────────────
// 锁定四点：
//  · 成功路径：租约获取 → 执行 → 保存 → 释放，存储落库且租约列清空；
//  · 租约不可用：他人持有时抛 SagaLeaseUnavailableException 且零步骤执行；
//  · fence lost：执行期间租约被收复（版本前进）时保存 0 行，抛 SagaFenceLostException
//    且不覆盖新持有者的状态；
//  · 未实现能力接口的存储：显式 NotSupportedException，不静默降级为无租约执行。

/// <summary>ExecuteLeasedAsync 的租约与 fencing 语义（ADR-041 锁定）。</summary>
public sealed class SagaExecuteLeasedTests
{
    /// <summary>成功路径：状态推进落库、租约释放、步骤执行恰好一次。</summary>
    [Test]
    public async Task ExecuteLeased_Success_SavesAndReleasesLease()
    {
        var store = new InMemorySagaStateStore<TestSagaState>();
        var state = new TestSagaState { CurrentState = "Start", Status = SagaStatus.Active };
        store.Add(state);
        var saga = new LeaseProbeSaga();

        var result = await saga.ExecuteLeasedAsync(
            state, new object(), store, "owner-a", TimeSpan.FromMinutes(1));

        await Assert.That(result.CurrentState).IsEqualTo("Done");
        var stored = await store.GetByIdAsync(state.SagaId, CancellationToken.None);
        await Assert.That(stored!.CurrentState).IsEqualTo("Done");
        await Assert.That(stored.LeasedBy).IsNull()
            .Because("成功保存后必须释放租约（无需等 LeaseDuration 过期）");
        await Assert.That(saga.Executions).IsEqualTo(1);
    }

    /// <summary>他人持有未过期租约：抛租约不可用，零步骤执行。</summary>
    [Test]
    public async Task ExecuteLeased_LeasedByOther_ThrowsUnavailableWithoutExecuting()
    {
        var store = new InMemorySagaStateStore<TestSagaState>();
        var state = new TestSagaState { CurrentState = "Start", Status = SagaStatus.Active };
        store.Add(state);
        var lease = store;
        var held = await lease.TryLeaseAsync(
            state.SagaId, "owner-b", TimeSpan.FromMinutes(1), DateTimeOffset.UtcNow);
        await Assert.That(held is null).IsFalse();

        var saga = new LeaseProbeSaga();
        await Assert.That(async () =>
            await saga.ExecuteLeasedAsync(state, new object(), store, "owner-a", TimeSpan.FromMinutes(1)))
            .Throws<SagaLeaseUnavailableException>();

        await Assert.That(saga.Executions).IsEqualTo(0)
            .Because("租约不可用时不得执行任何步骤（可重试信号交还调用方）");
    }

    /// <summary>执行期间租约被收复：保存 0 行，抛 fence lost 且不覆盖新持有者状态。</summary>
    [Test]
    public async Task ExecuteLeased_LeaseLostDuringExecution_ThrowsFenceLost_NoOverwrite()
    {
        var store = new InMemorySagaStateStore<TestSagaState>();
        var state = new TestSagaState { CurrentState = "Start", Status = SagaStatus.Active };
        store.Add(state);
        var lease = store;

        var saga = new LeaseProbeSaga
        {
            OnExecute = async ct =>
            {
                // 模拟长步骤期间租约过期被收复：释放 + 他人重租（版本前进两次）。
                await lease.ReleaseLeaseAsync("owner-a", state.SagaId, ct);
                await lease.TryLeaseAsync(state.SagaId, "owner-b", TimeSpan.FromMinutes(1), DateTimeOffset.UtcNow, ct);
            },
        };

        await Assert.That(async () =>
            await saga.ExecuteLeasedAsync(state, new object(), store, "owner-a", TimeSpan.FromMinutes(1)))
            .Throws<SagaFenceLostException>();

        var stored = await store.GetByIdAsync(state.SagaId, CancellationToken.None);
        await Assert.That(stored!.CurrentState).IsEqualTo("Start")
            .Because("fence lost 的内存结果不得覆盖新持有者视图");
        await Assert.That(stored.LeasedBy).IsEqualTo("owner-b")
            .Because("新持有者租约保持有效（fence lost 方不执行释放）");
    }

    /// <summary>存储未实现能力接口：显式 NotSupportedException（不静默降级）。</summary>
    [Test]
    public async Task ExecuteLeased_StoreWithoutCapability_ThrowsNotSupported()
    {
        var store = new PlainStore();
        var state = new TestSagaState { CurrentState = "Start" };

        await Assert.That(async () =>
            await new LeaseProbeSaga().ExecuteLeasedAsync(
                state, new object(), store, "owner-a", TimeSpan.FromMinutes(1)))
            .Throws<NotSupportedException>();
    }

    /// <summary>
    /// T3-14：重试耗尽且补偿成功时，终态必须落库并释放租约。
    /// 修前 ProcessEventAsync 在内存置 Compensated 后仍抛 AggregateException，
    /// ExecuteLeasedAsync 的异常路径既不保存也不释放，租约到期后整条流程重放、重复补偿。
    /// </summary>
    [Test]
    public async Task ExecuteLeased_RetriesExhausted_SavesCompensatedStateAndReleasesLease()
    {
        var store = new InMemorySagaStateStore<TestSagaState>();
        var state = new TestSagaState { CurrentState = "Start", Status = SagaStatus.Active };
        store.Add(state);
        var saga = new FailingProbeSaga();

        await Assert.That(async () =>
            await saga.ExecuteLeasedAsync(state, new object(), store, "owner-a", TimeSpan.FromMinutes(1)))
            .Throws<AggregateException>();

        var stored = await store.GetByIdAsync(state.SagaId, CancellationToken.None);
        await Assert.That(stored!.Status).IsEqualTo(SagaStatus.Compensated)
            .Because("补偿成功后的终态必须落库（修前只留在内存）");
        await Assert.That(stored.LeasedBy).IsNull()
            .Because("异常路径也必须释放租约，无需等 LeaseDuration 过期");
    }

    /// <summary>单步 Saga：执行必失败、补偿成功（终态应为 Compensated）。</summary>
    private sealed class FailingProbeSaga : Saga<TestSagaState>
    {
        public FailingProbeSaga()
        {
            MaxRetries = 0;
            When("Start", new SagaStep("Step",
                execute: (_, _, _) => throw new InvalidOperationException("boom"),
                compensate: (_, _) => ValueTask.CompletedTask));
        }
    }

    /// <summary>单步 Saga：execute 计次并可选注入「执行期间」动作。</summary>
    private sealed class LeaseProbeSaga : Saga<TestSagaState>
    {
        public int Executions;
        public Func<CancellationToken, Task>? OnExecute;

        public LeaseProbeSaga()
        {
            MaxRetries = 0;
            When("Start", new SagaStep("Step",
                execute: async (s, _, ct) =>
                {
                    Executions++;
                    if (OnExecute is not null)
                        await OnExecute(ct);
                    s.CurrentState = "Done";
                    return s;
                },
                compensate: (_, _) => ValueTask.CompletedTask));
        }
    }

    /// <summary>只实现基础契约、无单 Saga 租约能力的存储（能力缺失对照）。</summary>
    private sealed class PlainStore : ISagaStateStore<TestSagaState>
    {
        public ValueTask<IReadOnlyList<TestSagaState>> GetActiveSagasAsync(int batchSize, CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyList<TestSagaState>>([]);

        public ValueTask<IReadOnlyList<TestSagaState>> LeaseActiveSagasAsync(
            string owner, TimeSpan leaseDuration, int batchSize, CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyList<TestSagaState>>([]);

        public ValueTask<TestSagaState?> GetByIdAsync(PalUlid sagaId, CancellationToken ct)
            => ValueTask.FromResult<TestSagaState?>(null);

        public ValueTask<IReadOnlyList<TestSagaState>> GetByStatusAsync(
            SagaStatus status, int maxCount, CancellationToken ct = default)
            => ValueTask.FromResult<IReadOnlyList<TestSagaState>>([]);

        public ValueTask<int> SaveChangesAsync(TestSagaState state, CancellationToken ct)
            => ValueTask.FromResult(1);
    }
}
