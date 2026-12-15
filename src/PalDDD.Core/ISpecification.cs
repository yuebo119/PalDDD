using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;

namespace PalDDD.Core;

// ─────────────────────────────────────────────────────────────
// 📐 ISpecification<T> — DDD 规约模式（轻量级）
// ─────────────────────────────────────────────────────────────
//
// 💡 通俗解释 —— 什么是规约？
//   ｜ 规约（Specification）是一个「判断标准」，用来回答「这个对象满足条件吗？」
//   ｜ 例如：「订单金额大于 100」「用户已激活」「商品有库存」都是规约。
//   ｜ 规约可以组合：「金额大于 100 且 用户已激活」→ And 操作。
//
// 💡 为什么放在 PalDDD.Core？
//   ｜ 规约表达的是领域规则 —— 属于领域层的战术 DDD 模式。
//   ｜ Specification 不依赖任何 ORM 或基础设施，可以安全地放在 Core。
//   ｜ 与 IPalValidator 同级：Validator 产生验证错误列表，Specification 产生布尔判断。
//
// 💡 两种使用路径：
//   ｜ 1. 内存判断：IsSatisfiedBy(entity) —— 领域层使用，纯内存操作
//   ｜ 2. EF Core 查询：ToExpression() —— 转为 Where() 的 lambda，数据库执行
//   ｜ Dapper 不强制集成：应用层自行将规约转为 SQL WHERE 子句
// ─────────────────────────────────────────────────────────────

/// <summary>
/// DDD 规约接口 — 封装可复用的领域规则。
/// <para>
/// 规约是可组合的：通过 <c>And</c> / <c>Or</c> / <c>Not</c> 构建复杂条件，
/// 避免在领域逻辑中内联大量 if 判断。
/// </para>
/// </summary>
/// <typeparam name="T">规约适用的实体/值对象类型</typeparam>
/// <remarks>
/// <b>与 IPalValidator 的区别：</b><br/>
/// — IPalValidator 返回 <see cref="PalValidationResult"/>（含多个错误描述），用于输入验证<br/>
/// — ISpecification 返回 <c>bool</c>，用于业务规则判断和查询过滤
/// <para>
/// ⚠️ <b>NativeAOT 注意（ITM-225）</b>：<see cref="IsSatisfiedBy"/> 的内存求值路径
/// 内部调用 <c>Expression.Compile()</c>，在 NativeAOT 环境下不受支持。
/// AOT 应用请使用 <see cref="ToExpression"/> 将规约传给查询提供者（EF Core / Dapper），
/// 该翻译路径全程零编译、零动态代码。
/// </para>
/// </remarks>
[SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "And/Or/Not 是 DDD Specification 模式的标准命名，VB.NET 兼容性非本项目关注。")]
public interface ISpecification<T>
{
    /// <summary>在内存中判断实体是否满足此规约。</summary>
    /// <remarks>
    /// ITM-073：内存求值需要编译表达式树（Expression.Compile），NativeAOT 下不受支持——
    /// AOT 应用请改用 <see cref="ToExpression"/> 将规约传给查询提供者（EF Core 等）在数据库端求值。
    /// </remarks>
    bool IsSatisfiedBy(T entity);

    /// <summary>
    /// 将规约转为表达式树 — 用于 EF Core 的 <c>Where()</c> 查询过滤。
    /// <para>
    /// 💡 <b>组合规约的 EF Core 兼容性：</b>使用 ParameterReplacer 将子表达式参数统一替换，
    /// 生成的表达式树可被 EF Core 的 LINQ 提供器完整翻译为 SQL。
    /// 单层规约和组合规约（And/Or/Not）均完全兼容 EF Core 8+。
    /// </para>
    /// <para>Dapper 使用者可调用此方法获取表达式，自行转为 SQL 或直接在内存中过滤。</para>
    /// </summary>
    Expression<Func<T, bool>> ToExpression();

    /// <summary>逻辑与 — 两个规约同时满足</summary>
    ISpecification<T> And(ISpecification<T> other)
        => new AndSpecification<T>(this, other);

    /// <summary>逻辑或 — 任一规约满足</summary>
    ISpecification<T> Or(ISpecification<T> other)
        => new OrSpecification<T>(this, other);

    /// <summary>逻辑非 — 规约不满足</summary>
    ISpecification<T> Not()
        => new NotSpecification<T>(this);
}

// ─────────────────────────────────────────────────────────────
// DIM 组合实现 — 内部类，零外部依赖
// ─────────────────────────────────────────────────────────────
//
// 💡 Expression 组合策略：
//   使用 ParameterReplacer 将左右表达式的参数替换为公共参数，
//   而非 Expression.Invoke。后者生成的表达式树在 EF Core 等 LINQ
//   提供器中无法翻译为 SQL，会导致运行时 NotSupportedException。
// ─────────────────────────────────────────────────────────────

/// <summary>表达式参数替换器 — 将表达式树中的参数引用统一替换为目标参数</summary>
internal sealed class ParameterReplacer : ExpressionVisitor
{
    private readonly ParameterExpression _oldParam;
    private readonly ParameterExpression _newParam;

    public ParameterReplacer(ParameterExpression oldParam, ParameterExpression newParam)
    {
        _oldParam = oldParam;
        _newParam = newParam;
    }

    protected override Expression VisitParameter(ParameterExpression node)
        => node == _oldParam ? _newParam : base.VisitParameter(node);
}

internal sealed class AndSpecification<T> : ISpecification<T>
{
    private readonly ISpecification<T> _left;
    private readonly ISpecification<T> _right;

    public AndSpecification(ISpecification<T> left, ISpecification<T> right)
    {
        _left = left ?? throw new ArgumentNullException(nameof(left));
        _right = right ?? throw new ArgumentNullException(nameof(right));
    }

    internal ISpecification<T> Left => _left;
    internal ISpecification<T> Right => _right;

    public bool IsSatisfiedBy(T entity)
        => _left.IsSatisfiedBy(entity) && _right.IsSatisfiedBy(entity);

    public Expression<Func<T, bool>> ToExpression()
    {
        // B（2026-12-15 评审）：一次创建根参数，内置组合树展开一次——每个叶子只调一次
        // ToExpression 且仅替换自由参数（原逐层重建导致参数访问 O(n²)，64 条件 191KB/次）。
        var parameter = Expression.Parameter(typeof(T));
        var body = SpecificationExpressionBuilder<T>.Build(this, parameter);
        return Expression.Lambda<Func<T, bool>>(body, parameter);
    }
}

internal sealed class OrSpecification<T> : ISpecification<T>
{
    private readonly ISpecification<T> _left;
    private readonly ISpecification<T> _right;

    public OrSpecification(ISpecification<T> left, ISpecification<T> right)
    {
        _left = left ?? throw new ArgumentNullException(nameof(left));
        _right = right ?? throw new ArgumentNullException(nameof(right));
    }

    internal ISpecification<T> Left => _left;
    internal ISpecification<T> Right => _right;

    public bool IsSatisfiedBy(T entity)
        => _left.IsSatisfiedBy(entity) || _right.IsSatisfiedBy(entity);

    public Expression<Func<T, bool>> ToExpression()
    {
        var parameter = Expression.Parameter(typeof(T));
        var body = SpecificationExpressionBuilder<T>.Build(this, parameter);
        return Expression.Lambda<Func<T, bool>>(body, parameter);
    }
}

internal sealed class NotSpecification<T> : ISpecification<T>
{
    private readonly ISpecification<T> _inner;

    public NotSpecification(ISpecification<T> inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    internal ISpecification<T> Inner => _inner;

    public bool IsSatisfiedBy(T entity)
        => !_inner.IsSatisfiedBy(entity);

    public Expression<Func<T, bool>> ToExpression()
    {
        var parameter = Expression.Parameter(typeof(T));
        var body = SpecificationExpressionBuilder<T>.Build(this, parameter);
        return Expression.Lambda<Func<T, bool>>(body, parameter);
    }
}

/// <summary>
/// B（2026-12-15 评审）：内置 And/Or/Not 组合树的单次构树器——显式栈迭代（高深度不栈溢出），
/// 保持原短路顺序与嵌套 Lambda 作用域（仅替换叶子顶层参数，嵌套 lambda 的私有参数不动）。
/// 第三方 <see cref="ISpecification{T}"/> 走叶子路径（只调用一次其 <see cref="ISpecification{T}.ToExpression"/>，
/// 不缓存捕获可变状态的表达式）。
/// </summary>
internal static class SpecificationExpressionBuilder<T>
{
    public static Expression Build(ISpecification<T> root, ParameterExpression rootParameter)
    {
        // 常见 1–2 条件路径：无嵌套内置组合时直接路径（避免栈帧/列表分配）
        if (root is not AndSpecification<T> and not OrSpecification<T> and not NotSpecification<T>)
            return Leaf(root, rootParameter);

        if (root is AndSpecification<T> simpleAnd && IsLeaf(simpleAnd.Left) && IsLeaf(simpleAnd.Right))
            return Expression.AndAlso(Leaf(simpleAnd.Left, rootParameter), Leaf(simpleAnd.Right, rootParameter));
        if (root is OrSpecification<T> simpleOr && IsLeaf(simpleOr.Left) && IsLeaf(simpleOr.Right))
            return Expression.OrElse(Leaf(simpleOr.Left, rootParameter), Leaf(simpleOr.Right, rootParameter));
        if (root is NotSpecification<T> simpleNot && IsLeaf(simpleNot.Inner))
            return Expression.Not(Leaf(simpleNot.Inner, rootParameter));

        var results = new Stack<Expression>();
        var pending = new Stack<(ISpecification<T> Spec, bool Expand)>();
        pending.Push((root, true));
        while (pending.Count > 0)
        {
            var (spec, expand) = pending.Pop();
            switch (spec)
            {
                case AndSpecification<T> and:
                    if (!expand)
                    {
                        var rightBody = results.Pop();
                        var leftBody = results.Pop();
                        results.Push(Expression.AndAlso(leftBody, rightBody));
                    }
                    else
                    {
                        // 先访问右后访问左（栈逆序），出栈合并时左在右前——保持原短路顺序
                        pending.Push((spec, false));
                        pending.Push((and.Right, true));
                        pending.Push((and.Left, true));
                    }
                    break;
                case OrSpecification<T> or:
                    if (!expand)
                    {
                        var rightBody = results.Pop();
                        var leftBody = results.Pop();
                        results.Push(Expression.OrElse(leftBody, rightBody));
                    }
                    else
                    {
                        pending.Push((spec, false));
                        pending.Push((or.Right, true));
                        pending.Push((or.Left, true));
                    }
                    break;
                case NotSpecification<T> not:
                    if (!expand)
                    {
                        results.Push(Expression.Not(results.Pop()));
                    }
                    else
                    {
                        pending.Push((spec, false));
                        pending.Push((not.Inner, true));
                    }
                    break;
                default:
                    results.Push(Leaf(spec, rootParameter));
                    break;
            }
        }
        return results.Pop();
    }

    private static Expression Leaf(ISpecification<T> spec, ParameterExpression rootParameter)
    {
        var expression = spec.ToExpression();
        var oldParameter = expression.Parameters[0];
        return ReferenceEquals(oldParameter, rootParameter)
            ? expression.Body
            : new ParameterReplacer(oldParameter, rootParameter).Visit(expression.Body);
    }

    private static bool IsLeaf(ISpecification<T> spec)
        => spec is not AndSpecification<T> and not OrSpecification<T> and not NotSpecification<T>;
}

/// <summary>
/// 规约构建器 — 简化组合规约的创建。
/// <para>
/// 通过静态工厂方法 <c>Spec&lt;T&gt;.Where(...)</c> 创建规约，
/// 然后链式组合。
/// </para>
/// </summary>
/// <example>
/// <code>
/// var spec = Spec&lt;Order&gt;.Where(o => o.Amount > 100)
///     .And(Spec&lt;Order&gt;.Where(o => o.Status == OrderStatus.Active));
///
/// // 内存判断（组合规约的 IsSatisfiedBy 使用短路逻辑）
/// if (spec.IsSatisfiedBy(order)) { ... }
///
/// // EF Core 查询（组合规约使用 ParameterReplacer，EF Core 8+ 可翻译为 SQL）
/// var activeOrders = dbContext.Orders.Where(spec.ToExpression()).ToList();
/// </code>
/// </example>
public static class Spec<T>
{
    /// <summary>
    /// 创建一个基于 lambda 表达式的规约。
    /// </summary>
    /// <param name="predicate">判断条件（同时也是 EF Core 的查询表达式）</param>
    public static ISpecification<T> Where(Expression<Func<T, bool>> predicate)
        => new ExpressionSpecification<T>(predicate);

    /// <summary>始终满足的规约（恒真）</summary>
    // P3 修复（十七轮）：static readonly 缓存（属性只初始化一次）——原实现每次访问
    // 都 new ExpressionSpecification 并 Compile 恒真 lambda，规约常在查询组合中
    // 高频访问（如 And(All) 兜底），造成重复分配与编译开销
    public static ISpecification<T> All { get; } = new ExpressionSpecification<T>(_ => true);

    /// <summary>始终不满足的规约（恒假）</summary>
    public static ISpecification<T> None { get; } = new ExpressionSpecification<T>(_ => false);
}

/// <summary>
/// 表达式规约实现 — 同时支持内存求值（<see cref="IsSatisfiedBy"/>）与查询翻译（<see cref="ToExpression"/>）。
/// <para>
/// ITM-073 修复：<c>Compile()</c> 从构造期延迟到首次 <see cref="IsSatisfiedBy"/> 调用——
/// 原实现构造即编译（含 <c>Spec&lt;T&gt;.All/None</c> 静态初始化），NativeAOT 下任何触碰
/// Spec&lt;T&gt; 的代码都会在构造期触发 PlatformNotSupportedException，且与
/// <see cref="Spec{T}"/> 文档承诺的"AOT 场景走 ToExpression() 零编译"矛盾。
/// 延迟后：仅内存求值路径需要动态代码（该路径由私有 helper <see cref="ExpressionSpecification{T}.Compile"/>
/// 的 [RequiresDynamicCode] 标注诚实声明，公共 API 不带标注以满足 AotContractTests），
/// ToExpression 查询翻译路径全程零编译，AOT 应用可安全使用 Spec&lt;T&gt; 组合查询。
/// </para>
/// </summary>
internal sealed class ExpressionSpecification<T> : ISpecification<T>
{
    private readonly Expression<Func<T, bool>> _expression;
    private Func<T, bool>? _compiled;

    public ExpressionSpecification(Expression<Func<T, bool>> expression)
    {
        _expression = expression ?? throw new ArgumentNullException(nameof(expression));
    }
    /// <summary>判断当前表达式规格是否满足指定实体（内存求值，结果缓存）。</summary>
    /// <remarks>
    /// ITM-073：编译延迟到首次内存求值（结果缓存），AOT 场景走 <see cref="ToExpression"/> 零编译；
    /// 编译动作收敛在私有 helper（<see cref="Compile"/>）并诚实标注 RequiresDynamicCode——
    /// 公共 API 不带该标注（AotContractTests 禁止 A 类程序集公共成员标注），
    /// 但此路径在 NativeAOT 下确实需要动态代码，故在调用点以 UnconditionalSuppressMessage
    /// 抑制 IL3050 并声明理由（对齐 conventions 抑制策略）。
    /// </remarks>
    [UnconditionalSuppressMessage("AOT", "IL3050:Members annotated with RequiresDynamicCodeAttribute may require dynamic code",
        Justification = "IsSatisfiedBy 的内存求值路径需要编译表达式树；AOT 场景应使用 ToExpression() 传给查询提供者（EF Core 等），该路径零编译。生产代码不在 AOT 环境下通过 IsSatisfiedBy 做内存评估。")]
    public bool IsSatisfiedBy(T entity)
    {
        // v25 P3 勘正族 C8：原 `_compiled ??= Compile(_expression)` 非原子——并发首调双写
        // 后写者覆盖先写者。镜像 SmartEnum 惰性初始化形态（Interlocked.CompareExchange 先到者胜 +
        // Volatile.Read 读取）：并发重复编译幂等无害（两个委托实例功能等价，丢弃其一），
        // Interlocked 只防覆盖竞态与重复劳动。
        var compiled = Volatile.Read(ref _compiled);
        if (compiled is null)
        {
            // 审计 2026-09-20 Q5：原写法 `Interlocked.CompareExchange(ref _compiled,
            // Compile(_expression), null)` 把 Compile()（Expression.Compile，IL 发射，
            // 本方法最贵操作）写在 CompareExchange 的实参里——它在比较**之前**无条件求值，
            // 并发首调时两个线程各编译一份、其中一份被丢弃。改为本地变量：仅当确认
            // _compiled 仍为 null 的那一个线程真正编译（失败的那次编译仍是必要成本，
            // 但至少不再每个进入线程都编译）。
            var fresh = Compile(_expression);
            Interlocked.CompareExchange(ref _compiled, fresh, null);
            compiled = Volatile.Read(ref _compiled);
        }
        return compiled(entity);
    }

    /// <summary>编译表达式树（ITM-073 延迟编译——首次内存求值才触发，结果缓存于 <c>_compiled</c>）。</summary>
    [RequiresDynamicCode("表达式树编译（Expression.Compile）在 NativeAOT 下不受支持；AOT 场景请使用 ToExpression() 传给查询提供者。")]
    private static Func<T, bool> Compile(Expression<Func<T, bool>> expression)
        => expression.Compile();

    public Expression<Func<T, bool>> ToExpression() => _expression;
}
