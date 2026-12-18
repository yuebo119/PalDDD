// ─────────────────────────────────────────────────────────────
// Outbox 并发车道 — N worker 租约争用（2026-10-08 特性面缺口清单第 ① 项）
// 「多实例并发发布零丢失零重复」此前只有正确性测试，无性能数据。本车道把该主张
// 升级为可测量口径：每 invoke = 一个完整 wave（清场 + 种子 800 条 + N 个 worker
// 并发抢租至清空 + 零重复不变量守卫）。两层对照：
//   InMemory 层——store 内部 lock 争用（LeasePendingMessagesAsync 全程持锁，测框架簿记开销）
//   Dapper SQLite 层——真库租约 UPDATE 争用（单写者串行 + busy 等待，单机最坏形态；
//     PG/MySQL 网络真库车道仍缺，见 performance.md 未完成项）
// 口径注：wave 含种子与 Task.Run 调度成本（跨 N 恒定，N 间比值即争用信号），
// SeedOnly_800 提供趋势级减法锚。入口 --concurrency（MediumRun InProcess 同 --framework）。
// ─────────────────────────────────────────────────────────────
using BenchmarkDotNet.Attributes;
using PalDDD.Transactions;

namespace PalDDD.Benchmarks;

[MemoryDiagnoser]
// ⚠️ 无 job attribute：--concurrency 入口传显式 MediumRun InProcess ManualConfig，
// 类级 job attribute 会与之 union 叠加出双 job——CsProj 工具链 job 在 net11-rc moniker
// 上触发 DotNetSdkValidator 崩溃（--persist/--compression 修复先例同款，见 Program.cs 注释）
public class OutboxConcurrencyInMemoryBenchmarks
{
    protected const int TotalMessages = 800;
    protected const int BatchSize = 100;

    [Benchmark(Baseline = true)]
    public async Task<int> Drain_Sequential() => await DrainWaveAsync(1);

    [Benchmark]
    public async Task<int> Drain_2Workers() => await DrainWaveAsync(2);

    [Benchmark]
    public async Task<int> Drain_4Workers() => await DrainWaveAsync(4);

    [Benchmark]
    public async Task<int> Drain_8Workers() => await DrainWaveAsync(8);

    /// <summary>减法锚：种子与清场成本（无租约）。Drain_N − SeedOnly ≈ 租约耗时的趋势估计。</summary>
    [Benchmark]
    public async Task<int> SeedOnly_800()
    {
        var (store, inserted) = await SeedAsync();
        return inserted;
    }

    private static List<OutboxMessage> BuildSeed()
    {
        var messages = new List<OutboxMessage>(TotalMessages);
        for (var i = 0; i < TotalMessages; i++)
            messages.Add(new OutboxMessage
            {
                Type = "OrderCreated",
                Payload = "{}"u8.ToArray(),
                ContentType = "application/json"
            });
        return messages;
    }

    protected static async Task<(InMemoryOutboxStore Store, int Inserted)> SeedAsync()
    {
        var store = new InMemoryOutboxStore();
        var inserted = await store.AddMessagesAsync(BuildSeed());
        return (store, inserted);
    }

    protected static async Task<int> DrainWaveAsync(InMemoryOutboxStore store, int workers)
    {
        var tasks = new Task<int>[workers];
        for (var w = 0; w < workers; w++)
        {
            var owner = $"worker-{w}";
            tasks[w] = Task.Run(async () =>
            {
                var count = 0;
                while (true)
                {
                    var batch = await store.LeasePendingMessagesAsync(
                        BatchSize, owner, TimeSpan.FromSeconds(30), 10, default);
                    if (batch.Count == 0) break;
                    count += batch.Count;
                }
                return count;
            });
        }

        var results = await Task.WhenAll(tasks);
        var leased = 0;
        foreach (var c in results) leased += c;

        // 零重复不变量（多实例主张的直接守卫）：并发租约重叠时总和 > 种子数，
        // 漏租则 < 种子数——两种破坏形态均抛出，防基准在失真形态下静默出数
        if (leased != TotalMessages)
            throw new InvalidOperationException(
                $"并发租约不变量破坏：{workers} worker 租走 {leased} ≠ 种子 {TotalMessages}");
        return leased;
    }

    private static async Task<int> DrainWaveAsync(int workers)
    {
        var (store, _) = await SeedAsync();
        return await DrainWaveAsync(store, workers);
    }
}
