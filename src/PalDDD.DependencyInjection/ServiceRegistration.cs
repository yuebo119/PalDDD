// ─────────────────────────────────────────────────────────────
// 🏗️ 全局 DI 注册 — AddPalDDD / AddPalOutbox / AddPalPipelineBehaviors 等
// ─────────────────────────────────────────────────────────────
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PalDDD.Core.Logging;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using ZLogger;

namespace PalDDD.DependencyInjection;

/// <summary>PalDDD 核心 DI 注册 — 只注册内存总线、CQRS 分发和默认空消息代理</summary>
/// <remarks>
/// 所有 Handler 通过显式注册 API 或源码生成器注册，<b>不使用程序集扫描</b>——100% Native AOT 兼容。
/// 具体序列化、持久化、Outbox/Inbox、Broker 和 ASP.NET Core 能力由对应适配包显式注册。
/// </remarks>
public static class ServiceRegistration
{
    /// <summary>注册 PalDDD 核心：事件总线 + 分发器 + 空消息代理 + 迭代事件派发</summary>
    public static IServiceCollection AddPalDDD(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        // R11 F2：组件级入口自带日志门面（R7 家族）。Hosting 的 ExceptionMiddleware
        // 强制依赖 IPalLogger<T>，而 AddPalDDD 是 MapCommand/异常中间件最基础的注册；
        // 原实现只在 AddPalLogging/AddPalCoreStack/PipelineBehaviors 安装门面，导致
        // 「AddPalDDD + UsePalExceptionHandler」的最小应用首个请求失败。
        // 必须走 DI 包内 EnsureLoggerFacade（含 AddLogging）——只装门面会让 NullMessageBroker
        // 的可选 logger 构造从参数空构造切换到 PalLogger<T>，裸 ServiceCollection 解析失败。
        EnsureLoggerFacade(services);
        services.TryAddSingleton<CQRS.Dispatcher>();
        // 2026-12-15 评审 D4：启动期闭合工厂索引。显式 AddPalEventHandler 注册的闭合工厂
        // 在启动期按显式事件类型分组冻结；派发时只向当前作用域解析命中处理器，不再构造
        // 无关处理器。手工非泛型 IEventHandler 注册走原惰性聚合兼容路径（保留既有语义）。
        services.TryAddSingleton<Message.DomainEventHandlerFactoryRegistry>();
        var manualEventHandlerProbe = new ManualEventHandlerRegistrationProbe(services);
        services.TryAddScoped<Message.IDomainEventDispatcher>(sp => manualEventHandlerProbe.HasManualRegistrations
            ? new Message.IterativeDomainEventDispatcher(
                new LazyEventHandlers(sp),
                sp.GetService<Message.DomainEventDispatcherOptions>(),
                sp.GetService<Core.Logging.IPalLogger<Message.IterativeDomainEventDispatcher>>())
            : new Message.IterativeDomainEventDispatcher(
                sp.GetRequiredService<Message.DomainEventHandlerFactoryRegistry>(),
                sp,
                sp.GetService<Message.DomainEventDispatcherOptions>(),
                sp.GetService<Core.Logging.IPalLogger<Message.IterativeDomainEventDispatcher>>()));
        services.TryAddSingleton<Message.IMessageBroker, Message.NullMessageBroker>();
        services.TryAddSingleton<Message.DomainEventDispatcherOptions>();

        services.TryAddSingleton<HandlerCollector>();
        // P3 修复：TryAddEnumerable 防重——AddPalDDD 双调不双 Registrar
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, HandlerRegistrar>());

        return services;
    }

    /// <summary>注册 ByteAether.Ulid 统一 ID 生成器。</summary>
    /// <remarks>将 <see cref="Core.Identity.IPalIdGenerator"/> 注册为单例，供应用层替换 ID 生成策略消费
    ///（v37 P3 勘正：框架核心类型不经 DI 消费 ID 生成器——框架核心直调 <c>PalUlid.New</c>，
    /// 原声明"提供给 DomainEvent、OutboxMessage 等核心类型使用"失实，IPalIdGenerator 在框架内无核心消费方）。</remarks>
    public static IServiceCollection AddPalIdentity(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<Core.Identity.IPalIdGenerator, Core.Identity.ByteAetherUlidGenerator>();
        return services;
    }

    /// <summary>注册推荐的核心栈：<see cref="AddPalDDD"/> + <see cref="AddPalPipelineBehaviors"/> + <see cref="AddPalIdentity"/>。</summary>
    /// <remarks>
    /// 只包含核心、CQRS、内存消息能力；序列化、持久化、Broker、ASP.NET Core 适配器仍由对应包显式注册。
    /// <para>
    /// ⚠️ <b>Native AOT 限制</b>：本方法内部调用开放泛型 <see cref="AddPalPipelineBehaviors(IServiceCollection)"/>，
    /// 在 Native AOT（<c>RuntimeFeature.IsDynamicCodeSupported == false</c>）下注册期即抛
    /// <see cref="NotSupportedException"/>。AOT 应用请改用 <see cref="AddPalDDD"/> +
    /// <see cref="AddPalCommandHandler{TCommand,TResponse,THandler}"/> /
    /// <see cref="AddPalQueryHandler{TQuery,TResponse,THandler}"/>（内部闭合注册管道行为），
    /// 或显式调用闭合版 <see cref="AddPalPipelineBehaviors{TRequest,TResponse}"/>。
    /// </para>
    /// <para>
    /// 管道行为（验证/日志）需要 <see cref="IPalLogger{T}"/>——<see cref="AddPalPipelineBehaviors"/>
    /// 自带该门面的最小注册（依赖宿主 <c>ILogger&lt;T&gt;</c>，无 Provider 时为零输出）。
    /// <see cref="AddPalLogging(IServiceCollection)"/> 仍可选，只负责追加 ZLogger 控制台 Provider 与日志级别策略。
    /// </para>
    /// </remarks>
    public static IServiceCollection AddPalCoreStack(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddPalDDD().AddPalPipelineBehaviors().AddPalIdentity();
    }

    /// <summary>添加常用管道行为（验证 + 日志）— 开放泛型注册（仅 JIT / 非 Native AOT 场景）</summary>
    /// <remarks>
    /// 注册两个开放泛型管道行为：<br/>
    /// - <see cref="CQRS.ValidationBehavior{TRequest,TResponse}"/>：自动调用所有 IPalValidator<br/>
    /// - <see cref="CQRS.LoggingBehavior{TRequest,TResponse}"/>：编译时日志记录
    /// <para>
    /// ⚠️ <b>Native AOT 限制</b>：开放泛型注册在 AOT 下对<b>值类型响应</b>（Unit/int/Guid 等）抛
    /// <c>AotCannotCreateGenericValueType</c>（DI CallSiteFactory 硬校验，无配置可关）。AOT 场景请改用
    /// 闭合注册版 <c>AddPalPipelineBehaviors&lt;TRequest, TResponse&gt;()</c>，或
    /// <c>AddPalCommandHandler&lt;,&gt;()</c> / <c>AddPalQueryHandler&lt;,&gt;()</c>（内部自动闭合注册）。
    /// </para>
    /// <para><b>互斥语义</b>：与闭合注册版先到先得——服务集合已存在开放泛型 <c>IPipelineBehavior&lt;,&gt;</c>
    /// 注册（本方法重复调用）或闭合注册（AddPalCommandHandler/AddPalQueryHandler 自动注册）时本方法跳过，
    /// 避免两种注册叠加导致 behavior 重复执行（验证/日志各跑两次）。
    /// 超时行为（<see cref="AddPalTimeoutBehavior(IServiceCollection, TimeSpan, bool)"/>）不计入此互斥判定。
    /// v25 P3 勘正族 C10：闭合注册的匹配范围是<b>任意</b> <c>IPipelineBehavior&lt;,&gt;</c> 闭合注册——
    /// 含用户自定义 behavior，不仅限内置 Validation/Logging；用户先注册任意闭合 behavior 即抑制
    /// 内置 Validation/Logging 开放注册（先到先得）。匹配行为保持不变，仅显式声明。</para>
    /// <para><b>⚠️ 跳过的范围（R13 F8）</b>：开放泛型注册是<b>全局</b>的——被跳过时，<b>所有</b>
    /// 其他请求类型也不会获得 Validation/Logging（Dispatcher 按请求类型各自解析 behavior），
    /// 输入验证因此静默失效。混合注册（先 <c>AddPalCommandHandler</c> / 任意闭合 behavior，
    /// 后 <c>AddPalCoreStack</c>）时，请为每个请求类型显式调用
    /// <c>AddPalCommandHandler</c>/<c>AddPalQueryHandler</c> 或闭合版
    /// <c>AddPalPipelineBehaviors&lt;TRequest,TResponse&gt;()</c>。注册期没有可用的 logger，
    /// 该跳过不会产生日志/指标。</para>
    /// </remarks>
    public static IServiceCollection AddPalPipelineBehaviors(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        // 注册自身依赖的日志门面——LoggingBehavior 的构造函数要求 IPalLogger<T>。
        // 修复（2026-10-21 契约盘点）：原先只有 AddPalLogging 注册该门面，文档推荐的
        // AddPalCoreStack + AddPalCommandHandler 路径在首次 dispatch 抛
        // "Unable to resolve service for type IPalLogger<...>"。门面只依赖 MEL 的
        // ILogger<T>（AddLogging 提供，无 Provider 时静默），ZLogger 输出仍由 AddPalLogging 决定。
        EnsureLoggerFacade(services);
        // 互斥（替代十七轮哨兵 PalPipelineBehaviorsMarker，见 P0 决策）：检查服务集合实际状态而非
        // 代理标记——开放注册已存在（防双调）或闭合注册已存在（AddPalCommandHandler/AddPalQueryHandler
        // 已自动闭合注册）时跳过，避免 GetServices<IPipelineBehavior<T,R>>() 叠加出 4 个 behavior
        // （验证/日志重复执行）。哨兵是注册进容器但永不消费的死类，且无法防开放版+闭合版混用叠加；
        // 互斥检查同时解决自去重与跨方法协作两个问题。
        if (HasOpenGenericPipelineBehaviors(services) || HasClosedGenericPipelineBehaviors(services))
            return services;

        // v25 P3 勘正族 C4：AOT 门禁移至互斥检查之后——原顺序先 ThrowIfAotNotSupported() 再查互斥，
        // 被互斥跳过（已有闭合注册、无需开放泛型，AOT 下合法的用法组合）的调用也会触发
        // AOT 抛异常；互斥先行后，AOT 门禁仅在确定要注册开放泛型时生效。
        ThrowIfAotNotSupported();

        services.AddScoped(typeof(CQRS.IPipelineBehavior<,>), typeof(CQRS.ValidationBehavior<,>));
        services.AddScoped(typeof(CQRS.IPipelineBehavior<,>), typeof(CQRS.LoggingBehavior<,>));
        return services;
    }

    /// <summary>添加常用管道行为（验证 + 日志）— 闭合泛型注册（Native AOT 安全，值类型响应可用）</summary>
    /// <remarks>
    /// 与开放版 <c>AddPalPipelineBehaviors()</c> 的区别：<br/>
    /// - <b>闭合注册</b>（本方法）：注册 <c>IPipelineBehavior&lt;TRequest,TResponse&gt;</c> 的闭合实现，<br/>
    ///   DI 走 <c>TryCreateExact</c> 路径——闭合类型在编译期可见，native code 已生成，<br/>
    ///   <b>不经值类型校验</b>（AotCannotCreateGenericValueType 只发生在开放泛型解析路径）。<br/>
    /// - <b>开放注册</b>（<c>AddPalPipelineBehaviors()</c>）：运行时开放泛型解析，AOT 下值类型响应抛异常。
    /// <para><b>推荐用法</b>：AOT 场景用 <see cref="AddPalCommandHandler{TCommand, TResponse, THandler}"/> /
    /// <see cref="AddPalQueryHandler{TQuery, TResponse, THandler}"/>（内部自动调用本方法闭合注册），
    /// 或为每个命令/查询显式调用本方法。</para>
    /// <para><b>互斥语义</b>：与开放版先到先得——服务集合已存在开放泛型 <c>IPipelineBehavior&lt;,&gt;</c>
    /// 注册（旧代码显式调用开放版）时本方法跳过，避免两种注册叠加导致 behavior 重复执行。
    /// 超时行为注册不计入此互斥判定。</para>
    /// </remarks>
    /// <typeparam name="TRequest">请求类型</typeparam>
    /// <typeparam name="TResponse">响应类型（值类型如 Unit 也可，AOT 安全）</typeparam>
    public static IServiceCollection AddPalPipelineBehaviors<TRequest, TResponse>(this IServiceCollection services)
        where TRequest : CQRS.IRequest<TResponse>
    {
        ArgumentNullException.ThrowIfNull(services);
        EnsureLoggerFacade(services);
        // 互斥：开放泛型注册已存在时跳过闭合注册（先到先得）——
        // 避免 GetServices<IPipelineBehavior<T,R>>() 叠加出 4 个 behavior（验证/日志重复执行）。
        if (HasOpenGenericPipelineBehaviors(services)) return services;

        // TryAddEnumerable：按 ServiceType+ImplementationType 对去重，闭合注册多次调用不重复
        services.TryAddEnumerable(ServiceDescriptor.Scoped<CQRS.IPipelineBehavior<TRequest, TResponse>, CQRS.ValidationBehavior<TRequest, TResponse>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<CQRS.IPipelineBehavior<TRequest, TResponse>, CQRS.LoggingBehavior<TRequest, TResponse>>());
        return services;
    }

    /// <summary>添加请求级超时行为 — 开放泛型注册（仅 JIT / 非 Native AOT 场景）</summary>
    /// <remarks>
    /// 超时只放弃等待，不中断 handler（管道 next 委托不接收 CancellationToken）；
    /// 调用方取消仍按 <see cref="OperationCanceledException"/> 原样透传，只有超时转
    /// <see cref="TimeoutException"/>。默认不注册——超时预算是业务决策，框架不选默认值。
    /// <para><b>与验证/日志正交</b>：本方法不注册也不抑制 <see cref="AddPalPipelineBehaviors(IServiceCollection)"/>；
    /// 互斥检测显式排除本行为（<see cref="IsTimeoutBehavior"/>），两种注册可任意顺序组合。</para>
    /// <para><b>重复调用</b>：超时值后注册覆盖先注册（单例 options 取最后一个）；行为本体按
    /// 「开放/闭合任一形态已存在」去重，不会叠加执行两次。</para>
    /// <para>⚠️ <b>Native AOT 限制</b>：开放泛型注册在 AOT 下对值类型响应抛
    /// <c>AotCannotCreateGenericValueType</c>。AOT 场景请用闭合版
    /// <c>AddPalTimeoutBehavior&lt;TRequest, TResponse&gt;(...)</c>。</para>
    /// </remarks>
    /// <param name="services">服务集合</param>
    /// <param name="timeout">请求级超时预算，必须大于 <see cref="TimeSpan.Zero"/></param>
    public static IServiceCollection AddPalTimeoutBehavior(this IServiceCollection services, TimeSpan timeout)
        => AddPalTimeoutBehavior(services, timeout, scopedHandlerDependencies: false);

    /// <summary>添加请求级超时行为（含 T1-14 的 Scoped 依赖显式确认；见一参重载 remarks）。</summary>
    /// <param name="services">服务集合</param>
    /// <param name="timeout">请求级超时预算，必须大于 <see cref="TimeSpan.Zero"/></param>
    /// <param name="scopedHandlerDependencies">handler 是否依赖 Scoped 服务；<c>true</c> 即禁止组合（抛错）。</param>
    public static IServiceCollection AddPalTimeoutBehavior(
        this IServiceCollection services, TimeSpan timeout, bool scopedHandlerDependencies)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Timeout must be greater than zero.");
        if (scopedHandlerDependencies)
        {
            throw new InvalidOperationException(
                "AddPalTimeoutBehavior is not allowed for handlers that depend on scoped services "
                + "(DbContext/repositories): the request scope is disposed when the timeout returns while the "
                + "handler may still be running in the background. Manage the scope inside the handler, or use "
                + "WaitAsync(timeout) at the call site instead.");
        }

        // T3-12：AOT 门禁只在确实需要开放泛型注册时执行。修前门禁在互斥检查之前，
        // AOT 应用已用闭合重载注册全部超时行为后，再调本方法会被无谓拒绝启动。
        if (!services.Any(IsTimeoutBehavior))
        {
            ThrowIfAotNotSupported();
            services.AddScoped(typeof(CQRS.IPipelineBehavior<,>), typeof(CQRS.TimeoutBehavior<,>));
        }

        // options 每次调用都写入（后注册覆盖），与行为去重分离：改超时值不必先移除行为注册
        services.AddSingleton(new CQRS.PalTimeoutBehaviorOptions(timeout));
        return services;
    }

    /// <summary>添加请求级超时行为 — 闭合泛型注册（Native AOT 安全，值类型响应可用）</summary>
    /// <remarks>
    /// 与开放版的区别仅限注册形态；超时语义、取消分流、去重规则完全相同。
    /// <para><b>先到先得</b>：服务集合已有开放泛型超时注册时本方法跳过行为注册（options 仍更新），
    /// 避免开放 + 闭合叠加导致超时行为执行两次。</para>
    /// </remarks>
    /// <typeparam name="TRequest">请求类型</typeparam>
    /// <typeparam name="TResponse">响应类型（值类型如 Unit 也可，AOT 安全）</typeparam>
    /// <param name="services">服务集合</param>
    /// <param name="timeout">请求级超时预算，必须大于 <see cref="TimeSpan.Zero"/></param>
    public static IServiceCollection AddPalTimeoutBehavior<TRequest, TResponse>(
        this IServiceCollection services, TimeSpan timeout)
        where TRequest : CQRS.IRequest<TResponse>
        => AddPalTimeoutBehavior<TRequest, TResponse>(services, timeout, scopedHandlerDependencies: false);

    /// <summary>添加请求级超时行为（闭合泛型，含 T1-14 的 Scoped 依赖显式确认）。</summary>
    /// <typeparam name="TRequest">请求类型</typeparam>
    /// <typeparam name="TResponse">响应类型</typeparam>
    /// <param name="services">服务集合</param>
    /// <param name="timeout">请求级超时预算，必须大于 <see cref="TimeSpan.Zero"/></param>
    /// <param name="scopedHandlerDependencies">handler 是否依赖 Scoped 服务；<c>true</c> 即禁止组合（抛错）。</param>
    public static IServiceCollection AddPalTimeoutBehavior<TRequest, TResponse>(
        this IServiceCollection services, TimeSpan timeout, bool scopedHandlerDependencies)
        where TRequest : CQRS.IRequest<TResponse>
    {
        ArgumentNullException.ThrowIfNull(services);
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Timeout must be greater than zero.");
        if (scopedHandlerDependencies)
        {
            throw new InvalidOperationException(
                "AddPalTimeoutBehavior is not allowed for handlers that depend on scoped services "
                + "(DbContext/repositories): the request scope is disposed when the timeout returns while the "
                + "handler may still be running in the background. Manage the scope inside the handler, or use "
                + "WaitAsync(timeout) at the call site instead.");
        }

        services.AddSingleton(new CQRS.PalTimeoutBehaviorOptions(timeout));

        // 已存在开放泛型超时注册时跳过闭合注册（开放解析已覆盖本请求类型）
        if (services.Any(sd => sd.ServiceType == typeof(CQRS.IPipelineBehavior<,>) && IsTimeoutBehavior(sd)))
            return services;

        services.TryAddEnumerable(
            ServiceDescriptor.Scoped<CQRS.IPipelineBehavior<TRequest, TResponse>, CQRS.TimeoutBehavior<TRequest, TResponse>>());
        return services;
    }

    /// <summary>
    /// 管道行为的最小日志依赖：<c>AddLogging</c>（提供 <c>ILogger&lt;T&gt;</c>，无 Provider 时零输出）
    /// + <see cref="IPalLogger{T}"/> 门面。与 <see cref="AddPalLogging(IServiceCollection)"/> 的 Provider 配置正交；
    /// TryAdd 语义保证后者先注册时不覆盖。
    /// </summary>
    private static void EnsureLoggerFacade(IServiceCollection services)
    {
        services.AddLogging();
        // 2026-10-21 R7：门面映射统一由 Core 的 PalLoggerRegistration 提供（单一定义点）——
        // Transactions 的组件级入口调用同一方法，避免「单独注册组件时无法解析 IPalLogger<T>」。
        services.EnsurePalLoggerFacade();
    }

    /// <summary>是否已注册开放泛型管道行为（<c>IPipelineBehavior&lt;,&gt;</c> 开放定义）</summary>
    /// <remarks>
    /// 超时行为被排除：它是可选的独立横切件，既不应抑制验证/日志，也不应被它们抑制
    /// （与「用户自定义行为先到先得」不同——那类行为与内置验证/日志存在职责重叠，
    /// 超时与二者正交）。
    /// </remarks>
    private static bool HasOpenGenericPipelineBehaviors(IServiceCollection services)
        => services.Any(sd => sd.ServiceType == typeof(CQRS.IPipelineBehavior<,>) && !IsTimeoutBehavior(sd));

    /// <summary>是否已注册任何闭合管道行为（<c>IPipelineBehavior&lt;,&gt;</c> 闭合实例，排除开放泛型定义）</summary>
    private static bool HasClosedGenericPipelineBehaviors(IServiceCollection services)
        => services.Any(sd => sd.ServiceType.IsGenericType
                              && !sd.ServiceType.IsGenericTypeDefinition
                              && sd.ServiceType.GetGenericTypeDefinition() == typeof(CQRS.IPipelineBehavior<,>)
                              && !IsTimeoutBehavior(sd));

    /// <summary>是否为超时行为注册（开放定义或任一闭合实例）</summary>
    private static bool IsTimeoutBehavior(ServiceDescriptor sd)
        => sd.ImplementationType is { IsGenericType: true } type
           && type.GetGenericTypeDefinition() == typeof(CQRS.TimeoutBehavior<,>);

    /// <summary>Native AOT 检测 — 开放泛型注册在 AOT 下对值类型响应不可用，提前给出清晰错误。</summary>
    /// <exception cref="NotSupportedException">Native AOT 发布时抛出，提示使用闭合注册。</exception>
    private static void ThrowIfAotNotSupported()
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            throw new NotSupportedException(
                "AddPalPipelineBehaviors()（开放泛型注册）在 Native AOT 下对值类型响应（Unit/int/Guid）不可用——" +
                "DI CallSiteFactory 会抛 AotCannotCreateGenericValueType。请改用闭合注册：" +
                "AddPalPipelineBehaviors<TRequest, TResponse>() 或 AddPalCommandHandler<TCommand, TResponse, THandler>() / AddPalQueryHandler<TQuery, TResponse, THandler>()（内部自动闭合注册）。");
        }
    }

    /// <summary>注册 ZLogger + IPalLogger&lt;T&gt; 日志门面（追加语义）。</summary>
    /// <remarks>
    /// v2.0.0 二进制兼容重载（二轮评审 P2-NEW-2）：主签名改为 3 参后，已针对 1 参
    /// <c>AddPalLogging(IServiceCollection)</c> 编译的消费者升级本包会 MissingMethodException——
    /// 本重载委托至主签名，恢复二进制兼容；行为与主签名默认参数一致（追加，不清除）。
    /// 注意：v2.0.0 发布时的旧行为（ClearProviders + SetMinimumLevel(Information)）<b>未</b>
    /// 恢复——独占接管请显式传 <c>clearProviders: true</c>。
    /// </remarks>
    public static IServiceCollection AddPalLogging(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services); // v17 片E 假修勘正
        return services.AddPalLogging(clearProviders: false, minimumLevel: null);
    }

    /// <summary>注册 ZLogger + IPalLogger&lt;T&gt; 日志门面。</summary>
    /// <remarks>
    /// 追加 ZLogger 控制台 JSON Provider 并注册 <see cref="IPalLogger{T}"/> → <see cref="PalLogger{T}"/> 单例适配。<br/>
    /// <b>追加语义（评审 P2-2 修复）</b>：默认<b>不</b>清除用户已配置的日志 Provider、
    /// <b>不</b>覆盖最低级别——旧行为 <c>ClearProviders()</c> 会静默丢弃调用方的全部日志配置，
    /// 属隐式破坏性副作用。如需独占式接管日志管道，传 <paramref name="clearProviders"/>: true；
    /// 如需指定最低级别，传 <paramref name="minimumLevel"/>（未传时不触碰，尊重宿主默认/appsettings）。
    /// <para>
    /// ⚠️ <b>已知可观测变化（二轮评审验证轮）</b>：ASP.NET Core 默认宿主自带 Console
    /// Provider（<c>WebApplication.CreateBuilder</c> 默认添加 Console/Debug/EventSource 等，
    /// 官方文档"Logging providers"节）——追加语义下宿主 plain-text Console 与本方法添加的
    /// ZLoggerConsole JSON 并存，<b>每条日志双份输出</b>。需要单输出时传 <c>clearProviders: true</c>。
    /// <para>
    /// v35 P3 防重：同一 <see cref="IServiceCollection"/> 重复调用本方法为幂等 no-op——
    /// ZLogger provider 只注册一次（哨兵 descriptor 检测）；不同集合（多 Host / 测试各自
    /// 建 host）互不影响，各自正常注册。重复调用时的 <paramref name="clearProviders"/>/
    /// <paramref name="minimumLevel"/> 不再生效（首次配置为准）。
    /// </para>
    /// </remarks>
#pragma warning disable S3427 // 1 参重载为二进制兼容保留（ADR-026），无参调用绑定 1 参重载
    public static IServiceCollection AddPalLogging(
        this IServiceCollection services,
        bool clearProviders = false,
        LogLevel? minimumLevel = null)
#pragma warning restore S3427
    {
        ArgumentNullException.ThrowIfNull(services); // v17 片E 假修勘正（第 9 处守卫）
        // v35 P3 防重：AddZLoggerConsole 非幂等——同一 IServiceCollection 重复调用会注册
        // 第二个 ZLogger provider，每条日志双份输出（区别于上方 remarks 声明的"宿主自带
        // Console 与 ZLogger 并存"——那是不同 provider 共存，这是同 provider 自我重复）。
        // 防重形态：哨兵 descriptor——同一集合二次调用检测到 PalLoggingMarker 即整体幂等
        // 跳过。刻意不用进程级静态 Interlocked 标志位：AddPalLogging 按集合生效（多 Host /
        // 测试各建独立 host 均应获得 ZLogger），静态标志会静默吞掉第二个宿主的注册
        // （测试套件 13 处各自 new ServiceCollection 即此场景）。
        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType == typeof(PalLoggingMarker))
                return services; // 同集合已调用过——幂等跳过，防 ZLogger 双份输出
        }
        services.AddLogging(logging =>
        {
            if (clearProviders)
                logging.ClearProviders();
            if (minimumLevel is { } level)
                logging.SetMinimumLevel(level);
            logging.AddZLoggerConsole(options => options.UseJsonFormatter());
        });
        // 哨兵最后注册——仅当 ZLogger 注册路径完整走完后标记本集合"已处理"
        services.TryAddSingleton<PalLoggingMarker>();
        // v26 P3 声明：开放泛型注册在 AOT 下对值类型 T 解析会抛 AotCannotCreateGenericValueType
        // （同 AddPalPipelineBehaviors 的 ThrowIfAotNotSupported 注释自述机制——DI CallSiteFactory
        // 硬校验，开放泛型 + 值类型实参组合无 native code 可用）。T 惯例为引用类型
        // （logger 类别，如 IPalLogger<LoggingBehavior<,>>），值类型类别无业务意义，
        // 故不设 AOT 门禁仅此声明。
        services.EnsurePalLoggerFacade();
        return services;
    }

    // ═══════════════════════════════════════════════════════════════
    // 显式 Handler 注册 API — AOT 安全，零反射
    // typeof(T) 均为编译时常量，源码生成器自动调用这些方法
    // ═══════════════════════════════════════════════════════════════

    /// <summary>显式注册命令处理器（AOT 安全）</summary>
    /// <typeparam name="TCommand">命令类型</typeparam>
    /// <typeparam name="TResponse">响应类型</typeparam>
    /// <typeparam name="THandler">处理器类型</typeparam>
    /// <remarks>
    /// ITM-167 声明：命令处理器注册刻意使用 <c>TryAddScoped</c>（而非 <c>TryAddEnumerable</c>）——
    /// CQRS 命令/查询按请求类型单一处理器（Dispatcher 按具体 THandler 解析），同一请求的第二个
    /// 不同 THandler 属配置错误；TryAddScoped 保首注册胜出（确定性）。事件处理器
    /// （<see cref="AddPalEventHandler{TEvent,THandler}"/>）语义不同：同一事件允许多个 Handler，
    /// 故用 TryAddEnumerable 按 ServiceType+ImplementationType 对去重。
    /// </remarks>
    public static IServiceCollection AddPalCommandHandler<TCommand, TResponse,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors
            | DynamicallyAccessedMemberTypes.Interfaces)]
    THandler>(this IServiceCollection services)
        where TCommand : CQRS.IRequest<TResponse>
        where THandler : class, CQRS.ICommandHandler<TCommand, TResponse>
    {
        ArgumentNullException.ThrowIfNull(services);

        // 评审 P2-1 修复：自动确保核心注册（AddPalDDD 全 TryAdd，幂等零覆盖）——
        // 漏调 AddPalDDD 时旧实现把错误延迟到首个请求（HandlerRegistrar 缺失 →
        // Freeze 不发生 → 一律 HandlerNotFound 404），现在注册期即完成闭环。
        services.AddPalDDD();

        // ITM-220 修复（三十二轮）：同一命令的不同 Handler 在注册期快速失败——
        // 原实现静默追加 Marker，Dispatcher 后注册者覆盖先注册者（配置错误无诊断）。
        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType == typeof(HandlerMarker)
                && descriptor.ImplementationInstance is HandlerMarker existing
                && existing.RequestType == typeof(TCommand))
            {
                if (existing.HandlerType != typeof(THandler))
                    throw new InvalidOperationException(
                        $"Duplicate handler for {typeof(TCommand).Name}: {existing.HandlerType.Name} and {typeof(THandler).Name}. A request type must have exactly one handler.");
                // v54 P2：ResponseType 纵深防御校验——"同 Handler 跨 command/query 角色"场景
                // 经编译实证不可构造（两个 HandleAsync(TRequest, CT) 签名冲突 CS0111 + DIM 桥接
                // IHandler 无最具体实现 CS8705），本校验防御接口未来演化（如 DIM 形态变化
                // 解除签名冲突）时静默吞注册的回归；当前不可达，代价一次类型比较
                if (existing.ResponseType != typeof(TResponse))
                    throw new InvalidOperationException(
                        $"Handler {typeof(THandler).Name} is already registered for {typeof(TCommand).Name} with response {existing.ResponseType.Name}; cannot re-register with response {typeof(TResponse).Name} (command/query role conflict).");
                return services; // 同一 Handler 同角色重复注册——幂等跳过
            }
        }

        services.TryAddScoped<THandler>();
        services.TryAddScoped<CQRS.ICommandHandler<TCommand, TResponse>, THandler>();
        // 闭合注册内置管道行为（AOT 安全——值类型响应如 Unit 不触发 AotCannotCreateGenericValueType）
        services.AddPalPipelineBehaviors<TCommand, TResponse>();
        // 注册标记：typeof(TCommand) 和 typeof(THandler) 均为编译时常量
        services.AddSingleton(new HandlerMarker(
            requestType: typeof(TCommand),
            handlerType: typeof(THandler),
            responseType: typeof(TResponse),
            executor: CQRS.Dispatcher.ExecutePipelineAsync<TCommand, TResponse, THandler>));
        return services;
    }

    /// <summary>显式注册查询处理器（AOT 安全）</summary>
    /// <typeparam name="TQuery">查询类型</typeparam>
    /// <typeparam name="TResponse">响应类型</typeparam>
    /// <typeparam name="THandler">处理器类型</typeparam>
    /// <remarks>
    /// ITM-167 声明：同 <see cref="AddPalCommandHandler{TCommand,TResponse,THandler}"/>——
    /// 查询处理器按请求类型单一处理器，TryAddScoped 保首注册胜出；多处理器聚合语义
    /// 请用事件处理器注册（TryAddEnumerable）。
    /// </remarks>
    public static IServiceCollection AddPalQueryHandler<TQuery, TResponse,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors
            | DynamicallyAccessedMemberTypes.Interfaces)]
    THandler>(this IServiceCollection services)
        where TQuery : CQRS.IQuery<TResponse>
        where THandler : class, CQRS.IQueryHandler<TQuery, TResponse>
    {
        ArgumentNullException.ThrowIfNull(services);

        // 评审 P2-1 修复：同命令——自动确保核心注册（幂等），消除漏调 AddPalDDD 的 fail-late
        services.AddPalDDD();

        // ITM-220 修复（三十二轮）：同命令——查询的不同 Handler 也注册期快速失败
        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType == typeof(HandlerMarker)
                && descriptor.ImplementationInstance is HandlerMarker existing
                && existing.RequestType == typeof(TQuery))
            {
                if (existing.HandlerType != typeof(THandler))
                    throw new InvalidOperationException(
                        // v53 P3：中性措辞——同一类型同时实现 ICommand 与 IQuery 时，先注册的命令 Handler 被误标为 query handler
                        $"Duplicate handler for {typeof(TQuery).Name}: {existing.HandlerType.Name} and {typeof(THandler).Name}. A request type must have exactly one handler.");
                // v54 P2：ResponseType 纵深防御校验（对称 command 侧，场景实证见 command 侧注释）
                if (existing.ResponseType != typeof(TResponse))
                    throw new InvalidOperationException(
                        $"Handler {typeof(THandler).Name} is already registered for {typeof(TQuery).Name} with response {existing.ResponseType.Name}; cannot re-register with response {typeof(TResponse).Name} (command/query role conflict).");
                return services; // 同一 Handler 同角色重复注册——幂等跳过
            }
        }

        services.TryAddScoped<THandler>();
        services.TryAddScoped<CQRS.IQueryHandler<TQuery, TResponse>, THandler>();
        // 闭合注册内置管道行为（AOT 安全——值类型响应如 int/Guid 不触发 AotCannotCreateGenericValueType）
        services.AddPalPipelineBehaviors<TQuery, TResponse>();
        services.AddSingleton(new HandlerMarker(
            requestType: typeof(TQuery),
            handlerType: typeof(THandler),
            responseType: typeof(TResponse),
            executor: CQRS.Dispatcher.ExecutePipelineAsync<TQuery, TResponse, THandler>));
        return services;
    }

    /// <summary>显式注册流式查询处理器（AOT 安全，ADR-030 D7）</summary>
    /// <typeparam name="TQuery">流式查询类型</typeparam>
    /// <typeparam name="TItem">流元素类型</typeparam>
    /// <typeparam name="THandler">处理器类型</typeparam>
    /// <remarks>
    /// 与 <see cref="AddPalCommandHandler{TCommand,TResponse,THandler}"/> /
    /// <see cref="AddPalQueryHandler{TQuery,TResponse,THandler}"/> 的差异：流式查询
    /// <b>不经 Dispatcher</b>（ADR-030 D1 独立读形态）——不注册 HandlerMarker、不注册
    /// 管道行为；流式端点到请求作用域解析 handler 并在端点执行期内枚举（D2）。
    /// <para>ITM-220 同族裁决：同一 (TQuery, TItem) 注册两个不同 THandler 属配置错误，
    /// 注册期快速失败——静默覆盖会让后注册者顶替先注册者且无诊断。检测面为
    /// <c>IStreamQueryHandler&lt;,&gt;</c> 服务描述符（含手动 AddScoped 注册，
    /// 比命令/查询的 HandlerMarker 哨兵更宽）。</para>
    /// <para>自动 <see cref="AddPalDDD"/>（幂等）：漏调时注册期即补齐请求作用域基础设施。</para>
    /// </remarks>
    public static IServiceCollection AddPalStreamQueryHandler<TQuery, TItem,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors
            | DynamicallyAccessedMemberTypes.Interfaces)]
    THandler>(this IServiceCollection services)
        where TQuery : CQRS.IStreamQuery<TItem>
        where THandler : class, CQRS.IStreamQueryHandler<TQuery, TItem>
    {
        ArgumentNullException.ThrowIfNull(services);

        // 评审 P2-1 同族：自动确保核心注册（AddPalDDD 全 TryAdd，幂等零覆盖）
        services.AddPalDDD();

        // ITM-220 同族：同一 (TQuery, TItem) 的两个不同 THandler 注册期快速失败。
        // 形态：扫描已注册的 IStreamQueryHandler<,> 闭合服务描述符，比对泛型实参。
        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType is not { IsGenericType: true } serviceType)
                continue;
            if (serviceType.GetGenericTypeDefinition() != typeof(CQRS.IStreamQueryHandler<,>))
                continue;
            var args = serviceType.GetGenericArguments();
            if (args[0] != typeof(TQuery) || args[1] != typeof(TItem))
                continue;

            if (descriptor.ImplementationType != typeof(THandler))
            {
                var existingName = descriptor.ImplementationType?.Name
                    ?? descriptor.ImplementationInstance?.GetType().Name
                    ?? "(factory registration)";
                throw new InvalidOperationException(
                    $"Duplicate stream query handler for {typeof(TQuery).Name}: {existingName} and {typeof(THandler).Name}. A stream query type must have exactly one handler.");
            }
            return services; // 同一 Handler 同查询重复注册——幂等跳过
        }

        services.TryAddScoped<THandler>();
        services.TryAddScoped<CQRS.IStreamQueryHandler<TQuery, TItem>, THandler>();
        return services;
    }

    /// <summary>显式注册领域事件处理器（AOT 安全）</summary>
    /// <remarks>事件处理器默认注册为 Scoped，允许处理器安全依赖仓储、DbContext 或 Unit of Work。</remarks>
    /// <typeparam name="TEvent">领域事件类型</typeparam>
    /// <typeparam name="THandler">处理器类型</typeparam>
    public static IServiceCollection AddPalEventHandler<TEvent,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    THandler>(this IServiceCollection services)
        where TEvent : Core.DomainEvent
        where THandler : class, Message.IEventHandler<TEvent>
    {
        ArgumentNullException.ThrowIfNull(services);
        // v22 E-2：对齐 Command/Query 的 P2-1 修复——自动补核心注册（幂等）
        services.AddPalDDD();
        // P3 修复（八轮评审）→ P1 修正（十七轮）：八轮把三个注册统一 TryAddScoped 防重，
        // 但 TryAdd 按 ServiceType 去重——同事件第二个不同 THandler 的接口注册被静默吞掉
        // （运行探针实证 GetServices<IEventHandler<T>> 只剩首个 handler，破坏注释自述的
        // IEnumerable 聚合语义；PD19 变体：修复时未枚举多 handler 场景）。
        // 正确形态：接口注册用 TryAddEnumerable（按 ServiceType+ImplementationType 对去重——
        // 同 handler 双调仍防重、不同 handler 均保留）；具体注册保持 TryAddScoped。
        services.TryAddScoped<THandler>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Message.IEventHandler<TEvent>, THandler>());
        // R22（2026-12-15 评审）：注册到非泛型接口以便 IterativeDomainEventDispatcher 聚合时
        // 必须保留显式注册的事件类型。修前直接注册 THandler——当 THandler 实现的是逆变基类
        // 接口（如 IEventHandler<DomainEvent>）时，IEventHandler.EventType 暴露的是实现形参
        // DomainEvent，派发器按精确运行时类型键查 Paid 恒不命中（0 次调用）。适配器以显式
        // TEvent 作为 EventType 并把调用转换为闭合泛型调用，精确匹配语义保持不变（未显式
        // 订阅的派生类型不广播）。
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Message.IEventHandler, ExplicitEventHandlerAdapter<TEvent, THandler>>());
        // D4（2026-12-15 评审）：启动期闭合工厂（单例元数据，不持有处理器实例）——
        // 派发器按显式 TEvent 精确索引，只在当前作用域解析命中的 Scoped 处理器。
        services.TryAddEnumerable(ServiceDescriptor.Singleton<
            Message.IDomainEventHandlerFactory, ClosedDomainEventHandlerFactory<TEvent, THandler>>());
        return services;
    }
}

/// <summary>
/// D4（2026-12-15 评审）：闭合领域事件工厂——单例元数据按显式 <typeparamref name="TEvent"/>
/// 索引，调用时在当前作用域解析命中的 <typeparamref name="THandler"/> 并做闭合泛型调用。
/// 不持有处理器实例，Scoped 处理器生命周期与直接解析一致（AOT 安全，零反射）。
/// </summary>
internal sealed class ClosedDomainEventHandlerFactory<TEvent,
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
THandler> : Message.IDomainEventHandlerFactory
    where TEvent : Core.DomainEvent
    where THandler : class, Message.IEventHandler<TEvent>
{
    public Type EventType => typeof(TEvent);

    public ValueTask HandleAsync(IServiceProvider services, Core.DomainEvent @event, CancellationToken ct)
    {
        var handler = (THandler?)services.GetService(typeof(THandler))
            ?? throw new InvalidOperationException(
                $"Domain event handler '{typeof(THandler).FullName}' for '{typeof(TEvent).Name}' could not be resolved from the current scope.");
        return handler.HandleAsync((TEvent)@event, ct);
    }
}

/// <summary>
/// D4 兼容探针：判断用户是否手工注册了非泛型 <see cref="Message.IEventHandler"/>（框架显式注册
/// 的适配器除外）。手工注册存在时派发器走原聚合路径以保持全部既有语义；否则走闭合工厂索引。
/// </summary>
internal sealed class ManualEventHandlerRegistrationProbe(IServiceCollection services)
{
    private readonly Lazy<bool> _hasManualRegistrations = new(
        () => services.Any(IsManualEventHandlerDescriptor),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public bool HasManualRegistrations => _hasManualRegistrations.Value;

    private static bool IsManualEventHandlerDescriptor(ServiceDescriptor descriptor)
        => descriptor.ServiceType == typeof(Message.IEventHandler)
           && !(descriptor.ImplementationType is { IsGenericType: true } implementationType
                && implementationType.GetGenericTypeDefinition() == typeof(ExplicitEventHandlerAdapter<,>));
}

/// <summary>
/// R22（2026-12-15 评审）：显式领域事件注册适配器——把非泛型 <see cref="Message.IEventHandler"/>
/// 聚合项的 <see cref="Message.IEventHandler.EventType"/> 固定为显式注册的 <typeparamref name="TEvent"/>，
/// 调用转发到闭合泛型接口（AOT 安全，零反射）。同 scope 内解析到经 DI 注册的同一 <typeparamref name="THandler"/> 实例。
/// </summary>
internal sealed class ExplicitEventHandlerAdapter<TEvent,
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
THandler> : Message.IEventHandler
    where TEvent : Core.DomainEvent
    where THandler : class, Message.IEventHandler<TEvent>
{
    private readonly THandler _inner;

    public ExplicitEventHandlerAdapter(THandler inner)
        => _inner = inner;

    public ValueTask HandleAsync(Core.DomainEvent @event, CancellationToken ct)
        => ((Message.IEventHandler<TEvent>)_inner).HandleAsync((TEvent)@event, ct);

    public Type EventType => typeof(TEvent);
}

// ═══════════════════════════════════════════════════════════════
// 内部类型：Handler 标记收集器 + 启动注册器
// ═══════════════════════════════════════════════════════════════

/// <summary>Handler 类型映射标记 — 启动时由 HandlerRegistrar 消费</summary>
internal sealed class HandlerMarker
{
    public Type RequestType { get; }

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)]
    public Type HandlerType { get; }

    public Type ResponseType { get; }

    public CQRS.RequestExecutor Executor { get; }

    public HandlerMarker(
        Type requestType,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type handlerType,
        Type responseType,
        CQRS.RequestExecutor executor)
    {
        RequestType = requestType;
        HandlerType = handlerType;
        ResponseType = responseType;
        Executor = executor;
    }
}

/// <summary>收集所有通过显式 API 注册的 Handler 标记 — 构造函数注入聚合所有标记</summary>
internal sealed class HandlerCollector
{
    public ImmutableArray<HandlerMarker> Markers { get; }

    public HandlerCollector(IEnumerable<HandlerMarker> markers)
    {
        // v27 P3（v26 M2 批次漏网）：全仓构造守卫——同文件姊妹 HandlerRegistrar 构造函数已有，本构造补齐
        //（2026-10-21：移除行号引用，原 :391 已漂移 105 行）
        ArgumentNullException.ThrowIfNull(markers);
        Markers = markers.ToImmutableArray();
    }
}

/// <summary>启动时注册 Handler 到 Dispatcher — 零反射，仅消费编译时已知的类型标记</summary>
/// <remarks>
/// ⚠️ 本注册器是 <c>IHostedService</c>——仅在 IHost 宿主（HostBuilder/WebApplicationBuilder）
/// 启动时执行。纯 <c>BuildServiceProvider()</c> 场景（单元测试/控制台工具）IHostedService
/// 不会运行：Dispatcher 不 Freeze、Marker 不消费，<c>SendAsync</c> 将抛 HandlerNotFound。
/// 此类场景请改用 IHost 宿主，或手动解析 HandlerCollector 并调用 Dispatcher.Register/Freeze。
/// </remarks>
internal sealed class HandlerRegistrar : IHostedService
{
    private readonly CQRS.Dispatcher _dispatcher;
    private readonly HandlerCollector _collector;

    public HandlerRegistrar(
        CQRS.Dispatcher dispatcher,
        HandlerCollector collector,
        Message.DomainEventHandlerFactoryRegistry eventHandlerRegistry)
    {
        ArgumentNullException.ThrowIfNull(dispatcher); // v26 P3（ITM-284 对齐）：全仓构造守卫
        ArgumentNullException.ThrowIfNull(collector);
        ArgumentNullException.ThrowIfNull(eventHandlerRegistry);
        _dispatcher = dispatcher;
        _collector = collector;
        // 启动期强制构造闭合工厂索引（索引本身为元数据，不解析任何 Scoped 处理器）。
        _ = eventHandlerRegistry;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var marker in _collector.Markers)
        {
            _dispatcher.Register(marker.RequestType, marker.HandlerType, marker.ResponseType, marker.Executor);
        }

        _dispatcher.Freeze();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// v35 P3：<see cref="ServiceRegistration.AddPalLogging(Microsoft.Extensions.DependencyInjection.IServiceCollection, bool, Microsoft.Extensions.Logging.LogLevel?)"/> 防重哨兵——仅作
/// ServiceDescriptor 标记（同集合二次调用据此幂等跳过 ZLogger 注册），无运行时行为。
/// internal + 无依赖，不影响容器解析。
/// </summary>
#pragma warning disable S2094 // 哨兵标记类型（ServiceDescriptor 识别用，无运行时行为）
internal sealed class PalLoggingMarker
{
}
#pragma warning restore S2094

/// <summary>
/// 惰性处理器源（P1，2026-11-26 性能轮）——首次枚举时才向容器解析
/// <see cref="Message.IEventHandler"/> 集合，避免「解析分发器即构造全部处理器」。
/// </summary>
/// <remarks>
/// <see cref="Message.IterativeDomainEventDispatcher"/> 在首次派发时把本序列分组冻结一次
/// （<c>GetHandlers</c>），因此解析只发生一次；未派发事件的 scope 一次都不解析。
/// 与直接注入 <c>IEnumerable&lt;IEventHandler&gt;</c> 的区别仅在于时机，枚举语义不变。
/// </remarks>
internal sealed class LazyEventHandlers(IServiceProvider services) : IEnumerable<Message.IEventHandler>
{
    public IEnumerator<Message.IEventHandler> GetEnumerator()
        => services.GetServices<Message.IEventHandler>().GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
