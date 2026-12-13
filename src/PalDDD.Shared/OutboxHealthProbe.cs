// ──────────────────────────────────────────────────────────────
// OutboxHealthProbe — Outbox 存储健康探测（源码链接共享）
// ──────────────────────────────────────────────────────────────
// T2-07（2026-12-13）：Hosting 的 internal PalOutboxHealthCheck 与可选包
// OutboxHealth 的 public PalOutboxHealthCheck 逐行重复。探测逻辑抽到
// src/PalDDD.Shared，两个检查类各自链接后调用同一实现（检查类保留各自的
// 可见性与构造签名，公共 API 不受影响）。
// ──────────────────────────────────────────────────────────────

using Microsoft.Extensions.Diagnostics.HealthChecks;
using PalDDD.Transactions;
using System.Diagnostics.CodeAnalysis;

namespace PalDDD.Shared;

/// <summary>Outbox 存储健康探测：一次轻量查询验证数据库连接。</summary>
internal static class OutboxHealthProbe
{
    /// <summary>
    /// 对 <paramref name="store"/> 执行一次 <c>GetPendingMessagesAsync</c> 探测。
    /// <param name="store</param> 未注册时返回 Degraded；查询失败转 Unhealthy（保留异常对象）。
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "健康检查需将依赖探针失败转换为 unhealthy 结果，需捕获 Exception 基类。")]
    public static async Task<HealthCheckResult> CheckAsync(
        IPalOutboxStore? store, CancellationToken cancellationToken)
    {
        if (store is null)
            return HealthCheckResult.Degraded("发件箱存储未注册");

        try
        {
            // 尝试获取待处理消息来验证数据库连接
            await store.GetPendingMessagesAsync(
                1, IPalOutboxStore.DefaultMaxRetryCount, cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Healthy("发件箱存储可用（DB 查询成功）");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("发件箱存储不可用", ex);
        }
    }
}
