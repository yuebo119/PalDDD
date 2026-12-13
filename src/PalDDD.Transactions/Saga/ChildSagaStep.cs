// ─────────────────────────────────────────────────────────────
// 🧒 ChildSagaStep — 子 Saga 嵌套步骤
// ─────────────────────────────────────────────────────────────
//
// 💡 什么是 Child Saga？
//   ｜ 将一个完整 Saga 作为父 Saga 的一个步骤执行（嵌套编排）。
//   ｜ 例如：订单 Saga 中"支付"本身也是一个子 Saga（预授权→扣款→确认）。
//   ｜
// 💡 设计决策：
//   ｜ 输入/输出通过选择器函数从父/子状态中提取，保持类型安全。
//   ｜ 子 Saga 完成后父 Saga 继续执行后续步骤。
//   ｜ 子 Saga 失败时触发父 Saga 的补偿链。
//   ｜ ⚠️ 子 Saga 必须同步完成：含 InterruptStep / HITL 的子流程停在
//   ｜    AwaitingHumanDecision 时，父步骤以明确异常失败（不记为成功、不继续后续
//   ｜    步骤）。人工审批请建模为父 Saga 的 InterruptStep，或让子流程作为独立
//   ｜    顶层 Saga 运行（2026-10-22 R14 F3）。
// ─────────────────────────────────────────────────────────────

namespace PalDDD.Transactions;

/// <summary>内部子 Saga 步骤接口——非泛型调度，提取输入/输出为 object。</summary>
/// <remarks>T3-01（2026-12-13）：继承 <see cref="IChildSagaRuntime"/>，父 Saga 的子步骤执行
/// 经接口调用编译期特化实现，不再经反射分派。</remarks>
internal interface IInternalChildSagaStep : IChildSagaRuntime
{
    object? ExtractInput(SagaState parentState);
    void ApplyOutput(SagaState parentState, SagaState childState);
    Type ChildStateType { get; }
    SagaState CreateChildState();
    object? ResolveChildSaga(Func<object?>? owningSagaResolver);
}

/// <summary>
/// 子 Saga 包装步骤——允许一个 Saga 嵌套调用另一个 Saga。
/// </summary>
/// <typeparam name="TChildState">子 Saga 状态类型</typeparam>
/// <typeparam name="TInput">从父状态提取的输入</typeparam>
/// <typeparam name="TOutput">子 Saga 完成后提取到父状态的输出</typeparam>
public sealed class ChildSagaStep<TChildState, TInput, TOutput> : SagaStep, IInternalChildSagaStep
    where TChildState : SagaState, new()
    where TInput : notnull
    where TOutput : notnull
{
    private readonly Func<SagaState, TInput> _inputSelector;
    private readonly Func<TChildState, TOutput> _outputSelector;
    private readonly Action<SagaState, TOutput>? _outputApplier;
    private readonly Func<Saga<TChildState>>? _childSagaFactory;
    private readonly Func<TChildState>? _childStateFactory;

    /// <inheritdoc/>
    public override StepDispatchKind DispatchKind => StepDispatchKind.ChildSaga;

    /// <inheritdoc/>
    Type IInternalChildSagaStep.ChildStateType => typeof(TChildState);

    /// <summary>
    /// 创建子 Saga 步骤。
    /// </summary>
    /// <param name="key">步骤 key</param>
    /// <param name="inputSelector">从父 Saga 状态提取子 Saga 输入</param>
    /// <param name="outputSelector">从子 Saga 状态提取输出写回父状态</param>
    /// <param name="outputApplier">可选的输出应用器——将输出写回父状态。若为 null，
    /// <paramref name="outputSelector"/> 不会被求值：输出既不提取也不应用。</param>
    /// <param name="childSagaFactory">可选子 Saga 编排器工厂——优先于父 Saga 的
    /// <c>ResolveChildSaga&lt;TChildState&gt;</c> 回调（仅两者皆空时子编排器不可解析）。</param>
    /// <param name="childStateFactory">子状态创建工厂；默认使用 <c>new TChildState()</c>。</param>
    /// <param name="compensate">补偿动作（可选）</param>
    public ChildSagaStep(
        string key,
        Func<SagaState, TInput> inputSelector,
        Func<TChildState, TOutput> outputSelector,
        Action<SagaState, TOutput>? outputApplier = null,
        Func<SagaState, CancellationToken, ValueTask>? compensate = null,
        Func<Saga<TChildState>>? childSagaFactory = null,
        Func<TChildState>? childStateFactory = null)
        : base(key, execute: null!, compensate)
    {
        // ITM-166 修复：补 selector 空守卫——原输入/输出选择器在 ExtractInput/
        // ApplyOutput 首次调用时才抛 NRE，失败点远离构造参数；入口显式守卫。
        ArgumentNullException.ThrowIfNull(inputSelector);
        ArgumentNullException.ThrowIfNull(outputSelector);

        _inputSelector = inputSelector;
        _outputSelector = outputSelector;
        _outputApplier = outputApplier;
        _childSagaFactory = childSagaFactory;
        _childStateFactory = childStateFactory;
    }

    // v19 删除 internal 泛型 ExtractInput 死方法——grep 全仓确认零调用方（唯一分发走
    // :79 接口 object 版）；镜像 :75 ExtractOutput 先例（十七轮删一半留一半的姊妹补全）

    /// <summary>创建新子状态实例——默认编译期构造，允许调用方提供自有工厂。</summary>
    internal TChildState CreateChildState() => _childStateFactory?.Invoke() ?? new TChildState();

    SagaState IInternalChildSagaStep.CreateChildState() => CreateChildState();

    /// <summary>经接口解析子 Saga 编排器——优先显式工厂，其次父 Saga 的无参回调。</summary>
    object? IInternalChildSagaStep.ResolveChildSaga(Func<object?>? owningSagaResolver)
        => ResolveChildSaga(owningSagaResolver);

    /// <summary>解析子 Saga 编排器——优先显式工厂，其次父 Saga 的无参回调；均未提供时返回 null。</summary>
    internal Saga<TChildState>? ResolveChildSaga(Func<object?>? owningSagaResolver)
    {
        if (_childSagaFactory is not null)
            return _childSagaFactory();

        return owningSagaResolver?.Invoke() as Saga<TChildState>;
    }

    /// <inheritdoc/>
    object? IInternalChildSagaStep.ExtractInput(SagaState parentState)
        => _inputSelector(parentState);

    /// <inheritdoc/>
    void IInternalChildSagaStep.ApplyOutput(SagaState parentState, SagaState childState)
    {
        // P3 修复（八轮）：无应用器时跳过 outputSelector 求值——输出仅提取不被消费，
        // 用户选择器可能抛异常或依赖未初始化的子状态字段（惰性求值语义）
        if (_outputApplier is null) return;
        _outputApplier(parentState, _outputSelector((TChildState)childState));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// T3-01（2026-12-13）：编译期特化实现——<paramref name="childSaga"/> 断言为
    /// <c>Saga&lt;TChildState&gt;</c>（castclass，非反射），<paramref name="childState"/>
    /// 断言为 <c>TChildState</c>，直接调用 <c>ProcessEventAsync</c> 完成
    /// <c>ValueTask&lt;TChildState&gt;</c> 到 <c>ValueTask&lt;SagaState&gt;</c> 的收口。
    /// </remarks>
    ValueTask<SagaState> IChildSagaRuntime.ExecuteAsync(
        object childSaga,
        SagaState childState,
        object triggerEvent,
        CancellationToken ct)
    {
        if (childSaga is not Saga<TChildState> saga)
        {
            throw new ArgumentException(
                $"Child saga must be Saga<{typeof(TChildState).Name}>, got '{childSaga.GetType().Name}'.",
                nameof(childSaga));
        }
        if (childState is not TChildState state)
        {
            throw new ArgumentException(
                $"Child state must be {typeof(TChildState).Name}, got '{childState.GetType().Name}'.",
                nameof(childState));
        }

        return ExecuteChildAsync(saga, state, triggerEvent, ct);
    }

    private static async ValueTask<SagaState> ExecuteChildAsync(
        Saga<TChildState> saga,
        TChildState state,
        object triggerEvent,
        CancellationToken ct)
        => await saga.ProcessEventAsync(state, triggerEvent, ct).ConfigureAwait(false);
}
