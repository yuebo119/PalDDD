namespace PalDDD.Transactions.Tests;

// ═══════════════════════════════════════════════════════════════
// T3-01（2026-12-13）：IChildSagaRuntime 与 SagaChildDispatch 反射路径双轨等价
// ───────────────────────────────────────────────────────────────
// T3-01 只切换分派面（ChildSagaStep 编译期特化实现 IChildSagaRuntime），旧反射分派器
// 保留到 T3-02 删除。本测试锁定两条路径对同一子 Saga / 同一输入产出逐字等价的终态，
// 作为 T3-01 的等价性证据；T3-02 删除 SagaChildDispatch 时同步移除旧路径断言。
// ═══════════════════════════════════════════════════════════════

public sealed class ChildSagaRuntimeParityTests
{
    [Test]
    public async Task ChildSagaStep_ExecuteAsync_MatchesReflectionDispatch()
    {
        var step = new ChildSagaStep<ParityChildState, string, string>(
            "child",
            parent => "input",
            child => child.Mark);

        var child = new ParityChildSaga();
        var inputEvent = new ParityChildSaga.ChildSagaInputEvent("input");

        var stateA = new ParityChildState();
        var stateB = new ParityChildState();

        // 旧路径：SagaChildDispatch 反射分派（internal，IVT 可达）
        var viaDispatch = await SagaChildDispatch.ExecuteAsync(
            child, stateA, inputEvent, CancellationToken.None).ConfigureAwait(false);

        // 新路径：IChildSagaRuntime 编译期特化
        var viaRuntime = await ((IChildSagaRuntime)step).ExecuteAsync(
            child, stateB, inputEvent, CancellationToken.None).ConfigureAwait(false);

        await Assert.That(((ParityChildState)viaDispatch).Mark).IsEqualTo("child-run");
        await Assert.That(((ParityChildState)viaRuntime).Mark).IsEqualTo("child-run");
        await Assert.That(stateA.Status).IsEqualTo(stateB.Status);
    }
}

internal sealed class ParityChildState : SagaState
{
    public string Mark { get; set; } = "";
}

internal sealed class ParityChildSaga : Saga<ParityChildState>
{
    public ParityChildSaga()
    {
        When<ChildSagaInputEvent>(SagaState.InitialStateName, new SagaStep(
            "run",
            (state, evt, ct) =>
            {
                ((ParityChildState)state).Mark = "child-run";
                return new ValueTask<SagaState>(state);
            }));
    }
}
