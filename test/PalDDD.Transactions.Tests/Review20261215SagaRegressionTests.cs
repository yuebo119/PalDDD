namespace PalDDD.Transactions.Tests;

// ─────────────────────────────────────────────────────────────
// 2026-12-15 评审回归锁：R08（观察器 OCE 不重做业务）/ R09（终态不重开）
// ─────────────────────────────────────────────────────────────

/// <summary>2026-12-15 评审 R08 / R09 的回归锁定。</summary>
public sealed class Review20261215SagaRegressionTests
{
    /// <summary>R08：完成通知接收器抛 TaskCanceledException（外部令牌正常）时，业务步骤只执行一次、不补偿。</summary>
    [Test]
    public async Task ObserverCompletionThrowsTaskCanceled_DoesNotReplayBusinessStep()
    {
        var flow = new ObserverTimeoutFlow();
        using var observer = new SagaExecutionObserver(new CompletionTimeoutSink());
        var state = new TestSagaState { CurrentState = "Start", Status = SagaStatus.Active };

        var result = await flow.ProcessEventAsync(state, new object());

        await Assert.That(flow.Executions).IsEqualTo(1)
            .Because("观察者是 best-effort 通道——任何观察异常都不得触发业务重放");
        await Assert.That(flow.Compensations).IsEqualTo(0)
            .Because("完成通知异常不得把已成功的业务步骤当成失败补偿");
        await Assert.That(result.CurrentState).IsEqualTo("Done");
    }

    /// <summary>R09：重试耗尽补偿后为 Compensated 终态；同类型事件再次送达不得重做业务或重复补偿。</summary>
    [Test]
    public async Task CompensatedTerminal_RedeliveredEvent_DoesNotReexecuteOrRecompensate()
    {
        var flow = new TerminalCompensationFlow();
        var state = new TestSagaState { CurrentState = "Start", Status = SagaStatus.Active };

        await Assert.That(async () => await flow.ProcessEventAsync(state, new object()))
            .Throws<AggregateException>();
        await Assert.That(state.Status).IsEqualTo(SagaStatus.Compensated);
        await Assert.That(flow.Executions).IsEqualTo(1);
        await Assert.That(flow.Compensations).IsEqualTo(1);

        // 同类型事件再次送达（CurrentState 仍为 Start，补偿流程不覆写它）：
        var replay = await flow.ProcessEventAsync(state, new object());

        await Assert.That(flow.Executions).IsEqualTo(1)
            .Because("终态 Saga 的普通事件不得重开业务步骤（R09）");
        await Assert.That(flow.Compensations).IsEqualTo(1)
            .Because("终态 Saga 再次送达不得重复补偿（R09）");
        await Assert.That(replay.Status).IsEqualTo(SagaStatus.Compensated);
    }

    private sealed class ObserverTimeoutFlow : Saga<TestSagaState>
    {
        public int Executions;
        public int Compensations;

        public ObserverTimeoutFlow()
        {
            MaxRetries = 1;
            RetryDelay = TimeSpan.Zero;
            When("Start", new SagaStep("Step",
                execute: (s, _, _) =>
                {
                    Executions++;
                    s.CurrentState = "Done";
                    return ValueTask.FromResult(s);
                },
                compensate: (_, _) =>
                {
                    Compensations++;
                    return ValueTask.CompletedTask;
                }));
        }
    }

    private sealed class TerminalCompensationFlow : Saga<TestSagaState>
    {
        public int Executions;
        public int Compensations;

        public TerminalCompensationFlow()
        {
            MaxRetries = 0;
            When("Start", new SagaStep("Step",
                execute: (_, _, _) =>
                {
                    Executions++;
                    throw new InvalidOperationException("boom");
                },
                compensate: (_, _) =>
                {
                    Compensations++;
                    return ValueTask.CompletedTask;
                }));
        }
    }

    private sealed class CompletionTimeoutSink : ISagaEventSink
    {
        public ValueTask EmitAsync<T>(T sagaEvent, CancellationToken ct)
            where T : notnull
            => sagaEvent is SagaStepCompleted
                ? throw new TaskCanceledException()
                : ValueTask.CompletedTask;
    }
}
