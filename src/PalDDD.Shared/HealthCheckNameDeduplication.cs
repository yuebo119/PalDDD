// ──────────────────────────────────────────────────────────────
// HealthCheckNameDeduplication — 健康检查注册按名称去重（源码链接共享）
// ──────────────────────────────────────────────────────────────
// T2-07（2026-12-13）：去重逻辑原先在 Hosting 的 EnsureUniqueHealthCheckNames 与
// 可选包 OutboxHealth 的 PostConfigure 各存一份（同构 40 行，注释要求两处同步）。
// 抽到 src/PalDDD.Shared，两个包源码链接后单一出处，消除漂移。
// ──────────────────────────────────────────────────────────────

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using System.Diagnostics.CodeAnalysis;

namespace PalDDD.Shared;

/// <summary>健康检查注册按名称去重（保留最后一次注册）。</summary>
internal static class HealthCheckNameDeduplication
{
    /// <summary>
    /// 按名称去重 <see cref="HealthCheckServiceOptions.Registrations"/>：同名多注册时保留
    /// 最后注册者（后到覆盖先到，与 DI 惯例一致）。幂等由 <paramref name="markerType"/>
    /// 标记：同一标记只装配一次 PostConfigure。
    /// </summary>
    public static void EnsureUnique(
        IServiceCollection services,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type markerType)
    {
        if (services.Any(descriptor => descriptor.ServiceType == markerType))
            return;

        services.AddSingleton(markerType);
        services.AddOptions<HealthCheckServiceOptions>().PostConfigure(options =>
        {
            var snapshot = options.Registrations.ToList();
            var lastIndexByName = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < snapshot.Count; i++)
                lastIndexByName[snapshot[i].Name] = i;

            List<HealthCheckRegistration>? duplicates = null;
            for (var i = 0; i < snapshot.Count; i++)
            {
                if (lastIndexByName[snapshot[i].Name] != i)
                    (duplicates ??= []).Add(snapshot[i]);
            }

            if (duplicates is null)
                return;
            foreach (var duplicate in duplicates)
                options.Registrations.Remove(duplicate);
        });
    }
}
