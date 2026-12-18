using Microsoft.Extensions.DependencyInjection;
using PalDDD.Core;
using PalDDD.Core.Logging;

namespace PalDDD.CQRS.Tests;

// ─── 测试用命令/查询模型 ───

public sealed record CreateOrderCommand(string CustomerName, decimal Amount) : ICommand<Guid>;

public sealed record GetOrderQuery(Guid OrderId) : IQuery<string>;

public sealed record DeleteOrderCommand(Guid OrderId) : ICommand;

// ─── 测试用 Handler ───

public sealed class CreateOrderHandler : ICommandHandler<CreateOrderCommand, Guid>
{
    public ValueTask<Guid> HandleAsync(CreateOrderCommand command, CancellationToken ct)
        => new(Guid.NewGuid());
}

public sealed class GetOrderHandler : IQueryHandler<GetOrderQuery, string>
{
    public ValueTask<string> HandleAsync(GetOrderQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        return new($"Order:{query.OrderId}");
    }
}

public sealed class DeleteOrderHandler : ICommandHandler<DeleteOrderCommand, Unit>
{
    public int HandleCount { get; private set; }

    public ValueTask<Unit> HandleAsync(DeleteOrderCommand command, CancellationToken ct)
    {
        HandleCount++;
        return ValueTask.FromResult(new Unit());
    }
}

public sealed class CancellableHandler : ICommandHandler<CreateOrderCommand, Guid>
{
    public async ValueTask<Guid> HandleAsync(CreateOrderCommand command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await Task.Delay(100, ct);
        return Guid.NewGuid();
    }
}

// ─── DIM 桥接测试 ───

public sealed class DimBridgeTests
{
    [Test]
    public async Task CommandHandler_NonGenericBridge()
    {
        var handler = new CreateOrderHandler();
        var cmd = new CreateOrderCommand("Test", 100m);

        var result = await ((IHandler)handler).HandleAsync(cmd, CancellationToken.None);

        await Assert.That(result).IsNotNull();
        await Assert.That(result).IsTypeOf<Guid>();
    }

    [Test]
    public async Task QueryHandler_NonGenericBridge()
    {
        var handler = new GetOrderHandler();
        var query = new GetOrderQuery(Guid.NewGuid());
        var result = await ((IHandler)handler).HandleAsync(query, CancellationToken.None);

        await Assert.That(result).IsEqualTo($"Order:{query.OrderId}");
    }

    [Test]
    public async Task VoidCommandHandler_NonGenericBridge_ReturnsUnit()
    {
        var handler = new DeleteOrderHandler();
        var cmd = new DeleteOrderCommand(Guid.NewGuid());

        var result = await ((IHandler)handler).HandleAsync(cmd, CancellationToken.None);

        await Assert.That(result).IsTypeOf<Unit>();
    }
}

// ─── 请求接口测试 ───

public sealed class RequestInterfaceTests
{
    [Test]
    public async Task Command_ImplementsIRequestOfGuid()
    {
        // 反射验证接口契约（比 IsNotNull 恒真断言更有意义——验证继承关系而非对象非空）
        var implements = typeof(CreateOrderCommand).GetInterfaces()
            .Contains(typeof(IRequest<Guid>));
        await Assert.That(implements).IsTrue();
    }

    [Test]
    public async Task Query_ImplementsIRequestOfString()
    {
        var implements = typeof(GetOrderQuery).GetInterfaces()
            .Contains(typeof(IRequest<string>));
        await Assert.That(implements).IsTrue();
    }

    [Test]
    public async Task ICommand_ImplementsIRequestOfUnit()
    {
        var implements = typeof(DeleteOrderCommand).GetInterfaces()
            .Contains(typeof(IRequest<Unit>));
        await Assert.That(implements).IsTrue();
    }

    [Test]
    public async Task AllRequests_ImplementIBaseRequest()
    {
        await Assert.That(typeof(CreateOrderCommand).GetInterfaces().Contains(typeof(IBaseRequest))).IsTrue();
        await Assert.That(typeof(GetOrderQuery).GetInterfaces().Contains(typeof(IBaseRequest))).IsTrue();
        await Assert.That(typeof(DeleteOrderCommand).GetInterfaces().Contains(typeof(IBaseRequest))).IsTrue();
    }
}

// ─── 验证异常测试 ───

public sealed class PalValidationExceptionTests
{
    [Test]
    public async Task DefaultConstructor_HasEmptyErrors()
    {
        var ex = new PalValidationException();
        await Assert.That(ex!.Errors).IsEmpty();
        await Assert.That(ex!.Message).Contains("Validation failed");
    }

    [Test]
    public async Task MessageConstructor_HasEmptyErrors()
    {
        var ex = new PalValidationException("Custom message");
        await Assert.That(ex!.Errors).IsEmpty();
        await Assert.That(ex!.Message).IsEqualTo("Custom message");
    }

    [Test]
    public async Task InnerExceptionConstructor_PreservesInnerException()
    {
        var inner = new InvalidOperationException("inner");
        var ex = new PalValidationException("Outer", inner);
        await Assert.That(ex.InnerException).IsSameReferenceAs(inner);
    }

    [Test]
    public async Task ErrorsConstructor_PopulatesErrors()
    {
        var errors = new List<PalValidationError>
        {
            new("Name", "Required"),
            new("Age", "Must be positive")
        };
        var ex = new PalValidationException([.. errors]);
        await Assert.That(ex!.Errors.Length).IsEqualTo(2);
        await Assert.That(ex!.Errors[0].PropertyName).Contains("Name");
        await Assert.That(ex!.Errors[1].PropertyName).Contains("Age");
    }

    [Test]
    public async Task SingleErrorConstructor_ContainsSingleError()
    {
        var ex = new PalValidationException("Email", "Invalid format");
        await Assert.That(ex!.Errors).Count().IsEqualTo(1);
        await Assert.That(ex!.Errors[0].PropertyName).IsEqualTo("Email");
        await Assert.That(ex!.Errors[0].Message).IsEqualTo("Invalid format");
    }
}

// ─── 分发器测试 ───

public sealed class DispatcherTests
{
    private static ServiceProvider CreateProvider(
        Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<CreateOrderHandler>();
        services.AddSingleton<GetOrderHandler>();
        services.AddSingleton<DeleteOrderHandler>();
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    [Test]
    public async Task Register_LowLevelNoScope_WithoutRootProvider_ThrowsAtRegistration()
    {
        // R12 C-16 回归锁：手构 Dispatcher 未提供根容器时，needsScope:false 的注册
        // 原会在首个请求抛 NRE；现于注册期给出可操作异常。
        var sp = CreateProvider();
        var dispatcher = new Dispatcher(sp.GetRequiredService<IServiceScopeFactory>());

        await Assert.That(() => dispatcher.Register(
                typeof(CreateOrderCommand),
                typeof(CreateOrderHandler),
                typeof(Guid),
                static (_, _, _) => ValueTask.FromResult<object?>(Guid.Empty),
                needsScope: false))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task SendAsync_WithResponse_ReturnsCorrectType()
    {
        var sp = CreateProvider();
        var dispatcher = new Dispatcher(sp.GetRequiredService<IServiceScopeFactory>());
        dispatcher.Register<CreateOrderCommand, Guid, CreateOrderHandler>();

        var result = await dispatcher.SendAsync(new CreateOrderCommand("Test", 100m));

        await Assert.That(result).IsNotEqualTo(Guid.Empty);
    }

    [Test]
    public async Task SendAsync_VoidCommand_CompletesSuccessfully()
    {
        var sp = CreateProvider();
        var dispatcher = new Dispatcher(sp.GetRequiredService<IServiceScopeFactory>());
        dispatcher.Register<DeleteOrderCommand, Unit, DeleteOrderHandler>();

        await dispatcher.SendAsync(new DeleteOrderCommand(Guid.NewGuid()));

        var handler = sp.GetRequiredService<DeleteOrderHandler>();
        await Assert.That(handler.HandleCount).IsEqualTo(1);
    }

    [Test]
    public async Task QueryAsync_ReturnsResult()
    {
        var sp = CreateProvider();
        var dispatcher = new Dispatcher(sp.GetRequiredService<IServiceScopeFactory>());
        dispatcher.Register<GetOrderQuery, string, GetOrderHandler>();
        var orderId = Guid.NewGuid();

        var result = await dispatcher.QueryAsync(new GetOrderQuery(orderId));

        await Assert.That(result).IsEqualTo($"Order:{orderId}");
    }

    // v4.0 ①（ADR-026）：实例注册路径——免 per-request scope 派发的行为锁定
    [Test]
    public async Task InstanceRegistration_ZeroBehavior_ReturnsResult()
    {
        var sp = CreateProvider();
        var dispatcher = new Dispatcher(sp.GetRequiredService<IServiceScopeFactory>(), sp);
        dispatcher.Register<CreateOrderCommand, Guid, CreateOrderHandler>(
            sp.GetRequiredService<CreateOrderHandler>());

        var result = await dispatcher.SendAsync(new CreateOrderCommand("Instance", 50m));

        await Assert.That(result).IsNotEqualTo(Guid.Empty);
    }

    [Test]
    public async Task InstanceRegistration_DoesNotCreateScope()
    {
        // scope 计数锁定：DI 注册形态派发创建 1 个 scope；实例注册派发零 scope 创建。
        // 拦截在根 provider 层（MS DI 的 IServiceScopeFactory 是引擎服务，用户注册无法
        // 覆盖——scope-probe 实证 resolved!=注册实例，故经 IServiceProvider 包装拦截）
        var services = new ServiceCollection();
        services.AddSingleton<CreateOrderHandler>();
        services.AddSingleton<DeleteOrderHandler>();
        var sp = services.BuildServiceProvider();
        var root = new CountingScopeRoot(sp);
        var dispatcher = new Dispatcher(root.Proxy, root);
        dispatcher.Register<CreateOrderCommand, Guid, CreateOrderHandler>(
            sp.GetRequiredService<CreateOrderHandler>());
        dispatcher.Register<DeleteOrderCommand, Unit, DeleteOrderHandler>();

        await dispatcher.SendAsync(new DeleteOrderCommand(Guid.NewGuid()));
        await Assert.That(root.Proxy.ScopeCount).IsEqualTo(1);

        await dispatcher.SendAsync(new CreateOrderCommand("Instance", 1m));
        await Assert.That(root.Proxy.ScopeCount).IsEqualTo(1);
    }

    [Test]
    public async Task DIHandler_WithRequestServices_ReusesCallerScope()
    {
        var services = new ServiceCollection();
        services.AddScoped<CreateOrderHandler>();
        var sp = services.BuildServiceProvider();
        var root = new CountingScopeRoot(sp);
        var dispatcher = new Dispatcher(root.Proxy, root);
        dispatcher.Register<CreateOrderCommand, Guid, CreateOrderHandler>();

        using var requestScope = sp.CreateScope();
        var result = await dispatcher.SendAsync(
            new CreateOrderCommand("Scoped", 1m), requestScope.ServiceProvider);

        await Assert.That(result).IsNotEqualTo(Guid.Empty);
        // 端点传入的请求作用域被直接复用：不创建第二层 scope（原路径 +1）。
        await Assert.That(root.Proxy.ScopeCount).IsEqualTo(0);
    }

    [Test]
    public async Task InstanceRegistration_RootSingletonBehavior_Applies()
    {
        // 契约锁定：行为以单例注册于根容器时在实例路径生效（根容器解析语义）
        var behavior = new PipelineBehaviorTests.CountingBehavior<CreateOrderCommand, Guid>();
        var services = new ServiceCollection();
        services.AddSingleton<CreateOrderHandler>();
        services.AddSingleton(behavior);
        services.AddSingleton<IPipelineBehavior<CreateOrderCommand, Guid>>(behavior);
        var sp = services.BuildServiceProvider();
        var dispatcher = new Dispatcher(sp.GetRequiredService<IServiceScopeFactory>(), sp);
        dispatcher.Register<CreateOrderCommand, Guid, CreateOrderHandler>(
            sp.GetRequiredService<CreateOrderHandler>());

        await dispatcher.SendAsync(new CreateOrderCommand("WithBehavior", 1m));

        await Assert.That(behavior.BeforeCount).IsEqualTo(1);
    }

    [Test]
    public async Task InstanceRegistration_WithoutRootCtor_Throws()
    {
        var sp = CreateProvider();
        var dispatcher = new Dispatcher(sp.GetRequiredService<IServiceScopeFactory>());

        _ = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            dispatcher.Register<CreateOrderCommand, Guid, CreateOrderHandler>(
                sp.GetRequiredService<CreateOrderHandler>()));
    }

    /// <summary>v4.0 ①：scope 创建计数夹具——根 provider 包装层拦截 IServiceScopeFactory
    ///（引擎服务不可经用户注册覆盖，探针实证）；仅测试锁定用。</summary>
    public sealed class CountingScopeRoot(IServiceProvider inner) : IServiceProvider
    {
        public CountingScopeFactoryProxy Proxy { get; } = new(inner.GetRequiredService<IServiceScopeFactory>());

        public object? GetService(Type serviceType)
            => serviceType == typeof(IServiceScopeFactory) ? Proxy : inner.GetService(serviceType);
    }

    /// <summary>v4.0 ①：scope 创建计数代理（仅测试锁定用——DI 形态派发创建 scope，实例路径不创建）。</summary>
    public sealed class CountingScopeFactoryProxy(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        public int ScopeCount { get; private set; }

        public IServiceScope CreateScope()
        {
            ScopeCount++;
            return inner.CreateScope();
        }
    }

    [Test]
    public async Task UnregisteredRequest_ThrowsInvalidOperation()
    {
        var sp = CreateProvider();
        var dispatcher = new Dispatcher(sp.GetRequiredService<IServiceScopeFactory>());

        var ex = await Assert.That(() => dispatcher.SendAsync(new CreateOrderCommand("X", 0)).AsTask())
            .Throws<HandlerNotFoundException>();

        await Assert.That(ex!.Message).Contains("未找到请求类型");
        await Assert.That(ex!.Message).Contains(nameof(CreateOrderCommand));
        await Assert.That(ex.RequestType).IsEqualTo(typeof(CreateOrderCommand));
    }

    [Test]
    public async Task SendAsync_BeforeAnyRegistration_DoesNotFreezeEmptyRegistry()
    {
        // v29 P2 探针：用户 HostedService 先于 HandlerRegistrar 启动（IHostedService 按
        // 注册顺序执行 StartAsync）时发命令——修复前隐式冻结空表并清空 _entries，
        // Registrar 随后 Register 抛 ObjectDisposedException 使 host 启动崩溃；
        // 修复后空注册表不冻结，注册照常可用
        var sp = CreateProvider();
        var dispatcher = new Dispatcher(sp.GetRequiredService<IServiceScopeFactory>());

        await Assert.That(() => dispatcher.SendAsync(new CreateOrderCommand("X", 1)).AsTask())
            .Throws<HandlerNotFoundException>();

        // 未冻结证据：注册不抛 ODE，且注册后的派发可达
        dispatcher.Register<CreateOrderCommand, Guid, CreateOrderHandler>();
        var result = await dispatcher.SendAsync(new CreateOrderCommand("X", 1));
        await Assert.That(result).IsNotEqualTo(Guid.Empty);
    }

    [Test]
    public async Task Register_AfterFrozen_ThrowsObjectDisposedException()
    {
        // v53 P2（F 片 PD29）：ITM-182 冻结守卫锁定——此前零测试覆盖（守卫可被无声移除）
        var sp = CreateProvider();
        var dispatcher = new Dispatcher(sp.GetRequiredService<IServiceScopeFactory>());
        dispatcher.Register<CreateOrderCommand, Guid, CreateOrderHandler>();

        // 触发隐式冻结（首次派发）
        _ = await dispatcher.SendAsync(new CreateOrderCommand("X", 1));

        // 冻结后注册必须 ODE（不可变语义，ITM-027/182）
        await Assert.That(() => dispatcher.Register<CreateOrderCommand, Guid, CreateOrderHandler>())
            .Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task SendAsync_PassesCancellationToken_ToHandler()
    {
        // ITM-285（R45）：原断言仅 IsNotEqualTo(Empty)——Dispatcher 吞 token 换 None 也绿。
        // 改探针 handler 记录收到的 token，断言同一引用（真实验证传递）。
        // ITM-285：探针 handler 以 Singleton 实例注册进容器，Register 无参泛型由容器解析
        var handler = new CapturingCtHandler();
        var sp = CreateProvider(services => services.AddSingleton(handler));
        var dispatcher = new Dispatcher(sp.GetRequiredService<IServiceScopeFactory>());
        dispatcher.Register<CreateOrderCommand, Guid, CapturingCtHandler>();

        using var cts = new CancellationTokenSource();
        await dispatcher.SendAsync(new CreateOrderCommand("Test", 100m), cts.Token);

        await Assert.That(handler.ReceivedToken).IsNotNull();
        await Assert.That(handler.ReceivedToken!.Value.Equals(cts.Token)).IsTrue();
    }

    [Test]
    public async Task SendAsync_ShouldCancel_WhenTokenCancelled()
    {
        var services = new ServiceCollection();
        services.AddSingleton<CancellableHandler>();
        var sp = services.BuildServiceProvider();

        var dispatcher = new Dispatcher(sp.GetRequiredService<IServiceScopeFactory>());
        dispatcher.Register<CreateOrderCommand, Guid, CancellableHandler>();

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.That(() => dispatcher.SendAsync(new CreateOrderCommand("X", 0), cts.Token).AsTask())
            .Throws<OperationCanceledException>();
    }

    /// <summary>ITM-285：记录收到的 CancellationToken 的探针 handler。</summary>
    internal sealed class CapturingCtHandler : ICommandHandler<CreateOrderCommand, Guid>
    {
        public CancellationToken? ReceivedToken { get; private set; }
        public ValueTask<Guid> HandleAsync(CreateOrderCommand command, CancellationToken ct)
        {
            ReceivedToken = ct;
            return ValueTask.FromResult(Guid.NewGuid());
        }
    }
}

// ─── 管道行为测试 ───

public sealed class PipelineBehaviorTests
{
    // ─── 验证行为测试 ───

    public sealed class AlwaysValidValidator : IPalValidator<CreateOrderCommand>
    {
        public PalValidationResult Validate(CreateOrderCommand instance) => PalValidationResult.Success();
    }

    public sealed class AlwaysInvalidValidator : IPalValidator<CreateOrderCommand>
    {
        public PalValidationResult Validate(CreateOrderCommand instance)
            => PalValidationResult.Failed("CustomerName", "Required");
    }

    public sealed class DefaultReturningValidator : IPalValidator<CreateOrderCommand>
    {
        // v25 P2-2 场景：病态但真实的验证器（如逻辑分支遗漏 return 值）——
        // default(PalValidationResult) = IsValid false + Errors default
        public PalValidationResult Validate(CreateOrderCommand instance) => default;
    }

    [Test]
    public async Task ValidationBehavior_DefaultResult_ThrowsInsteadOfSilentPass()
    {
        // v25 P2-2 探针：IsValid=false 是验证器明确表达的失败判定——default 结果
        // （IsValid=false + Errors=default）旧行为 continue 吞掉失败事实静默放行，
        // 验证拦截被绕过（next 直接执行）；正确行为是占位错误 fail-fast
        var services = new ServiceCollection();
        services.AddSingleton<IPalValidator<CreateOrderCommand>, DefaultReturningValidator>();
        var sp = services.BuildServiceProvider();

        var behavior = new ValidationBehavior<CreateOrderCommand, Guid>(
            sp.GetServices<IPalValidator<CreateOrderCommand>>());

        var cmd = new CreateOrderCommand("Test", 100m);
        var nextCalled = false;

        await Assert.That(() => behavior.HandleAsync(cmd, CancellationToken.None,
            () => { nextCalled = true; return new ValueTask<Guid>(Guid.NewGuid()); }).AsTask())
            .Throws<PalValidationException>();

        await Assert.That(nextCalled).IsFalse();
    }

    [Test]
    public async Task ValidationBehavior_ValidRequest_Passes()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IPalValidator<CreateOrderCommand>, AlwaysValidValidator>();
        services.AddSingleton<CreateOrderHandler>();
        var sp = services.BuildServiceProvider();

        var behavior = new ValidationBehavior<CreateOrderCommand, Guid>(
            sp.GetServices<IPalValidator<CreateOrderCommand>>());

        var cmd = new CreateOrderCommand("Test", 100m);
        var handler = sp.GetRequiredService<CreateOrderHandler>();

        var result = await behavior.HandleAsync(cmd, CancellationToken.None,
            () => handler.HandleAsync(cmd, CancellationToken.None));

        await Assert.That(result).IsNotEqualTo(Guid.Empty);
    }

    [Test]
    public async Task ValidationBehavior_InvalidRequest_ThrowsValidationException()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IPalValidator<CreateOrderCommand>, AlwaysInvalidValidator>();
        var sp = services.BuildServiceProvider();

        var behavior = new ValidationBehavior<CreateOrderCommand, Guid>(
            sp.GetServices<IPalValidator<CreateOrderCommand>>());

        var cmd = new CreateOrderCommand("Test", 100m);

        var ex = await Assert.That(() => behavior.HandleAsync(cmd, CancellationToken.None,
            () => new ValueTask<Guid>(Guid.NewGuid())).AsTask()).Throws<PalValidationException>();

        await Assert.That(ex!.Errors).Count().IsEqualTo(1);
    }

    // ─── 日志行为测试 ───

    [Test]
    public async Task LoggingBehavior_PropagatesHandlerException()
    {
        // 测试日志行为在底层 Handler 抛异常时正确传播
        var behavior = new LoggingBehavior<CreateOrderCommand, Guid>(
            NullPalLogger<LoggingBehavior<CreateOrderCommand, Guid>>.Instance);

        var cmd = new CreateOrderCommand("Test", 100m);

        var ex = await Assert.That(() => behavior.HandleAsync(cmd, CancellationToken.None,
            () => throw new InvalidOperationException("Handler failed")).AsTask())
            .Throws<InvalidOperationException>();

        await Assert.That(ex!.Message).IsEqualTo("Handler failed");
    }

    [Test]
    public async Task LoggingBehavior_PropagatesOperationCanceledException()
    {
        // v53 P3（F 片 PD29）：OCE 过滤路径锁定——catch (Exception ex) when (ex is not OCE)
        // 使取消异常不记 Error 直接透传；此前零测试覆盖（过滤可被无声移除）
        var behavior = new LoggingBehavior<CreateOrderCommand, Guid>(
            NullPalLogger<LoggingBehavior<CreateOrderCommand, Guid>>.Instance);

        var cmd = new CreateOrderCommand("Test", 100m);

        // OCE（含 TaskCanceledException 派生形态）透传且不包装
        var ex = await Assert.That(() => behavior.HandleAsync(cmd, CancellationToken.None,
            () => throw new OperationCanceledException("cancelled")).AsTask())
            .Throws<OperationCanceledException>();

        var tcex = await Assert.That(() => behavior.HandleAsync(cmd, CancellationToken.None,
            () => throw new TaskCanceledException("timeout")).AsTask())
            .Throws<TaskCanceledException>();

        await Assert.That(ex).IsNotNull();
        await Assert.That(tcex).IsNotNull();
    }

    // ─── 管道链测试 ───

    public sealed class CountingBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
        where TRequest : IRequest<TResponse>
    {
        public int BeforeCount { get; private set; }
        public int AfterCount { get; private set; }

        public async ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct, Func<ValueTask<TResponse>> next)
        {
            ArgumentNullException.ThrowIfNull(next);

            BeforeCount++;
            var result = await next();
            AfterCount++;
            return result;
        }
    }

    [Test]
    public async Task Dispatcher_SinglePipelineBehavior_WrapsHandler()
    {
        // P3 诚实化：原名 ExecuteInOrder 但只注册一个 behavior，无"序"可言——多 behavior
        // 的嵌套顺序由 Dispatcher_MultiplePipelineBehaviors_NestedInRegistrationOrder 锁定，
        // 本测试守护单 behavior 包裹 handler 各执行一次的入口契约
        var services = new ServiceCollection();
        services.AddSingleton<CreateOrderHandler>();
        services.AddSingleton(typeof(IPipelineBehavior<,>), typeof(CountingBehavior<,>));
        var sp = services.BuildServiceProvider();

        var dispatcher = new Dispatcher(sp.GetRequiredService<IServiceScopeFactory>());
        dispatcher.Register<CreateOrderCommand, Guid, CreateOrderHandler>();

        var result = await dispatcher.SendAsync(new CreateOrderCommand("Test", 100m));

        await Assert.That(result).IsNotEqualTo(Guid.Empty);
        // 验证管道行为确实被执行（通过 CountingBehavior 计数验证）
        var behaviorObj = sp.GetServices(typeof(IPipelineBehavior<CreateOrderCommand, Guid>)).First();
        await Assert.That(behaviorObj).IsTypeOf<CountingBehavior<CreateOrderCommand, Guid>>();
        var behavior = (CountingBehavior<CreateOrderCommand, Guid>)behaviorObj!;
        await Assert.That(behavior.BeforeCount).IsEqualTo(1);
        await Assert.That(behavior.AfterCount).IsEqualTo(1);
    }

    /// <summary>记录执行顺序的管道行为（用于验证多 behavior 嵌套顺序）</summary>
    public sealed class OrderingBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
        where TRequest : IRequest<TResponse>
    {
        private readonly string _name;
        private readonly IList<string> _log;
        public OrderingBehavior(string name, IList<string> log) { _name = name; _log = log; }

        public async ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct, Func<ValueTask<TResponse>> next)
        {
            ArgumentNullException.ThrowIfNull(next);
            _log.Add($"{_name}.Before");
            var result = await next();
            _log.Add($"{_name}.After");
            return result;
        }
    }

    [Test]
    public async Task Dispatcher_MultiplePipelineBehaviors_NestedInRegistrationOrder()
    {
        var log = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton<CreateOrderHandler>();
        // 按注册顺序：Outer 先注册（外层），Inner 后注册（内层）
        services.AddSingleton<IPipelineBehavior<CreateOrderCommand, Guid>>(_ => new OrderingBehavior<CreateOrderCommand, Guid>("Outer", log));
        services.AddSingleton<IPipelineBehavior<CreateOrderCommand, Guid>>(_ => new OrderingBehavior<CreateOrderCommand, Guid>("Inner", log));
        var sp = services.BuildServiceProvider();

        var dispatcher = new Dispatcher(sp.GetRequiredService<IServiceScopeFactory>());
        dispatcher.Register<CreateOrderCommand, Guid, CreateOrderHandler>();

        await dispatcher.SendAsync(new CreateOrderCommand("Test", 100m));

        // 验证嵌套顺序：Outer.Before → Inner.Before → handler → Inner.After → Outer.After（洋葱模型）
        await Assert.That(log.Count).IsEqualTo(4);
        await Assert.That(log[0]).IsEqualTo("Outer.Before");
        await Assert.That(log[1]).IsEqualTo("Inner.Before");
        await Assert.That(log[2]).IsEqualTo("Inner.After");
        await Assert.That(log[3]).IsEqualTo("Outer.After");
    }

    [Test]
    public async Task PipelineBehavior_NonGenericBridge_Works()
    {
        // 通过非泛型接口调用泛型行为
        var services = new ServiceCollection();
        services.AddSingleton(typeof(IPipelineBehavior<,>), typeof(CountingBehavior<,>));
        var sp = services.BuildServiceProvider();

        var behaviors = sp.GetServices(typeof(IPipelineBehavior<CreateOrderCommand, Guid>)).ToArray();
        await Assert.That(behaviors).IsNotEmpty();

        var behavior = (IPipelineBehavior)behaviors[0]!;
        var cmd = new CreateOrderCommand("Test", 100m);
        var result = await behavior.HandleAsync(cmd, CancellationToken.None,
            () => new ValueTask<object?>(Guid.NewGuid()));

        await Assert.That(result).IsTypeOf<Guid>();
        var typed = (CountingBehavior<CreateOrderCommand, Guid>)behaviors[0]!;
        await Assert.That(typed.BeforeCount).IsEqualTo(1);
        await Assert.That(typed.AfterCount).IsEqualTo(1);
    }
}

// ═══════════════════════════════════════════════════════════════
// ⚡ CQRS 分配契约测试 — Dispatcher.SendAsync 热路径分配上限
// ═══════════════════════════════════════════════════════════════

public sealed class CqrsAllocationContractTests
{
    private const int Iterations = 5_000;

    private static long MeasureAllocation(Action action)
    {
        action();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Iterations; i++) action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [Test]
    public async Task Dispatcher_QueryAsync_NoHandlerOverhead_BaselineAllocation()
    {
        var services = new ServiceCollection();
        services.AddTransient<SimpleQueryHandler>();
        var sp = services.BuildServiceProvider();
        var dispatcher = new Dispatcher(sp.GetRequiredService<IServiceScopeFactory>());
        dispatcher.Register<SimpleQuery, string, SimpleQueryHandler>();

        var query = new SimpleQuery();
        var bytesPerCall = MeasureAllocation(() =>
        {
            dispatcher.QueryAsync<string>(query, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }) / Iterations;

        // 测试宿主（TUnit/MTP）订阅全局 ActivitySource，使 HasListeners() 恒真：
        // 每次 QueryAsync 除 ValueTask + scope 创建外，还会真实构造 Command Dispatch Activity
        // 与标签（实测 ~814B）。无监听器路径的零分配由 PalDiagnosticsShortCircuitTests 的
        // 源码形态锁定与 bench --smoke 覆盖；此处仍锁住有监听器时的有界分配（防 scope 泄漏）。
        await Assert.That(bytesPerCall).IsLessThan(1024);
    }

    // 最小 handler，避免业务逻辑分配干扰
    public sealed record SimpleQuery : IQuery<string>;
    public sealed class SimpleQueryHandler : IQueryHandler<SimpleQuery, string>
    {
        public ValueTask<string> HandleAsync(SimpleQuery query, CancellationToken ct) => new("ok");
    }

}
