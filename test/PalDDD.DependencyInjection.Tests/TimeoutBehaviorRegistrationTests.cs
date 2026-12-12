using Microsoft.Extensions.DependencyInjection;
using PalDDD.CQRS;

namespace PalDDD.DependencyInjection.Tests;

// ─────────────────────────────────────────────────────────────
// T1-14（2026-12-12 全量审计 P1）：超时行为的 Scoped 依赖启动期校验
// ─────────────────────────────────────────────────────────────
// 超时只放弃等待、不中断 handler：请求 scope 在超时返回后释放，后台 handler 若依赖
// Scoped 服务（DbContext/仓储）会访问已释放依赖。修前无任何启动期校验。
// 修后：注册 API 提供显式确认参数——调用方声明 handler 依赖 Scoped 服务时直接抛错
//（禁止组合），要超时预算的 Scoped handler 必须自行管理 scope 或改用调用点 WaitAsync。

/// <summary>超时行为注册的 Scoped 依赖校验（T1-14 锁定）。</summary>
public sealed class TimeoutBehaviorRegistrationTests
{
    /// <summary>显式声明 Scoped 依赖：注册期直接抛错（禁止组合）。</summary>
    [Test]
    public async Task ScopedHandlerDependencies_True_Throws()
    {
        var services = new ServiceCollection();

        await Assert.That(() => services.AddPalTimeoutBehavior(
                TimeSpan.FromSeconds(1), scopedHandlerDependencies: true))
            .Throws<InvalidOperationException>();
    }

    /// <summary>默认注册不受影响（既有调用方零破坏）。</summary>
    [Test]
    public async Task DefaultRegistration_RegistersBehavior()
    {
        var services = new ServiceCollection();
        services.AddPalTimeoutBehavior(TimeSpan.FromSeconds(1));

        await Assert.That(services.Any(sd => sd.ServiceType == typeof(IPipelineBehavior<,>))).IsTrue()
            .Because("默认路径必须保持既有行为注册（一参重载兼容）");
    }
}
