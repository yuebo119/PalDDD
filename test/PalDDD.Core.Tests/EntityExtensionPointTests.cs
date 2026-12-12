using PalDDD.Testing;

namespace PalDDD.Core.Tests;

// ─────────────────────────────────────────────────────────────
// T0-04（2026-12-12 全量审计 P1）：实体扩展点三项
// ─────────────────────────────────────────────────────────────
// 1. 瞬时判定可配置：Id 默认值有合法业务含义时派生实体可覆盖 IsTransient。
// 2. ORM 代理类型判定：默认精确 GetType 会把代理 vs 实体判不等；EqualityType 钩子
//    让实体声明真实类型（代理子类继承覆盖实现）。
// 3. 事件链截断可观测：跨聚合共享事件实例时，原链被截断，计数器必须 +1。

/// <summary>实体扩展点语义（T0-04 锁定）。</summary>
public sealed class EntityExtensionPointTests
{
    /// <summary>覆盖 EqualityType 的实体：代理子类与实体实例按真实类型比较。</summary>
    [Test]
    public async Task ProxyType_WithEqualityTypeOverride_EqualsBaseEntity()
    {
        var id = Guid.NewGuid();
        EntityWithProxyHook baseEntity = new OrderEntity(id);
        EntityWithProxyHook proxy = new OrderProxy(id); // 模拟 ORM 代理子类

        await Assert.That(baseEntity.Equals(proxy)).IsTrue()
            .Because("Order 覆盖 EqualityType 返回 typeof(OrderEntity)，代理子类继承该实现");
        await Assert.That(proxy.Equals(baseEntity)).IsTrue();
        await Assert.That(baseEntity.GetHashCode()).IsEqualTo(proxy.GetHashCode());
    }

    /// <summary>未覆盖的对照：代理与实体同 Id 仍判不等（证明默认精确类型行为不变）。</summary>
    [Test]
    public async Task ProxyType_WithoutOverride_IsNotEqualToBaseEntity()
    {
        var id = Guid.NewGuid();
        EntityWithProxyHook baseEntity = new PlainEntity(id);
        EntityWithProxyHook proxy = new PlainProxy(id);

        await Assert.That(baseEntity.Equals(proxy)).IsFalse()
            .Because("默认 EqualityType = GetType()：动态子类类型不同，同 Id 也判不等");
    }

    /// <summary>覆盖 IsTransient：Id 默认值可视为合法持久化标识。</summary>
    [Test]
    public async Task IsTransient_Overridden_TreatsDefaultIdAsPersistent()
    {
        var a = new ZeroIdEntity(0);
        var b = new ZeroIdEntity(0);

        await Assert.That(a.IsTransient()).IsFalse()
            .Because("派生实体覆盖 IsTransient 后，default(int) 不再等同未持久化");
        await Assert.That(a.Equals(b)).IsTrue();
        await Assert.That(a.GetHashCode()).IsEqualTo(b.GetHashCode());
    }

    /// <summary>
    /// 跨聚合共享事件实例：第二个聚合 Raise 时原链被截断，计数器 +1。
    /// </summary>
    [Test]
    [NotInParallel]
    public async Task SharedEventAcrossAggregates_IncrementsTruncatedCounter()
    {
        using var listener = new RecordingMeterListener("paldd.entity.event_chain_truncated");
        var first = new EventAggregate();
        var second = new EventAggregate();

        var shared = new ProbeDomainEvent();
        first.AddEvent(shared);
        first.AddEvent(new ProbeDomainEvent()); // shared 不再是尾节点

        second.AddEvent(shared); // 共享：清空 shared.Next，截断 first 的链

        await Assert.That(listener.Measurements.Count).IsEqualTo(1)
            .Because($"跨聚合共享事件必须触发截断计数（实际 {listener.Measurements.Count}）");
        var firstCount = 0;
        foreach (var _ in first.DomainEvents())
            firstCount++;
        await Assert.That(firstCount).IsEqualTo(1)
            .Because("first 的链被截断为 [shared]，后续事件不可达（契约违规的后果）");
    }
}

// ─── 测试用实体 ───

/// <summary>公共基类占位——让「代理」与「实体」有同一静态类型以调用 Equals。</summary>
public abstract class EntityWithProxyHook : Entity<Guid>
{
    protected EntityWithProxyHook(Guid id) : base(id) { }
}

/// <summary>覆盖 EqualityType 的实体（模拟可代理实体）。</summary>
public class OrderEntity : EntityWithProxyHook
{
    public OrderEntity(Guid id) : base(id) { }

    protected override Type EqualityType => typeof(OrderEntity);
}

/// <summary>OrderEntity 的「代理」子类：继承真实类型声明。</summary>
public sealed class OrderProxy : OrderEntity
{
    public OrderProxy(Guid id) : base(id) { }
}

/// <summary>未覆盖 EqualityType 的实体（默认精确类型比较）。</summary>
public class PlainEntity : EntityWithProxyHook
{
    public PlainEntity(Guid id) : base(id) { }
}

/// <summary>PlainEntity 的「代理」子类（默认行为对照）。</summary>
public sealed class PlainProxy : PlainEntity
{
    public PlainProxy(Guid id) : base(id) { }
}

/// <summary>覆盖瞬时判定的实体：int Id 的 0 是合法持久化标识。</summary>
public sealed class ZeroIdEntity : Entity<int>
{
    public ZeroIdEntity(int id) : base(id) { }

    public override bool IsTransient() => false;
}

/// <summary>暴露 RaiseEvent / DomainEvents 的聚合。</summary>
public sealed class EventAggregate : Entity<Guid>
{
    public EventAggregate() : base(Guid.NewGuid()) { }

    public void AddEvent(DomainEvent @event) => RaiseEvent(@event);
}

/// <summary>测试事件。</summary>
public sealed class ProbeDomainEvent : DomainEvent, IDomainEvent
{
    public static string EventName => "test.entity-extension.probe.v1";
}
