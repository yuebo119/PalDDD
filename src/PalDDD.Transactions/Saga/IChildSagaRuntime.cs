// ─────────────────────────────────────────────────────────────
// IChildSagaRuntime — 子 Saga 非泛型运行时（T3-01，2026-12-13）
// ────────────────────────────────────────────────────────────
// 把非泛型上下文（object 子 Saga、SagaState 子状态、object 触发事件）路由到子 Saga 的
// ProcessEventAsync。由 ChildSagaStep 以泛型特化实现（编译期已知 TChildState，类型检查
// 用 castclass 而非反射），替代 SagaChildDispatch 的 GetMethod + Invoke + ValueTask 拆箱，
// 消除子 Saga 执行路径的反射面，为 AOT 声明恢复铺路。
// ────────────────────────────────────────────────────────────

namespace PalDDD.Transactions;

/// <summary>子 Saga 运行时：非泛型上下文路由到子 Saga 的 <c>ProcessEventAsync</c>。</summary>
/// <remarks>
/// 由 <see cref="ChildSagaStep{TChildState, TInput, TOutput}"/> 以编译期特化实现
/// （零反射、AOT 安全）；父 Saga 的子步骤执行路径经本接口调用，不依赖反射分派。
/// </remarks>
public interface IChildSagaRuntime
{
    /// <summary>执行子 Saga。</summary>
    /// <param name="childSaga">子 Saga 编排器（<c>Saga&lt;TChildState&gt;</c> 实例）</param>
    /// <param name="childState">子 Saga 状态（调用方创建，重试不复用）</param>
    /// <param name="triggerEvent">触发子 Saga 的输入事件（<see cref="Saga{TState}.ChildSagaInputEvent"/>）</param>
    /// <param name="ct">取消令牌</param>
    /// <returns>子 Saga 处理后的最终状态</returns>
    ValueTask<SagaState> ExecuteAsync(
        object childSaga,
        SagaState childState,
        object triggerEvent,
        CancellationToken ct);
}
