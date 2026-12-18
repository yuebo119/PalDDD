using System.Collections.Concurrent;
using System.Diagnostics;
using PalDDD.Core.Diagnostics;

namespace PalDDD.Transactions.Tests;

// ─────────────────────────────────────────────────────────────
// M1-09：Saga 真实状态转换 Activity 接线锁定
//   · ProcessEventAsync 成功路径：Saga Transition span，from/to 状态标签为真实值；
//   · 失败路径：Status=Error；
//   · 标签仅 Saga 类型名与状态名（低基数）。
// ─────────────────────────────────────────────────────────────

public sealed class ActivitySagaState : SagaState;

public sealed class ActivitySaga : Saga<ActivitySagaState>
{
    public ActivitySaga()
    {
        MaxRetries = 0;
        When("Start", new SagaStep(
            "MoveToDone",
            execute: (state, _, _) =>
            {
                state.CurrentState = "Done";
                return ValueTask.FromResult(state);
            },
            compensate: (_, _) => ValueTask.CompletedTask));
    }
}

public sealed class FailingActivitySaga : Saga<ActivitySagaState>
{
    public FailingActivitySaga()
    {
        MaxRetries = 0;
        When("Start", new SagaStep(
            "FailStep",
            execute: (_, _, _) => throw new InvalidOperationException("saga-activity-boom"),
            compensate: (_, _) => ValueTask.CompletedTask));
    }
}

[NotInParallel]
public sealed class SagaActivityWiringTests
{
    [Test]
    public async Task ProcessEventAsync_EmitsSagaTransitionWithFromToTags(CancellationToken ct)
    {
        using var collector = new Collector();
        var saga = new ActivitySaga();
        var state = new ActivitySagaState { CurrentState = "Start" };

        var result = await saga.ProcessEventAsync(state, new object(), ct);

        var span = collector.Find(nameof(ActivitySaga));
        await Assert.That(result.CurrentState).IsEqualTo("Done");
        await Assert.That(span).IsNotNull();
        await Assert.That(span!.OperationName).IsEqualTo("Saga Transition");
        await Assert.That(span.GetTagItem("pal.saga.from")).IsEqualTo("Start");
        await Assert.That(span.GetTagItem("pal.saga.to")).IsEqualTo("Done");
        await Assert.That(span.Status).IsNotEqualTo(ActivityStatusCode.Error);
    }

    [Test]
    public async Task ProcessEventAsync_WhenStepFails_MarksSagaTransitionAsError(CancellationToken ct)
    {
        using var collector = new Collector();
        var saga = new FailingActivitySaga();
        var state = new ActivitySagaState { CurrentState = "Start" };

        await Assert.That(async () => await saga.ProcessEventAsync(state, new object(), ct))
            .Throws<AggregateException>();

        var span = collector.Find(nameof(FailingActivitySaga));
        await Assert.That(span).IsNotNull();
        await Assert.That(span!.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(span.GetTagItem("pal.saga.from")).IsEqualTo("Start");
    }

    private sealed class Collector : IDisposable
    {
        private readonly ActivityListener _listener;

        private readonly ConcurrentQueue<Activity> _stopped = [];

        public Collector()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = static source => source.Name == PalActivitySource.Name,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                    ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity => _stopped.Enqueue(activity),
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public Activity? Find(string sagaName)
            => _stopped.FirstOrDefault(a => a.OperationName == "Saga Transition"
                && string.Equals(a.GetTagItem("pal.saga") as string, sagaName, StringComparison.Ordinal));

        public void Dispose() => _listener.Dispose();
    }
}
