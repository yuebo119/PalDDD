using Microsoft.Extensions.Diagnostics.HealthChecks;
using PalDDD.Shared;
using PalDDD.Transactions;

namespace PalDDD.Hosting.AspNetCore.OutboxHealth;

/// <summary>Outbox 存储健康检查（可选包）：对 <see cref="IPalOutboxStore"/> 做一次轻量查询。</summary>
/// <remarks>
/// 与 <c>PalDDD.Hosting.AspNetCore</c> 内置的同名检查行为一致；本包让不使用其他 Hosting
/// 能力的应用可以只引用健康检查所需的 Transactions 依赖。
/// 新老入口二选一，同时注册会产生两个名为 <c>outbox</c> 的检查（去重保留最后一次注册）。
/// T2-07（2026-12-13）：探测逻辑与内置检查共享 <c>src/PalDDD.Shared/OutboxHealthProbe.cs</c>。
/// </remarks>
public sealed class PalOutboxHealthCheck(IPalOutboxStore? store = null) : IHealthCheck
{
    private readonly IPalOutboxStore? _store = store;

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
        => OutboxHealthProbe.CheckAsync(_store, cancellationToken);
}
