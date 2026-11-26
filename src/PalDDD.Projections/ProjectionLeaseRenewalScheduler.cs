// ─────────────────────────────────────────────────────────────
// ⏱ ProjectionLeaseRenewalScheduler — 进程级租约续期调度器
// ─────────────────────────────────────────────────────────────
// 2026-11-26 性能轮：取代 ProjectionProcessor 的「逐消息心跳」。
//
// 💡 修前形态（每事件一笔固定开销）：
//   ｜ ProcessAsync 每次都建 CancellationTokenSource + PeriodicTimer（+ Task.Run 状态机），
//   ｜ 并为「去重检查点」跑一次 LINQ（params 数组、OfType、DistinctBy、ToArray）。
//   ｜ 四个内置栈全部实现 IProjectionLeaseRenewalStore，所以该开销在在线稳态路径上处处生效。
//   ｜ 本机实测（.NET 11.0.0，同步 handler，N=20000）：50.8 µs/条、主线程 5.3 KB/条、
//   ｜ 进程 13.9 KB/条；剥掉心跳后 0.86 µs/条、305 B/条。
//
// 💡 修后形态：
//   ｜ 全进程一个低频扫描循环（首个注册时惰性启动），维护「在飞租约」表；
//   ｜ 逐消息只付一次注册/注销（锁内列表增删，百纳秒级），租约仍按
//   ｜ timeout/3 的节奏续期，慢 handler 的保障不变。
//
// ⚠️ 语义边界（与修前逐条一致）：
//   ｜ 1. 续期失败（Store 返回 false 或抛异常）→ 记一次 Warning 后停止对该条续期，
//   ｜    租约由 LeaseDuration 兜底过期；handler 结果始终为准（不因续期失败改写结果）。
//   ｜ 2. 续期调用以 CancellationToken.None 发起（修前同款：handler 级取消不得中断续期，
//   ｜    否则被抢占窗口重新打开）。
//   ｜ 3. 扫描间隔按最小 timeout/3 自适应，下限 20ms（修前逐条计时器下限 50ms；
//   ｜    多条目共存时取更小值以保证最短租约仍被覆盖）。
//
// ✅ AOT 安全：零反射、零动态代码。
// ─────────────────────────────────────────────────────────────

using PalDDD.Core.Logging;

namespace PalDDD.Projections;
/// <summary>
/// 进程级租约续期调度器（2026-11-26 性能轮）——单一扫描循环 + 在飞租约表。
/// </summary>
internal static class ProjectionLeaseRenewalScheduler
{
    /// <summary>空表时的休眠间隔——无在飞租约时不产生任何 Store 调用。</summary>
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(1);

    /// <summary>扫描间隔下限——防止极短租约把循环变成忙转。</summary>
    private static readonly TimeSpan MinScanDelay = TimeSpan.FromMilliseconds(20);

    private static readonly Lock Gate = new();
    private static readonly List<Entry> Entries = [];
    private static CancellationTokenSource? s_cts;
    private static Task? s_loop;

    /// <summary>
    /// 注册一批检查点的在飞租约；返回的句柄<see cref="IDisposable.Dispose"/>即停止续期。
    /// </summary>
    /// <param name="store">续期能力（调用方已确认实现 <see cref="IProjectionLeaseRenewalStore"/>）。</param>
    /// <param name="checkpoints">本条消息涉及的检查点（1 条单路径，最多 2 条批路径）。</param>
    /// <param name="timeout">租约时长（续期节奏 = timeout / 3，下限 50ms）。</param>
    /// <param name="projectionName">投影名（仅用于告警文案）。</param>
    /// <param name="warn">告警回调（处理器侧以门面 Warning 传入）；null 时静默。</param>
    /// <param name="clock">时间源（与处理器一致，测试可注入）。</param>
    public static IDisposable Register(
        IProjectionLeaseRenewalStore store,
        ProjectionCheckpoint[] checkpoints,
        TimeSpan timeout,
        string projectionName,
        Action<string>? warn,
        TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(checkpoints);
        ArgumentNullException.ThrowIfNull(projectionName);
        ArgumentNullException.ThrowIfNull(clock);

        var entry = new Entry
        {
            Store = store,
            Checkpoints = checkpoints,
            Timeout = timeout,
            ProjectionName = projectionName,
            Warn = warn,
            Clock = clock,
            // 续期节奏：timeout/3（修前同口径），下限 50ms——再短的租约由扫描下限兜住。
            RenewAfter = TimeSpan.FromTicks(Math.Max(timeout.Ticks / 3, TimeSpan.TicksPerMillisecond * 50)),
            LastRenewedAt = clock.GetUtcNow(),
        };

        lock (Gate)
        {
            Entries.Add(entry);
            EnsureLoopLocked();
        }

        return new Registration(entry);
    }

    private static void EnsureLoopLocked()
    {
        if (s_loop is not null)
            return;

        s_cts = new CancellationTokenSource();
        var token = s_cts.Token;
        s_loop = Task.Run(() => LoopAsync(token), CancellationToken.None);
    }

    private static async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Entry[] snapshot;
            TimeSpan delay;
            lock (Gate)
            {
                if (Entries.Count == 0)
                {
                    snapshot = [];
                    delay = IdleDelay;
                }
                else
                {
                    snapshot = [.. Entries];
                    delay = ComputeScanDelay(Entries);
                }
            }

            if (snapshot.Length > 0)
                await RenewDueAsync(snapshot, ct).ConfigureAwait(false);

            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>扫描间隔 = 在飞条目里最小续期节奏（下限 <see cref="MinScanDelay"/>）。</summary>
    private static TimeSpan ComputeScanDelay(List<Entry> entries)
    {
        var ticks = long.MaxValue;
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Stopped == 0 && entries[i].RenewAfter.Ticks < ticks)
                ticks = entries[i].RenewAfter.Ticks;
        }

        if (ticks == long.MaxValue)
            return IdleDelay;

        var candidate = TimeSpan.FromTicks(ticks);
        return candidate < MinScanDelay ? MinScanDelay : candidate;
    }

    private static async Task RenewDueAsync(Entry[] snapshot, CancellationToken ct)
    {
        for (var i = 0; i < snapshot.Length; i++)
        {
            var entry = snapshot[i];
            if (Volatile.Read(ref entry.Stopped) != 0)
                continue;

            if (ct.IsCancellationRequested)
                return;

            var now = entry.Clock.GetUtcNow();
            if (now - entry.LastRenewedAt < entry.RenewAfter)
                continue;

            try
            {
                var checkpoints = entry.Checkpoints;
                for (var c = 0; c < checkpoints.Length; c++)
                {
                    var renewed = await entry.Store.RenewLeaseAsync(
                        checkpoints[c], now, entry.Timeout, CancellationToken.None).ConfigureAwait(false);
                    if (!renewed)
                    {
                        Warn(entry,
                            $"Projection '{entry.ProjectionName}' lease renewal failed for position {checkpoints[c].Position}; "
                            + "another worker may take over and project concurrently.");
                        Volatile.Write(ref entry.Stopped, 1);
                        break;
                    }
                }

                entry.LastRenewedAt = now;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // R13 F13：续期故障不得覆盖 handler 结果——记一次后停止该条续期，
                // 租约由 LeaseDuration 兜底（与修前 StopLeaseHeartbeatAsync 的告警同义）。
                Warn(entry,
                    $"Projection '{entry.ProjectionName}' lease heartbeat failed; handler result is authoritative: {ex.Message}");
                Volatile.Write(ref entry.Stopped, 1);
            }
            catch (OperationCanceledException)
            {
                // 调度循环关停：不记录（进程退出路径）。
                return;
            }
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "后台续期循环的告警通道：日志器自身故障不得中断扫描（与框架内其他后台循环的异常隔离纪律一致），非吞错。")]
    private static void Warn(Entry entry, string message)
    {
        // 每条在飞租约最多告警一次（Stopped 已置位后不再进入本方法）。
        try
        {
            entry.Warn?.Invoke(message);
        }
        catch (Exception)
        {
            // 日志器故障不得中断扫描循环。
        }
    }

    private static void Unregister(Entry entry)
    {
        lock (Gate)
        {
            _ = Entries.Remove(entry);
        }
    }

    private sealed class Entry
    {
        public required IProjectionLeaseRenewalStore Store { get; init; }

        public required ProjectionCheckpoint[] Checkpoints { get; init; }

        public required TimeSpan Timeout { get; init; }

        public required TimeSpan RenewAfter { get; init; }

        public required string ProjectionName { get; init; }

        public required Action<string>? Warn { get; init; }

        public required TimeProvider Clock { get; init; }

        /// <summary>上次续期时刻——只由调度循环写。</summary>
        public DateTimeOffset LastRenewedAt { get; set; }

        /// <summary>0 = 活跃；非 0 = 续期失败已停止（Volatile 读写）。</summary>
        public int Stopped;
    }

    private sealed class Registration(Entry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            Unregister(entry);
        }
    }
}
