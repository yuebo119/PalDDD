// ─────────────────────────────────────────────────────────────
// 💾 ISagaStateStore<T> — Saga 状态持久化抽象
// ─────────────────────────────────────────────────────────────
using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.Transactions;

/// <summary>Saga 状态持久化抽象 — 解耦 Saga 存储与具体数据库实现</summary>
/// <remarks>
/// EF Core implementation is provided by the PalDDD.Transactions.EFCore adapter package.<br/>
/// 其他实现（MongoDB / Redis / DynamoDB）只需实现此接口即可接入 Saga 处理器。
/// </remarks>
/// <typeparam name="TState">Saga 状态类型</typeparam>
public interface ISagaStateStore<TState> where TState : SagaState
{    /// <summary>
     /// 获取一批活跃的 Saga 状态（<see cref="SagaStatus.Active"/> 与
     /// <see cref="SagaStatus.AwaitingHumanDecision"/>——三十四轮起中断态纳入扫描，
     /// 用于中断步骤超时兜底补偿；v43 勘正：IsTimedOut 判据含"步骤未成功完成"排除
     /// （ExecutedStepKeys 排除）——同状态已成功步骤的残留时间戳不再触发中断态兜底补偿）。
     /// </summary>
    ValueTask<IReadOnlyList<TState>> GetActiveSagasAsync(int batchSize, CancellationToken ct);

    /// <summary>
    /// 租约获取一批活跃 Saga，避免多实例后台扫描器重复处理同一状态。<br/>
    /// 扫描集含 <see cref="SagaStatus.Active"/> 与 <see cref="SagaStatus.AwaitingHumanDecision"/>
    ///（三十四轮中断态超时兜底）——是否补偿由 <c>SagaTimeoutProcessor.IsTimedOut</c> 门控：
    /// 中断步骤配置了 Timeout 且超期才触发补偿，否则仅经历租约获取/释放（显式无限等待）。
    /// </summary>
    ValueTask<IReadOnlyList<TState>> LeaseActiveSagasAsync(
        string owner,
        TimeSpan leaseDuration,
        int batchSize,
        CancellationToken ct);

    /// <summary>根据 ID 获取 Saga 状态</summary>
    ValueTask<TState?> GetByIdAsync(PalUlid sagaId, CancellationToken ct);

    /// <summary>
    /// 按生命周期状态列举 Saga（批次 B，2026-11-04）——读侧补齐：原有读方法只覆盖
    /// 「活跃 + 等待人工决策」两个状态，其余四态无法从抽象层列举，运维只能连库写裸 SQL。
    /// </summary>
    /// <param name="status">目标状态。必须为已定义值——传未定义值抛
    /// <see cref="InvalidOperationException"/>（拒绝静默返回空结果）。</param>
    /// <param name="maxCount">最多返回条数（正数）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <remarks>
    /// <para>
    /// 四栈语义统一为 <c>WHERE status = @status ORDER BY saga_id LIMIT @maxCount</c>
    ///（按 <c>saga_id</c> 排序使结果在跨栈、跨轮次之间可比；ULID 字典序即创建序）。
    /// 走既有 <c>(status)</c> 索引。
    /// </para>
    /// <para>
    /// <b>HITL 运营待办</b>的正确入口是本方法加
    /// <see cref="SagaStatus.AwaitingHumanDecision"/>——v5.0.0 删除了原先恒返回空列表的
    /// <c>ISagaManager.GetInterruptedSagasAsync</c>（误信其空返回等于「无人工待办」）。
    /// </para>
    /// <para>
    /// <b>为什么不给默认实现</b>：DIM 返回空列表会让未更新的自定义存储静默给出「查无此状态」，
    /// 正是本批次要消灭的假 API 形态。自定义实现必须显式提供。
    /// </para>
    /// </remarks>
    ValueTask<IReadOnlyList<TState>> GetByStatusAsync(
        SagaStatus status,
        int maxCount,
        CancellationToken ct = default);

    /// <summary>持久化 Saga 状态更改。</summary>
    /// <param name="state">被修改的状态实例。
    /// Dapper 适配器：必需，无变更跟踪。
    /// EF Core 适配器：内部使用 DbContext 变更跟踪，但建议传入以保持接口一致。</param>
    /// <param name="ct">取消令牌</param>
    /// <returns>受影响行数：<c>1</c> 表示写入生效；<c>0</c> 表示目标行不存在或乐观锁冲突
    /// （他实例已写同一 Saga），调用方据此判定本实例内存快照作废（P3 修复·十七轮：
    /// 统一 EF/Dapper/内存三实现的返回值语义，避免调用方按 0 行误判或漏判冲突）。</returns>
    ValueTask<int> SaveChangesAsync(TState state, CancellationToken ct);
}

/// <summary>
/// 单 Saga 定向租约能力（ADR-041，T1-02）——事件驱动执行路径在执行前获取「执行所有权」。
/// <para>
/// 与 <see cref="ISagaStateStore{TState}.LeaseActiveSagasAsync"/> 的批量扫描租约互补：
/// 批量租约服务超时扫描器（成批、按到期/轮转排序），本接口服务事件路径（按 sagaId 定向、
/// 失败即回可重试信号）。获取失败（行不存在或他人持有）返回 null，调用方抛
/// <see cref="SagaLeaseUnavailableException"/> 并退避重投，不执行任何步骤。
/// </para>
/// <para>
/// fencing：租约与释放都换代 <see cref="SagaState.Version"/>（+1），旧持有者的
/// <see cref="ISagaStateStore{TState}.SaveChangesAsync"/> 因版本落后返回 0——防写覆盖；
/// 「执行所有权」防的是重复执行（副作用），二者缺一不可（ADR-041 决策）。
/// </para>
/// </summary>
public interface ISagaSingleLeaseStore<TState> : ISagaStateStore<TState> where TState : SagaState
{
    /// <summary>
    /// 尝试租约单个 Saga。行不存在或已被他人持有（<c>leased_until &gt; now</c> 且
    /// <c>leased_by != owner</c>）返回 null；同 owner 重入视为续租（换代并刷新到期时刻）。
    /// </summary>
    ValueTask<TState?> TryLeaseAsync(
        PalUlid sagaId,
        string owner,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        CancellationToken ct = default);

    /// <summary>
    /// 释放本 owner 持有的租约（<c>leased_by = owner</c> 守卫，命中换代 +1 并清租约列）。
    /// 返回 false = 租约已被他人持有/换代（含 fence lost 后释放），调用方无需处理。
    /// </summary>
    ValueTask<bool> ReleaseLeaseAsync(string owner, PalUlid sagaId, CancellationToken ct = default);

    /// <summary>
    /// 按租约代号释放：除 owner 守卫外还要求持久化版本等于 <paramref name="expectedVersion"/>，
    /// 防止同 owner 重入换代后旧任务释放新租约。默认实现回退到无代号的 owner 守卫（兼容自定义存储）。
    /// </summary>
    ValueTask<bool> ReleaseLeaseAsync(
        string owner,
        PalUlid sagaId,
        int expectedVersion,
        CancellationToken ct = default)
        => ReleaseLeaseAsync(owner, sagaId, ct);
}

/// <summary>
/// 单笔租约保存合并能力（2026-12-15 评审 D3）：把业务快照保存与释放本 owner 租约合并为
/// 一条条件 UPDATE。条件为 <c>saga_id = id AND version = 预期版本 AND leased_by = owner</c>；
/// 成功返回 1 并把内存 <see cref="SagaState.Version"/> 推进一次（与
/// <see cref="ISagaStateStore{TState}.SaveChangesAsync"/> 相同的内存契约），持久化版本合计
/// +2（保存 +1、释放 +1，与分步 Save+Release 一致）。0 行表示版本冲突或租约已被换代——
/// 调用方不得再按 owner 释放，直接视为 fence lost。
/// </summary>
public interface ISagaSaveAndReleaseLeaseStore<TState> : ISagaSingleLeaseStore<TState> where TState : SagaState
{
    /// <summary>以版本与 owner 双守卫保存状态并释放租约（单条命令）。</summary>
    ValueTask<int> SaveChangesAndReleaseLeaseAsync(TState state, string owner, CancellationToken ct = default);
}

/// <summary>
/// 单 Saga 租约不可用（ADR-041）：目标 Saga 行不存在，或另一 owner 持有未过期的租约。
/// 语义为「可重试」——调用方应退避重投（Inbox 重试/DLQ），不得继续执行步骤。
/// </summary>
public sealed class SagaLeaseUnavailableException : Exception
{
    /// <summary>创建实例。</summary>
    public SagaLeaseUnavailableException()
    {
    }

    /// <summary>创建实例。</summary>
    public SagaLeaseUnavailableException(string message) : base(message)
    {
    }

    /// <summary>创建实例。</summary>
    public SagaLeaseUnavailableException(string message, Exception innerException) : base(message, innerException)
    {
    }

    /// <summary>创建实例（带 Saga 标识与持有者）。</summary>
    public SagaLeaseUnavailableException(PalUlid sagaId, string owner)
        : base($"Saga '{sagaId}' is unavailable for lease owner '{owner}' "
               + "(row missing or another owner holds an unexpired lease). Retry later; do not execute steps.")
        => SagaId = sagaId;

    /// <summary>目标 Saga 标识。</summary>
    public PalUlid SagaId { get; }
}

/// <summary>
/// 租约 fencing 失败（ADR-041）：保存时版本落后（租约已被收复/他人已写入），
/// 本实例的内存结果作废。语义为「不可重试」——调用方应重新加载 Saga 再决策，
/// 不得重放同一事件（该事件可能已被新持有者处理）。
/// </summary>
public sealed class SagaFenceLostException : Exception
{
    /// <summary>创建实例。</summary>
    public SagaFenceLostException()
    {
    }

    /// <summary>创建实例。</summary>
    public SagaFenceLostException(string message) : base(message)
    {
    }

    /// <summary>创建实例。</summary>
    public SagaFenceLostException(string message, Exception innerException) : base(message, innerException)
    {
    }

    /// <summary>创建实例（带 Saga 标识与持有者）。</summary>
    public SagaFenceLostException(PalUlid sagaId, string owner)
        : base($"Saga '{sagaId}' lease fence lost for owner '{owner}': the persisted version advanced "
               + "(lease taken over or a concurrent writer won). Reload the saga; do not replay the event.")
        => SagaId = sagaId;

    /// <summary>目标 Saga 标识。</summary>
    public PalUlid SagaId { get; }
}

/// <summary>
/// 到期时间租约能力（2026-10-19 性能迁移 M1）——只租约 <see cref="SagaState.NextCheckAt"/>
/// 已到期或为空的活跃 Saga。实现方在 SQL/查询层下推过滤；未实现本接口的自定义 store
/// 继续走 <see cref="ISagaStateStore{TState}.LeaseActiveSagasAsync"/> 全量路径。
/// <para>
/// 空值语义（2026-10-21）：活动 Saga 的 NextCheckAt 恒有值——无待检查步骤时为哨兵
/// <see cref="SagaState.NoPendingTimeout"/>；NULL 只来自迁移前存量行，实现方必须把 NULL
/// 视为到期（<c>NextCheckAt IS NULL OR NextCheckAt &lt;= now</c>），否则存量行永不扫描。
/// 首次扫描后 <c>SagaProcessor</c> 回填真实时刻或哨兵，无需独立回填即可用默认配置运行。
/// </para>
/// </summary>
public interface IDueTimeSagaStore<TState> : ISagaStateStore<TState> where TState : SagaState
{
    /// <summary>租约一批 NextCheckAt 已到期的活跃 Saga。</summary>
    ValueTask<IReadOnlyList<TState>> LeaseDueSagasAsync(
        string owner,
        TimeSpan leaseDuration,
        int batchSize,
        DateTimeOffset now,
        CancellationToken ct);
}

/// <summary>
/// Saga 租约批量释放能力（EPSL 地毯审计 2026-10-11 B-1，能力子接口——对齐
/// <c>IImmediateWriteOutboxStore</c> 先例：不破坏 <see cref="ISagaStateStore{TState}"/> 既有实现方）。
/// <para>超时扫描器对未超时 Saga 的租约释放（<c>SagaTimeoutProcessor.CheckTimeoutsAsync</c>
/// 非超时分支的常态路径）由此前的逐 saga <see cref="ISagaStateStore{TState}.SaveChangesAsync"/>
///（每 saga 一次 DB 往返 + 全量快照序列化；EF 栈还叠加全跟踪实体的 DetectChanges）改为
/// 单语句批量释放：仅清租约列并换代（version+1），以 <c>leased_by = owner</c> 为防抢占守卫
/// ——租约已被他实例抢占（重租换代）或已终态保存时，该行正确退化为不匹配（计入 0 行）。</para>
/// <para>⚠️ <b>已裁决取舍</b>：冲突信号粒度由「逐 saga Warning」收粗为「批次计数 Warning」
///（expected 与 affected 的差值，无法定位具体 saga）——P3（八轮）声明的排障信号保留、
/// 粒度收粗；需要逐条定位时存储未实现本接口即回落逐条路径。</para>
/// </summary>
public interface ISagaLeaseBatchStore<TState> : ISagaStateStore<TState> where TState : SagaState
{
    /// <summary>批量释放本 owner 持有的 Saga 租约（仅租约列 + 换代，不写业务字段）。</summary>
    /// <param name="owner">租约持有者（与 <see cref="ISagaStateStore{TState}.LeaseActiveSagasAsync"/> 的 owner 一致）。</param>
    /// <param name="sagas">待释放的 Saga 状态列表（只消费其 <see cref="SagaState.SagaId"/>；Dapper 栈按 Ulid 文本绑定）。</param>
    /// <param name="ct">取消令牌（终态写入语义下调用方传 <see cref="CancellationToken.None"/>）。</param>
    /// <returns>实际释放行数（<c>0 ≤ n ≤ sagas.Count</c>；<c>sagas.Count - n</c> = 被抢占/已换代的冲突数）。</returns>
    ValueTask<int> ReleaseLeasesAsync(string owner, IReadOnlyList<TState> sagas, CancellationToken ct);
}

/// <summary>
/// Saga 扫描轮转能力（2026-10-21 审计 P0）。legacy 全量扫描按 <c>created_at</c> 取前 N 条，
/// 释放后 <c>leased_until</c> 清 NULL 会让同一批永远排在最前：活跃 Saga 超过
/// <c>TimeoutScanBatchSize</c> 时后续行永不被扫描，超时补偿无法触发。
/// <para>
/// 实现方在释放时把 <c>leased_until</c> 写成本次扫描时间（过去时刻），租约查询按
/// <c>leased_until NULLS FIRST, created_at</c> 排序：从未扫描的行（NULL）优先，已扫描行按
/// 扫描时间轮转，形成无状态游标。三参数 <see cref="ISagaLeaseBatchStore{TState}.ReleaseLeasesAsync"/>
/// 保持清 NULL 的旧语义，供自定义 store 兼容；内置四栈实现本接口，处理器优先使用。
/// </para>
/// </summary>
public interface ISagaScanCursorStore<TState> : ISagaLeaseBatchStore<TState> where TState : SagaState
{
    /// <summary>批量释放租约，并把 <paramref name="checkedAt"/> 写入 <c>leased_until</c> 作为轮转游标。</summary>
    ValueTask<int> ReleaseLeasesAsync(
        string owner,
        IReadOnlyList<TState> sagas,
        DateTimeOffset checkedAt,
        CancellationToken ct);
}

/// <summary>
/// Saga 后台批量写入能力（2026-10-20 性能轮）。<see cref="SagaTimeoutProcessor{TState}"/> 的
/// 到期推进/回填/补偿终态此前逐 Saga <c>SaveChangesAsync</c>：每行一次提交，EF 栈每次
/// <c>SaveChanges</c> 还要遍历整个 ChangeTracker（与批内行数叠加成 O(n²)），PalORM/Dapper
/// 每行一次完整快照序列化。实现本接口后由处理器收集整批、一次提交；未实现的自定义 store
/// 保持逐行路径不变。
/// <para>
/// 失败隔离契约：<see cref="SaveManyAsync"/> 返回与入参同序的逐行结果（1=写入生效，
/// 0=行不存在或乐观锁冲突）。批量提交整体失败时实现方可返回全 0（本 tick 不写，租约由
/// LeaseDuration 兜底），不得把部分成功伪装成全成功。
/// </para>
/// </summary>
public interface ISagaBatchStateStore<TState> : ISagaStateStore<TState> where TState : SagaState
{
    /// <summary>
    /// 批量推进 NextCheckAt（只写 next_check_at + version，不重写业务快照）。
    /// <paramref name="owner"/> 非空时以 <c>leased_by = owner</c> 守卫本实例仍持有租约；
    /// 逐行版本不匹配计为 0。
    /// </summary>
    ValueTask<int> AdvanceNextCheckAtAsync(string owner, IReadOnlyList<TState> sagas, CancellationToken ct);

    /// <summary>批量保存完整状态（回填/补偿终态）。返回与 <paramref name="sagas"/> 同序的逐行结果。</summary>
    ValueTask<IReadOnlyList<int>> SaveManyAsync(IReadOnlyList<TState> sagas, CancellationToken ct);
}
