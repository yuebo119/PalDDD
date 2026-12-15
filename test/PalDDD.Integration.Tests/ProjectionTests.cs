namespace PalDDD.Integration.Tests;

using PalDDD.Projections;
using PalDDD.Testing;
using System.Diagnostics;

using TUnit.Core;

[NotInParallel]
public sealed class ProjectionTests
{
    // v68 守卫回归网（mutation 红测抓缺口——v64 加守卫时无测试锁定，移除守卫后套件仍绿）：
    // 负值 processingTimeout 必须抛 ArgumentOutOfRangeException（对齐 EFCore v33 姊妹口径）
    [Test]
    public async Task InMemoryCheckpoint_TryStartAsync_NegativeTimeout_ThrowsArgumentOutOfRange()
    {
        var store = new InMemoryProjectionCheckpointStore();
        await Assert.That(() => store.TryStartAsync(
                "ordering", "orders", "pos-1",
                DateTimeOffset.UtcNow,
                TimeSpan.FromSeconds(-1),
                default).AsTask())
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ProcessAsync_SkipsAlreadyCompletedCheckpoint(CancellationToken cancellationToken)
    {
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new CountingProjectionHandler();
        var processor = new ProjectionProcessor<OrderPlaced>(handler, store) { CheckpointBatchSize = 1 };
        var context = new ProjectionContext("orders", "42", DateTimeOffset.UnixEpoch);

        var first = await processor.ProcessAsync(new OrderPlaced(Guid.NewGuid()), context, cancellationToken);
        var second = await processor.ProcessAsync(new OrderPlaced(Guid.NewGuid()), context, cancellationToken);
        var checkpoint = await store.GetAsync("order-summary", "orders", "42", cancellationToken);

        await Assert.That(first).IsTrue();
        await Assert.That(second).IsFalse();
        await Assert.That(handler.Count).IsEqualTo(1);
        await Assert.That(checkpoint).IsNotNull();
        await Assert.That(checkpoint.Status).IsEqualTo(ProjectionCheckpointStatus.Completed);
    }

    [Test]
    public async Task RebuildAsync_ResetsCheckpointsAndReplaysEventsInOrder(CancellationToken cancellationToken)
    {
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new CountingProjectionHandler();
        var processor = new ProjectionProcessor<OrderPlaced>(handler, store) { CheckpointBatchSize = 1 };
        var source = new InMemoryReplaySource<OrderPlaced>(
        [
            new ReplayEvent<OrderPlaced>("orders", "1", DateTimeOffset.UnixEpoch.AddSeconds(1), new OrderPlaced(Guid.NewGuid())),
            new ReplayEvent<OrderPlaced>("orders", "2", DateTimeOffset.UnixEpoch.AddSeconds(2), new OrderPlaced(Guid.NewGuid()))
        ]);
        var rebuilder = new ProjectionRebuilder<OrderPlaced>(
            handler.ProjectionName,
            "orders",
            source,
            store,
            processor);

        await Assert.That(await processor.ProcessAsync(
            new OrderPlaced(Guid.NewGuid()),
            new ProjectionContext("orders", "1", DateTimeOffset.UnixEpoch),
            cancellationToken)).IsTrue();

        var replayed = await rebuilder.RebuildAsync(cancellationToken);

        await Assert.That(replayed).IsEqualTo(2);
        await Assert.That(handler.Count).IsEqualTo(3);
        await Assert.That(await store.GetAsync("order-summary", "orders", "1", cancellationToken)).IsNotNull();
        await Assert.That(await store.GetAsync("order-summary", "orders", "2", cancellationToken)).IsNotNull();
    }

    [Test]
    public async Task RebuildAsync_EmitsProjectionRebuildActivity(CancellationToken cancellationToken)
    {
        using var listener = new RecordingActivityListener();
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new CountingProjectionHandler();
        var processor = new ProjectionProcessor<OrderPlaced>(handler, store) { CheckpointBatchSize = 1 };
        var source = new InMemoryReplaySource<OrderPlaced>(
        [
            new ReplayEvent<OrderPlaced>("orders", "1", DateTimeOffset.UnixEpoch.AddSeconds(1), new OrderPlaced(Guid.NewGuid())),
            new ReplayEvent<OrderPlaced>("orders", "2", DateTimeOffset.UnixEpoch.AddSeconds(2), new OrderPlaced(Guid.NewGuid()))
        ]);
        var rebuilder = new ProjectionRebuilder<OrderPlaced>(
            handler.ProjectionName,
            "orders",
            source,
            store,
            processor);

        var replayed = await rebuilder.RebuildAsync(cancellationToken);

        var matches = listener.StoppedActivities.Where(a => a.OperationName == "Projection Rebuild").ToList();
        await Assert.That(matches).Count().IsGreaterThanOrEqualTo(1);
        var activity = matches.First(a =>
            string.Equals(a.GetTagItem("pal.projection.name") as string, "order-summary", StringComparison.Ordinal));
        await Assert.That(replayed).IsEqualTo(2);
        await Assert.That(activity.GetTagItem("pal.projection.name")).IsEqualTo("order-summary");
        await Assert.That(activity.GetTagItem("pal.projection.source")).IsEqualTo("orders");
        await Assert.That(activity.GetTagItem("pal.projection.replayed")).IsEqualTo(2);
    }

    [Test]
    public async Task RebuildAsync_RecordsProjectionReplayedMetric(CancellationToken cancellationToken)
    {
        // R13（2026-12-15 评审）：处理器是唯一记账点（逐事件 +1 / 批量按成功条数 +N），
        // 重建器不再重复累加；对隔离监听区间求和，批宽 1/2/1000 总量相同（修前批宽 1
        // 单事件被计 2 次，Contains(2) 弱断言掩盖双计数）。
        using var listener = new RecordingMeterListener("paldd.projection.replayed");
        foreach (var width in new[] { 1, 2, 1000 })
        {
            var store = new InMemoryProjectionCheckpointStore();
            var handler = new CountingProjectionHandler();
            var processor = new ProjectionProcessor<OrderPlaced>(handler, store) { CheckpointBatchSize = width };
            var source = new InMemoryReplaySource<OrderPlaced>(
            [
                new ReplayEvent<OrderPlaced>("orders", "1", DateTimeOffset.UnixEpoch.AddSeconds(1), new OrderPlaced(Guid.NewGuid())),
                new ReplayEvent<OrderPlaced>("orders", "2", DateTimeOffset.UnixEpoch.AddSeconds(2), new OrderPlaced(Guid.NewGuid()))
            ]);
            var rebuilder = new ProjectionRebuilder<OrderPlaced>(
                handler.ProjectionName,
                "orders",
                source,
                store,
                processor);

            var before = listener.Measurements.Sum();
            await rebuilder.RebuildAsync(cancellationToken);
            var delta = listener.Measurements.Sum() - before;

            await Assert.That(delta).IsEqualTo(2)
                .Because($"批宽 {width} 成功回放 2 条事件的总量必须为 2（R13：处理器单次记账，重建器不重复累加）");
        }
    }

    [Test]
    public async Task RebuildAsync_PassesReplayAuditToProjectionContext(CancellationToken cancellationToken)
    {
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new CapturingProjectionHandler();
        var processor = new ProjectionProcessor<OrderPlaced>(handler, store) { CheckpointBatchSize = 1 };
        var audit = new ReplayAuditMetadata(
            "user-123",
            "rebuild order projection",
            Guid.Parse("ae9ce6d5-1263-43a0-a7f2-263f15d57e64"),
            Guid.Parse("9ea92652-d96f-4700-8d99-a92a6beb87d7"),
            "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
            "tenant=ordering");
        var source = new InMemoryReplaySource<OrderPlaced>(
        [
            new ReplayEvent<OrderPlaced>(
                "orders",
                "1",
                DateTimeOffset.UnixEpoch.AddSeconds(1),
                new OrderPlaced(Guid.Parse("9c5bd607-9cfc-4f44-ae90-c7198ebe43be")),
                audit)
        ]);
        var rebuilder = new ProjectionRebuilder<OrderPlaced>(
            handler.ProjectionName,
            "orders",
            source,
            store,
            processor);

        await rebuilder.RebuildAsync(cancellationToken);

        await Assert.That(handler.Context.Audit).IsEqualTo(audit);
    }

    [Test]
    public async Task RebuildAsync_WhenProjectionFails_MarksActivityAsError(CancellationToken cancellationToken)
    {
        using var listener = new RecordingActivityListener();
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new FailingProjectionHandler();
        var processor = new ProjectionProcessor<OrderPlaced>(handler, store) { CheckpointBatchSize = 1 };
        var source = new InMemoryReplaySource<OrderPlaced>(
        [
            new ReplayEvent<OrderPlaced>("orders", "1", DateTimeOffset.UnixEpoch.AddSeconds(1), new OrderPlaced(Guid.NewGuid()))
        ]);
        var rebuilder = new ProjectionRebuilder<OrderPlaced>(
            handler.ProjectionName,
            "orders",
            source,
            store,
            processor);

        var exception = await Assert.That(
            async () => await rebuilder.RebuildAsync(cancellationToken)).Throws<InvalidOperationException>();

        var matches = listener.StoppedActivities.Where(a => a.OperationName == "Projection Rebuild").ToList();
        await Assert.That(matches).Count().IsGreaterThanOrEqualTo(1);
        var activity = matches.First(a => a.Status == ActivityStatusCode.Error);
        await Assert.That(exception!.Message).IsEqualTo("projection failed");
        await Assert.That(activity.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(activity.StatusDescription).Contains("projection failed");
    }

    [Test]
    public async Task RebuildAsync_WhenProjectionFails_RecordsProjectionFailedMetric(CancellationToken cancellationToken)
    {
        using var listener = new RecordingMeterListener("paldd.projection.failed");
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new FailingProjectionHandler();
        var processor = new ProjectionProcessor<OrderPlaced>(handler, store) { CheckpointBatchSize = 1 };
        var source = new InMemoryReplaySource<OrderPlaced>(
        [
            new ReplayEvent<OrderPlaced>("orders", "1", DateTimeOffset.UnixEpoch.AddSeconds(1), new OrderPlaced(Guid.NewGuid()))
        ]);
        var rebuilder = new ProjectionRebuilder<OrderPlaced>(
            handler.ProjectionName,
            "orders",
            source,
            store,
            processor);

        await Assert.That(
            async () => await rebuilder.RebuildAsync(cancellationToken)).Throws<InvalidOperationException>();

        // ITM-285（R45 勘回）：同上——测量值断言非计数断言
        await Assert.That(listener.Measurements).Contains(1);
    }

    [Test]
    public async Task ProcessAsync_WhenProjectionFails_MarksCheckpointFailed(CancellationToken cancellationToken)
    {
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new FailingProjectionHandler();
        var processor = new ProjectionProcessor<OrderPlaced>(handler, store) { CheckpointBatchSize = 1 };
        var context = new ProjectionContext("orders", "failed", DateTimeOffset.UnixEpoch);

        await Assert.That(
            async () => await processor.ProcessAsync(new OrderPlaced(Guid.NewGuid()), context, cancellationToken)).Throws<InvalidOperationException>();

        var checkpoint = await store.GetAsync("order-summary", "orders", "failed", cancellationToken);
        await Assert.That(checkpoint).IsNotNull();
        await Assert.That(checkpoint.Status).IsEqualTo(ProjectionCheckpointStatus.Failed);
        await Assert.That(checkpoint.Error).IsEqualTo("projection failed");
    }

    [Test]
    public async Task ProcessAsync_WhenProjectionCanceled_DoesNotMarkCheckpointFailed(CancellationToken cancellationToken)
    {
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new CanceledProjectionHandler();
        var processor = new ProjectionProcessor<OrderPlaced>(handler, store) { CheckpointBatchSize = 1 };
        var context = new ProjectionContext("orders", "canceled", DateTimeOffset.UnixEpoch);

        await Assert.That(
            async () => await processor.ProcessAsync(new OrderPlaced(Guid.NewGuid()), context, cancellationToken)).Throws<OperationCanceledException>();

        var checkpoint = await store.GetAsync("order-summary", "orders", "canceled", cancellationToken);
        await Assert.That(checkpoint).IsNotNull();
        await Assert.That(checkpoint.Status).IsEqualTo(ProjectionCheckpointStatus.Processing);
        await Assert.That(checkpoint.Error).IsNull();
    }

    [Test]
    public async Task RebuildAsync_AfterMidStreamFailure_CanBeRetriedFromScratch(CancellationToken cancellationToken)
    {
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new FailOnceProjectionHandler();
        var processor = new ProjectionProcessor<OrderPlaced>(handler, store) { CheckpointBatchSize = 1 };
        var source = new InMemoryReplaySource<OrderPlaced>(
        [
            new ReplayEvent<OrderPlaced>("orders", "1", DateTimeOffset.UnixEpoch.AddSeconds(1), new OrderPlaced(Guid.NewGuid())),
            new ReplayEvent<OrderPlaced>("orders", "2", DateTimeOffset.UnixEpoch.AddSeconds(2), new OrderPlaced(Guid.NewGuid())),
            new ReplayEvent<OrderPlaced>("orders", "3", DateTimeOffset.UnixEpoch.AddSeconds(3), new OrderPlaced(Guid.NewGuid()))
        ]);
        var rebuilder = new ProjectionRebuilder<OrderPlaced>(
            handler.ProjectionName,
            "orders",
            source,
            store,
            processor);

        await Assert.That(
            async () => await rebuilder.RebuildAsync(cancellationToken)).Throws<InvalidOperationException>();

        var replayed = await rebuilder.RebuildAsync(cancellationToken);

        await Assert.That(replayed).IsEqualTo(3);
        await Assert.That(await store.GetAsync("order-summary", "orders", "1", cancellationToken)).IsNotNull();
        await Assert.That(await store.GetAsync("order-summary", "orders", "2", cancellationToken)).IsNotNull();
        await Assert.That(await store.GetAsync("order-summary", "orders", "3", cancellationToken)).IsNotNull();
    }

    [Test]
    public async Task ReplayAsync_SkipsCompletedCheckpointsAndOnlyProcessesMissing(CancellationToken cancellationToken)
    {
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new CountingProjectionHandler();
        var processor = new ProjectionProcessor<OrderPlaced>(handler, store) { CheckpointBatchSize = 1 };
        var source = new InMemoryReplaySource<OrderPlaced>(
        [
            new ReplayEvent<OrderPlaced>("orders", "1", DateTimeOffset.UnixEpoch.AddSeconds(1), new OrderPlaced(Guid.NewGuid())),
            new ReplayEvent<OrderPlaced>("orders", "2", DateTimeOffset.UnixEpoch.AddSeconds(2), new OrderPlaced(Guid.NewGuid())),
            new ReplayEvent<OrderPlaced>("orders", "3", DateTimeOffset.UnixEpoch.AddSeconds(3), new OrderPlaced(Guid.NewGuid()))
        ]);
        var rebuilder = new ProjectionRebuilder<OrderPlaced>(
            handler.ProjectionName,
            "orders",
            source,
            store,
            processor);

        await Assert.That(await processor.ProcessAsync(
            new OrderPlaced(Guid.NewGuid()),
            new ProjectionContext("orders", "1", DateTimeOffset.UnixEpoch),
            cancellationToken)).IsTrue();
        await Assert.That(handler.Count).IsEqualTo(1);

        var replayed = await rebuilder.ReplayAsync(cancellationToken);

        await Assert.That(replayed).IsEqualTo(2);
        await Assert.That(handler.Count).IsEqualTo(3);
        var cp1 = await store.GetAsync("order-summary", "orders", "1", cancellationToken);
        await Assert.That(cp1).IsNotNull();
        await Assert.That(cp1.Status).IsEqualTo(ProjectionCheckpointStatus.Completed);
    }

    [Test]
    public async Task ReplayAsync_AfterMidStreamFailure_OldCheckpointsIntact(CancellationToken cancellationToken)
    {
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new FailOnceProjectionHandler();
        var processor = new ProjectionProcessor<OrderPlaced>(handler, store) { CheckpointBatchSize = 1 };
        var source = new InMemoryReplaySource<OrderPlaced>(
        [
            new ReplayEvent<OrderPlaced>("orders", "1", DateTimeOffset.UnixEpoch.AddSeconds(1), new OrderPlaced(Guid.NewGuid())),
            new ReplayEvent<OrderPlaced>("orders", "2", DateTimeOffset.UnixEpoch.AddSeconds(2), new OrderPlaced(Guid.NewGuid())),
            new ReplayEvent<OrderPlaced>("orders", "3", DateTimeOffset.UnixEpoch.AddSeconds(3), new OrderPlaced(Guid.NewGuid()))
        ]);
        var rebuilder = new ProjectionRebuilder<OrderPlaced>(
            handler.ProjectionName,
            "orders",
            source,
            store,
            processor);

        await processor.ProcessAsync(
            new OrderPlaced(Guid.NewGuid()),
            new ProjectionContext("orders", "1", DateTimeOffset.UnixEpoch),
            cancellationToken);

        await Assert.That(
            async () => await rebuilder.ReplayAsync(cancellationToken)).Throws<InvalidOperationException>();

        var cp1 = await store.GetAsync("order-summary", "orders", "1", cancellationToken);
        await Assert.That(cp1).IsNotNull();
        await Assert.That(cp1.Status).IsEqualTo(ProjectionCheckpointStatus.Completed);

        var replayed = await rebuilder.ReplayAsync(cancellationToken);
        await Assert.That(replayed).IsEqualTo(2);
    }

    [Test]
    public async Task ReplayAsync_DefaultBatch_NonResumableSource_SkipsCompletedPrefix(CancellationToken cancellationToken)
    {
        // R11 F1 回归锁：默认 CheckpointBatchSize=100 + 非续读回放源时，已完成前缀
        // 被组首 TryStart 判为「租用冲突」，整轮返回 0（handler 零调用）。修复后应按
        // 续读位置跳过前缀并处理缺失位置。
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new CountingProjectionHandler();
        var processor = new ProjectionProcessor<OrderPlaced>(handler, store); // 默认批大小
        var source = new InMemoryReplaySource<OrderPlaced>(CreateReplayEvents(10));
        var rebuilder = new ProjectionRebuilder<OrderPlaced>(handler.ProjectionName, "orders", source, store, processor);

        for (var i = 0; i < 5; i++)
            await MarkCompletedAsync(store, i);

        var replayed = await rebuilder.ReplayAsync(cancellationToken);

        await Assert.That(replayed).IsEqualTo(5);
        await Assert.That(handler.Count).IsEqualTo(5);
        await Assert.That((await store.GetAsync("order-summary", "orders", "5", cancellationToken))!.Status)
            .IsEqualTo(ProjectionCheckpointStatus.Completed);
    }

    [Test]
    public async Task ReplayAsync_DefaultBatch_LeadingFailedHoleWithCompletedSuffix_ReplaysHole(CancellationToken cancellationToken)
    {
        // R11 F1 回归锁（D4 形态）：组首 Failed 洞 + 其余 Completed。组末 TryStart 返回
        // null 时原实现把组首标 Failed 后返回 0，洞永远无法重放。修复后应裁掉已完成尾部
        // 并单独处理洞位。
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new CountingProjectionHandler();
        var processor = new ProjectionProcessor<OrderPlaced>(handler, store);
        var source = new InMemoryReplaySource<OrderPlaced>(CreateReplayEvents(10));
        var rebuilder = new ProjectionRebuilder<OrderPlaced>(handler.ProjectionName, "orders", source, store, processor);

        var hole = await store.TryStartAsync("order-summary", "orders", "0", DateTimeOffset.UnixEpoch, TimeSpan.FromMinutes(5));
        await store.MarkFailedAsync(hole!, "boom", DateTimeOffset.UnixEpoch);
        for (var i = 1; i < 10; i++)
            await MarkCompletedAsync(store, i);

        var replayed = await rebuilder.ReplayAsync(cancellationToken);

        await Assert.That(replayed).IsEqualTo(1);
        await Assert.That(handler.Count).IsEqualTo(1);
        await Assert.That((await store.GetAsync("order-summary", "orders", "0", cancellationToken))!.Status)
            .IsEqualTo(ProjectionCheckpointStatus.Completed);
    }

    [Test]
    public async Task ReplayAsync_DefaultBatch_AllCompleted_ReturnsZeroWithoutHandlerCalls(CancellationToken cancellationToken)
    {
        // R11 F1 负向对照：全部已完成时必须返回 0 且不得调用 handler（跳过 ≠ 重放）。
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new CountingProjectionHandler();
        var processor = new ProjectionProcessor<OrderPlaced>(handler, store);
        var source = new InMemoryReplaySource<OrderPlaced>(CreateReplayEvents(10));
        var rebuilder = new ProjectionRebuilder<OrderPlaced>(handler.ProjectionName, "orders", source, store, processor);

        for (var i = 0; i < 10; i++)
            await MarkCompletedAsync(store, i);

        var replayed = await rebuilder.ReplayAsync(cancellationToken);

        await Assert.That(replayed).IsEqualTo(0);
        await Assert.That(handler.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ProcessAsync_SlowHandler_HeartbeatKeepsLease(CancellationToken cancellationToken)
    {
        // R12 C-02 回归锁：handler 执行超过 processingTimeout 时，心跳续租必须阻止另一
        // worker 重租同一位置（修复前 1.2s 后租约已过期，TryStart 会返回新 checkpoint）。
        var store = new InMemoryProjectionCheckpointStore();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new BlockingProjectionHandler(started, release);
        var processor = new ProjectionProcessor<OrderPlaced>(
            handler, store, processingTimeout: TimeSpan.FromSeconds(1));
        var context = new ProjectionContext("orders", "slow-1", DateTimeOffset.UtcNow);

        var processing = processor.ProcessAsync(
            new OrderPlaced(Guid.NewGuid()), context, cancellationToken).AsTask();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        // 2026-12-11：等待窗口 1200→1500ms。全量面板 16 项目并行时调度抖动实测
        // 超 200ms 余量（单项目面板 3/3 绿、全量间歇红）；旧缺陷（无心跳续租）在
        // 任何 >1s 的等待下仍必红，检出能力不变。
        await Task.Delay(TimeSpan.FromMilliseconds(1500), cancellationToken);

        var takeover = await store.TryStartAsync(
            handler.ProjectionName,
            "orders",
            "slow-1",
            DateTimeOffset.UtcNow,
            TimeSpan.FromSeconds(1),
            cancellationToken);

        await Assert.That(takeover).IsNull();

        release.SetResult(true);
        await Assert.That(await processing).IsTrue();
    }

    [Test]
    public async Task ReplayAsync_CheckpointFlushIntervalAtOrAboveLease_ThrowsAtReplay(CancellationToken cancellationToken)
    {
        // R12 C-31 回归锁：批模式时间界 >= 租约时长会让组首租约在提交前过期，
        // 另一 worker 可重租同组并发投影；必须在回放入口拒绝。
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new CountingProjectionHandler();
        var processor = new ProjectionProcessor<OrderPlaced>(
            handler, store, processingTimeout: TimeSpan.FromSeconds(10));
        var source = new InMemoryReplaySource<OrderPlaced>(CreateReplayEvents(3));
        var rebuilder = new ProjectionRebuilder<OrderPlaced>(
            handler.ProjectionName, "orders", source, store, processor)
        {
            CheckpointFlushInterval = TimeSpan.FromSeconds(10),
        };

        await Assert.That(async () => await rebuilder.ReplayAsync(cancellationToken))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task ProcessAsync_LeaseHeartbeatFaults_HandlerSuccessIsNotMasked()
    {
        // R13 F13 回归锁：续租心跳抛非 OCE（连接闪断/超时）时，StopLeaseHeartbeatAsync
        // 只 catch OCE，异常从 await heartbeat.Task 逃逸并覆盖 handler 的成功结果——
        // 检查点不标 Completed、调用方重放整组（重复副作用）。心跳失败只应记 Warning。
        var inner = new InMemoryProjectionCheckpointStore();
        var store = new FailingRenewalStore(inner);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new BlockingProjectionHandler(started, release);
        var processor = new ProjectionProcessor<OrderPlaced>(
            handler, store, processingTimeout: TimeSpan.FromMilliseconds(300));
        var context = new ProjectionContext("orders", "renew-1", DateTimeOffset.UtcNow);

        var processing = processor.ProcessAsync(
            new OrderPlaced(Guid.NewGuid()), context, CancellationToken.None).AsTask();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(TimeSpan.FromMilliseconds(500)); // 心跳至少触发一次并 fault
        release.SetResult(true);

        await Assert.That(await processing).IsTrue();
        var checkpoint = await inner.GetAsync(handler.ProjectionName, "orders", "renew-1");
        await Assert.That(checkpoint!.Status).IsEqualTo(ProjectionCheckpointStatus.Completed);
    }

    private sealed class FailingRenewalStore(InMemoryProjectionCheckpointStore inner)
        : IProjectionCheckpointStore, IProjectionLeaseRenewalStore
    {
        public ValueTask<ProjectionCheckpoint?> GetAsync(
            string projectionName, string sourceName, string position, CancellationToken ct = default)
            => inner.GetAsync(projectionName, sourceName, position, ct);

        public ValueTask<ProjectionCheckpoint?> TryStartAsync(
            string projectionName, string sourceName, string position,
            DateTimeOffset startedAt, TimeSpan processingTimeout, CancellationToken ct = default)
            => inner.TryStartAsync(projectionName, sourceName, position, startedAt, processingTimeout, ct);

        public ValueTask MarkCompletedAsync(
            ProjectionCheckpoint checkpoint, DateTimeOffset completedAt, CancellationToken ct = default)
            => inner.MarkCompletedAsync(checkpoint, completedAt, ct);

        public ValueTask MarkFailedAsync(
            ProjectionCheckpoint checkpoint, string failureReason, DateTimeOffset failedAt, CancellationToken ct = default)
            => inner.MarkFailedAsync(checkpoint, failureReason, failedAt, ct);

        public ValueTask ResetAsync(string projectionName, string sourceName, CancellationToken ct = default)
            => inner.ResetAsync(projectionName, sourceName, ct);

        public ValueTask<bool> RenewLeaseAsync(
            ProjectionCheckpoint checkpoint, DateTimeOffset now, TimeSpan processingTimeout, CancellationToken ct = default)
            => throw new IOException("simulated renewal connection loss");
    }

    private static List<ReplayEvent<OrderPlaced>> CreateReplayEvents(int count) =>
        [.. Enumerable.Range(0, count).Select(i =>
            new ReplayEvent<OrderPlaced>("orders", i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                DateTimeOffset.UnixEpoch.AddSeconds(i), new OrderPlaced(Guid.NewGuid())))];

    private static async Task MarkCompletedAsync(InMemoryProjectionCheckpointStore store, int position)
    {
        var checkpoint = await store.TryStartAsync(
            "order-summary", "orders",
            position.ToString(System.Globalization.CultureInfo.InvariantCulture),
            DateTimeOffset.UnixEpoch,
            TimeSpan.FromMinutes(5));
        await store.MarkCompletedAsync(checkpoint!, DateTimeOffset.UnixEpoch.AddSeconds(1));
    }

    private sealed record OrderPlaced(Guid OrderId);

    private sealed class CountingProjectionHandler : IProjectionHandler<OrderPlaced>
    {
        public int Count { get; private set; }

        public string ProjectionName => "order-summary";

        public ValueTask ProjectAsync(OrderPlaced message, ProjectionContext context, CancellationToken ct = default)
        {
            Count++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BlockingProjectionHandler(
        TaskCompletionSource<bool> started,
        TaskCompletionSource<bool> release) : IProjectionHandler<OrderPlaced>
    {
        public string ProjectionName => "order-summary";

        public async ValueTask ProjectAsync(OrderPlaced message, ProjectionContext context, CancellationToken ct = default)
        {
            started.TrySetResult(true);
            await release.Task.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private sealed class CapturingProjectionHandler : IProjectionHandler<OrderPlaced>
    {
        public string ProjectionName => "order-summary";

        public ProjectionContext Context { get; private set; }

        public ValueTask ProjectAsync(OrderPlaced message, ProjectionContext context, CancellationToken ct = default)
        {
            Context = context;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailingProjectionHandler : IProjectionHandler<OrderPlaced>
    {
        public string ProjectionName => "order-summary";

        public ValueTask ProjectAsync(OrderPlaced message, ProjectionContext context, CancellationToken ct = default)
            => throw new InvalidOperationException("projection failed");
    }

    private sealed class CanceledProjectionHandler : IProjectionHandler<OrderPlaced>
    {
        public string ProjectionName => "order-summary";

        public ValueTask ProjectAsync(OrderPlaced message, ProjectionContext context, CancellationToken ct = default)
            => throw new OperationCanceledException("projection canceled");
    }

    private sealed class FailOnceProjectionHandler : IProjectionHandler<OrderPlaced>
    {
        private int _attemptCount;
        private bool _hasFailed;

        public string ProjectionName => "order-summary";

        public ValueTask ProjectAsync(OrderPlaced message, ProjectionContext context, CancellationToken ct = default)
        {
            _attemptCount++;
            if (!_hasFailed && _attemptCount == 2)
            {
                _hasFailed = true;
                throw new InvalidOperationException("transient projection failure");
            }
            return ValueTask.CompletedTask;
        }
    }

    [Test]
    public async Task InMemoryCheckpoint_TryStartAsync_PreemptsZombieAndOldHolderMarkIgnored()
    {
        // P3 回归（十八轮验证轮 V3）：InMemory 僵尸路径现返回新实例（引用隔离对齐 EFCore
        // Revision 语义）——被抢占旧实例的 MarkCompletedAsync 必须被静默忽略
        var store = new InMemoryProjectionCheckpointStore();
        var now = DateTimeOffset.Parse("2026-08-16T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

        // 行为断言（弱断言棘轮约束：新测试禁 IsNotNull 守卫式）——状态即非空证明
        var first = await store.TryStartAsync("order-summary", "orders", "42", now, TimeSpan.FromMinutes(5));
        await Assert.That(first!.Status).IsEqualTo(ProjectionCheckpointStatus.Processing);

        // 租约未过期——同位置不可重入
        var stillAlive = await store.TryStartAsync("order-summary", "orders", "42", now.AddMinutes(1), TimeSpan.FromMinutes(5));
        await Assert.That(stillAlive).IsNull();

        // 租约过期——僵尸被抢占，返回新实例
        var preempted = await store.TryStartAsync("order-summary", "orders", "42", now.AddMinutes(6), TimeSpan.FromMinutes(5));
        await Assert.That(preempted!.Status).IsEqualTo(ProjectionCheckpointStatus.Processing);
        await Assert.That(preempted).IsNotSameReferenceAs(first);

        // 被抢占旧实例的 Mark 必须被守卫忽略——新持有者的 Processing 状态不受影响
        await store.MarkCompletedAsync(first!, now.AddMinutes(7));
        var current = await store.GetAsync("order-summary", "orders", "42");
        await Assert.That(current!.Status).IsEqualTo(ProjectionCheckpointStatus.Processing);
    }

    [Test]
    public async Task ProcessAsync_MarkCompletedThrowsOce_ReturnsTrueInsteadOfEscaping(CancellationToken cancellationToken)
    {
        // ITM-653 回归（v66 镜像 InboxProcessor）：MarkCompletedAsync 以 CancellationToken.None
        // 调用，其抛 OCE 属存储异常形态而非请求级取消传播——原 `when (not OCE)` 过滤让 OCE
        // 逃逸给调用方，而投影 handler 实际已成功（副作用已发生），调用方按取消处理会触发
        // 重试重放路径。移除过滤后按成功（true）返回（completed-pending-confirmation 语义）。
        var store = new ThrowingOnCompleteCheckpointStore();
        var handler = new CountingProjectionHandler();
        var processor = new ProjectionProcessor<OrderPlaced>(handler, store) { CheckpointBatchSize = 1 };
        var context = new ProjectionContext("orders", "pos-oce", DateTimeOffset.UnixEpoch);

        var result = await processor.ProcessAsync(new OrderPlaced(Guid.NewGuid()), context, cancellationToken);

        // 副作用已发生：按成功返回而非 OCE 逃逸（修复前该断言不可达——OCE 直接抛出）
        await Assert.That(result).IsTrue();
        await Assert.That(handler.Count).IsEqualTo(1);
        // 关键：MarkFailedAsync 必须零调用（不得把已成功 checkpoint 标 Failed）
        await Assert.That(store.MarkFailedCalls).IsEqualTo(0);
    }

    /// <summary>MarkCompleted 抛存储侧 OCE 的 checkpoint 存储装置 —— ITM-653 测试专用。
    /// 其余成员为最小直通实现（TryStart 恒放行新 checkpoint，与 InMemory 版语义一致）。</summary>
    private sealed class ThrowingOnCompleteCheckpointStore : IProjectionCheckpointStore
    {
        public int MarkFailedCalls;

        public ValueTask<ProjectionCheckpoint?> GetAsync(
            string projectionName, string sourceName, string position, CancellationToken ct = default)
            => ValueTask.FromResult<ProjectionCheckpoint?>(null);

        public ValueTask<ProjectionCheckpoint?> TryStartAsync(
            string projectionName, string sourceName, string position,
            DateTimeOffset startedAt, TimeSpan processingTimeout, CancellationToken ct = default)
            => ValueTask.FromResult<ProjectionCheckpoint?>(new ProjectionCheckpoint(
                projectionName, sourceName, position, ProjectionCheckpointStatus.Processing, startedAt));

        // None token 语义——处理器调用点恒传 CancellationToken.None，此处抛 OCE 模拟存储侧异常形态
        public ValueTask MarkCompletedAsync(
            ProjectionCheckpoint checkpoint, DateTimeOffset completedAt, CancellationToken ct = default)
            => throw new OperationCanceledException();

        public ValueTask MarkFailedAsync(
            ProjectionCheckpoint checkpoint, string failureReason, DateTimeOffset failedAt, CancellationToken ct = default)
        {
            MarkFailedCalls++;
            return ValueTask.CompletedTask;
        }

        public ValueTask ResetAsync(string projectionName, string sourceName, CancellationToken ct = default)
            => ValueTask.CompletedTask;
    }

    private sealed class InMemoryReplaySource<TMessage>(IReadOnlyList<ReplayEvent<TMessage>> events)
        : IEventReplaySource<TMessage>
    {
        public async IAsyncEnumerable<ReplayEvent<TMessage>> ReadAsync(
            string sourceName,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var @event in events)
            {
                ct.ThrowIfCancellationRequested();

                if (@event.SourceName == sourceName)
                    yield return @event;

                await Task.Yield();
            }
        }
    }
}
