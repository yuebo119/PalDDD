using System.Threading.Tasks.Sources;
using Microsoft.Extensions.DependencyInjection;
using PalDDD.Core;

namespace PalDDD.CQRS.Tests;

// ─────────────────────────────────────────────────────────────
// 2026-12-15 评审回归锁：R20（自建作用域异步释放）/ R21（同步成功消费 ValueTask 结果）
// ─────────────────────────────────────────────────────────────

/// <summary>2026-12-15 评审 CQRS 回归锁定。</summary>
public sealed class Review20261215CqrsRegressionTests
{
    /// <summary>R20：仅实现 IAsyncDisposable 的 Scoped 处理器——自建作用域必须异步释放。</summary>
    [Test]
    public async Task R20_Dispatcher_SelfCreatedScope_DisposesAsyncOnlyHandler()
    {
        AsyncDisposableHandler.Executed = 0;
        AsyncDisposableHandler.Disposed = 0;
        await using var provider = new ServiceCollection()
            .AddScoped<AsyncDisposableHandler>()
            .BuildServiceProvider();
        var dispatcher = new Dispatcher(provider.GetRequiredService<IServiceScopeFactory>());
        dispatcher.Register<R20Command, Unit, AsyncDisposableHandler>();

        var result = await dispatcher.SendAsync(new R20Command());

        await Assert.That(result).IsTypeOf<Unit>();
        await Assert.That(AsyncDisposableHandler.Executed).IsEqualTo(1);
        await Assert.That(AsyncDisposableHandler.Disposed).IsEqualTo(1)
            .Because("自建作用域必须异步释放（修前同步 using 对仅 IAsyncDisposable 处理器抛 InvalidOperationException 且释放 0 次）");
    }

    /// <summary>R21：Unit 快速路径必须消费一次 IValueTaskSource 结果（归还源码租约）。</summary>
    [Test]
    public async Task R21_CommandAndQueryHandler_UnitFastPath_ConsumesValueTaskSourceResult()
    {
        var commandHandler = new ValueTaskSourceCommandHandler();
        await ((IHandler)commandHandler).HandleAsync(new R21Command(), CancellationToken.None);
        await Assert.That(commandHandler.GetResultCalls).IsEqualTo(1);

        var queryHandler = new ValueTaskSourceQueryHandler();
        await ((IHandler)queryHandler).HandleAsync(new R21Query(), CancellationToken.None);
        await Assert.That(queryHandler.GetResultCalls).IsEqualTo(1);
    }

    public sealed record R20Command : ICommand<Unit>;

    public sealed class AsyncDisposableHandler : ICommandHandler<R20Command, Unit>, IAsyncDisposable
    {
        public static int Executed { get; set; }
        public static int Disposed { get; set; }

        public ValueTask<Unit> HandleAsync(R20Command command, CancellationToken ct)
        {
            Executed++;
            return ValueTask.FromResult(default(Unit));
        }

        public ValueTask DisposeAsync()
        {
            Disposed++;
            return ValueTask.CompletedTask;
        }
    }

    public sealed record R21Command : ICommand<Unit>;

    public sealed record R21Query : IQuery<Unit>;

    public sealed class ValueTaskSourceCommandHandler : ICommandHandler<R21Command, Unit>, IValueTaskSource<Unit>
    {
        public int GetResultCalls { get; private set; }

        public ValueTask<Unit> HandleAsync(R21Command command, CancellationToken ct)
            => new(this, 0);

        public Unit GetResult(short token)
        {
            GetResultCalls++;
            return default;
        }

        public ValueTaskSourceStatus GetStatus(short token) => ValueTaskSourceStatus.Succeeded;

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => throw new NotSupportedException();
    }

    public sealed class ValueTaskSourceQueryHandler : IQueryHandler<R21Query, Unit>, IValueTaskSource<Unit>
    {
        public int GetResultCalls { get; private set; }

        public ValueTask<Unit> HandleAsync(R21Query query, CancellationToken ct)
            => new(this, 0);

        public Unit GetResult(short token)
        {
            GetResultCalls++;
            return default;
        }

        public ValueTaskSourceStatus GetStatus(short token) => ValueTaskSourceStatus.Succeeded;

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => throw new NotSupportedException();
    }
}
