using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.Transactions.Tests;

// ─────────────────────────────────────────────────────────────
// T3-16（2026-12-14 全量重读审计）：中断恢复注册的接口契约
// ─────────────────────────────────────────────────────────────
// 修前 Saga 执行 InterruptStep 时以 `is DefaultSagaManager` 特判注册中断条目：
// 外部程序集实现的 ISagaManager（v5.0 已公开化）完全不参与，注册点不可达，
// Saga 停在 AwaitingHumanDecision 且人工决策无人消费——静默滞留。
// 修后入口收敛到接口 DIM：未实现 RegisterInterrupted 的 manager 在首次中断时显式
// 抛 NotSupportedException，不再静默挂起。

/// <summary>中断恢复注册的接口契约（T3-16 锁定）。</summary>
public sealed class SagaInterruptRegistrationTests
{
    /// <summary>仅实现必选成员的 manager：中断注册走 DIM，显式失败。</summary>
    [Test]
    public async Task InterruptStep_ManagerWithoutRegistration_ThrowsNotSupported()
    {
        var state = new TestSagaState { CurrentState = "Start", Status = SagaStatus.Active };
        var saga = new InterruptProbeSaga { SagaManager = new PersistOnlyManager() };

        await Assert.That(async () => await saga.ProcessEventAsync(state, new object()))
            .Throws<NotSupportedException>();
    }

    /// <summary>接口 DIM 直接调用同样显式失败（不静默吞掉注册）。</summary>
    [Test]
    public async Task CustomManager_RegisterInterrupted_ThrowsNotSupported()
    {
        ISagaManager manager = new PersistOnlyManager();

        await Assert.That(() => manager.RegisterInterrupted(
                PalUlid.New(),
                static (_, _) => ValueTask.FromResult<SagaState>(new TestSagaState())))
            .Throws<NotSupportedException>();
    }

    /// <summary>单步 Saga：注册一个中断步骤（通配事件）。</summary>
    private sealed class InterruptProbeSaga : Saga<TestSagaState>
    {
        public InterruptProbeSaga()
        {
            When("Start", new InterruptStep(
                "await-approval", "approval-required", typeof(string)));
        }
    }

    /// <summary>只实现必选成员、不覆写中断注册的管理器（外部持久化 manager 的最小形态）。</summary>
    private sealed class PersistOnlyManager : ISagaManager
    {
        public ValueTask ResumeAsync<TDecision>(PalUlid sagaId, TDecision decision, CancellationToken ct)
            where TDecision : notnull
            => throw new NotSupportedException();

        public ValueTask<TChildState> ExecuteChildSagaAsync<TChildState>(
            Saga<TChildState> childSaga,
            TChildState childState,
            object triggerEvent,
            CancellationToken ct)
            where TChildState : SagaState, new()
            => throw new NotSupportedException();
    }
}
