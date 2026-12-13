namespace PalDDD.Transactions.Tests;

// ═══════════════════════════════════════════════════════════════
// T3-02（2026-12-13）：ChildSagaStep / IChildSagaRuntime 编译期特化执行
// ───────────────────────────────────────────────────────────────
// T3-01 双轨等价已证明新路径与旧反射分派逐字等价；T3-02 删除旧分派器后，
// 本文件保留新路径独立断言（子 Saga 输入事件路由 + 输出投影），作为
// 删除后的回归锚点。
// ═══════════════════════════════════════════════════════════════

public sealed class ChildSagaRuntimeParityTests
{
    [Test]
    public async Task ChildSagaStep_ExecuteAsync_RoutesInputAndMarksChildState()
    {
        var step = new ChildSagaStep<ParityChildState, string, string>(
            "child",
            parent => "input",
            child => child.Mark);

        var childSaga = new ParityChildSaga();
        var inputEvent = new ParityChildSaga.ChildSagaInputEvent("input");
        var state = new ParityChildState();

        var result = await ((IChildSagaRuntime)step).ExecuteAsync(
            childSaga, state, inputEvent, CancellationToken.None).ConfigureAwait(false);

        await Assert.That(((ParityChildState)result).Mark).IsEqualTo("child-run");
        await Assert.That(state.Mark).IsEqualTo("child-run");
        await Assert.That(state.Status).IsEqualTo(result.Status);
    }

    [Test]
    public async Task ChildSagaStep_ExecuteAsync_RejectsMismatchedRuntimeAndStateTypes()
    {
        var step = new ChildSagaStep<ParityChildState, string, string>(
            "child",
            parent => "input",
            child => child.Mark);

        await Assert.That(async () => await ((IChildSagaRuntime)step).ExecuteAsync(
                new object(), new ParityChildState(), new object(), CancellationToken.None)
                .ConfigureAwait(false))
            .Throws<ArgumentException>();

        await Assert.That(async () => await ((IChildSagaRuntime)step).ExecuteAsync(
                new ParityChildSaga(), new OtherSagaState(), new object(), CancellationToken.None)
                .ConfigureAwait(false))
            .Throws<ArgumentException>();
    }
}

internal sealed class ParityChildState : SagaState
{
    public string Mark { get; set; } = "";
}

internal sealed class OtherSagaState : SagaState
{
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
