using PalDDD.Projections;

namespace PalDDD.Integration.Tests;

// ─────────────────────────────────────────────────────────────
// T0-07（2026-12-12 全量审计 P1）：投影租约续期调度器顶层保护
// ─────────────────────────────────────────────────────────────
// 修前：扫描循环体无顶层 try/catch——任一条目读取注入 TimeProvider 抛异常即从
// 专用后台线程逸出，整条续期线程终止，此后全部投影租约停续（等待过期被抢，
// 静默并发投影）；且同轮后续条目也被跳过。
// 修后：逐条隔离（故障条目置 Stopped 后跳过，健康条目照常续期）+ 循环顶层兜底。
// 本用例：注册一个「第二次读时钟即抛」的故障条目 + 一个健康条目，断言健康条目
// 持续获得续期——修前线程已死，健康条目零续期。

/// <summary>投影续期调度器的故障隔离语义（T0-07 锁定）。</summary>
public sealed class ProjectionLeaseRenewalSchedulerTests
{
    [Test]
    [NotInParallel("projection-lease-scheduler")]
    public async Task Loop_SurvivesFaultyClock_AndKeepsRenewingHealthyEntries()
    {
        var healthyStore = new RecordingRenewalStore();
        var warnings = new List<string>();

        // 故障条目：注册时读一次时钟（Register 内部），此后扫描读到即抛。
        var poisoned = ProjectionLeaseRenewalScheduler.Register(
            new RecordingRenewalStore(),
            [Checkpoint("poisoned")],
            TimeSpan.FromMilliseconds(150),
            "poisoned",
            warnings.Add,
            new ThrowAfterFirstUseTimeProvider());

        using var healthy = ProjectionLeaseRenewalScheduler.Register(
            healthyStore,
            [Checkpoint("healthy")],
            TimeSpan.FromMilliseconds(150),
            "healthy",
            warnings.Add,
            TimeProvider.System);

        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (healthyStore.RenewCalls == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(50);

            await Assert.That(healthyStore.RenewCalls).IsGreaterThanOrEqualTo(1)
                .Because("故障条目的时钟异常不得终止续期线程或阻断健康条目（修前线程死亡，健康条目零续期）");
        }
        finally
        {
            poisoned.Dispose();
        }
    }

    private static ProjectionCheckpoint Checkpoint(string projectionName)
        => new(projectionName, "test-source", "0", ProjectionCheckpointStatus.Processing, DateTimeOffset.UtcNow);

    /// <summary>第一次读返回当前时间（供 Register 初始化），此后抛异常。</summary>
    private sealed class ThrowAfterFirstUseTimeProvider : TimeProvider
    {
        private int _calls;

        public override DateTimeOffset GetUtcNow()
            => Interlocked.Increment(ref _calls) == 1
                ? DateTimeOffset.UtcNow
                : throw new InvalidOperationException("clock boom");
    }

    /// <summary>记录续期调用次数的租约存储。</summary>
    private sealed class RecordingRenewalStore : IProjectionLeaseRenewalStore
    {
        private int _renewCalls;

        public int RenewCalls => Volatile.Read(ref _renewCalls);

        public ValueTask<bool> RenewLeaseAsync(
            ProjectionCheckpoint checkpoint,
            DateTimeOffset now,
            TimeSpan processingTimeout,
            CancellationToken ct = default)
        {
            Interlocked.Increment(ref _renewCalls);
            return ValueTask.FromResult(true);
        }
    }
}
