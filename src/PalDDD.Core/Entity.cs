// ═══════════════════════════════════════════════════════════════
// 👑 Entity（实体） — DDD 核心抽象
// ═══════════════════════════════════════════════════════════════
//
// 💡 设计原则：
//   ｜ 实体由"身份"（Identity）定义 —— 两个实体即使所有属性相同，只要 Id 不同，就是不同的实体。
//   ｜ 领域事件用单链表存储 —— O(1) 追加、零容器分配、零扩容。
//   ｜ 为什么不用 List&lt;T&gt;？因为 List 无参构造仍分配 List 对象自身（v70 勘正：内部数组用 Array.Empty 单例不分配），每个 Add 可能触发扩容。
//   ｜ 单链表在无事件时只占 16B（两个 null 指针），有事件时每事件一个节点对象（无容器开销；v62 勘正：原"88B/事件"具体数字无法从当前字段布局推导，改定性描述）。
// ═══════════════════════════════════════════════════════════════

using System.Diagnostics.CodeAnalysis;
using PalDDD.Core.Diagnostics;

namespace PalDDD.Core;

/// <summary>
/// 实体基类（无泛型 Id）—— 只负责领域事件的存储和清理。
/// <para>
/// 💡 <b>领域事件如何存储？</b><br/>
/// 通过单链表存储：_head 指向第一个事件，_tail 指向最后一个事件。<br/>
/// 性能特性：追加 O(1)，清空 O(1)，遍历 O(n)，无额外堆分配。
/// </para>
/// <para>
/// ⚠️ <b>线程安全</b>：instances are not thread-safe; one aggregate per concurrency context。<br/>
/// 领域事件的链表节点（<c>_head</c>/<c>_tail</c>）未做同步保护，跨线程共享同一聚合实例会出现竞态。<br/>
/// 推荐每个并发上下文（请求/事务/工作单元）持有独立的聚合实例，跨边界传递时通过值拷贝或新加载。
/// </para>
/// </summary>
public abstract class Entity
{
    private DomainEvent? _head;
    private DomainEvent? _tail;

    /// <summary>是否有未处理的领域事件</summary>
    public bool HasDomainEvents => _head is not null;

    /// <summary>
    /// 添加领域事件到链表尾部。
    /// <para>
    /// 💡 性能优化：O(1) 追加，零堆分配。用 _tail 指针避免每次追加都遍历整个链表。
    /// </para>
    /// </summary>
    protected void RaiseEvent(DomainEvent @event)
    {
        ArgumentNullException.ThrowIfNull(@event);
        // P3 修复（八轮评审）：单链表完整性防御——
        // ① 尾节点即同一实例时幂等跳过：否则 tail.Next = tail 形成自引用环（枚举死循环），
        //    仅清 Next 不够——tail 本身就是该实例时追加点与被追加点重合。
        // ② 追加前清引用：ClearDomainEvents 后复用旧实例时，残留 Next 会让幽灵事件复活；
        //    中链实例复用会截断其后事件（同实例重复发布属调用方误用，防御性取新链位置）。
        // ⚠️ 跨实体共享限制（九轮评审声明）：事件实例是节点本身——把已在实体 A 链中的事件
        //    Raise 给实体 B 会清掉其 Next，A 的链从此断为 [该事件]，后续事件静默不可达。
        //    事件不可跨聚合共享；确需同一事实传播给多个聚合时请各自 Raise 新实例。
        if (ReferenceEquals(_tail, @event)) return;
        // T0-04（2026-12-12 审计）：事件链截断检测。@event.Next 非空说明该事件已挂在
        // 另一条链中（或本链中部）——下方的 Next=null 会把原链从此处截断，后续事件静默
        // 不可达。这是调用方违反「事件不可跨聚合共享」契约的可观测信号：计数 + 继续
        //（不抛异常，保持既有防御性行为）。
        if (@event.Next is not null)
            PalMetrics.DomainEventChainTruncated.Add(1);
        @event.Next = null;
        if (_head is null) { _head = _tail = @event; }
        else { _tail!.Next = @event; _tail = @event; }
    }

    /// <summary>获取所有领域事件的只读视图（ref struct 枚举器，零分配 foreach）</summary>
    public DomainEventEnumerable DomainEvents() => new(_head);

    /// <summary>清空所有领域事件 —— 通常在 SaveChanges 成功后调用</summary>
    public void ClearDomainEvents()
    { _head = _tail = null; }
}

/// <summary>
/// 带强类型主键的实体 —— 用 DDD 身份模式替代基础类型 Id。
/// <para>
/// 💡 <b>通俗解释 —— 什么是实体？</b><br/>
/// 实体是"有身份"的对象。它的身份（Id）在生命周期中保持不变，即使其他属性变了。<br/>
/// 比如你换手机号后还是同一个人（身份证号不变）。
/// </para>
/// <para>
/// 💡 <b>为什么用强类型 Id 而不是 Guid？</b><br/>
/// Guid userId 和 Guid orderId 在编译期无法区分，容易写错参数顺序。<br/>
/// UserId id 和 OrderId id 是不同类型，编译器会阻止错误赋值。
/// </para>
/// </summary>
/// <typeparam name="TId">强类型 Id，如 UserId、OrderId</typeparam>
public abstract class Entity<TId> : Entity
    where TId : notnull, IEquatable<TId>
{
    /// <summary>实体唯一标识</summary>
    /// <remarks>
    /// ITM-224：get-only——构造后不可被对象初始化器覆盖（原 init 允许 new Entity(id1){ Id = id2 }
    /// 造成构造器与最终 Id 不一致的竞态）。EF Core 经构造函数绑定（protected Entity(TId id)），
    /// Dapper 经 SQL 直接映射，均不依赖 init setter。
    /// </remarks>
    public TId Id { get; }

    protected Entity(TId id)
    {
        // v60 P3：运行时 null 守卫（镜像 SmartEnum v35 ITM-284——where TId : notnull 仅约束
        // 编译期可空性标注，引用类型 ID 仍可运行时传 null，失败点远离构造处）
        ArgumentNullException.ThrowIfNull(id);
        Id = id;
    }

    /// <summary>
    /// 判断实体是否为瞬时状态（尚未持久化，Id 为默认值）。
    /// <para>
    /// T0-04（2026-12-12 审计）：改为 virtual——默认策略是「Id 等于 <c>default(TId)</c>」，
    /// 当 Id 类型的默认值有合法业务含义（如 int 自增主键从 0 开始且 0 可持久化）时，
    /// 派生实体可覆盖本方法给出自定义判据。覆盖时须同步 <see cref="GetHashCode"/> 依赖的
    /// 同一判据（两者都经本方法，覆盖一处即一致）。
    /// </para>
    /// </summary>
    public virtual bool IsTransient() => EqualityComparer<TId>.Default.Equals(Id, default);

    /// <summary>
    /// 相等性比较使用的实体类型——默认 <see cref="object.GetType"/>。
    /// <para>
    /// T0-04（2026-12-12 审计）：ORM 懒加载代理（EF Core / Castle DynamicProxy）的运行时类型
    /// 是实体的动态子类，精确 GetType 比较会把「代理实例 vs 实体实例」判为不等（同 Id 也
    /// 判不等）。命中该场景的实体覆盖本属性返回真实实体类型（如 <c>typeof(Order)</c>），
    /// Equals 即按覆盖后的类型比较。
    /// </para>
    /// </summary>
    protected virtual Type EqualityType => GetType();

    /// <summary>
    /// 判断两个实体是否相等 —— 基于 Id 的值相等性。
    /// <para>
    /// 💡 关键设计：类型必须完全匹配、两个瞬时实体视为不同、持久化实体只比较 Id。
    /// </para>
    /// </summary>
    public override bool Equals(object? obj)
    {
        // P1 修复（八轮评审）：Equals 自反性契约（x.Equals(x) 必须为 true）——
        // 瞬时实体的 Id 判等短路会让 e.Equals(e) 返回 false，放入 HashSet 后
        // Contains(同一实例) 找不到自身。引用相等先行短路，与 GetHashCode 的
        // "瞬态以引用相等性为准" 设计声明对齐。
        if (ReferenceEquals(this, obj)) return true;
        // T0-04：经 EqualityType 钩子比较——ORM 代理场景由实体覆盖返回真实类型。
        if (obj is not Entity<TId> other || EqualityType != other.EqualityType) return false;
        if (IsTransient() || other.IsTransient()) return false;
        return EqualityComparer<TId>.Default.Equals(Id, other.Id);
    }

    [SuppressMessage("Sonar", "S3249", Justification = "瞬态实体（未持久化）以引用相等性为准，base.GetHashCode() 是正确选择。")]
    [SuppressMessage("Sonar", "S3875", Justification = "== 运算符是实体值相等性 API 的一部分，对下游调用方更自然。")]
    public override int GetHashCode()
        => IsTransient() ? base.GetHashCode() : EqualityComparer<TId>.Default.GetHashCode(Id);

    public override string ToString() => $"{GetType().Name} [Id={Id}]";

    [SuppressMessage("Sonar", "S3875", Justification = "== 运算符是实体值相等性 API 的一部分，对下游调用方更自然。")]
    public static bool operator ==(Entity<TId>? left, Entity<TId>? right)
        => left?.Equals(right) ?? right is null;

    [SuppressMessage("Sonar", "S3875", Justification = "!= 与 == 配套，保持相等性 API 完整性。")]
    public static bool operator !=(Entity<TId>? left, Entity<TId>? right)
        => !(left == right);
}
