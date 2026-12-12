namespace PalDDD.Projections.EventLog.Tests;

using PalDDD.Projections;

// ─────────────────────────────────────────────────────────────
// T1-06（2026-12-12 全量审计 P1）：投影 TryStart 三态与 HeldByOther 停止语义
// ─────────────────────────────────────────────────────────────
// 修前 TryStartAsync 的 null 合并「已完成」与「被他人持有」两态：组末被持有时处理器把
// 组首锚点标 Failed 让下一轮重来——持有者长期存在时形成 Failed 翻转与重试风暴（活锁）。
// 修后三态能力接口 + 处理器分组路径：遇 HeldByOther 直接放弃本组且不改写锚点，
// 保留 Processing 由持有者租约到期机制回收。

/// <summary>投影三态启动与组路径 HeldByOther 语义（T1-06 锁定）。</summary>
public sealed class ProjectionTryStartOutcomeTests
{
    /// <summary>InMemory 三态：Started / HeldByOther / AlreadyCompleted 可区分。</summary>
    [Test]
    public async Task InMemory_TryStartWithOutcome_DistinguishesThreeStates()
    {
        var store = new InMemoryProjectionCheckpointStore();
        var now = DateTimeOffset.UtcNow;
        var timeout = TimeSpan.FromMinutes(1);

        var started = await store.TryStartWithOutcomeAsync("p", "s", "1", now, timeout);
        await Assert.That(started.Outcome).IsEqualTo(ProjectionStartOutcome.Started);
        await Assert.That(started.Checkpoint is null).IsFalse();

        var held = await store.TryStartWithOutcomeAsync("p", "s", "1", now, timeout);
        await Assert.That(held.Outcome).IsEqualTo(ProjectionStartOutcome.HeldByOther)
            .Because("同位置租约未到期时必须区分于已完成");
        await Assert.That(held.Checkpoint is null).IsTrue();

        await store.MarkCompletedAsync(started.Checkpoint!, now);
        var done = await store.TryStartWithOutcomeAsync("p", "s", "1", now, timeout);
        await Assert.That(done.Outcome).IsEqualTo(ProjectionStartOutcome.AlreadyCompleted);
    }

    /// <summary>组末被他人持有：本组不处理、锚点保持 Processing（修前被标 Failed）。</summary>
    [Test]
    public async Task Batch_EndHeldByOther_DoesNotMarkAnchorFailed()
    {
        var store = new InMemoryProjectionCheckpointStore();
        var handler = new ProbeHandler();
        var processor = new ProjectionProcessor<ProbeMessage>(
            handler, store, processingTimeout: TimeSpan.FromMinutes(1));
        var now = DateTimeOffset.UtcNow;

        // 另一 worker 预占组末位置（租约未过期）。
        var other = await store.TryStartAsync("probe", "src", "2", now, TimeSpan.FromMinutes(1));
        await Assert.That(other is null).IsFalse();

        var batch = new List<(ProbeMessage Message, ProjectionContext Context)>
        {
            (new ProbeMessage(), new ProjectionContext("src", "1", now)),
            (new ProbeMessage(), new ProjectionContext("src", "2", now)),
        };

        var processed = await processor.ProcessBatchAsync(batch);

        await Assert.That(processed).IsEqualTo(0);
        await Assert.That(handler.Calls).IsEqualTo(0)
            .Because("组末不可启动时组内事件不得被处理");
        var anchor = await store.GetAsync("probe", "src", "1");
        await Assert.That(anchor!.Status).IsEqualTo(ProjectionCheckpointStatus.Processing)
            .Because("组末被持有不得改写锚点状态（修前标 Failed 会形成 Failed 翻转活锁）");
    }

    private sealed class ProbeMessage;

    private sealed class ProbeHandler : IProjectionHandler<ProbeMessage>
    {
        public int Calls;

        public string ProjectionName => "probe";

        public ValueTask ProjectAsync(
            ProbeMessage message, ProjectionContext context, CancellationToken ct = default)
        {
            Calls++;
            return ValueTask.CompletedTask;
        }
    }
}
