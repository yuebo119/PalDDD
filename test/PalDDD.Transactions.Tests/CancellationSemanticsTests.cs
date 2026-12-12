using Microsoft.Extensions.DependencyInjection;
using System.Diagnostics.CodeAnalysis;

namespace PalDDD.Transactions.Tests;

// ─────────────────────────────────────────────────────────────
// T0-02（2026-12-12 全量审计 P1）：非外部取消的 OCE 不得冒充关停
// ─────────────────────────────────────────────────────────────
// 修前：Saga 重试车道、Saga 补偿、周期轮询基类、RetryExecutor 用户回调的
// OperationCanceledException 一律按外部关停处理——步骤内部 linked-CTS 超时
// （TaskCanceledException）既不重试也不补偿、tick 失败永久静默、回调 OCE 中断重试链。
// 修后：只有 token 确实取消才走关停语义，其余 OCE 与普通失败同车道。
// 本组四个用例各自锁定一处，修前均为红。

/// <summary>Saga 内部超时 OCE 的重试与补偿语义（T0-02 锁定）。</summary>
public sealed class CancellationSemanticsTests
{
    /// <summary>
    /// 步骤抛非外部 OCE（模拟内部 linked-CTS 超时）时必须按失败重试，耗尽后补偿。
    /// 修前：OCE 直抛，执行 1 次、补偿 0 次。
    /// </summary>
    [Test]
    public async Task SagaStep_InternalTimeoutOce_IsRetriedAndCompensated()
    {
        var saga = new InternalTimeoutSaga();
        var state = new TestSagaState { CurrentState = "Start" };

        var ex = await Assert.That(() =>
            saga.ProcessEventAsync(state, new object()).AsTask()).Throws<AggregateException>();

        await Assert.That(saga.Executions).IsEqualTo(2)
            .Because("MaxRetries=1：非外部 OCE 应作为瞬时失败重试一次（修前只执行 1 次）");
        await Assert.That(saga.Compensations).IsEqualTo(1)
            .Because("重试耗尽后失败步骤必须进入补偿（修前 OCE 直抛，补偿为 0）");
        await Assert.That(ex!.InnerExceptions.Any(static e => e is OperationCanceledException)).IsTrue();
    }

    /// <summary>
    /// 补偿动作抛非外部 OCE 时不得中断后续补偿；已收集异常随 AggregateException 抛出。
    /// 修前：OCE 立即逃逸，前序步骤不再补偿、异常聚合被丢弃。
    /// </summary>
    [Test]
    public async Task SagaCompensation_InternalTimeoutOce_DoesNotAbortRemainingSteps()
    {
        var log = new List<string>();
        var saga = new InternalTimeoutCompensationSaga(log);
        var state = new TestSagaState { CurrentState = "Start" };
        state = await saga.ProcessEventAsync(state, new object());
        state = await saga.ProcessEventAsync(state, new object());

        var ex = await Assert.That(() =>
            saga.CompensateAsync(state).AsTask()).Throws<AggregateException>();

        await Assert.That(log).Contains("compensate:Step2");
        await Assert.That(log).Contains("compensate:Step1")
            .Because("Step2 补偿的内部超时 OCE 不得中断 Step1 的补偿（修前 Step1 不被补偿）");
        await Assert.That(ex!.InnerExceptions.Any(static e => e is OperationCanceledException)).IsTrue();
    }

    /// <summary>
    /// 周期轮询的 tick 抛非外部 OCE 时必须上报 OnTickFailed，不得静默吞弃。
    /// 修前：无过滤的 OCE catch 静默忽略，失败信号永久丢失。
    /// </summary>
    [Test]
    public async Task PeriodicTick_InternalTimeoutOce_ReportsTickFailure()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        await using var provider = services.BuildServiceProvider();
        var processor = new OceTickProcessor(
            provider.GetRequiredService<IServiceScopeFactory>(), TimeSpan.FromMilliseconds(50));

        await processor.StartAsync(CancellationToken.None);
        try
        {
            var failed = await processor.Failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(failed).IsTypeOf<OperationCanceledException>();
        }
        finally
        {
            await processor.StopAsync(CancellationToken.None);
            processor.Dispose();
        }
    }

    /// <summary>
    /// RetryExecutor 的 ShouldRetry 回调抛非外部 OCE 时按「不重试」降级并抛原始异常。
    /// 修前：过滤无条件排除 OCE，回调异常冒充外部取消从重试链逃逸。
    /// </summary>
    [Test]
    public async Task RetryExecutor_ShouldRetryCallbackOce_WithoutCallerCancellation_Downgrades()
    {
        var calls = 0;
        var options = new RetryOptions
        {
            MaxRetries = 3,
            BackoffPolicy = new FixedBackoffPolicy(TimeSpan.Zero),
            ShouldRetry = _ => throw new TaskCanceledException("callback internal timeout"),
        };

        var caught = await CaptureAsync(() => RetryExecutor.ExecuteAsync(
            _ =>
            {
                calls++;
                return ValueTask.FromException(new TimeoutException("business"));
            },
            options).AsTask());

        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(caught is TimeoutException).IsTrue()
            .Because("回调 OCE 应降级为不重试，原始 TimeoutException 原样抛出（修前抛 OCE）");
    }

    /// <summary>RetryExecutor 的 OnRetry 回调抛非外部 OCE 时吞掉并继续重试链。</summary>
    [Test]
    public async Task RetryExecutor_OnRetryCallbackOce_WithoutCallerCancellation_KeepsRetrying()
    {
        var calls = 0;
        var options = new RetryOptions
        {
            MaxRetries = 2,
            BackoffPolicy = new FixedBackoffPolicy(TimeSpan.Zero),
            OnRetry = (_, _) => throw new TaskCanceledException("callback internal timeout"),
        };

        var caught = await CaptureAsync(() => RetryExecutor.ExecuteAsync(
            _ =>
            {
                calls++;
                return ValueTask.FromException(new TimeoutException("business"));
            },
            options).AsTask());

        await Assert.That(calls).IsEqualTo(3)
            .Because("MaxRetries=2：OnRetry 回调 OCE 不得中断重试链（修前只执行 1 次）");
        await Assert.That(caught is TimeoutException).IsTrue();
    }

    /// <summary>捕获任意异常（重试执行器的失败语义是异常原样传播，断言需要看到具体实例）。</summary>
    [SuppressMessage("Design", "CA1031",
        Justification = "测试断言必须捕获任意异常以验证原样传播与耗尽语义；捕获后不吞掉，返回给调用方断言。")]
    private static async Task<Exception?> CaptureAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }
}

/// <summary>步骤内部超时 Saga — execute 抛非外部 OCE，统计执行与补偿次数。</summary>
internal sealed class InternalTimeoutSaga : Saga<TestSagaState>
{
    public int Executions;
    public int Compensations;

    public InternalTimeoutSaga()
    {
        MaxRetries = 1;
        RetryDelay = TimeSpan.FromMilliseconds(1);

        When("Start", new SagaStep("Step",
            execute: (_, _, _) =>
            {
                Executions++;
                return ValueTask.FromException<SagaState>(
                    new TaskCanceledException("step internal timeout"));
            },
            compensate: (_, _) =>
            {
                Compensations++;
                return ValueTask.CompletedTask;
            }));
    }
}

/// <summary>补偿内部超时 Saga — Step2 补偿抛非外部 OCE，Step1 补偿正常。</summary>
internal sealed class InternalTimeoutCompensationSaga : Saga<TestSagaState>
{
    public InternalTimeoutCompensationSaga(List<string> log)
    {
        MaxRetries = 0;

        When("Start", new SagaStep("Step1",
            execute: (s, _, _) => { s.CurrentState = "Step1"; return ValueTask.FromResult(s); },
            compensate: (_, _) => { log.Add("compensate:Step1"); return ValueTask.CompletedTask; }));

        When("Step1", new SagaStep("Step2",
            execute: (s, _, _) => { s.CurrentState = "Step2"; return ValueTask.FromResult(s); },
            compensate: (_, _) =>
            {
                log.Add("compensate:Step2");
                return ValueTask.FromException(new TaskCanceledException("compensation internal timeout"));
            }));
    }
}

/// <summary>tick 抛非外部 OCE 的轮询器 — OnTickFailed 被调用即置位。</summary>
internal sealed class OceTickProcessor(IServiceScopeFactory scopeFactory, TimeSpan interval)
    : PeriodicBackgroundProcessor(scopeFactory, interval)
{
    public TaskCompletionSource<Exception> Failed { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override ValueTask ExecuteTickAsync(CancellationToken ct)
        => ValueTask.FromException(new OperationCanceledException("tick internal timeout"));

    protected override void OnTickFailed(Exception ex) => Failed.TrySetResult(ex);
}
