using Microsoft.Extensions.DependencyInjection;
using PalDDD.CQRS;

namespace PalDDD.Hosting.AspNetCore.Tests;

// ─────────────────────────────────────────────────────────────
// T1-19（2026-12-12 全量审计 P1）：Stream 所有者隔离与每 owner 配额
// ─────────────────────────────────────────────────────────────
// 修前只有全局 MaxConcurrentRuns——单个主体可占满全部容量；且 owner 配额不存在。
// 修后：DetachedStreamOptions.MaxConcurrentRunsPerOwner（默认 null 不限制）——同 owner
// 运行中 run 达到配额即抛 StreamRunOwnerQuotaExceededException（端点 503，文案区分维度）；
// 仅对有 owner 的 run 生效（null owner 不受限，与所有权校验「null 只匹配 null」一致）。

/// <summary>Stream 每 owner 配额语义（T1-19 锁定）。</summary>
public sealed class StreamRunOwnerQuotaTests
{
    [Test]
    public async Task PerOwnerQuota_EnforcedAndIsolated()
    {
        var options = new DetachedStreamOptions
        {
            MaxBufferedItems = 4,
            MaxItems = 100,
            MaxConcurrentRuns = 10,
            MaxConcurrentRunsPerOwner = 1,
            DetachGrace = TimeSpan.FromSeconds(30),
            MaxRunDuration = TimeSpan.FromMinutes(1),
        };
        var services = new ServiceCollection();
        services.AddLogging();
        using var provider = services.BuildServiceProvider();
        using var registry = new StreamRunRegistry(
            options, provider.GetRequiredService<IServiceScopeFactory>());

        var first = registry.RegisterDeferred<RegQuery, RegChunk>(
            new RegQuery("p"), null, null, "owner-a", out _);
        await Assert.That(first).IsNotEmpty();

        await Assert.That(() => registry.RegisterDeferred<RegQuery, RegChunk>(
                new RegQuery("p"), null, null, "owner-a", out _))
            .Throws<StreamRunOwnerQuotaExceededException>();

        // owner 隔离：A 满不影响 B；null owner 不受配额限制。
        var other = registry.RegisterDeferred<RegQuery, RegChunk>(
            new RegQuery("p"), null, null, "owner-b", out _);
        await Assert.That(other).IsNotEmpty();
        var anonymous = registry.RegisterDeferred<RegQuery, RegChunk>(
            new RegQuery("p"), null, null, null, out _);
        await Assert.That(anonymous).IsNotEmpty();
    }
}
