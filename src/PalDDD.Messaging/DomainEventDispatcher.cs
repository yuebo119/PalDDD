// ─────────────────────────────────────────────────────────────
// 🔄 IDomainEventDispatcher — 防栈溢出 + 去重的事件派发
// ─────────────────────────────────────────────────────────────
using PalDDD.Core.Diagnostics;
using PalDDD.Core.Logging;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics;

namespace PalDDD.Messaging;

// ─────────────────────────────────────────────────────────────
// 迭代式领域事件派发器
// ─────────────────────────────────────────────────────────────

/// <summary>领域事件派发器 — 迭代循环防栈溢出 + HashSet 去重防循环事件</summary>
public interface IDomainEventDispatcher
{
    ValueTask DispatchAsync(IReadOnlyList<Core.DomainEvent> events, CancellationToken ct = default);
}

/// <summary>迭代式领域事件派发器配置</summary>
public sealed class DomainEventDispatcherOptions
{
    /// <summary>单次派发的初始事件数上限 — 超出即拒绝派发（默认 1000）。
    /// 注意：只比较初始批大小，不是循环迭代上限（2026-10-21 勘正）。</summary>
    public int MaxIterations { get; set; } = 1000;
}

/// <summary>迭代式领域事件派发 — 用 while 循环替代递归，防深层事件链导致栈溢出</summary>
/// <remarks>
/// 通过 <see cref="IEventHandler.EventType"/> 属性（DIM 编译时常量）构建处理器映射，<br/>
/// 完全消除 <c>MakeGenericType</c> 运行时反射——100% Native AOT 兼容。<br/>
/// 循环事件检测时记录 Warning 日志以便诊断。
/// <para><b>派发语义</b>：本 dispatcher 仅处理传入的初始事件集合，不自动收集 handler 执行期间新产生的领域事件。
/// 链式事件（handler 产生新事件）应由外层应用层负责——典型模式是 aggregate.Apply → 收集事件 → SaveChanges → 调用 DispatchAsync。
/// 这样保证事务边界清晰，避免 dispatcher 内部无限递归。</para>
/// </remarks>
internal interface IDomainEventHandlerFactory
{
    /// <summary>显式注册的事件类型（精确匹配键，不随处理器实现的泛型参数漂移）。</summary>
    Type EventType { get; }

    /// <summary>在当前作用域解析命中的处理器并调用。</summary>
    ValueTask HandleAsync(IServiceProvider services, Core.DomainEvent @event, CancellationToken ct);
}

/// <summary>
/// 2026-12-15 评审 D4：启动期闭合工厂索引——按显式事件类型分组，工厂本身为单例元数据，
/// 不持有处理器实例（Scoped 处理器只在当前作用域命中时解析）。
/// </summary>
internal sealed class DomainEventHandlerFactoryRegistry
{
    private readonly FrozenDictionary<Type, ImmutableArray<IDomainEventHandlerFactory>> _factories;

    public DomainEventHandlerFactoryRegistry(IEnumerable<IDomainEventHandlerFactory> factories)
    {
        ArgumentNullException.ThrowIfNull(factories);
        _factories = factories
            .GroupBy(static f => f.EventType)
            .ToFrozenDictionary(static g => g.Key, static g => g.ToImmutableArray());
    }

    public bool TryGetFactories(Type eventType, out ImmutableArray<IDomainEventHandlerFactory> factories)
        => _factories.TryGetValue(eventType, out factories);
}

internal sealed class IterativeDomainEventDispatcher : IDomainEventDispatcher
{
    private FrozenDictionary<Type, ImmutableArray<IEventHandler>>? _handlers;
    private readonly IEnumerable<IEventHandler>? _handlersSource;
    private readonly DomainEventHandlerFactoryRegistry? _factoryRegistry;
    private readonly IServiceProvider? _scopeServices;
    private readonly Lock _handlersLock = new();
    private readonly DomainEventDispatcherOptions _options;
    private readonly IPalLogger<IterativeDomainEventDispatcher>? _logger;

    /// <summary>构造函数 — 保存处理器源，首次派发时再分组索引（未派发事件的 scope 零建表成本）。</summary>
    public IterativeDomainEventDispatcher(
        IEnumerable<IEventHandler> handlers,
        DomainEventDispatcherOptions? options = null,
        IPalLogger<IterativeDomainEventDispatcher>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(handlers);

        _handlersSource = handlers;
        _options = options ?? new DomainEventDispatcherOptions();
        // ITM-166 修复：MaxIterations 非正数会在下方循环中形成 0 次迭代或负循环
        // （for 条件恒 false/语义错乱），事件静默不派发——入口 fail-fast。
        if (_options.MaxIterations <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "DomainEventDispatcherOptions.MaxIterations must be greater than zero.");
        _logger = logger;
    }

    /// <summary>
    /// 闭合工厂构造（DI 路径）——启动期按事件类型索引工厂，派发时只向当前作用域解析命中者，
    /// 不枚举或构造无关处理器。
    /// </summary>
    public IterativeDomainEventDispatcher(
        DomainEventHandlerFactoryRegistry factoryRegistry,
        IServiceProvider scopeServices,
        DomainEventDispatcherOptions? options = null,
        IPalLogger<IterativeDomainEventDispatcher>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(factoryRegistry);
        ArgumentNullException.ThrowIfNull(scopeServices);

        _factoryRegistry = factoryRegistry;
        _scopeServices = scopeServices;
        _options = options ?? new DomainEventDispatcherOptions();
        if (_options.MaxIterations <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "DomainEventDispatcherOptions.MaxIterations must be greater than zero.");
        _logger = logger;
    }

    /// <summary>处理器映射（首次派发时构建一次；scope 内后续派发复用）。</summary>
    private FrozenDictionary<Type, ImmutableArray<IEventHandler>> GetHandlers()
    {
        var handlers = Volatile.Read(ref _handlers);
        if (handlers is not null)
            return handlers;

        lock (_handlersLock)
        {
            handlers = _handlers;
            if (handlers is not null)
                return handlers;

            handlers = _handlersSource!
                .GroupBy(h => h.EventType)
                .ToFrozenDictionary(g => g.Key, g => g.ToImmutableArray());
            Volatile.Write(ref _handlers, handlers);
            return handlers;
        }
    }

    public async ValueTask DispatchAsync(IReadOnlyList<Core.DomainEvent> events, CancellationToken ct = default)
    {
        // ITM-166 修复：补 events null 守卫（空集合语义保留）。
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0) return;

        // v43 P3：逐元素 null 校验（镜像姊妹 InMemoryEventLog.AppendAsync 的逐元素
        // ThrowIfNull 形态）——原实现 null 元素在派发循环首次 Dequeue 后读 EventId
        // （processed.Add）处 NRE：前序事件 handler 副作用已发生后才炸，重试会二次
        // 派发已完成事件。入口 fail-fast，与三十八轮 P2 的批量预检同位置原则。
        foreach (var @event in events)
        {
            if (@event is null)
                throw new ArgumentNullException(nameof(events), "The events collection contains a null element.");
        }

        // EPSL 地毯审计 2026-10-11 B-6：移除 new Queue(events) 整份拷贝与单事件路径的
        // HashSet——:35/:102 语义声明 Handler 不产生新入队事件，队列在生命周期内恒为
        // 初始列表的纯副本，按下标迭代 IReadOnlyList 等价（fail-fast 上限判 events.Count）。
        // v17 哨兵 throw 的守卫对象（再入队行为变更）随 Queue 一并结构性消失：入口
        // events.Count > MaxIterations fail-fast（三十八轮 P2）已完整覆盖该上限语义
        //（约束初始批量大小），去重由 EventId 承担，二者均保留。
        var maxIterations = _options.MaxIterations;
        if (events.Count > maxIterations)
            throw new InvalidOperationException(
                $"Domain event initial batch size ({events.Count}) exceeds MaxIterations ({maxIterations}) — refusing to partially dispatch. "
                + "Split the batch or raise DomainEventDispatcherOptions.MaxIterations.");

        if (events.Count == 1)
        {
            // 单事件（最常见形态）：无循环可能，免 HashSet 分配直派
            await DispatchSingleAsync(events[0], ct).ConfigureAwait(false);
            return;
        }

        var processed = new HashSet<Guid>(); // 防止循环事件（多事件路径）
        for (int i = 0; i < events.Count; i++)
        {
            var @event = events[i];
            if (!processed.Add(@event.EventId))
            {
                // 循环事件检测 — 记录 Warning 以便诊断
                if (_logger is not null)
                    _logger.Warning($"Domain event cycle detected: {@event.GetType().Name} (EventId={@event.EventId}) already processed, skipping");
                continue;
            }

            await DispatchSingleAsync(@event, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// O(1) 字典查找 → DIM 桥接调用 —— 零反射，完全 AOT 安全。
    /// <para>📐 分发契约（V25 探针 b 实测，2026-09-09）：<b>精确运行时类型匹配</b>——
    /// 以 <c>@event.GetType()</c> 为键查找，派生类型实例不会命中基类的注册 handler，
    /// 且零日志、零指标、零异常（静默跳过）。派生事件需显式注册自己的 handler。</para>
    /// </summary>
    private async ValueTask DispatchSingleAsync(Core.DomainEvent @event, CancellationToken ct)
    {
        using var activity = PalActivitySource.StartEventDispatch(@event.GetType().Name);

        try
        {
            var eventType = @event.GetType();
            if (_factoryRegistry is not null)
            {
                if (_factoryRegistry.TryGetFactories(eventType, out var factories))
                {
                    foreach (var factory in factories)
                    {
                        await factory.HandleAsync(_scopeServices!, @event, ct).ConfigureAwait(false);
                        PalMetrics.EventHandlersHandled.Add(1);
                    }
                }
            }
            else if (GetHandlers().TryGetValue(eventType, out var handlers))
            {
                foreach (var h in handlers)
                {
                    await h.HandleAsync(@event, ct).ConfigureAwait(false);
                    PalMetrics.EventHandlersHandled.Add(1);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            PalMetrics.EventHandlersFailed.Add(1);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }
}
