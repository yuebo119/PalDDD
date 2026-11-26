// ─────────────────────────────────────────────────────────────
// 📨 IEventHandler<T> — 事件处理器 DIM 桥接
// ─────────────────────────────────────────────────────────────
namespace PalDDD.Messaging;

// ─────────────────────────────────────────────────────────────
// 事件处理器 DIM 桥接
// ─────────────────────────────────────────────────────────────

/// <summary>非泛型事件处理器接口 — 派发器通过此接口零反射调用（AOT 安全）</summary>
/// <remarks>
/// <see cref="IEventHandler{TEvent}"/> 通过默认接口方法（DIM）自动实现此接口。<br/>
/// Handler 作者无需关心此接口的存在。<br/>
/// <see cref="EventType"/> 属性提供编译时类型标识，消除运行时 MakeGenericType。
/// </remarks>
public interface IEventHandler
{
    /// <summary>处理领域事件 — 泛型桥接到具体 Handler</summary>
    ValueTask HandleAsync(Core.DomainEvent @event, CancellationToken ct);

    /// <summary>此 Handler 处理的领域事件类型 — DIM 编译时常量，零反射</summary>
    Type EventType { get; }
}

/// <summary>泛型事件处理器接口 — 通过 DIM 桥接 <see cref="IEventHandler"/>（AOT 安全）</summary>
/// <typeparam name="TEvent">领域事件类型</typeparam>
public interface IEventHandler<in TEvent> : IEventHandler
    where TEvent : Core.DomainEvent
{
    /// <summary>处理领域事件</summary>
    ValueTask HandleAsync(TEvent @event, CancellationToken ct);

    /// <summary>非泛型桥接 — 默认实现，Handler 作者无需覆盖</summary>
    /// <remarks>
    /// 同步完成路径零分配（跳过 async 状态机），异步路径按需分配。
    /// <para>
    /// ITM-168 声明（ValueTask 源语义）：桥接只对传入 ValueTask 做一次 <c>await</c> 消费，
    /// 不调用 <c>GetAwaiter().GetResult()</c> 也不访问 <c>IValueTaskSource</c> 专属成员——
    /// 异常/取消/结果传播与常规 async ValueTask 完全一致。若实现者返回由自定义
    /// IValueTaskSource 支撑的 ValueTask（非常规 async 方法返回值），本桥接同样只消费一次，
    /// 这属于刻意简化：领域事件 Handler 契约约定返回常规 async ValueTask。
    /// </para>
    /// <para>
    /// 2026-11-26 性能轮：直接返回 handler 的 ValueTask。原实现为「同步完成时丢弃、异步时
    /// 再包一层 <c>AwaitAndForget</c> 状态机」——那层状态机只为转发一个 ValueTask，异步
    /// handler 每个事件多一个 box。调用方（<c>DispatchSingleAsync</c>）本就只 await 一次，
    /// 单次消费规则不变。
    /// </para>
    /// </remarks>
    ValueTask IEventHandler.HandleAsync(Core.DomainEvent @event, CancellationToken ct)
        => HandleAsync((TEvent)@event, ct);

    /// <summary>AOT 安全事件类型标识 — typeof(TEvent) 是编译时常量</summary>
    Type IEventHandler.EventType => typeof(TEvent);
}
