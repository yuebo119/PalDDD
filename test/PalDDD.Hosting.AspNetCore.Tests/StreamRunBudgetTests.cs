using Microsoft.Extensions.DependencyInjection;
using PalDDD.CQRS;
using System.Runtime.CompilerServices;

namespace PalDDD.Hosting.AspNetCore.Tests;

// ─────────────────────────────────────────────────────────────
// T0-11（2026-12-12 全量审计 P1）：Stream 预算超时的名额释放
// ─────────────────────────────────────────────────────────────
// 修前：预算边界只做 _cts.CancelAfter，终态依赖 pump 观测取消后调 FinishAsync。
// handler 不响应取消（挂起）时 pump 永不返回 → 终态回调永不触发 → 注册表运行
// 名额永不归还（MaxConcurrentRuns 耗尽后所有新 run 被拒绝，直至进程重启）。
// 修后：取消回调直接强制终态（FinishAsync 幂等），迟到产出由 Append 终态守卫丢弃。

/// <summary>流 run 预算超时的强制终态语义（T0-11 锁定）。</summary>
public sealed class StreamRunBudgetTests
{
    /// <summary>挂起 handler 不响应取消时，预算耗尽必须强制终态并归还运行名额。</summary>
    [Test]
    public async Task HungHandler_BudgetExhaustion_ForcesTerminalAndReleasesSlot()
    {
        var options = new DetachedStreamOptions
        {
            MaxBufferedItems = 4,
            MaxItems = 100_000,
            MaxConcurrentRuns = 1,
            DetachGrace = TimeSpan.FromSeconds(30),
            MaxRunDuration = TimeSpan.FromMilliseconds(300),
        };
        var handler = new NeverCancelHandler();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IStreamQueryHandler<RegQuery, RegChunk>>(handler);
        using var provider = services.BuildServiceProvider();
        using var registry = new StreamRunRegistry(
            options, provider.GetRequiredService<IServiceScopeFactory>());

        try
        {
            var runId = registry.RegisterDeferred<RegQuery, RegChunk>(
                new RegQuery("p"), null, null, owner: null, out var run);
            await Assert.That(runId).IsNotEmpty();
            run!.StartFromServices(new RegQuery("p"), null, null);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (run.State == StreamRunState.Running && DateTime.UtcNow < deadline)
                await Task.Delay(25);

            await Assert.That(run.State).IsEqualTo(StreamRunState.Cancelled)
                .Because("挂起 handler 不响应取消时，预算到期必须强制终态（修前 pump 卡死、状态恒 Running）");

            // 名额已归还：MaxConcurrentRuns=1 下第二个 run 必须能注册。
            var second = registry.RegisterDeferred<RegQuery, RegChunk>(
                new RegQuery("p"), null, null, owner: null, out _);
            await Assert.That(second).IsNotEmpty()
                .Because("强制终态必须归还运行名额（修前名额被孤儿 run 永久占用）");
        }
        finally
        {
            handler.Release();
        }
    }

    /// <summary>不响应取消的惰性 handler：首项后阻塞在无 token 的 TCS 上。</summary>
    private sealed class NeverCancelHandler : IStreamQueryHandler<RegQuery, RegChunk>
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        public async IAsyncEnumerable<RegChunk> HandleAsync(
            RegQuery query,
            [EnumeratorCancellation] CancellationToken ct)
        {
            yield return new RegChunk(0);
            await _release.Task;
        }
    }
}
