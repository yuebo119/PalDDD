using PalDDD.Projections;
using PalDDD.Testing;

namespace PalDDD.Integration.Tests;

// ═══════════════════════════════════════════════════════════════
// 🔁 R6/P0-3（ADR-028，2026-10-14 性能实施轮）增量回放续读锁定测试
// ═══════════════════════════════════════════════════════════════
// 三组锁定：
// A. InMemory 续读三态语义（洞位 / max+1 / null / 非数值回退）。
// B. Rebuilder 续读集成——store+源双能力齐备时从洞位下推读取（OfferedCount 只含增量；
//    红证明：注释 Rebuilder 续读分支后 OfferedCount=9 判红，恢复后 4 绿——变异探针在案）。
// C. Dapper/EF SQLite 真库续读 SQL 正确性（方言 CAST 聚合）。
// ═══════════════════════════════════════════════════════════════

public sealed class InMemoryResumePositionTests
{
    private static async Task MarkAsync(
        InMemoryProjectionCheckpointStore store, string position, bool completed)
    {
        var checkpoint = await store.TryStartAsync(
            "proj", "orders", position, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1), CancellationToken.None);
        if (checkpoint is null)
            throw new InvalidOperationException($"TryStart returned null for {position} (seed path)");
        if (completed)
            await store.MarkCompletedAsync(checkpoint, DateTimeOffset.UtcNow, CancellationToken.None);
        else
            await store.MarkFailedAsync(checkpoint, "seed failure", DateTimeOffset.UtcNow, CancellationToken.None);
    }

    [Test]
    public async Task EmptyStore_ReturnsNull()
    {
        var store = new InMemoryProjectionCheckpointStore();
        var resume = await store.GetResumePositionAsync("proj", "orders", CancellationToken.None);
        await Assert.That(resume).IsNull();
    }

    [Test]
    public async Task FailedHole_ReturnsFirstIncompletePosition()
    {
        var store = new InMemoryProjectionCheckpointStore();
        for (var i = 0; i <= 4; i++)
            await MarkAsync(store, i.ToString(), completed: true);
        await MarkAsync(store, "5", completed: false);
        await MarkAsync(store, "6", completed: true);

        var resume = await store.GetResumePositionAsync("proj", "orders", CancellationToken.None);
        await Assert.That(resume).IsEqualTo("5");
    }

    [Test]
    public async Task AllCompleted_ReturnsMaxPlusOne()
    {
        var store = new InMemoryProjectionCheckpointStore();
        for (var i = 0; i <= 4; i++)
            await MarkAsync(store, i.ToString(), completed: true);

        var resume = await store.GetResumePositionAsync("proj", "orders", CancellationToken.None);
        await Assert.That(resume).IsEqualTo("5");
    }

    [Test]
    public async Task NonNumericPosition_ReturnsNullFallback()
    {
        var store = new InMemoryProjectionCheckpointStore();
        await MarkAsync(store, "0", completed: true);
        await MarkAsync(store, "not-a-number", completed: true);

        var resume = await store.GetResumePositionAsync("proj", "orders", CancellationToken.None);
        await Assert.That(resume).IsNull();
    }

    [Test]
    public async Task OtherProjectionOrSource_Isolated()
    {
        var store = new InMemoryProjectionCheckpointStore();
        await MarkAsync(store, "0", completed: true);

        var other = await store.GetResumePositionAsync("proj", "other-source", CancellationToken.None);
        var missing = await store.GetResumePositionAsync("other-proj", "orders", CancellationToken.None);
        await Assert.That(other).IsNull();
        await Assert.That(missing).IsNull();
    }
}

public sealed class RebuilderResumeTests
{
    [Test]
    public async Task ReplayAsync_ResumesFromFirstIncompleteHole()
    {
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new CountingResumeHandler();
        var processor = new ProjectionProcessor<ResumeEvent>(handler, store) { CheckpointBatchSize = 1 };
        // 检查点前置状态：0..4 完成、5 失败、6 完成；事件流 0..8
        for (var i = 0; i <= 4; i++)
            await SeedAsync(store, i.ToString(), completed: true);
        await SeedAsync(store, "5", completed: false);
        await SeedAsync(store, "6", completed: true);

        List<ReplayEvent<ResumeEvent>> events = [];
        for (var i = 0; i <= 8; i++)
            events.Add(new ReplayEvent<ResumeEvent>("orders", i.ToString(), DateTimeOffset.UnixEpoch.AddSeconds(i), new ResumeEvent()));
        var source = new RecordingResumableSource(events);
        var rebuilder = new ProjectionRebuilder<ResumeEvent>(
            handler.ProjectionName, "orders", source, store, processor);

        var processed = await rebuilder.ReplayAsync(CancellationToken.None);

        // 续读核心断言：源从洞位 5 起读（OfferedCount=4：5/6/7/8——旧全量形态 9 判红）；
        // 处理计数：5 重试成功 + 7/8 新位置 = 3（6 已完成被 TryStart 跳过）
        await Assert.That(source.RequestedFromPosition).IsEqualTo(5);
        await Assert.That(source.OfferedCount).IsEqualTo(4);
        await Assert.That(processed).IsEqualTo(3);
    }

    [Test]
    public async Task ReplayAsync_EmptyCheckpoints_ReadsFromStart()
    {
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new CountingResumeHandler();
        var processor = new ProjectionProcessor<ResumeEvent>(handler, store);
        List<ReplayEvent<ResumeEvent>> events = [new("orders", "0", DateTimeOffset.UnixEpoch, new ResumeEvent())];
        var source = new RecordingResumableSource(events);
        var rebuilder = new ProjectionRebuilder<ResumeEvent>(
            handler.ProjectionName, "orders", source, store, processor);

        var processed = await rebuilder.ReplayAsync(CancellationToken.None);

        // 无检查点（首跑）→ 续读 null → 全量（fromPosition 0，OfferedCount=全部）
        await Assert.That(source.OfferedCount).IsEqualTo(1);
        await Assert.That(processed).IsEqualTo(1);
    }

    [Test]
    public async Task ReplayDetailedAsync_GroupHeldByAnotherWorker_ReportsStoppedForLease()
    {
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new CountingResumeHandler();
        var processor = new ProjectionProcessor<ResumeEvent>(handler, store) { CheckpointBatchSize = 2 };
        // 组首位置被另一个 worker 持有（Processing 未完成）：本轮回放必须提前停止，
        // 且通过 ReplayDetailedAsync.StoppedForLease 让调用方区分「追平」与「租约冲突」。
        var held = await store.TryStartAsync(
            handler.ProjectionName, "orders", "0", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), CancellationToken.None);
        await Assert.That(held).IsNotNull();

        List<ReplayEvent<ResumeEvent>> events = [];
        for (var i = 0; i <= 3; i++)
            events.Add(new ReplayEvent<ResumeEvent>("orders", i.ToString(), DateTimeOffset.UnixEpoch.AddSeconds(i), new ResumeEvent()));
        var source = new RecordingResumableSource(events);
        var rebuilder = new ProjectionRebuilder<ResumeEvent>(
            handler.ProjectionName, "orders", source, store, processor);

        var result = await rebuilder.ReplayDetailedAsync(CancellationToken.None);

        await Assert.That(result.Processed).IsEqualTo(0);
        await Assert.That(result.StoppedForLease).IsTrue();
    }

    [Test]
    public async Task ReplayDetailedAsync_NonResumableStore_WithBatchSize_ThrowsActionable()
    {
        // R14：批模式只在组首/组末写锚点；非续读 store 走全量读取时，已完成组的内层事件
        // 会在每轮重复执行（R11 的逐位置裁剪保留，用于前缀跳过与洞重放）。入口显式拒绝
        // 该组合，而非静默持续重复。
        var store = new NonResumableCheckpointStore(new InMemoryProjectionCheckpointStore());
        var handler = new CountingResumeHandler();
        var processor = new ProjectionProcessor<ResumeEvent>(handler, store) { CheckpointBatchSize = 100 };
        List<ReplayEvent<ResumeEvent>> events = [new("orders", "0", DateTimeOffset.UnixEpoch, new ResumeEvent())];
        var source = new RecordingResumableSource(events);
        var rebuilder = new ProjectionRebuilder<ResumeEvent>(
            handler.ProjectionName, "orders", source, store, processor);

        InvalidOperationException? captured = null;
        try
        {
            await rebuilder.ReplayDetailedAsync(CancellationToken.None);
        }
        catch (InvalidOperationException ex)
        {
            captured = ex;
        }

        await Assert.That(captured).IsTypeOf<InvalidOperationException>();
        await Assert.That(
            captured!.Message.Contains("IResumableProjectionCheckpointStore", StringComparison.Ordinal)).IsTrue();
    }

    /// <summary>只实现基础检查点接口（不含续读/续租能力）——模拟自定义 store 的全量回放路径。</summary>
    private sealed class NonResumableCheckpointStore(IProjectionCheckpointStore inner) : IProjectionCheckpointStore
    {
        public ValueTask<ProjectionCheckpoint?> GetAsync(
            string projectionName, string sourceName, string position, CancellationToken ct)
            => inner.GetAsync(projectionName, sourceName, position, ct);

        public ValueTask<ProjectionCheckpoint?> TryStartAsync(
            string projectionName, string sourceName, string position,
            DateTimeOffset now, TimeSpan processingTimeout, CancellationToken ct)
            => inner.TryStartAsync(projectionName, sourceName, position, now, processingTimeout, ct);

        public ValueTask MarkCompletedAsync(
            ProjectionCheckpoint checkpoint, DateTimeOffset completedAt, CancellationToken ct)
            => inner.MarkCompletedAsync(checkpoint, completedAt, ct);

        public ValueTask MarkFailedAsync(
            ProjectionCheckpoint checkpoint, string reason, DateTimeOffset failedAt, CancellationToken ct)
            => inner.MarkFailedAsync(checkpoint, reason, failedAt, ct);

        public ValueTask ResetAsync(string projectionName, string sourceName, CancellationToken ct)
            => inner.ResetAsync(projectionName, sourceName, ct);
    }

    [Test]
    public async Task ReplayAsync_BatchHandler_ReceivesWholeGroupsOnce()
    {
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new BatchCountingResumeHandler();
        var processor = new ProjectionProcessor<ResumeEvent>(handler, store) { CheckpointBatchSize = 4 };
        List<ReplayEvent<ResumeEvent>> events = [];
        for (var i = 0; i <= 9; i++)
            events.Add(new ReplayEvent<ResumeEvent>("orders", i.ToString(), DateTimeOffset.UnixEpoch.AddSeconds(i), new ResumeEvent()));
        var source = new RecordingResumableSource(events);
        var rebuilder = new ProjectionRebuilder<ResumeEvent>(
            handler.ProjectionName, "orders", source, store, processor);

        var processed = await rebuilder.ReplayAsync(CancellationToken.None);

        await Assert.That(processed).IsEqualTo(10);
        // 实现批量能力后逐条入口不再被调用：三组 4/4/2 各一次。
        await Assert.That(handler.ProjectAsyncCalls).IsEqualTo(0);
        await Assert.That(string.Join(",", handler.BatchSizes)).IsEqualTo("4,4,2");
        await Assert.That(handler.ItemCount).IsEqualTo(10);
    }

    [Test]
    public async Task ReplayAsync_BatchedCheckpoints_ProcessesAllAndLeavesHighWater()
    {
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new CountingResumeHandler();
        var processor = new ProjectionProcessor<ResumeEvent>(handler, store) { CheckpointBatchSize = 4 };
        List<ReplayEvent<ResumeEvent>> events = [];
        for (var i = 0; i <= 9; i++)
            events.Add(new ReplayEvent<ResumeEvent>("orders", i.ToString(), DateTimeOffset.UnixEpoch.AddSeconds(i), new ResumeEvent()));
        var source = new RecordingResumableSource(events);
        var rebuilder = new ProjectionRebuilder<ResumeEvent>(
            handler.ProjectionName, "orders", source, store, processor);

        var processed = await rebuilder.ReplayAsync(CancellationToken.None);

        await Assert.That(processed).IsEqualTo(10);
        await Assert.That(handler.Count).IsEqualTo(10);
        // 每组写组首锚点（0/4/8）与组末位置（3/7/9），全部 Completed；max+1 = 10，
        // 组内中间位置无检查点行。
        await Assert.That(await store.GetResumePositionAsync("order-summary", "orders", CancellationToken.None))
            .IsEqualTo("10");
    }

    [Test]
    public async Task ReplayAsync_TimeBoundFlush_CommitsPartialBatch()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new CountingResumeHandler();
        // 默认批量 1000（2026-10-22 性能轮由 100 提升）：本测试靠 1 秒时间界提前提交，
        // 证明慢回放不会攒满批——10 条远小于批宽，时间界不生效就会整批一次提交。
        var processor = new ProjectionProcessor<ResumeEvent>(handler, store);
        List<ReplayEvent<ResumeEvent>> events = [];
        for (var i = 0; i <= 9; i++)
            events.Add(new ReplayEvent<ResumeEvent>("orders", i.ToString(), DateTimeOffset.UnixEpoch.AddSeconds(i), new ResumeEvent()));
        var source = new TimeAdvancingSource(events, time, TimeSpan.FromSeconds(1));
        var rebuilder = new ProjectionRebuilder<ResumeEvent>(
            handler.ProjectionName, "orders", source, store, processor)
        {
            TimeProvider = time,
            CheckpointFlushInterval = TimeSpan.FromSeconds(1),
        };

        var processed = await rebuilder.ReplayAsync(CancellationToken.None);

        await Assert.That(processor.CheckpointBatchSize).IsEqualTo(1000);
        await Assert.That(processed).IsEqualTo(10);
        await Assert.That(handler.Count).IsEqualTo(10);
        // 两项各推进 1s：第二项到达时距组首满 1s，触发时间界提交位置 1。
        var partial = await store.GetAsync("order-summary", "orders", "1", CancellationToken.None);
        await Assert.That(partial!.Status).IsEqualTo(ProjectionCheckpointStatus.Completed);
    }

    [Test]
    public async Task ReplayAsync_BatchFailure_ResumesFromGroupStartNotAfterGroup()
    {
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new FailingResumeHandler(failAt: "5");
        var processor = new ProjectionProcessor<ResumeEvent>(handler, store) { CheckpointBatchSize = 4 };
        List<ReplayEvent<ResumeEvent>> events = [];
        for (var i = 0; i <= 9; i++)
            events.Add(new ReplayEvent<ResumeEvent>("orders", i.ToString(), DateTimeOffset.UnixEpoch.AddSeconds(i), new ResumeEvent()));
        var source = new RecordingResumableSource(events);
        var rebuilder = new ProjectionRebuilder<ResumeEvent>(
            handler.ProjectionName, "orders", source, store, processor);

        await Assert.That(async () => await rebuilder.ReplayAsync(CancellationToken.None))
            .Throws<InvalidOperationException>();

        // 第一批 0..3 完成；第二批 4..7 在 5 失败。组首 4 必须标 Failed，
        // 否则续读会从组末 7 之后开始，跳过 4/5/6。
        await Assert.That(await store.GetResumePositionAsync("order-summary", "orders", CancellationToken.None))
            .IsEqualTo("4");
    }

    private static async Task SeedAsync(InMemoryProjectionCheckpointStore store, string position, bool completed)
    {
        var checkpoint = await store.TryStartAsync(
            "order-summary", "orders", position, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1), CancellationToken.None)
            ?? throw new InvalidOperationException($"seed TryStart null for {position}");
        if (completed)
            await store.MarkCompletedAsync(checkpoint, DateTimeOffset.UtcNow, CancellationToken.None);
        else
            await store.MarkFailedAsync(checkpoint, "seed failure", DateTimeOffset.UtcNow, CancellationToken.None);
    }

    // ─── stubs ─────────────────────────────────────────────────

    private sealed record ResumeEvent;

    private sealed class CountingResumeHandler : IProjectionHandler<ResumeEvent>
    {
        public int Count;

        public string ProjectionName => "order-summary";

        public ValueTask ProjectAsync(ResumeEvent message, ProjectionContext context, CancellationToken ct = default)
        {
            Count++;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>批量能力探针：记录每批大小与总项数，逐条入口只计不应被调用。</summary>
    private sealed class BatchCountingResumeHandler : IProjectionBatchHandler<ResumeEvent>
    {
        public List<int> BatchSizes { get; } = [];
        public int ItemCount { get; private set; }
        public int ProjectAsyncCalls { get; private set; }

        public string ProjectionName => "order-summary";

        public ValueTask ProjectAsync(ResumeEvent message, ProjectionContext context, CancellationToken ct = default)
        {
            ProjectAsyncCalls++;
            return ValueTask.CompletedTask;
        }

        public ValueTask ProjectBatchAsync(
            IReadOnlyList<(ResumeEvent Message, ProjectionContext Context)> batch,
            CancellationToken ct = default)
        {
            BatchSizes.Add(batch.Count);
            ItemCount += batch.Count;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailingResumeHandler(string failAt) : IProjectionHandler<ResumeEvent>
    {
        public string ProjectionName => "order-summary";

        public ValueTask ProjectAsync(ResumeEvent message, ProjectionContext context, CancellationToken ct = default)
            => context.Position == failAt
                ? throw new InvalidOperationException("simulated projection failure")
                : ValueTask.CompletedTask;
    }

    /// <summary>每次产出前推进 FakeTimeProvider，驱动回放的时间界冲刷。</summary>
    private sealed class TimeAdvancingSource(
        IReadOnlyList<ReplayEvent<ResumeEvent>> events,
        FakeTimeProvider time,
        TimeSpan step) : IEventReplaySource<ResumeEvent>
    {
        public async IAsyncEnumerable<ReplayEvent<ResumeEvent>> ReadAsync(
            string sourceName,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var @event in events)
            {
                ct.ThrowIfCancellationRequested();
                if (@event.SourceName != sourceName)
                    continue;
                time.Advance(step);
                yield return @event;
                await Task.Yield();
            }
        }
    }

    /// <summary>续读可观测桩——记录请求的 fromPosition 与实际产出事件数（OfferedCount）。</summary>
    private sealed class RecordingResumableSource(IReadOnlyList<ReplayEvent<ResumeEvent>> events)
        : IResumableEventReplaySource<ResumeEvent>
    {
        public long? RequestedFromPosition;
        public int OfferedCount;

        public async IAsyncEnumerable<ReplayEvent<ResumeEvent>> ReadAsync(
            string sourceName,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var @event in events)
            {
                ct.ThrowIfCancellationRequested();
                if (@event.SourceName != sourceName)
                    continue;
                OfferedCount++;
                yield return @event;
                await Task.Yield();
            }
        }

        public async IAsyncEnumerable<ReplayEvent<ResumeEvent>> ReadAsync(
            string sourceName,
            long fromPosition,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            RequestedFromPosition = fromPosition;
            foreach (var @event in events)
            {
                ct.ThrowIfCancellationRequested();
                if (@event.SourceName != sourceName)
                    continue;
                if (!long.TryParse(@event.Position, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var position)
                    || position < fromPosition)
                    continue;
                OfferedCount++;
                yield return @event;
                await Task.Yield();
            }
        }
    }
}