namespace PalDDD.Transactions.Tests;

// ─────────────────────────────────────────────────────────────
// T1-03（2026-12-12 全量审计 P1）：Saga 补偿后的终态迁移
// ─────────────────────────────────────────────────────────────
// 修前：CompensateExecutedStepsAsync / CompensateAllAsync 只执行补偿动作，不改 Status——
// 事件路径补偿后 Status 停留在原值（如 Active），调用方保存后超时扫描（只租 Active/AWD）
// 再次命中并重复补偿，CompensationFailed 终态永不落库。
// 修后：补偿全成功 → Status=Compensated；有失败 → Status=CompensationFailed 且
// CurrentState=CompensationFailedStateName（对齐超时车道的终态形态）。

/// <summary>补偿终态迁移（T1-03 锁定）。</summary>
public sealed class SagaCompensationTerminalTests
{
    /// <summary>事件路径：重试耗尽后补偿全成功，Status 必须迁移为 Compensated。</summary>
    [Test]
    public async Task EventPath_CompensationSucceeds_TransitionsToCompensated()
    {
        var log = new List<string>();
        var saga = new ExecutedStepThenFailingSaga(CompensationPolicy.Backward, log);
        var state = new TestSagaState { CurrentState = "Start" };
        state = await saga.ProcessEventAsync(state, new object());

        await Assert.That(async () => await saga.ProcessEventAsync(state, new object()))
            .Throws<AggregateException>();

        await Assert.That(log).Contains("compensate:Failing");
        await Assert.That(state.Status).IsEqualTo(SagaStatus.Compensated)
            .Because("补偿全成功必须迁移终态（修前 Active 会让二次扫描重复补偿）");
    }

    /// <summary>事件路径：补偿动作失败时迁移 CompensationFailed 且 CurrentState 同步失败态名。</summary>
    [Test]
    public async Task EventPath_CompensationFails_TransitionsToCompensationFailed()
    {
        var log = new List<string>();
        var saga = new FailingCompensationSaga(log);
        var state = new TestSagaState { CurrentState = "Start" };
        state = await saga.ProcessEventAsync(state, new object());
        state = await saga.ProcessEventAsync(state, new object());

        await Assert.That(async () => await saga.CompensateAsync(state))
            .Throws<AggregateException>();

        await Assert.That(state.Status).IsEqualTo(SagaStatus.CompensationFailed)
            .Because("补偿失败必须迁移终态，避免二次扫描重入");
        await Assert.That(state.CurrentState).IsEqualTo(SagaState.CompensationFailedStateName);
    }
}
