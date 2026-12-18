using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using PalDDD.Core.Diagnostics;

namespace PalDDD.CQRS.Tests;

// ─────────────────────────────────────────────────────────────
// M1-09：Dispatcher 命令/查询分发 Activity 接线锁定
//   · 成功路径：Command Dispatch span 存在，pal.command/pal.handler 为类型名（低基数）；
//   · 失败路径：Status=Error（异常类型作状态描述）；
//   · 无监听器路径由工厂 HasListeners 短路覆盖（PalDiagnosticsShortCircuitTests 源码锁定）。
// ─────────────────────────────────────────────────────────────

public sealed record DispatchActivityCommand(int Value) : ICommand<int>;

public sealed class DispatchActivityHandler : ICommandHandler<DispatchActivityCommand, int>
{
    public ValueTask<int> HandleAsync(DispatchActivityCommand command, CancellationToken ct)
        => ValueTask.FromResult(command.Value);
}

public sealed record FailingDispatchActivityCommand : ICommand<int>;

public sealed class FailingDispatchActivityHandler : ICommandHandler<FailingDispatchActivityCommand, int>
{
    public async ValueTask<int> HandleAsync(FailingDispatchActivityCommand command, CancellationToken ct)
    {
        await Task.Yield();
        throw new InvalidOperationException("dispatch-activity-boom");
    }
}

[NotInParallel]
public sealed class DispatchActivityTests
{
    [Test]
    public async Task SendAsync_EmitsCommandDispatchActivityWithLowCardinalityTags(CancellationToken ct)
    {
        using var listener = new Collector();
        await using var provider = BuildProvider();
        var dispatcher = CreateDispatcher(provider);
        dispatcher.Register<DispatchActivityCommand, int, DispatchActivityHandler>();

        var result = await dispatcher.SendAsync(new DispatchActivityCommand(7), ct);

        var span = listener.Find("Command Dispatch", "pal.command", nameof(DispatchActivityCommand));
        await Assert.That(result).IsEqualTo(7);
        await Assert.That(span).IsNotNull();
        await Assert.That(span!.GetTagItem("pal.handler")).IsEqualTo(nameof(DispatchActivityHandler));
        await Assert.That(span.Status).IsNotEqualTo(ActivityStatusCode.Error);
    }

    [Test]
    public async Task SendAsync_WhenHandlerThrows_MarksCommandDispatchActivityAsError(CancellationToken ct)
    {
        using var listener = new Collector();
        await using var provider = BuildProvider();
        var dispatcher = CreateDispatcher(provider);
        dispatcher.Register<FailingDispatchActivityCommand, int, FailingDispatchActivityHandler>();

        await Assert.That(async () =>
                await dispatcher.SendAsync(new FailingDispatchActivityCommand(), ct))
            .Throws<InvalidOperationException>();

        var span = listener.Find("Command Dispatch", "pal.command", nameof(FailingDispatchActivityCommand));
        await Assert.That(span).IsNotNull();
        await Assert.That(span!.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(span.StatusDescription).IsEqualTo(nameof(InvalidOperationException));
    }

    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<DispatchActivityHandler>();
        services.AddSingleton<FailingDispatchActivityHandler>();
        return services.BuildServiceProvider();
    }

    private static Dispatcher CreateDispatcher(IServiceProvider provider)
        => new(provider.GetRequiredService<IServiceScopeFactory>());

    private sealed class Collector : IDisposable
    {
        private readonly ActivityListener _listener;

        public ConcurrentQueue<Activity> Stopped { get; } = [];

        public Collector()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = static source => source.Name == PalActivitySource.Name,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                    ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity => Stopped.Enqueue(activity),
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public Activity? Find(string operationName, string tagName, string tagValue)
            => Stopped.FirstOrDefault(a => a.OperationName == operationName
                && string.Equals(a.GetTagItem(tagName) as string, tagValue, StringComparison.Ordinal));

        public void Dispose() => _listener.Dispose();
    }
}
