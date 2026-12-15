using Microsoft.Extensions.DependencyInjection;
using PalDDD.Core;
using PalDDD.Messaging;

namespace PalDDD.DependencyInjection.Tests;

// ─────────────────────────────────────────────────────────────
// 2026-12-15 评审 D4：领域事件派发启动期闭合工厂
// ─────────────────────────────────────────────────────────────

/// <summary>D4 闭合工厂：只解析命中处理器，保留手工非泛型注册兼容路径。</summary>
[TUnit.Core.NotInParallel]
public sealed class DomainEventDispatcherFactoryTests
{
    [Test]
    public async Task ClosedFactory_OnlyConstructsMatchedHandler_AndKeepsScopedIdentity()
    {
        MatchedHandler.Reset();
        UnrelatedHandler.Reset();

        await using var provider = new ServiceCollection()
            .AddPalEventHandler<MatchedEvent, MatchedHandler>()
            .AddPalEventHandler<UnrelatedEvent, UnrelatedHandler>()
            .BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDomainEventDispatcher>();

        await dispatcher.DispatchAsync([new MatchedEvent()]);

        await Assert.That(MatchedHandler.Constructed).IsEqualTo(1);
        await Assert.That(MatchedHandler.HandleCount).IsEqualTo(1);
        await Assert.That(UnrelatedHandler.Constructed).IsEqualTo(0)
            .Because("闭合工厂按显式事件类型索引，未命中的无关处理器不得在当前作用域构造");
        await Assert.That(UnrelatedHandler.HandleCount).IsEqualTo(0);

        var resolved = scope.ServiceProvider.GetRequiredService<MatchedHandler>();
        await Assert.That(ReferenceEquals(resolved, MatchedHandler.LastInstance)).IsTrue()
            .Because("工厂解析的处理器与当前作用域直接解析为同一 Scoped 实例");

        await dispatcher.DispatchAsync([new UnrelatedEvent()]);
        await Assert.That(UnrelatedHandler.Constructed).IsEqualTo(1);
        await Assert.That(UnrelatedHandler.HandleCount).IsEqualTo(1);
        await Assert.That(MatchedHandler.Constructed).IsEqualTo(1);
        await Assert.That(MatchedHandler.HandleCount).IsEqualTo(1);
    }

    [Test]
    public async Task ManualNonGenericRegistration_RemainsDispatched_WithExplicitHandler()
    {
        MatchedHandler.Reset();
        var manual = new ManualHandler();

        var services = new ServiceCollection();
        services.AddPalEventHandler<MatchedEvent, MatchedHandler>();
        services.AddSingleton<IEventHandler>(manual);

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDomainEventDispatcher>();

        await dispatcher.DispatchAsync([new MatchedEvent()]);

        await Assert.That(manual.HandleCount).IsEqualTo(1)
            .Because("手工非泛型 IEventHandler 注册走兼容路径，仍须被派发");
        await Assert.That(MatchedHandler.HandleCount).IsEqualTo(1)
            .Because("显式注册处理器与手工注册处理器共存时均不得丢失");
    }

    [Test]
    public async Task ClosedFactory_WithUnrelatedRegistrations_OnlyMatchedConstructed()
    {
        MatchedHandler.Reset();

        var services = new ServiceCollection();
        services.AddPalEventHandler<MatchedEvent, MatchedHandler>();
        RegisterUnrelated<(int, int)>(services);
        RegisterUnrelated<(int, long)>(services);
        RegisterUnrelated<(long, int)>(services);
        RegisterUnrelated<(long, long)>(services);
        RegisterUnrelated<(int, int, int)>(services);
        RegisterUnrelated<(int, int, long)>(services);
        RegisterUnrelated<(int, long, int)>(services);
        RegisterUnrelated<(int, long, long)>(services);
        RegisterUnrelated<(long, int, int)>(services);
        RegisterUnrelated<(long, int, long)>(services);
        RegisterUnrelated<(long, long, int)>(services);
        RegisterUnrelated<(long, long, long)>(services);
        RegisterUnrelated<(short, int)>(services);
        RegisterUnrelated<(short, long)>(services);
        RegisterUnrelated<(byte, int)>(services);
        RegisterUnrelated<(byte, long)>(services);
        RegisterUnrelated<(uint, int)>(services);
        RegisterUnrelated<(uint, long)>(services);
        RegisterUnrelated<(ulong, int)>(services);
        RegisterUnrelated<(ulong, long)>(services);
        RegisterUnrelated<(float, int)>(services);
        RegisterUnrelated<(float, long)>(services);
        RegisterUnrelated<(double, int)>(services);
        RegisterUnrelated<(double, long)>(services);
        RegisterUnrelated<(decimal, int)>(services);
        RegisterUnrelated<(decimal, long)>(services);
        RegisterUnrelated<(char, int)>(services);
        RegisterUnrelated<(char, long)>(services);
        RegisterUnrelated<(bool, int)>(services);
        RegisterUnrelated<(bool, long)>(services);
        RegisterUnrelated<(nint, int)>(services);
        RegisterUnrelated<(nuint, long)>(services);

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDomainEventDispatcher>();

        await dispatcher.DispatchAsync([new MatchedEvent()]);

        await Assert.That(MatchedHandler.Constructed).IsEqualTo(1);
        await Assert.That(MatchedHandler.HandleCount).IsEqualTo(1);
        await Assert.That(UnrelatedProbe.Constructed).IsEqualTo(0)
            .Because("32 个无关处理器注册不得在任何作用域被构造");
    }

    private static void RegisterUnrelated<TMarker>(IServiceCollection services)
        => services.AddPalEventHandler<UnrelatedEvent<TMarker>, UnrelatedHandler<TMarker>>();

    public sealed class MatchedEvent : DomainEvent;

    public sealed class UnrelatedEvent : DomainEvent;

    public sealed class UnrelatedEvent<TMarker> : DomainEvent;

    public sealed class MatchedHandler : IEventHandler<MatchedEvent>
    {
        public static int Constructed { get; private set; }
        public static int HandleCount { get; private set; }
        public static MatchedHandler? LastInstance { get; private set; }

        public static void Reset()
        {
            Constructed = 0;
            HandleCount = 0;
            LastInstance = null;
        }

        public MatchedHandler() => Constructed++;

        public ValueTask HandleAsync(MatchedEvent @event, CancellationToken ct)
        {
            HandleCount++;
            LastInstance = this;
            return ValueTask.CompletedTask;
        }
    }

    public sealed class UnrelatedHandler : IEventHandler<UnrelatedEvent>
    {
        public static int Constructed { get; private set; }
        public static int HandleCount { get; private set; }

        public static void Reset()
        {
            Constructed = 0;
            HandleCount = 0;
        }

        public UnrelatedHandler() => Constructed++;

        public ValueTask HandleAsync(UnrelatedEvent @event, CancellationToken ct)
        {
            HandleCount++;
            return ValueTask.CompletedTask;
        }
    }

    public static class UnrelatedProbe
    {
        public static int Constructed { get; set; }
    }

    public sealed class UnrelatedHandler<TMarker> : IEventHandler<UnrelatedEvent<TMarker>>
    {
        public UnrelatedHandler() => UnrelatedProbe.Constructed++;

        public ValueTask HandleAsync(UnrelatedEvent<TMarker> @event, CancellationToken ct)
            => ValueTask.CompletedTask;
    }

    public sealed class ManualHandler : IEventHandler
    {
        public int HandleCount { get; private set; }

        public ValueTask HandleAsync(DomainEvent @event, CancellationToken ct)
        {
            HandleCount++;
            return ValueTask.CompletedTask;
        }

        public Type EventType => typeof(MatchedEvent);
    }
}
