using Microsoft.Extensions.DependencyInjection;
using PalDDD.Core;
using PalDDD.Messaging;

namespace PalDDD.DependencyInjection.Tests;

// ─────────────────────────────────────────────────────────────
// 2026-12-15 评审回归锁：R22（显式注册保留事件类型，逆变实现可派发）
// ─────────────────────────────────────────────────────────────

/// <summary>2026-12-15 评审领域事件注册回归锁定（静态计数共享，串行执行）。</summary>
[TUnit.Core.NotInParallel]
public sealed class Review20261215DiRegressionTests
{
    /// <summary>R22：显式注册 Paid 的逆变实现（IEventHandler&lt;DomainEvent&gt;）必须被派发且只派发显式类型。</summary>
    [Test]
    public async Task R22_ExplicitHandlerWithContravariantBase_DispatchesExplicitEventTypeOnly()
    {
        AuditEventHandlers.Reset();
        await using var provider = new ServiceCollection()
            .AddPalEventHandler<PaidEvent, AuditEventHandlers>()
            .BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var resolved = scope.ServiceProvider.GetRequiredService<AuditEventHandlers>();

        await scope.ServiceProvider.GetRequiredService<IDomainEventDispatcher>()
            .DispatchAsync([new PaidEvent()]);

        await Assert.That(AuditEventHandlers.Count).IsEqualTo(1)
            .Because("显式注册 Paid 的逆变实现必须被派发（修前 EventType 暴露实现形参 DomainEvent，精确匹配 0 次）");
        await Assert.That(ReferenceEquals(AuditEventHandlers.LastInstance, resolved)).IsTrue()
            .Because("适配器在同 scope 内解析的 Thandler 与直接解析为同一 Scoped 实例");

        // 未显式订阅的派生类型不广播（精确匹配语义保持）
        await scope.ServiceProvider.GetRequiredService<IDomainEventDispatcher>()
            .DispatchAsync([new DerivedPaidEvent()]);
        await Assert.That(AuditEventHandlers.Count).IsEqualTo(1);
    }

    /// <summary>R22：同一实现显式注册两个目标 + 重复注册——两目标均派发、重复不重复调用。</summary>
    [Test]
    public async Task R22_SameHandlerTwoTargets_DuplicateRegistrationDeduped()
    {
        AuditEventHandlers.Reset();
        await using var provider = new ServiceCollection()
            .AddPalEventHandler<PaidEvent, AuditEventHandlers>()
            .AddPalEventHandler<RefundedEvent, AuditEventHandlers>()
            .AddPalEventHandler<PaidEvent, AuditEventHandlers>()
            .BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDomainEventDispatcher>();

        await dispatcher.DispatchAsync([new PaidEvent(), new RefundedEvent()]);

        await Assert.That(AuditEventHandlers.Count).IsEqualTo(2)
            .Because("Paid 与 Refunded 各派发一次；重复注册 Paid 不产生第二次调用");
    }

    public sealed class PaidEvent : DomainEvent;

    public sealed class DerivedPaidEvent : DomainEvent;

    public sealed class RefundedEvent : DomainEvent;

    public sealed class AuditEventHandlers : IEventHandler<DomainEvent>
    {
        public static int Count { get; set; }
        public static object? LastInstance { get; set; }

        public static void Reset()
        {
            Count = 0;
            LastInstance = null;
        }

        public ValueTask HandleAsync(DomainEvent @event, CancellationToken ct)
        {
            Count++;
            LastInstance = this;
            return ValueTask.CompletedTask;
        }
    }
}
