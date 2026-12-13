using PalDDD.Testing;

namespace PalDDD.Transactions.Tests;

// ─────────────────────────────────────────────────────────────
// T2-12（2026-12-12 优化方案）：Retention 三路清理的并发语义
// ─────────────────────────────────────────────────────────────
// 内置三栈（Dapper/PalORM/EF Core）的清理 store 各自持有单个连接或 DbContext，
// 并发访问同一实例会冲突。修后：store 显式声明 IRetentionStoreSupportsConcurrency
// 时三路并行（单轮墙钟 = 三者最大），未声明时保持串行。
// 锁定条款：声明并发的 store 必须三路同时进入；未声明的 store 同时进入数恒为 1。

/// <summary>Retention 并发语义（T2-12 锁定）。</summary>
public sealed class RetentionConcurrencyTests
{
    /// <summary>声明支持并发的 store：三路清理必须同时进入。</summary>
    [Test]
    public async Task ConcurrencyCapableStore_RunsThreeCleanupsInParallel(CancellationToken ct)
    {
        var store = new ConcurrentRetentionStore();
        var processor = new RetentionProcessor(
            store, new FixedOptionsMonitor<RetentionOptions>(new RetentionOptions()), TimeProvider.System);

        var run = processor.RunOnceAsync(ct).AsTask();
        var allEntered = await store.WaitAllEnteredAsync(TimeSpan.FromSeconds(10), ct);

        await Assert.That(allEntered).IsTrue()
            .Because("声明支持并发的 store 必须三路同时进入清理");
        store.Release();
        await run;
    }

    /// <summary>未声明的 store：三路清理必须串行（同时进入数为 1）。</summary>
    [Test]
    public async Task PlainStore_RunsSequentially(CancellationToken ct)
    {
        var store = new PlainRetentionStore();
        var processor = new RetentionProcessor(
            store, new FixedOptionsMonitor<RetentionOptions>(new RetentionOptions()), TimeProvider.System);

        await processor.RunOnceAsync(ct);

        await Assert.That(store.MaxConcurrent).IsEqualTo(1)
            .Because("未声明并发的 store 必须串行执行（单连接/单上下文，并行会冲突）");
    }

    /// <summary>记录进入数与并发度的清理 store 基类（不声明并发能力）。</summary>
    private abstract class TrackingRetentionStore : IRetentionStore
    {
        private int _concurrent;
        private int _maxConcurrent;

        public int MaxConcurrent => Volatile.Read(ref _maxConcurrent);

        public ValueTask<int> DeleteExpiredOutboxAsync(
            DateTimeOffset cutoff, int batchSize, bool includeDead, CancellationToken ct = default)
            => TrackAsync(ct);

        public ValueTask<int> DeleteExpiredInboxAsync(
            DateTimeOffset cutoff, int batchSize, CancellationToken ct = default)
            => TrackAsync(ct);

        public ValueTask<int> DeleteExpiredInboxAsync(
            DateTimeOffset cutoff, int batchSize, bool includeFailed, CancellationToken ct = default)
            => TrackAsync(ct);

        public ValueTask<int> DeleteExpiredIdempotencyAsync(
            DateTimeOffset now, int batchSize, CancellationToken ct = default)
            => TrackAsync(ct);

        protected abstract ValueTask<int> TrackAsync(CancellationToken ct);

        protected int Enter()
        {
            var current = Interlocked.Increment(ref _concurrent);
            UpdateMax(current);
            return current;
        }

        protected void Exit() => Interlocked.Decrement(ref _concurrent);

        private void UpdateMax(int current)
        {
            var observed = Volatile.Read(ref _maxConcurrent);
            while (current > observed)
            {
                var previous = Interlocked.CompareExchange(ref _maxConcurrent, current, observed);
                if (previous == observed)
                    return;
                observed = previous;
            }
        }
    }

    /// <summary>未声明并发能力：清理带真实异步等待，并发度可观测。</summary>
    private sealed class PlainRetentionStore : TrackingRetentionStore
    {
        protected override async ValueTask<int> TrackAsync(CancellationToken ct)
        {
            Enter();
            // 真实异步等待（Task.Yield 在测试同步上下文下会被内联，无法制造并发窗口）：
            // 若实现误并行，三个清理会在此交错，MaxConcurrent 大于 1。
            await Task.Delay(1, ct);
            Exit();
            return 0;
        }
    }

    /// <summary>声明并发能力：三路进入后阻塞在 gate 上，由测试放行。</summary>
    private sealed class ConcurrentRetentionStore : TrackingRetentionStore, IRetentionStoreSupportsConcurrency
    {
        private readonly TaskCompletionSource _allEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _entered;

        public async Task<bool> WaitAllEnteredAsync(TimeSpan timeout, CancellationToken ct)
        {
            try
            {
                await _allEntered.Task.WaitAsync(timeout, ct);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        public void Release() => _release.TrySetResult();

        protected override async ValueTask<int> TrackAsync(CancellationToken ct)
        {
            Enter();
            if (Interlocked.Increment(ref _entered) == 3)
                _allEntered.TrySetResult();
            await _release.Task.WaitAsync(ct).ConfigureAwait(false);
            Exit();
            return 0;
        }
    }
}
