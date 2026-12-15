// ─────────────────────────────────────────────────────────────
// 📨 ICommandHandler<T,R> — 命令处理器 DIM 桥接
// ─────────────────────────────────────────────────────────────
// 💡 开发者只需实现 ICommandHandler<TCmd,TResp>。
// DIM（默认接口方法）自动提供 IHandler.HandleAsync 桥接，
// 使 Dispatcher 可以零反射地调用泛型处理器。
//
namespace PalDDD.CQRS;

// ─────────────────────────────────────────────────────────────
// 非泛型处理器桥接接口 — 分发器零反射调用 Handler 的基础
// ─────────────────────────────────────────────────────────────
//
// IHandler 是 DIM（Default Interface Method）桥接架构的核心基础设施接口，
// 不是 DDD 领域概念。ICommandHandler<TCommand,TResponse> 和
// IQueryHandler<TQuery,TResult> 通过 DIM 自动实现此接口。
//
// 将其定义在 CommandHandler.cs 而非独立文件，是因为它只在 CommandHandler.cs
// 和 QueryHandler.cs 中被引用。独立的文件会让开发者误以为这是需要关注
// 的领域抽象；它实际上是 AOT 安全分发器内部实现细节。

/// <summary>非泛型处理器接口 — 分发器通过此接口零反射调用 Handler（AOT 安全）</summary>
/// <remarks>
/// <see cref="ICommandHandler{TCommand,TResponse}"/> 和 <see cref="IQueryHandler{TQuery,TResult}"/>
/// 通过默认接口方法（DIM）自动实现此接口。Handler 作者无需关心此接口的存在。
/// </remarks>
public interface IHandler
{
    /// <summary>处理请求 — 泛型桥接到具体 Handler</summary>
    ValueTask<object?> HandleAsync(IBaseRequest request, CancellationToken ct);
}

/// <summary>
/// Unit 单例箱（R2/A-F10，2026-10-14 性能实施轮）——<see cref="Core.Unit"/> 是零字段
/// readonly record struct（全实例值相等），值类型响应经 DIM 桥转 <c>object?</c> 时每次装箱
/// 24B/命令；全进程共享一个箱对象语义等价（值相等恒成立），typeof 特判分支经 JIT 值类型
/// 实例化折叠为常量（非 Unit 实例化中整体消除，零运行时成本）。
/// </summary>
internal static class UnitBox
{
    public static readonly object Shared = default(Core.Unit);
}

// ─────────────────────────────────────────────────────────────
// 命令处理器 DIM 桥接 — 用默认接口方法消除 MakeGenericType 反射
// ─────────────────────────────────────────────────────────────

/// <summary>命令处理器接口 — 通过 DIM 桥接 <see cref="IHandler"/>（AOT 安全）</summary>
/// <typeparam name="TCommand">命令类型</typeparam>
/// <typeparam name="TResponse">响应类型</typeparam>
public interface ICommandHandler<TCommand, TResponse> : IHandler
    where TCommand : IRequest<TResponse>
{
    /// <summary>处理命令</summary>
    ValueTask<TResponse> HandleAsync(TCommand command, CancellationToken ct);

    /// <summary>非泛型桥接 — 默认实现，Handler 作者无需覆盖</summary>
    /// <remarks>
    /// v26 P3 勘正：原"同步完成路径零分配"声明对值类型响应失实——快路径
    /// <c>new ValueTask&lt;object?&gt;(task.Result)</c> 在 TResponse 为值类型时有 1 次装箱
    /// 分配，引用类型响应才零分配（对齐 PipelineBehavior.cs v25 勘正措辞）。快路径的实际
    /// 收益是跳过 AwaitAndBox 状态机分配，非零分配；异步路径另按需分配状态机。
    /// <para>R2（A-F10，2026-10-14）：Unit 响应的单次装箱也消除——typeof 特判经 JIT 值类型
    /// 实例化折叠（Unit 实例化中 task.Result 不再被访问装箱、非 Unit 实例化中分支整体消除），
    /// 共享 <see cref="UnitBox.Shared"/>。</para>
    /// </remarks>
    ValueTask<object?> IHandler.HandleAsync(IBaseRequest request, CancellationToken ct)
    {
        var task = HandleAsync((TCommand)request, ct);
        if (task.IsCompletedSuccessfully)
        {
            // R21（2026-12-15 评审）：同步成功也必须消费一次结果——IValueTaskSource 形态的
            // 处理器依赖 GetResult 归还源码租约（修前 Unit 快速路径跳过读取，源码未消费）。
            var result = task.Result;
            if (typeof(TResponse) == typeof(Core.Unit))
                return new ValueTask<object?>(UnitBox.Shared);
            return new ValueTask<object?>(result);
        }
        return AwaitAndBox(task);

        static async ValueTask<object?> AwaitAndBox(ValueTask<TResponse> vt)
        {
            var result = await vt.ConfigureAwait(false);
            // R2（A-F10）：Unit 异步完成路径同享单例箱（非 Unit 实例化分支被 JIT 折叠消除）
            return typeof(TResponse) == typeof(Core.Unit) ? UnitBox.Shared : result;
        }
    }
}
