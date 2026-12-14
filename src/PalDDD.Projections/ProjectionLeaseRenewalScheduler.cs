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
//   ｜ 2. 续期调用以调度器令牌发起（T2-12 勘正）：handler 级取消不影响续期（两者是不同
//   ｜    令牌，被抢占窗口不因此打开）；注销后（Stopped）与调度器关停时（令牌取消）不再
//   ｜    继续写租约——检查点可能已被完成或回收，续期写是无效写。
//   ｜ 3. 扫描间隔按最小 timeout/3 自适应，下限 20ms（修前逐条计时器下限 50ms；
//   ｜    多条目共存时取更小值以保证最短租约仍被覆盖）。
//
// ✅ AOT 安全：零反射、零动态代码。
// ─────────────────────────────────────────────────────────────

using PalDDD.Core.Diagnostics;
using PalDDD.Core.Logging;

namespace PalDDD.Projections;
/// <summary>
/// 进程级租约续期调度器（2026-11-26 性能轮）——单一扫描循环 + 在飞租约表。
/// </summary>
internal static class ProjectionLeaseRenewalScheduler
{
#pragma warning disable S1450 // s_cts 是进程级调度循环的跨调用生命周期字段，无法降为局部变量
#pragma warning disable S2930 // 调度循环与进程同寿，无更早的释放点；停机由进程退出回收
    /// <summary>空表时的休眠间隔——无在飞租约时不产生任何 Store 调用。</summary>
    /// <remarks>Register 通过 <see cref="Wake"/> 即时唤醒睡眠中的循环，故空闲可低频；
    /// 2026-12-11 根因实证：无唤醒时，循环按其他大 timeout 条目算出长 delay（最长
    /// 续期节奏量级）入睡，新注册的短租约在睡眠期间得不到首次续期，1s 租约在
    /// 1.5s 检查点被抢（全量面板稳定复现，诊断显示只有 register 无 renew/scan）。</remarks>
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(1);

    /// <summary>扫描间隔下限——防止极短租约把循环变成忙转。</summary>
    private static readonly TimeSpan MinScanDelay = TimeSpan.FromMilliseconds(20);

    private static readonly Lock Gate = new();
    private static readonly List<Entry> Entries = [];

    /// <summary>新注册唤醒信号——睡眠中的扫描循环收到后立即重算扫描间隔。</summary>
    private static readonly ManualResetEventSlim Wake = new(initialState: false);
    private static CancellationTokenSource? s_cts; // NOSONAR: S1450 进程级调度循环生命周期字段，非每次调用局部
    private static Thread? s_thread;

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

        // 唤醒睡眠中的循环，使其按新条目的续期节奏重算扫描间隔（锁外调用）。
        Wake.Set();

        return new Registration(entry);
    }

    private static void EnsureLoopLocked()
    {
        if (s_thread is not null)
            return;

        s_cts = new CancellationTokenSource(); // NOSONAR: S2930 静态循环与进程同寿，停机由进程退出回收
        var token = s_cts.Token;
        // 2026-12-11 修复：改专用后台线程（原 Task.Run + Task.Delay）。全量面板实证
        // 线程池饥饿（16 项目并行 + 测试基建的同步阻塞连接）时 Task.Delay 续体被推迟
        // 数秒，扫描循环停摆、无一次续期（诊断实证：只有 register、无 renew）。
        // InMemory 续期同步完成，在专用线程上即可闭环；线程名便于诊断转储识别。
        s_thread = new Thread(() => Loop(token))
        {
            IsBackground = true,
            Name = "PalDDD-ProjectionLeaseRenewal",
        };
        s_thread.Start();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "续期扫描线程的顶层保护：任何单轮异常都不得终止整条续期线程（投影租约停续即并发投影），记 Trace 后退避继续，非吞错。")]
    private static void Loop(CancellationToken ct)
    {
        // T0-07（2026-12-12 审计）：扫描循环全段顶层保护——修前任一异常（如注入的
        // TimeProvider 抛错）从专用线程逸出即终止整条续期线程，此后全部投影的租约
        // 都不再续期（等待租约过期被抢，静默并发投影）。单轮故障只跳过本轮，
        // 按空闲间隔退避后继续（避免持续故障造成热循环）。
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // 先清信号再扫描：Register 在扫描后、Wait 前 Set 时，Wait 会立即返回。
                Wake.Reset();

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
                    RenewDueAsync(snapshot, ct);

                // 专用线程上阻塞等待：不占线程池；新注册唤醒或取消时立即返回。
                Wake.Wait((int)Math.Ceiling(delay.TotalMilliseconds), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning(
                    $"Projection lease renewal loop error (continuing): {ex.Message}");
                try
                {
                    Wake.Wait((int)IdleDelay.TotalMilliseconds, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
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

    // 2026-12-11 修复：续期解耦。原实现逐条串行 await，并行化后仍用 WhenAll 等全部
    // 条目完成——同一进程内任一慢 store（DB 往返、SQLite 锁等待）都会把扫描循环卡住，
    // 本进程其他投影的短租约在等它的窗口里过期被抢（全量面板实证：心跳用例单跑绿、
    // 并行间歇红）。现在循环只做「检查 + 启动」：到期且无在飞续期的条目 fire-and-forget
    // 启动，循环按自身节奏继续。Renewing 标志防同一周期重复启动；RenewEntryAsync 内
    // 全量 try/catch，无未观察异常。告警与停止语义不变。
    private static void RenewDueAsync(Entry[] snapshot, CancellationToken ct)
    {
        for (var i = 0; i < snapshot.Length; i++)
        {
            var entry = snapshot[i];
            if (Volatile.Read(ref entry.Stopped) != 0)
                continue;

            if (ct.IsCancellationRequested)
                return;

            // T0-07：单条条目的时钟/状态读取异常不得中断同轮其他条目——逐条隔离，
            // 故障条目记 Trace 后置 Stopped（下轮起跳过），健康条目继续续期。
            try
            {
                var now = entry.Clock.GetUtcNow();
                if (now - entry.LastRenewedAt < entry.RenewAfter)
                    continue;

                // 已有在飞续期（慢 store 未返回）→ 本轮跳过，不重复启动、也不等待。
                if (Interlocked.CompareExchange(ref entry.Renewing, 1, 0) != 0)
                    continue;

                // 乐观占位：本轮立即推进 LastRenewedAt，成功后 RenewEntryAsync 会再精确覆盖。
                entry.LastRenewedAt = now;
                _ = RenewEntryAsync(entry, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                System.Diagnostics.Trace.TraceWarning(
                    $"Projection lease renewal scan failed for '{entry.ProjectionName}': {ex.Message}");
                Volatile.Write(ref entry.Stopped, 1);
            }
        }
    }

    private static async Task RenewEntryAsync(Entry entry, CancellationToken ct)
    {
        var now = entry.Clock.GetUtcNow();
        try
        {
            var checkpoints = entry.Checkpoints;
            for (var c = 0; c < checkpoints.Length; c++)
            {
                // T2-12（心跳取消）：注销（StopLeaseHeartbeat）后不再继续写租约——
                // 检查点可能已被 MarkCompleted 或被回收，续期写属于无效写且会延长
                // 一个不该续的租约。调度器关停时 ct 取消，同样在此退出。
                if (Volatile.Read(ref entry.Stopped) != 0)
                    return;

                var renewed = await entry.Store.RenewLeaseAsync(
                    checkpoints[c], now, entry.Timeout, ct).ConfigureAwait(false);
                if (!renewed)
                {
                    PalMetrics.ProjectionLeaseRenewalFailed.Add(1);
                    PalMetrics.ProjectionLeaseStolen.Add(1);
                    Warn(entry,
                        $"Projection '{entry.ProjectionName}' lease renewal failed for position {checkpoints[c].Position}; "
                        + "another worker may take over and project concurrently.");
                    Volatile.Write(ref entry.Stopped, 1);
                    return;
                }
            }

            entry.LastRenewedAt = now;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // R13 F13：续期故障不得覆盖 handler 结果——记一次后停止该条续期，
            // 租约由 LeaseDuration 兜底（与修前 StopLeaseHeartbeatAsync 的告警同义）。
            PalMetrics.ProjectionLeaseRenewalFailed.Add(1);
            Warn(entry,
                $"Projection '{entry.ProjectionName}' lease heartbeat failed; handler result is authoritative: {ex.Message}");
            Volatile.Write(ref entry.Stopped, 1);
        }
        catch (OperationCanceledException)
        {
            // 调度循环关停：不记录（进程退出路径）。
        }
        finally
        {
            // 无论成功/失败/关停都释放在飞标志，下一周期可再次启动（失败条目已置 Stopped）。
            Volatile.Write(ref entry.Renewing, 0);
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "后台续期循环的告警通道：日志器自身故障不得中断扫描（与框架内其他后台循环的异常隔离纪律一致），非吞错。")]
    private static void Warn(Entry entry, string message)
    {
        // 每条在飞租约最多告警一次（Stopped 已置位后不再进入本方法）。
#pragma warning disable RCS1075 // 日志器故障不得中断后台扫描循环（SuppressMessage CA1031 已声明同一意图）
        try
        {
            entry.Warn?.Invoke(message);
        }
        catch (Exception)
        {
            // 日志器故障不得中断扫描循环。
        }
#pragma warning restore RCS1075
    }

#pragma warning disable S3398 // 静态调度器级操作，不属于 Registration 实例生命周期
    private static void Unregister(Entry entry)
    {
        // T2-12（心跳取消）：注销同时置 Stopped——扫描层本就跳过已注销条目，但正在飞的
        // RenewEntryAsync 遍历多个检查点时尚需该标志在每个检查点前退出，否则会对已完成
        // 或已被回收的检查点继续写租约。
        Volatile.Write(ref entry.Stopped, 1);
        lock (Gate)
        {
            _ = Entries.Remove(entry);
        }
#pragma warning restore S3398
    }

    private sealed class Entry
    {
        public required IProjectionLeaseRenewalStore Store { get; init; }

        public required ProjectionCheckpoint[] Checkpoints { get; init; }

        public required TimeSpan Timeout { get; init; }

        public required TimeSpan RenewAfter { get; init; }

        public required string ProjectionName { get; init; }

#pragma warning disable S3218 // Entry 的告警回调属性与外部 Warn 方法语义不同
        public required Action<string>? Warn { get; init; }
#pragma warning restore S3218

        public required TimeProvider Clock { get; init; }

        /// <summary>上次续期时刻——只由调度循环写。</summary>
        public DateTimeOffset LastRenewedAt { get; set; }

        /// <summary>0 = 活跃；非 0 = 续期失败已停止（Volatile 读写）。</summary>
        public int Stopped;

        /// <summary>续期在飞标志（Interlocked）：0 = 空闲；1 = 已有续期启动且未返回，
        /// 防止慢 store 期间同一周期重复启动。</summary>
        public int Renewing;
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
#pragma warning restore S2930
#pragma warning restore S1450
}
