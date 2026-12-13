using PalDDD.Projections;
using PalDDD.Testing;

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

    /// <summary>
    /// T2-12（心跳取消）：注销后一次续期遍历中不得继续写后续检查点。
    /// 批路径注册组首 + 组末两个检查点；首个续期在飞时注销，放行后组末不得被续期
    /// （检查点可能已 Completed 或被回收，续期写是无效写）。修前无注销检查，两个都续。
    /// </summary>
    [Test]
    [NotInParallel("projection-lease-scheduler")]
    public async Task Dispose_DuringRenewal_StopsRemainingCheckpoints()
    {
        var store = new BlockingFirstRenewalStore();
        var registration = ProjectionLeaseRenewalScheduler.Register(
            store,
            [Checkpoint("anchor"), Checkpoint("end")],
            TimeSpan.FromMilliseconds(60),
            "dispose-mid-renewal",
            null,
            TimeProvider.System);

        try
        {
            await store.FirstRenewStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            registration.Dispose();
            store.Release();
            await Task.Delay(300);

            await Assert.That(store.RenewedPositions.Count).IsEqualTo(1)
                .Because("注销后同一次续期遍历不得继续写后续检查点（修前两个检查点都被续期）");
        }
        finally
        {
            registration.Dispose();
            store.Release();
        }
    }

    /// <summary>首次续期阻塞、记录被续期检查点的存储。</summary>
    private sealed class BlockingFirstRenewalStore : IProjectionLeaseRenewalStore
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> _renewedPositions = [];
        private int _calls;

        public TaskCompletionSource FirstRenewStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<string> RenewedPositions
        {
            get { lock (_renewedPositions) return [.. _renewedPositions]; }
        }

        public void Release() => _release.TrySetResult();

        public async ValueTask<bool> RenewLeaseAsync(
            ProjectionCheckpoint checkpoint,
            DateTimeOffset now,
            TimeSpan processingTimeout,
            CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                FirstRenewStarted.TrySetResult();
                await _release.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            lock (_renewedPositions)
                _renewedPositions.Add(checkpoint.Position);
            return true;
        }
    }

    private static ProjectionCheckpoint Checkpoint(string projectionName)
        => new(projectionName, "test-source", "0", ProjectionCheckpointStatus.Processing, DateTimeOffset.UtcNow);

    [Test]
    [NotInParallel("projection-lease-scheduler")]
    public async Task RenewalFailure_IncrementsLeaseRenewalAndStolenCounters()
    {
        using var renewalListener = new RecordingMeterListener("paldd.projection.lease_renewal_failed");
        using var stolenListener = new RecordingMeterListener("paldd.projection.lease_stolen");
        var store = new FalseRenewalStore();
        var registration = ProjectionLeaseRenewalScheduler.Register(
            store,
            [Checkpoint("stolen")],
            TimeSpan.FromMilliseconds(60),
            "stolen-projection",
            null,
            TimeProvider.System);

        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (store.RenewCalls == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(25);

            await Task.Delay(125);
            await Assert.That(store.RenewCalls).IsGreaterThanOrEqualTo(1)
                .Because("租约续期返回 false 时调度器必须实际调用 Store 续期");
            await Assert.That(renewalListener.Measurements.Sum()).IsEqualTo(1)
                .Because("续期失败必须计入 lease_renewal_failed 且只记一次（Stopped 后不再续期）");
            await Assert.That(stolenListener.Measurements.Sum()).IsEqualTo(1)
                .Because("续期返回 false 表示租约已被接管，必须计入 lease_stolen");
        }
        finally
        {
            registration.Dispose();
        }
    }

    [Test]
    [NotInParallel("projection-lease-scheduler")]
    public async Task RenewalException_IncrementsOnlyRenewalFailedCounter()
    {
        using var renewalListener = new RecordingMeterListener("paldd.projection.lease_renewal_failed");
        using var stolenListener = new RecordingMeterListener("paldd.projection.lease_stolen");
        var store = new ThrowingRenewalStore();
        var registration = ProjectionLeaseRenewalScheduler.Register(
            store,
            [Checkpoint("throwing")],
            TimeSpan.FromMilliseconds(60),
            "throwing-projection",
            null,
            TimeProvider.System);

        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (store.RenewCalls == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(25);

            await Task.Delay(125);
            await Assert.That(store.RenewCalls).IsGreaterThanOrEqualTo(1)
                .Because("续期抛异常时调度器必须实际调用 Store 续期");
            await Assert.That(renewalListener.Measurements.Sum()).IsEqualTo(1)
                .Because("续期抛异常必须计入 lease_renewal_failed 且只记一次");
            await Assert.That(stolenListener.Measurements.Sum()).IsEqualTo(0)
                .Because("续期抛异常不是已被接管，不得计入 lease_stolen");
        }
        finally
        {
            registration.Dispose();
        }
    }

    /// <summary>续期返回 false 的 Store（模拟租约已被他人接管）。</summary>
    private sealed class FalseRenewalStore : IProjectionLeaseRenewalStore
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
            return ValueTask.FromResult(false);
        }
    }

    /// <summary>续期直接抛异常的 Store。</summary>
    private sealed class ThrowingRenewalStore : IProjectionLeaseRenewalStore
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
            throw new InvalidOperationException("renewal store unavailable");
        }
    }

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
