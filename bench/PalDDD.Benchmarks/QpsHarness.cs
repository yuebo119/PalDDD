// ─────────────────────────────────────────────────────────────
// 绝对 QPS 并行吞吐量具（--qps harness，非 BDN：BDN 单线程 ns/op 不可直接
// 外推多线程聚合吞吐，专门量具做 1/4/8 线程 × 2 场景的实测 ops/sec）。
// 2026-12-12：外来对比基准（MediatR / DotNetCore.CAP）连同 bench 车道移除，
// 本文件只保留自研 QPS 量具与 Pal 侧分发契约。
// ─────────────────────────────────────────────────────────────
using System.Data.Common;
using System.Text.Json.Serialization;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.DependencyInjection;
using PalDDD.CQRS;
using PalDDD.Dapper;
using PalDDD.Serialization;
using PalDDD.Serialization.Json;
using PalDDD.Transactions;
using PalHandlerIface = PalDDD.CQRS.ICommandHandler<PalDDD.Benchmarks.CmpCommand, PalDDD.Benchmarks.CmpResult>;

namespace PalDDD.Benchmarks;

// 对比契约（命名空间层级：using 别名需要完整类型名，嵌套私有类不可达）
public sealed record CmpCommand(string Name, decimal Amount) : PalDDD.CQRS.ICommand<CmpResult>;
public sealed record CmpResult(Guid Id);

// QPS 量具的 Pal 侧处理器（原 MediatRComparisonBenchmarks 内嵌类，2026-12-12 提取）
public sealed class PalHandler : PalHandlerIface
{
    public ValueTask<CmpResult> HandleAsync(CmpCommand cmd, CancellationToken ct)
        => ValueTask.FromResult(new CmpResult(Guid.NewGuid()));
}

// ═══════════════════════════════════════════════════════════
// 绝对 QPS 量具（--qps harness）——1/4/8 线程 × 2 场景，每格 3 秒实测聚合 ops/sec。
// 非 BDN：多线程聚合吞吐不是单线程 ns/op 的线性外推（锁竞争/分配压力/GC 并发），
// 专门 harness 直接测量；口径与 --smoke 同级（趋势级，环境标签必带）。
// 场景：dispatch = 纯分发（零行为）；chain = 分发→序列化→Outbox 落入→SaveChanges
//（InMemory store 逐 op 重建——与 EndToEndChainBenchmarks 同口径，ThreadLocal 保线程安全）。
// ═══════════════════════════════════════════════════════════
internal static class QpsHarness
{
    internal static int Run()
    {
        const int durationSeconds = 3;
        int[] threadsSet = [1, 4, 8];

        Console.WriteLine($"QPS harness: {durationSeconds}s/格 · 场景=dispatch/chain · 线程={string.Join("/", threadsSet)}");
        Console.WriteLine("口径：趋势级（单轮实测；同日同机可比，跨环境须带标签复测）");

        // dispatch 场景（共享 Dispatcher——线程安全 Singleton）
        var plain = new ServiceCollection();
        plain.AddSingleton<PalHandler>();
        var dispatcher = new Dispatcher(plain.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
        dispatcher.Register<CmpCommand, CmpResult, PalHandler>();
        var command = new CmpCommand("qps", 1m);

        foreach (var threads in threadsSet)
            RunCell("dispatch", threads, durationSeconds, () => dispatcher.SendAsync(command).AsTask().GetAwaiter().GetResult());

        // chain 场景（ThreadLocal store——每线程独立，逐 op 重建与 EndToEnd 同口径）
        var chainServices = new ServiceCollection();
        chainServices.AddSingleton<ChainHandler>();
        var chainDispatcher = new Dispatcher(chainServices.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
        chainDispatcher.Register<CmpCommand, CmpResult, ChainHandler>();
        var chainHandler = chainServices.BuildServiceProvider().GetRequiredService<ChainHandler>();

        foreach (var threads in threadsSet)
        {
            RunCell("chain", threads, durationSeconds, () =>
            {
                chainHandler.Store.Value = new InMemoryOutboxStore();
                _ = chainDispatcher.SendAsync(command).AsTask().GetAwaiter().GetResult();
            });
        }

        Console.WriteLine("✅ QPS harness 完成");
        return 0;
    }

    private static void RunCell(string scenario, int threads, int seconds, Action op)
    {
        // 预热 200ms（JIT/内联稳定；不计入）
        var warmupEnd = DateTime.UtcNow.AddMilliseconds(200);
        while (DateTime.UtcNow < warmupEnd) op();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // 专项治理轮（2026-10-10）：单轮 3s 是趋势级口径，跨轮波动不可分离——改 3 轮取中位
        // 并报区间（min~max），单轮离群（后台负载窗口）不再主导读数；中位数与历史单轮值同量纲
        const int rounds = 3;
        var roundQps = new double[rounds];
        for (var r = 0; r < rounds; r++)
        {
            var counts = new long[threads];
            var threadsArr = new Thread[threads];
            for (var t = 0; t < threads; t++)
            {
                var idx = t;
                threadsArr[t] = new Thread(() =>
                {
                    long c = 0;
                    var end = DateTime.UtcNow.AddSeconds(seconds);
                    while (DateTime.UtcNow < end)
                    {
                        op();
                        c++;
                    }
                    counts[idx] = c;
                });
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var th in threadsArr) th.Start();
            foreach (var th in threadsArr) th.Join();
            sw.Stop();

            var total = 0L;
            foreach (var c in counts) total += c;
            roundQps[r] = total / sw.Elapsed.TotalSeconds;
        }

        Array.Sort(roundQps);
        var median = roundQps[rounds / 2];
        Console.WriteLine(
            $"{scenario,-8} threads={threads} : 中位 {median:N0} ops/s（{rounds} 轮，区间 {roundQps[0]:N0}~{roundQps[^1]:N0}；{1_000_000_000 / (median / threads):F0} ns/op/线程）");
    }

    private sealed class ChainHandler : PalHandlerIface
    {
        private readonly JsonMessageSerializer _serializer;
        private object? _last;

        public ChainHandler()
        {
            var builder = new MessageCatalogBuilder();
            builder.Add<QpsChainPlaced>(QpsJsonContext.Default.QpsChainPlaced, "bench.chain.v1");
            _serializer = new JsonMessageSerializer(builder.Build());
        }

        // ThreadLocal：--qps chain 场景多线程下每线程独立 store（逐 op 重建，EndToEnd 同口径）
        public ThreadLocal<InMemoryOutboxStore> Store { get; } = new(() => new InMemoryOutboxStore());

        public async ValueTask<CmpResult> HandleAsync(CmpCommand cmd, CancellationToken ct)
        {
            var orderId = Guid.NewGuid();
            var payload = _serializer.Serialize(new QpsChainPlaced(orderId, cmd.Name, cmd.Amount));
            var store = Store.Value!;
            await store.AddMessageAsync(new OutboxMessage
            {
                Type = "bench.chain.v1",
                Payload = payload.ToArray(),
                ContentType = "application/json"
            });
            await store.SaveChangesAsync(ct);
            _last = store;   // 观测点防 DCE
            return new CmpResult(orderId);
        }
    }
}

[JsonSerializable(typeof(QpsChainPlaced))]
internal sealed partial class QpsJsonContext : System.Text.Json.Serialization.JsonSerializerContext
{
}

// QpsHarness 内部无法声明满足 JsonSerializerContext 的包含链（SYSLIB1032），
// 命名空间层级记录作载体
internal sealed record QpsChainPlaced(Guid OrderId, string Name, decimal Amount);
