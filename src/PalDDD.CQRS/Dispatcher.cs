// ═══════════════════════════════════════════════════════════════
// 🎯 分发器 — CQRS 命令/查询路由中心（零反射、零 MakeGenericType）
// ═══════════════════════════════════════════════════════════════
//
// 💡 怎么做？Handler 通过 Register<TCmd,TResp,THandler>() 注册，
//   FrozenDictionary<Type,HandlerEntry> 存储，Freeze() 后不可变。
//   O(1) 查找 + 零 GC — 比 ConcurrentDictionary 更快。
//
// 💡 为什么 Freeze() → GetFrozenEntries()？消除重复的双重检查锁定。
//
using Microsoft.Extensions.DependencyInjection;
using PalDDD.Core.Diagnostics;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;

namespace PalDDD.CQRS;

// ─────────────────────────────────────────────────────────────
// CQRS 分发器 — 增量注册 + FrozenDictionary + 管道执行
// ─────────────────────────────────────────────────────────────

/// <summary>为具体请求类型生成或注册的 AOT 安全请求执行器。</summary>
public delegate ValueTask<object?> RequestExecutor(IServiceProvider services, IBaseRequest request, CancellationToken ct);

/// <summary>命令/查询分发器 — 零 MakeGenericType、AOT 安全、管道行为管线集成</summary>
/// <remarks>
/// 通过 <see cref="IPipelineBehavior"/> 非泛型接口 + DIM 编译时类型标识属性，<br/>
/// 完全消除 <c>MakeGenericType</c> 运行时反射。<br/>
/// 同步完成路径低分配 —<br/>
/// 使用可重用 <see cref="PipelineStateMachine"/> 替代闭包链，降低每请求分配。
/// </remarks>
public sealed class Dispatcher
{
    private readonly IServiceScopeFactory _scopeFactory;
    // v4.0 ①（ADR-026）：根容器引用——实例注册路径的行为解析源（免 per-request scope）。
    // 构造第二参注入（DI 组装自动提供）；仅工厂构造（手构兼容形态）下为 null，
    // 实例注册在该形态抛 InvalidOperationException（见 Register 实例重载守卫）
    private readonly IServiceProvider? _rootProvider;
    private Dictionary<Type, HandlerEntry> _entries = [];
    private FrozenDictionary<Type, HandlerEntry>? _frozen;
    private readonly Lock _freezeLock = new();

    // P3 修复（十七轮）：_frozen 的无锁读点改用 Volatile.Read（对齐 SmartEnum 的
    // Volatile.Read 模式）——引用赋值虽原子，但弱内存模型下 Freeze() 写入对
    // 并发读取线程的可见顺序无保证；Register 的 ObjectDisposedException 守卫与
    // Send/Query 的快路径读都可能读到过期 null。发布写入用 Volatile.Write。
    internal bool IsFrozen => Volatile.Read(ref _frozen) is not null;

    /// <summary>冻结注册表 — 转换字典为不可变只读格式，注册完成后调用。</summary>
    /// <remarks>v65 P3（特例声明）：空注册表下本调用<b>不触发后续 Register 的 ObjectDisposedException</b>
    /// ——<see cref="GetFrozenEntries"/> 对 <c>_entries.Count == 0</c> 返回临时空冻结表且不缓存、
    /// 不置空 <c>_entries</c>（防"HostedService 先于 HandlerRegistrar 启动"隐式冻结空表清空注册）。
    /// 非空表冻结后 Register 才抛 ODE。</remarks>
    internal void Freeze() => GetFrozenEntries();

    /// <summary>获取当前只读注册表 — 冻结后返回 <see cref="FrozenDictionary"/>，线程安全</summary>
    private FrozenDictionary<Type, HandlerEntry> GetFrozenEntries()
    {
        var frozen = Volatile.Read(ref _frozen);
        if (frozen is { } f) return f;

        lock (_freezeLock)
        {
            // lock 内已有全屏障——二次检查普通读即可
            if (_frozen is { } f2) return f2;
            // v29 P2 修复：空注册表不冻结——用户 HostedService 先于 HandlerRegistrar 启动
            // （IHostedService 按注册顺序执行 StartAsync）时发命令会隐式冻结空表并清空
            // _entries，Registrar 随后 Register 抛 ObjectDisposedException 使整个 host 启动
            // 崩溃。空表冻结无任何价值（永久空表）；此处返回临时空冻结表（不缓存、不清
            // _entries），查找照常 miss 抛 HandlerNotFoundException，Registrar 启动后注册
            // 不受影响。部分注册中的冻结窗口仍存在——v33 P3 勘正：原"见 HandlerRegistrar
            // remarks 的场景声明"为跨文件悬空引用（目标 remarks 无该内容），改为本处自含
            // 声明；v34 P3 再勘正：v33 归因"多 HandlerMarker 分段注册、部分 Registrar 运行"
            // 失实——HandlerRegistrar 经 TryAddEnumerable 防重为单实例（ServiceRegistration），
            // 标准 IHost 接线下不存在"部分 Registrar 运行"。冻结窗口真实可达路径：手动分阶段
            // Register（公共 API）或自定义 HostedService 注册部分 handler 后派发——空表不冻结
            // 已兜掉启动崩溃，部分注册冻结仍会 ODE（Register 抛 ObjectDisposedException）；
            // 规避方式：保证全部注册先于首个命令派发（如注册完成后才启动派发方 HostedService）。
            if (_entries.Count == 0)
            {
                // M4（perf-opt-sweep，2026-09-20）：空表返回共享的静态空冻结字典——原每次
                // 派发临时 ToFrozenDictionary()（启动窗口内每命令一次分配）。不缓存 _entries
                // 的语义保留（后续 Register 仍可正常进行）
                return FrozenDictionary<Type, HandlerEntry>.Empty;
            }
            Volatile.Write(ref _frozen, _entries.ToFrozenDictionary());
            _entries = null!;
            return _frozen;
        }
    }

    /// <summary>
    /// 构造分发器。<paramref name="rootProvider"/> 非空时启用实例注册路径
    ///（<see cref="Register{TRequest,TResponse,THandler}(THandler)"/>——免 per-request scope，
    /// 行为从根容器解析）。DI 组装（AddPalDDD 系）自动注入根容器；经典手构（仅工厂）下
    /// 实例注册抛 <see cref="InvalidOperationException"/>。
    /// v4.0 ①（ADR-026）实施期形态修正：首版双公共构造（IServiceScopeFactory / IServiceProvider）
    /// 在 MS DI 激活下二义（两者恒可解析，DI 测试实证）——收敛为单构造可选参，未发布零破坏。
    /// </summary>
    public Dispatcher(IServiceScopeFactory scopeFactory, IServiceProvider? rootProvider = null)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);

        _scopeFactory = scopeFactory;
        _rootProvider = rootProvider;
    }

    /// <summary>
    /// 注册请求类型到预生成 executor 的映射（启动时调用）。<br/>
    /// ⚠️ <b>调用约束</b>：
    /// <para>
    /// 1. <b>单线程调用</b>：_entries 是普通 Dictionary，非线程安全。必须在启动期单线程注册，禁止运行时并发 Register。<br/>
    /// 2. <b>冻结前完成</b>：调用 Freeze() 后 _entries 转为 FrozenDictionary，再调用 Register 抛 ObjectDisposedException。<br/>
    /// 3. <b>由 HandlerRegistrar 自动调用</b>：Handler 注册由 HandlerMarker + HandlerRegistrar（IHostedService）在启动时触发，应用层通常无需手动调用。
    /// </para>
    /// </summary>
    public void Register(Type requestType, Type handlerType, Type responseType, RequestExecutor executor, bool needsScope = true)
    {
        ArgumentNullException.ThrowIfNull(requestType);
        ArgumentNullException.ThrowIfNull(handlerType);
        ArgumentNullException.ThrowIfNull(responseType);
        ArgumentNullException.ThrowIfNull(executor);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _frozen) is not null, this);
        // R12 C-16：needsScope:false 的 executor 在派发时直接使用 _rootProvider!。
        // 低层 Register 是公开 API，手构 Dispatcher(scopeFactory)（未提供根容器）后
        // 传入 needsScope:false 会让首个请求抛 NRE；注册期 fail-fast 并给出可操作提示。
        if (!needsScope && _rootProvider is null)
            throw new InvalidOperationException(
                "Register(needsScope: false) requires the Dispatcher to be constructed with a root provider "
                + "(Dispatcher(IServiceScopeFactory, IServiceProvider?)). Pass the root provider, or register "
                + "the handler through the DI overload Register<TRequest, TResponse, THandler>().");
        // ITM-182 修复（二十九轮）：Freeze 在发布 _frozen 后置 _entries = null!——并发
        // Register 通过上方守卫后的狭窄窗口内 _entries 已失效，直接写入抛 NRE。
        // 补 null 检查以抛与守卫一致的可定位异常（违反"启动期单线程"文档契约时，
        // 从 NRE 变为明确的 ObjectDisposedException）。守卫本身不承诺并发安全。
        // v35 P3 勘正：上句"仅把失败形态从晦涩 NRE 转为可诊断异常"声明的失败形态
        // 集合不全——并发 Register 违约下除 {NRE→ODE} 外还有两种未声明形态：
        // ① 注册静默丢失——写入发生在冻结线程 ToFrozenDictionary 快照之后、
        //    _entries 置 null 之前，写入成功但进的是已被弃用的旧 Dictionary，
        //    永不出现在冻结表，且无任何异常；
        // ② Dictionary 并发枚举崩溃——冻结线程 ToFrozenDictionary 枚举 _entries
        //    时另一线程并发写入，抛 InvalidOperationException（版本号校验）。
        // 两者均无法靠 null 守卫拦截，根因是违反"启动期单线程注册"契约本身。
        ObjectDisposedException.ThrowIf(_entries is null, this);

        _entries[requestType] = new HandlerEntry(handlerType, responseType, executor, needsScope);
    }

    /// <summary>
    /// 注册请求类型到 Handler 类型的映射（泛型 AOT 安全路径）。<br/>
    /// ⚠️ 同 <see cref="Register(Type, Type, Type, RequestExecutor, Boolean)"/> 的启动期单线程调用约束。
    /// <para>v53 P3 覆盖语义声明：同一 requestType 重复 Register 为<b>后者静默覆盖</b>
    /// （索引器赋值语义，手动分阶段注册场景的刻意替换用法）；DI 装配路径的重复冲突
    /// 检测在 ServiceRegistration 层快速失败（ITM-220），不经本方法。</para>
    /// </summary>
    public void Register<TRequest, TResponse, THandler>()
        where TRequest : IRequest<TResponse>
        where THandler : class, IHandler
        => Register(typeof(TRequest), typeof(THandler), typeof(TResponse), ExecutePipelineAsync<TRequest, TResponse, THandler>);

    /// <summary>
    /// v4.0 ①（ADR-026）：实例注册——直接绑定 handler 实例，派发路径<b>不经 per-request scope</b>
    /// （handler 即注册实例，行为从根容器解析）。免 scope 使零行为分发降至 ~64B 级
    ///（DI 注册形态 160B 中的最大剩余项即 scope 创建，优化轮实测）。
    /// <para>
    /// ⚠️ <b>契约约束</b>：实例注册隐含「handler 无 scoped 依赖、行为（IPipelineBehavior）以
    /// 单例注册于根容器」——<b>scoped 注册的行为与 handler 依赖在本路径不可见</b>（根容器解析
    /// 语义）。需要 scoped 依赖的 handler 请使用 DI 注册形态（<see cref="Register{TRequest,TResponse,THandler}()"/>，
    /// per-request scope 派发）。本重载要求构造时提供根容器（<see cref="Dispatcher(IServiceScopeFactory, IServiceProvider?)"/>
    /// 第二参非空；仅工厂构造下调用抛 <see cref="InvalidOperationException"/>）。
    /// </para>
    /// <para>同 <see cref="Register(Type, Type, Type, RequestExecutor, Boolean)"/> 的启动期单线程/冻结前
    /// 调用约束与后者静默覆盖语义。</para>
    /// </summary>
    public void Register<TRequest, TResponse, THandler>(THandler handlerInstance)
        where TRequest : IRequest<TResponse>
        where THandler : class, IHandler
    {
        ArgumentNullException.ThrowIfNull(handlerInstance);
        if (_rootProvider is null)
            throw new InvalidOperationException(
                "实例注册要求 Dispatcher 构造时提供根容器（Dispatcher(IServiceScopeFactory, IServiceProvider?) 第二参——根容器是行为解析源）。"
                + "请改用该构造形态，或对需要 scoped 依赖的 handler 使用 DI 注册形态 Register<TRequest, TResponse, THandler>()。");
        // 闭包捕获 handler 实例——注册期一次性分配，派发期零额外捕获分配
        RequestExecutor executor = (services, request, ct) =>
            ExecuteInstancePipelineAsync<TRequest, TResponse, THandler>(services, request, ct, handlerInstance);
        Register(typeof(TRequest), typeof(THandler), typeof(TResponse), executor, needsScope: false);
    }

    /// <summary>
    /// v4.0 ①（ADR-026）：实例管道执行——handler 为绑定实例（无 DI 解析），行为从传入的
    /// 根容器解析；空行为快路径同 DI 形态（C5），状态机路径同构。
    /// </summary>
    private static async ValueTask<object?> ExecuteInstancePipelineAsync<TRequest, TResponse, THandler>(
        IServiceProvider services,
        IBaseRequest request,
        CancellationToken ct,
        THandler handler)
        where TRequest : IRequest<TResponse>
        where THandler : class, IHandler
    {
        ArgumentNullException.ThrowIfNull(request);

        var allBehaviors = services.GetServices<IPipelineBehavior<TRequest, TResponse>>();
        var matching = MaterializeBehaviors(allBehaviors);
        if (matching.Length == 0)
            return await handler.HandleAsync(request, ct).ConfigureAwait(false);

        var pipeline = new PipelineStateMachine();
        pipeline.Reset(matching, handler, request, ct);
        return await pipeline.ExecuteNextAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// R1（A-F1，2026-10-14 性能实施轮）：泛型行为枚举到非泛型数组的物化——数组协变直取
    /// 优先（MS DI 多服务解析常态返回 <c>T[]</c> 实例，含缓存的空数组：转型零分配零拷贝），
    /// 免除原 <c>Select+ToImmutableArray</c> 的迭代器加 builder 物化链（1+ 行为场景每请求
    /// ~100-150B）；非数组形态（第三方容器/包装枚举）回落单次 ToArray 物化。
    /// 引用恒等转型无语义差异（<c>IPipelineBehavior&lt;,&gt;</c> 经 DIM 实现非泛型接口）。
    /// </summary>
    private static IPipelineBehavior[] MaterializeBehaviors<TRequest, TResponse>(
        IEnumerable<IPipelineBehavior<TRequest, TResponse>> allBehaviors)
        where TRequest : IRequest<TResponse>
        => allBehaviors as IPipelineBehavior[]
           ?? allBehaviors.Select(b => (IPipelineBehavior)b).ToArray();

    /// <summary>发送命令（无返回值）— 同步完成零分配</summary>
    public ValueTask SendAsync(ICommand cmd, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cmd);

        var vt = ExecutePipelineAsync(cmd.GetType(), cmd, requestServices: null, ct);
        return vt.IsCompletedSuccessfully ? ValueTask.CompletedTask : DiscardResultAsync(vt);
    }

    /// <summary>发送命令（有返回值）</summary>
    [OverloadResolutionPriority(1)]
    public async ValueTask<TResponse> SendAsync<TResponse>(ICommand<TResponse> cmd, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cmd);

        // ITM-223：移除运行时 null 检查——泛型 TResponse 的可空性由编译期 NRT 契约决定，
        // 运行时无法区分 T 与 T?（typeof(OrderDto?) == typeof(OrderDto)）。
        // IQuery<OrderDto?> 未找到返回 null 是合法契约；非空契约由调用方 NRT 保证。
        // ITM-218 修复（三十二轮）：库内核心分发路径补 ConfigureAwait(false)（G12 口径）
        var result = await ExecutePipelineAsync(cmd.GetType(), cmd, requestServices: null, ct).ConfigureAwait(false);
        return (TResponse)result!;
    }

    /// <summary>
    /// 发送命令（无返回值），复用调用方提供的作用域（2026-10-19 性能实施轮）。
    /// ASP.NET 端点应传 <c>HttpContext.RequestServices</c>，避免每请求再建一层 scope。
    /// </summary>
    public ValueTask SendAsync(ICommand cmd, IServiceProvider requestServices, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentNullException.ThrowIfNull(requestServices);

        var vt = ExecutePipelineAsync(cmd.GetType(), cmd, requestServices, ct);
        return vt.IsCompletedSuccessfully ? ValueTask.CompletedTask : DiscardResultAsync(vt);
    }

    /// <summary>发送命令（有返回值），复用调用方提供的作用域。</summary>
    [OverloadResolutionPriority(1)]
    public async ValueTask<TResponse> SendAsync<TResponse>(
        ICommand<TResponse> cmd, IServiceProvider requestServices, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        ArgumentNullException.ThrowIfNull(requestServices);

        var result = await ExecutePipelineAsync(cmd.GetType(), cmd, requestServices, ct).ConfigureAwait(false);
        return (TResponse)result!;
    }

    /// <summary>执行查询</summary>
    public async ValueTask<TResponse> QueryAsync<TResponse>(IQuery<TResponse> q, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(q);

        // ITM-223：同 SendAsync——IQuery<OrderDto?> 合法返回 null
        // ITM-218 修复（三十二轮）：补 ConfigureAwait(false)（见 SendAsync）
        var result = await ExecutePipelineAsync(q.GetType(), q, requestServices: null, ct).ConfigureAwait(false);
        return (TResponse)result!;
    }

    /// <summary>执行查询，复用调用方提供的作用域。</summary>
    public async ValueTask<TResponse> QueryAsync<TResponse>(
        IQuery<TResponse> query, IServiceProvider requestServices, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(requestServices);

        var result = await ExecutePipelineAsync(query.GetType(), query, requestServices, ct).ConfigureAwait(false);
        return (TResponse)result!;
    }

    /// <summary>执行完整的管道链：行为1 → 行为2 → ... → Handler</summary>
    /// <remarks>
    /// 使用 <see cref="PipelineStateMachine"/> 替代逐行为 async lambda 链：<br/>
    /// — next 委托构造期缓存一次（每请求 1 笔 ~64B，R1/A-F3——原为每行为一次 Func 分配，v27 勘正形态）<br/>
    /// — 行为物化走 <see cref="MaterializeBehaviors{TRequest,TResponse}"/> 数组协变直取
    ///   （R1/A-F1——原 Select+ToImmutableArray 迭代器物化链，1+ 行为场景每请求 ~100-150B）<br/>
    /// — 快路径省 AwaitAndBox 状态机装箱；每次请求创建新状态机实例（~40B），确保线程安全（Dispatcher 为 Singleton）
    /// </remarks>
    private async ValueTask<object?> ExecutePipelineAsync(
        Type requestType, IBaseRequest request, IServiceProvider? requestServices, CancellationToken ct)
    {
        if (!GetFrozenEntries().TryGetValue(requestType, out var entry))
            throw new HandlerNotFoundException(requestType);

        // M1-09：命令/查询分发 span（低基数组件类型名；无监听器时工厂短路零分配）。
        // 标签只放请求/处理器类型名，不放请求 ID 或业务键。
        var activity = PalActivitySource.StartCommandDispatch(requestType.Name, entry.HandlerType.Name);
        try
        {
            // 2026-10-19 性能实施轮：HTTP 端点传入 ASP.NET 请求作用域时直接复用，避免在
            // 请求作用域内再建一层 scope；同时保证中间件与 handler 解析到同一个 scoped 实例
            //（原实现每请求两个 DbContext/连接的最坏形态由此消除）。
            if (requestServices is not null)
                return await entry.Executor(requestServices, request, ct).ConfigureAwait(false);

            // v4.0 ①（ADR-026）：实例注册路径免 scope——handler 即注册实例、行为从根容器解析，
            // 无 per-request scope 创建（零行为分发 160B 中的最大剩余项）
            if (!entry.NeedsScope)
                return await entry.Executor(_rootProvider!, request, ct).ConfigureAwait(false);

            // R20（2026-12-15 评审）：自建作用域必须异步释放——仅实现 IAsyncDisposable 的
            // Scoped handler 在同步 Dispose 时抛 InvalidOperationException（handler 已执行但
            // 释放失败）。CreateAsyncScope 的释放对 IDisposable/IAsyncDisposable 均正确。
            // 超时语义（ADR-038/040）：超时只放弃等待，仍在运行的处理器与作用域由被放弃任务
            // 持有至其自行完成（框架不强制中断，也不等待其收尾再释放）。
            await using var scope = _scopeFactory.CreateAsyncScope();
            var services = scope.ServiceProvider;
            // ITM-218 修复（三十二轮）：补 ConfigureAwait(false)（见 SendAsync）
            return await entry.Executor(services, request, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.GetType().Name);
            throw;
        }
        finally
        {
            activity?.Dispose();
        }
    }

    /// <summary>执行完整的泛型管道链，供源码生成器或显式注册 API 绑定。</summary>
    public static async ValueTask<object?> ExecutePipelineAsync<TRequest, TResponse, THandler>(
        IServiceProvider services,
        IBaseRequest request,
        CancellationToken ct)
        where TRequest : IRequest<TResponse>
        where THandler : class, IHandler
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(request);

        var allBehaviors = services.GetServices<IPipelineBehavior<TRequest, TResponse>>();
        var matching = MaterializeBehaviors(allBehaviors);

        var handler = (IHandler)services.GetRequiredService<THandler>();

        // C5（2026-10-09 优化轮）：零行为快路径——空管道下状态机首步即直呼 handler，
        // 此处直接返回等价 ValueTask，省状态机实例与 next 委托两笔分配
        // （实测零行为 216B/op 中约半数为该两笔）；语义与状态机空路径逐字一致
        if (matching.Length == 0)
            return await handler.HandleAsync(request, ct).ConfigureAwait(false);

        var pipeline = new PipelineStateMachine();
        pipeline.Reset(matching, handler, request, ct);
        // ITM-218 修复（三十二轮）：补 ConfigureAwait(false)（见 SendAsync）
        return await pipeline.ExecuteNextAsync().ConfigureAwait(false);
    }

    private static async ValueTask DiscardResultAsync(ValueTask<object?> vt)
    {
        // ITM-218 修复（三十二轮）：补 ConfigureAwait(false)（见 SendAsync）
        await vt.ConfigureAwait(false);
    }

    // v65 P3（未消费参数声明）：HandlerType/ResponseType 当前仅由本类构造写入、执行路径
    // 只读 Executor——两字段为诊断/未来扩展保留（如冻结表内省、重复注册报错携带类型），
    // 属刻意保留的诊断元数据而非死代码；删除会使冻结表丢失请求→handler 的类型映射。
    // v4.0 ①（ADR-026）：NeedsScope=false 标记实例注册路径（免 per-request scope 派发）
    private sealed record HandlerEntry(Type HandlerType, Type ResponseType, RequestExecutor Executor, bool NeedsScope);
}
