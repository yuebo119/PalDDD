using Microsoft.Extensions.DependencyInjection;
using PalDDD.Core.Logging;
using PalDDD.Shared;

namespace PalDDD.Hosting.AspNetCore.OutboxHealth;

/// <summary>可选 Outbox 健康检查的注册入口。</summary>
public static class OutboxHealthServiceCollectionExtensions
{
    /// <summary>
    /// 注册名为 <c>outbox</c> 的健康检查（tags: pal, persistence）。
    /// </summary>
    /// <remarks>
    /// 与 <c>PalDDD.Hosting.AspNetCore</c> 的 <c>AddPalHealthChecks()</c> 二选一：
    /// 后者同时注册 message_broker 与 outbox，并因此引用 Transactions；本入口只注册 outbox。
    /// </remarks>
    public static IServiceCollection AddPalOutboxHealthCheck(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        // T2-07（2026-12-13）：去重逻辑与 Hosting 的 EnsureUniqueHealthCheckNames 共享
        // src/PalDDD.Shared 单一出处（本包仍不引用 Hosting，只源码链接共享文件）——
        // 原实现两处同构 40 行，注释要求两处同步，漂移风险随改动累积。
        services.EnsurePalLoggerFacade();
        HealthCheckNameDeduplication.EnsureUnique(services, typeof(PalOutboxHealthDeduplicationMarker));
        services.AddHealthChecks()
            .AddCheck<PalOutboxHealthCheck>("outbox", tags: ["pal", "persistence"]);
        return services;
    }
}

/// <summary>R11 F3：本包健康检查去重 PostConfigure 的幂等标记。</summary>
#pragma warning disable S2094 // 标记类型：只作 PostConfigure 幂等键，永不实例化（DI 类型身份即用途）
internal sealed class PalOutboxHealthDeduplicationMarker;
#pragma warning restore S2094
