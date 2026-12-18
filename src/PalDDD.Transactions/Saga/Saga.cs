using PalDDD.Core.Diagnostics;
using System.Collections.Frozen;
using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.Transactions;

// ─────────────────────────────────────────────────────────────
// Saga 状态机编排器 — 长事务补偿 + 重试 + 超时
// ─────────────────────────────────────────────────────────────
//
// 💡 Saga 是什么？
//   ｜ 一个跨多个步骤的业务流程编排器。每个步骤可独立成功或失败。
//   ｜ 当任一步骤失败且重试耗尽时，Saga 执行补偿：回滚已成功执行的步骤。
//   ｜ 例如："下单→扣库存→扣款"中，如果"扣款"失败，Saga 会补偿"扣库存"（恢复库存）。
//   ｜
// 💡 步骤查找用 Dictionary 而非 List.Find：
//   ｜ List.Find 是 O(n)，当步骤数量增加时查找变慢。
//   ｜ Dictionary 是 O(1)，同时通过 _stepsInOrder 保持注册顺序供超时检测使用
//   ｜ （v39 P3 勘正：补偿顺序由 SagaState.ExecutedStepKeys 按执行顺序承载，非本 List）。
//
// 📁 文件拆分（Batch 8）：
//   ｜ 策略组件（补偿/超时）已提取为独立类：
//   ｜   SagaCompensation.cs · SagaTimeoutDetector.cs
//   ｜ 状态/步骤类型已提取：
//   ｜   SagaStatus.cs · SagaState.cs · SagaStep.cs
//   ｜ Saga<TState> 核心编排（When/ProcessEventAsync/HandleEventAsync）保持在单文件中。
//
// 🧩 Agent 增强能力（Batch 9）：
//   ｜ DispatchKind 枚举驱动步骤分发：FanOut / ChildSaga / Interrupt / Dynamic。
//   ｜ SagaExecutionObserver 贯穿全生命周期发射事件。
//   ｜ ISagaManager 提供中断恢复和子 Saga 执行。
// ─────────────────────────────────────────────────────────────

/// <summary>补偿策略</summary>
public enum CompensationPolicy
{
    /// <summary>无补偿 — 失败后不执行任何回滚</summary>
    None,

    /// <summary>逆序补偿 — 失败后按执行顺序逆序回滚已执行步骤（最后执行的先回滚）。
    /// v39 P3 勘正：原声明"按注册顺序逆序"失实——补偿范围与顺序以
    /// <see cref="SagaState.ExecutedStepKeys"/>（执行序）为准，与注册顺序无关</summary>
    Backward,

    /// <summary>正序补偿 — 失败后按执行顺序回滚已执行步骤（先执行的先回滚）。
    /// v39 P3 勘正：原声明"按注册顺序正序"失实，同 Backward 以执行序为准</summary>
    Forward
}

/// <summary>Saga 编排器基类 — 状态机 + 补偿 + 重试 + 超时 + Agent 增强能力</summary>
/// <typeparam name="TState">Saga 状态类型</typeparam>
/// <remarks>
/// 子类在构造函数中通过 <c>When</c> 方法定义状态转换规则。<br/>
/// 使用 FrozenDictionary 实现 O(1) 状态+事件查找（AOT 安全）。<br/>
/// 补偿按实际已执行步骤的逆序执行。<br/>
/// 内置重试策略：<see cref="MaxRetries"/> + <see cref="RetryBackoffPolicy"/> 控制失败重试。<br/>
/// 支持 4 种增强步骤类型：FanOut / ChildSaga / Interrupt / Dynamic。<br/>
/// 推荐使用 <see cref="ProcessEventAsync"/> 替代直接调用 <see cref="HandleEventAsync"/>，
/// 它自动处理重试和补偿。
/// </remarks>
public abstract class Saga<TState> where TState : SagaState, new()
{
    /// <summary>已注册的步骤 — 以 (状态名, 事件名) 元组为键，查找期零字符串拼接。
    /// 持久化 key（"State|EventName"）在注册期固化到 <see cref="SagaStepRegistration"/>，
    /// 仍用于 ExecutedStepKeys/StepStartedAt 与观察者事件，线格式不变。</summary>
    private readonly Dictionary<(string State, string? EventName), SagaStepRegistration> _stepsByKey = [];

    /// <summary>持久化 key 索引——动态路由按完整 key 查找时使用（仅注册期写入）。</summary>
    private readonly Dictionary<string, SagaStep> _stepsByStringKey = new(StringComparer.Ordinal);

    /// <summary>保持原始注册顺序（v29 P3 勘正：注册顺序由本 List 维护——Dictionary 枚举序无保证）。
    /// v39 P3 勘正用途声明：本 List 供超时检测（<see cref="TimeoutDetector"/>）与
    /// <see cref="Steps"/> 消费——补偿顺序由 <see cref="SagaState.ExecutedStepKeys"/> 承载，非本 List</summary>
    private readonly List<SagaStepRegistration> _stepsInOrder = [];

    private FrozenDictionary<(string State, string? EventName), SagaStepRegistration>? _frozen;
    private FrozenDictionary<string, SagaStep>? _frozenByStringKey;
    private IReadOnlyList<(string Key, SagaStep Step)>? _stepsView;
    // ADR-039（A4）：公开步骤表的投影快照缓存，注册时与 _stepsView 一并失效
    private IReadOnlyList<SagaStepDescriptor>? _stepDescriptors;

    // ═══════════════════════════════════════════════════════════════
    // 策略组件（内部组合，非多态替换）
    // ═══════════════════════════════════════════════════════════════

    private SagaCompensation<TState>? _compensation;
    private SagaTimeoutDetector<TState>? _timeoutDetector;

    // v65 P3（策略快照声明）：_compensation 惰性创建一次——构造时捕获当时的
    // CompensationPolicy（值快照）；此后修改 CompensationPolicy 不会传导到已缓存的
    // SagaCompensation 实例（其内部保留旧策略）。2026-10-21：查找表改为冻结索引，
    // Register 会同时失效 _compensation/_timeoutDetector，注册期新增步骤仍可见；
    // 支持范围不变，仍须在首次 ProcessEventAsync 前完成注册（见 When 的启动期单线程约束）。
    private SagaCompensation<TState> Compensation
        => _compensation ??= new(CompensationPolicy, GetFrozenByStringKey());

    private SagaTimeoutDetector<TState> TimeoutDetector
        => _timeoutDetector ??= new(_stepsInOrder);

    /// <summary>计算状态的下一次超时检查时间（M1 回填/测试入口）。</summary>
    internal DateTimeOffset? ComputeNextCheckAt(TState state)
        => TimeoutDetector.ComputeNextCheckAt(state);

    /// <summary>写入状态时同步 NextCheckAt；活动态无待检查超时时写哨兵，终态清空。</summary>
    private void UpdateNextCheckAt(TState state)
        => state.NextCheckAt = state.Status is SagaStatus.Active or SagaStatus.AwaitingHumanDecision
            ? TimeoutDetector.ComputeNextCheckAt(state) ?? SagaState.NoPendingTimeout
            : null;

    // ═══════════════════════════════════════════════════════════════
    // 策略配置
    // ═══════════════════════════════════════════════════════════════

    /// <summary>时间提供者 — 派生编排器可在测试中替换</summary>
    protected virtual TimeProvider Clock => TimeProvider.System;

    /// <summary>补偿策略 — 默认逆序补偿</summary>
    public CompensationPolicy CompensationPolicy { get; protected set; } = CompensationPolicy.Backward;

    /// <summary>最大重试次数 — 0 表示不重试</summary>
    /// <remarks>ITM-186 修复（二十九轮）：负值无语义（for 循环零次执行、静默跳过），setter 拒绝。</remarks>
    private int _maxRetries = 3;

    public int MaxRetries
    {
        get => _maxRetries;
        protected set
        {
            // ITM-186 修复：负重试次数会让重试循环零次执行、ProcessEventAsync 静默返回
            // current（步骤未执行也无异常），调用方误以为走完——断言非负。
#pragma warning disable MA0015 // 属性 setter 的 value 参数；异常指向属性名 MaxRetries 更可读
            ArgumentOutOfRangeException.ThrowIfNegative(value, nameof(MaxRetries));
#pragma warning restore MA0015
            _maxRetries = value;
        }
    }

    /// <summary>重试退避策略 — 默认固定 1 秒，保持历史 RetryDelay 语义</summary>
    public IRetryBackoffPolicy RetryBackoffPolicy { get; protected set; } = new FixedBackoffPolicy(TimeSpan.FromSeconds(1));

    /// <summary>重试间隔 — 兼容旧配置，赋值时同步为固定退避策略</summary>
    public TimeSpan RetryDelay
    {
        get => RetryBackoffPolicy.ComputeDelay(1);
        // v17 声明（v34 P3 勘正）：protected set 不做 null 校验——派生类显式置 null 属
        // 程序化配置错误。v17 原"重试路径 NRE 自曝"已被 v30 ComputeRetryDelaySafely
        // catch(Exception) 吞掉静默降级 1s 推翻：null 策略经降级守卫静默 1s，无异常暴露
        // ——配置错误检测靠调用方启动期校验（ValidateOnStart 模式）与步骤异常复现，非 NRE。
        protected set => RetryBackoffPolicy = new FixedBackoffPolicy(value);
    }

    /// <summary>
    /// v30 P3：重试延迟计算降级守卫（镜像 v29 OutboxBatchProcessor 的 ComputeDelay 降级形态）。
    /// 四处重试路径（Normal/FanOut/ChildSaga/Dynamic）原先裸调
    /// <c>Task.Delay(RetryBackoffPolicy.ComputeDelay(...))</c>——自定义策略的 ComputeDelay
    /// 抛异常时，策略异常会替换原始步骤异常向上传播（Task.Delay 实参求值即抛，步骤根因
    /// failures 与 AggregateException 均不再到达调用方）。降级为默认 1s（对齐 RetryDelay
    /// 默认 FixedBackoffPolicy(1s) 语义），保证重试循环按原始异常路径继续。
    /// </summary>
    /// <remarks>M3-5：降级时调用 <see cref="OnRetryDelayComputationFailed"/> 钩子——默认无操作，
    /// 派生类可重写以接入日志/指标（可观测性扩展点，不改变降级语义）。</remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "v30 P3：自定义退避策略的任意计算异常降级为 1s 默认延迟（镜像 v29 OutboxBatchProcessor 同款）——策略故障不得替换/吞掉原始步骤异常。")]
    private TimeSpan ComputeRetryDelaySafely(int attempt)
    {
        try
        {
            return RetryBackoffPolicy.ComputeDelay(attempt);
        }
        catch (Exception ex)
        {
            OnRetryDelayComputationFailed(ex);
            return TimeSpan.FromSeconds(1);
        }
    }

    /// <summary>
    /// 重试延迟计算失败的可观测性钩子——默认无操作（no-op）。M3-5。
    /// <para>
    /// <see cref="ComputeRetryDelaySafely"/> 在自定义 <see cref="RetryBackoffPolicy"/> 抛异常时
    /// 调用本方法，然后降级为 1s 默认延迟。派生类可重写以记录日志/指标；
    /// <see cref="DefaultSagaManager"/> 或观察者体系可在后续版本接入。
    /// 重写方法不应抛出异常（会替换原始步骤异常路径）。
    /// </para>
    /// </summary>
    /// <param name="ex">策略计算抛出的异常</param>
    protected virtual void OnRetryDelayComputationFailed(Exception ex) { }

    /// <summary>获取所有已注册的步骤（按注册顺序）</summary>
    /// <remarks>2026-10-21：注册项改为内部结构后按需投影一次并缓存，注册时失效；
    /// 该属性不在热路径，缓存避免调用方每次触发交付投影。</remarks>
    protected IReadOnlyList<(string Key, SagaStep Step)> Steps
        => _stepsView ??= _stepsInOrder.Select(static r => (r.Key, r.Step)).ToArray();

    /// <summary>
    /// 只读步骤表（ADR-039 / 审计 A4）：返回已注册步骤的 key、分发类型与超时。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Steps"/> 是 <c>protected</c>，框架此前无公开枚举入口——<c>DynamicStep.Route</c>
    /// 返回未知 key 时零信号，拼写错误与滚动发布窗口期未注册新 key 在观测上不可区分。
    /// 本方法给宿主/运维一个可查询的步骤清单（启动期自检、诊断端点、健康探针）。
    /// </para>
    /// <para>
    /// 返回的是<b>投影快照</b>（不可变 DTO），不暴露 <see cref="SagaStep"/> 本身——
    /// 步骤委托与可变成员不进公共面。<see cref="SagaStepDescriptor.Timeout"/> 与
    /// <see cref="SagaStep.Timeout"/> 同义（仅快照超时检测器消费）。
    /// </para>
    /// </remarks>
    public IReadOnlyList<SagaStepDescriptor> GetRegisteredSteps()
        => _stepDescriptors ??= _stepsInOrder
            .Select(static r => new SagaStepDescriptor(r.Key, r.Step.DispatchKind, r.Step.Timeout))
            .ToArray();

    // ═══════════════════════════════════════════════════════════════
    // Saga 管理器（中断恢复 + 子 Saga 执行）
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Saga 管理器——提供中断恢复和子 Saga 执行能力。<br/>
    /// 可由 DI 注入或手动设置。若为 null，<c>ChildSagaStep</c> 仍会由临时
    /// <see cref="DefaultSagaManager"/> 执行；但子 Saga 内含 <see cref="InterruptStep"/> 时，
    /// 决策条目注册到该临时实例并在返回时丢弃（决策不可达，Saga 滞留
    /// <see cref="SagaStatus.AwaitingHumanDecision"/>）。恢复流程需要非 null 的 manager。<br/>
    /// ⚠️ <b>中断后果（P3 声明·十七轮；三十四轮兜底落地）</b>：<see cref="InterruptStep"/> 执行时若本属性为 null
    /// （或非 <see cref="DefaultSagaManager"/> 类型），中断条目无处注册——该 Saga 状态已被置为
    /// <see cref="SagaStatus.AwaitingHumanDecision"/> 且无人能消费后续人工决策，将<b>滞留</b>在中断态。
    /// 滞留时长由中断步骤的 <see cref="SagaStep.Timeout"/> 决定：<br/>
    /// - <b>配置了 Timeout</b>：超期后 <c>SagaProcessor.CheckTimeoutsAsync</c> 扫描
    ///   （三十四轮起 <c>LeaseActiveSagasAsync</c> 纳入 AwaitingHumanDecision）命中
    ///   <c>IsTimedOut</c>，触发补偿回滚（Status → Compensated）——人工决策超时兜底；<br/>
    /// - <b>未配置 Timeout</b>：显式无限等待——仅人工决策可恢复，超时扫描永不命中。<br/>
    /// 使用 Interrupt 步骤前必须设置本属性。
    /// <para>
    /// v65 P3（DI 声明）：本属性为普通读写属性，<b>DI 容器不会自动注入</b>——基础设施在构造
    /// 编排器时无法感知其类型参数，需调用方显式赋值（<c>saga.SagaManager = manager;</c>，
    /// 通常在派生构造函数或宿主装配代码中完成，并与 <see cref="ISagaManager"/> 的 DI 单例
    /// 实例复用）。
    /// </para>
    /// </summary>
    public ISagaManager? SagaManager { get; set; }

    /// <summary>
    /// 解析子 Saga 编排器。派生类可重写以提供自定义解析逻辑（如从 DI 容器）。
    /// 默认返回 null。T3-03：该泛型回调仅作兼容入口；AOT 路径应优先给
    /// <see cref="ChildSagaStep{TChildState, TInput, TOutput}"/> 提供显式工厂，
    /// 非泛型父步骤执行不通过反射调用泛型方法。
    /// </summary>
    /// <typeparam name="TChildState">子 Saga 状态类型</typeparam>
    protected virtual Saga<TChildState>? ResolveChildSaga<TChildState>()
        where TChildState : SagaState, new()
        => null;

    // ═══════════════════════════════════════════════════════════════
    // 步骤注册
    // ═══════════════════════════════════════════════════════════════

    /// <summary>定义状态转换——通过事件类型精确匹配。</summary>
    /// <remarks>
    /// 必须在启动期单线程调用（通常从派生编排器的构造函数中调用）。<br/>
    /// 首次 <see cref="ProcessEventAsync"/> 调用后不得再添加步骤——<br/>
    /// <see cref="_stepsByKey"/> 和 <see cref="_frozen"/> 的读写无同步保护，<br/>
    /// 并发调用可能导致状态不一致或 FrozenDictionary 构建时的数据损坏。
    /// </remarks>
    internal void When(string state, Type eventType, SagaStep step)
        => Register(state, eventType, step);

    /// <summary>定义状态转换——泛型版本，消除 typeof(TEvent) 样板</summary>
    protected void When<TEvent>(string state, SagaStep step)
        => Register(state, typeof(TEvent), step);

    /// <summary>定义状态转换（简化版 — 不指定事件类型，任何事件触发）</summary>
    protected internal void When(string state, SagaStep step)
        => Register(state, null, step);

    /// <summary>
    /// 注册（或覆盖）一个步骤。key 在注册期固化，运行期按 (state, eventType) 元组查找，
    /// 不再为每个事件拼接 "State|EventName" 字符串。重复注册同（状态, 事件）时先移除旧项，
    /// 防止超时扫描执行已作废步骤。
    /// </summary>
    private void Register(string state, Type? eventType, SagaStep step)
    {
        var key = SagaKey.Make(state, eventType);
        // 事件段沿用旧字符串键的 Type.Name 语义：ChildSagaInputEvent 是嵌套泛型类型，
        // 父/子 Saga 的泛型实例不同但 Name 相同，按 Type 引用匹配会断开父子路由。
        var eventName = eventType?.Name;
        var registration = new SagaStepRegistration(state, eventName, key, step);
        _stepsInOrder.RemoveAll(existing => existing.State == state && existing.EventName == eventName);
        _stepsByKey[(state, eventName)] = registration;
        _stepsByStringKey[key] = step;
        _stepsInOrder.Add(registration);
        _frozen = null;
        _frozenByStringKey = null;
        _stepsView = null;
        _stepDescriptors = null;
        // 策略组件持有查找表快照：注册后重建，保持"注册期单线程、首次执行前完成"契约下的可见性。
        _compensation = null;
        _timeoutDetector = null;
    }

    /// <summary>注册动态路由步骤——运行时根据状态决定下一步 key。</summary>
    protected void WhenDynamic(string state, DynamicStep step)
        => When(state, step);

    /// <summary>注册动态路由步骤（事件精确匹配版本）。</summary>
    protected void WhenDynamic<TEvent>(string state, DynamicStep step)
        => When<TEvent>(state, step);

    // ═══════════════════════════════════════════════════════════════
    // 事件处理（带重试 + 补偿 + Agent 增强能力分发）
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// 在租约保护下执行一次事件（ADR-041，T1-02）——事件驱动路径的「执行所有权」入口。
    /// <para>
    /// 时序：<c>TryLeaseAsync</c>（他人持有即抛 <see cref="SagaLeaseUnavailableException"/>，
    /// 不执行任何步骤）→ <see cref="ProcessEventAsync"/>（内存编排，含步骤重试与补偿）→
    /// <c>SaveChangesAsync</c>（0 行即租约换代/版本冲突，抛 <see cref="SagaFenceLostException"/>）
    /// → <c>ReleaseLeaseAsync</c>（成功与 fence lost 路径释放；外部取消与保存异常不释放，
    /// 由 LeaseDuration 自然过期）。
    /// </para>
    /// <para>
    /// 存储须实现 <see cref="ISagaSingleLeaseStore{TState}"/>；未实现时抛
    /// <see cref="NotSupportedException"/>（不静默降级为无租约执行）。不含本能力的调用方
    /// 继续使用 <see cref="ProcessEventAsync"/>，其语义为「调用方保证串行」。
    /// </para>
    /// </summary>
    /// <param name="state">当前 Saga 状态（以 SagaId 寻址；其余字段以存储行为准）。</param>
    /// <param name="event">触发事件。</param>
    /// <param name="store">状态存储（须实现 <see cref="ISagaSingleLeaseStore{TState}"/>）。</param>
    /// <param name="owner">租约持有者标识（多实例部署时须唯一）。</param>
    /// <param name="leaseDuration">租约时长（步骤执行超过该时长会被他人抢占，步骤须幂等）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>保存成功的执行结果状态。</returns>
    public async ValueTask<TState> ExecuteLeasedAsync(
        TState state,
        object @event,
        ISagaStateStore<TState> store,
        string owner,
        TimeSpan leaseDuration,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(@event);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        if (store is not ISagaSingleLeaseStore<TState> leaseStore)
        {
            throw new NotSupportedException(
                $"Saga store '{store.GetType().FullName}' does not implement "
                + $"ISagaSingleLeaseStore<{typeof(TState).Name}>; ExecuteLeasedAsync requires "
                + "single-saga leasing (ADR-041). Use ProcessEventAsync with caller-guaranteed "
                + "serialization instead, or implement the capability interface.");
        }

        var leased = await leaseStore
            .TryLeaseAsync(state.SagaId, owner, leaseDuration, Clock.GetUtcNow(), ct)
            .ConfigureAwait(false)
            ?? throw new SagaLeaseUnavailableException(state.SagaId, owner);

        var leaseVersion = leased.Version;
        var release = false;
        var releaseExpectedVersion = leaseVersion;
        try
        {
            var result = await ProcessEventAsync(leased, @event, ct).ConfigureAwait(false);
            // R06（2026-12-15 评审）：步骤可替换业务快照（返回新实例），但必须保留租约凭证
            // 的 ID 与预期版本——否则新实例的默认 SagaId/Version=0 会被存储层当作新建插入，
            // 库中同时存在原行与新行。替换实例统一归一为租约身份与预期版本；ID 不一致是
            // 步骤契约错误，显式拒绝。
            if (!ReferenceEquals(result, leased))
            {
                if (result.SagaId != leased.SagaId)
                    throw new InvalidOperationException(
                        $"Saga step returned a state with SagaId '{result.SagaId}' but the leased saga id is '{leased.SagaId}'. "
                        + "A step may replace the state instance but must preserve the leased SagaId.");
                result.Version = leased.Version;
            }
            // R08（2026-12-15 评审）：业务已完成后的保存不再受调用方取消令牌影响——步骤已
            // 产生副作用，必须确定提交结果（取消不能把已完成业务的结果丢弃）。步骤执行前
            // 或执行中的外部取消仍由 ProcessEventAsync 内的 OCE 路径上抛（不保存、不释放）。
            if (store is ISagaSaveAndReleaseLeaseStore<TState> combinedStore)
            {
                // D3（2026-12-15 评审）：保存与释放按版本+owner 双守卫合并为单条命令。
                var combined = await combinedStore
                    .SaveChangesAndReleaseLeaseAsync(result, owner, CancellationToken.None)
                    .ConfigureAwait(false);
                if (combined == 0)
                    throw new SagaFenceLostException(result.SagaId, owner);
                return result;
            }
            var saved = await store.SaveChangesAsync(result, CancellationToken.None).ConfigureAwait(false);
            // 保存已发生（含 0 行）：释放；按持久化版本守卫，0 行时自然拒绝且不会释放同 owner 新租约。
            release = true;
            if (saved == 0)
                throw new SagaFenceLostException(result.SagaId, owner);
            releaseExpectedVersion = result.Version;
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // T3-14：重试耗尽时 ProcessEventAsync 已在内存把状态置为终态（Compensated /
            // CompensationFailed）后抛 AggregateException。修前该终态不落库、租约不释放，
            // 租约到期后整条流程重放并重复执行补偿副作用。这里保存内存终态（fencing 仍生效：
            // Version 落后时 SaveChanges 返回 0），保存失败只记指标，原始异常照常上抛。
            if (leased.Status is SagaStatus.Compensated or SagaStatus.CompensationFailed)
            {
                try
                {
                    var terminalSaved = await store.SaveChangesAsync(leased, CancellationToken.None).ConfigureAwait(false);
                    if (terminalSaved > 0)
                        releaseExpectedVersion = leased.Version;
                }
                catch (Exception saveEx) when (saveEx is not OutOfMemoryException)
                {
                    // 复用补偿失败指标：语义是「补偿终态未能可靠持久化」，与动作失败同族。
                    PalMetrics.SagaCompensationFailed.Add(1);
                }
            }
            // 终态已尽力落库；无论保存结果如何都按租约版本释放，避免占锁到过期且不释放新租约。
            release = true;
            throw;
        }
        finally
        {
            if (release)
            {
                await leaseStore.ReleaseLeaseAsync(owner, state.SagaId, releaseExpectedVersion, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
    }

    /// <summary>处理事件并自动重试 — 所有重试耗尽后补偿全部已执行步骤</summary>
    /// <remarks>
    /// 这是对外推荐的主入口。与 <see cref="HandleEventAsync"/> 不同，<br/>
    /// 此方法自动处理失败重试和补偿编排。<br/>
    /// 支持 4 种增强步骤类型：FanOut / ChildSaga / Interrupt / Dynamic。<br/>
    /// 补偿范围：所有已成功执行的步骤（按执行顺序或其逆序，由 <see cref="CompensationPolicy"/> 控制；v39 P3 勘正——原"按注册顺序或逆序"失实，补偿以 <see cref="SagaState.ExecutedStepKeys"/> 执行序为准），<br/>
    /// 而非仅当前失败的步骤。<br/>
    /// 重试策略见 <see cref="MaxRetries"/> 和 <see cref="RetryBackoffPolicy"/>。
    /// <para>
    /// ADR-041：本方法<b>不含租约</b>——并发安全由 <c>Version</c> 乐观锁保证「写不覆盖」，
    /// 但不防「两个执行者都跑过步骤」（副作用泄漏）。多实例或并发消费同一 Saga 时必须改用
    /// <see cref="ExecuteLeasedAsync"/>（租约 + fencing）；继续调用本方法视为「调用方保证串行」。
    /// </para>
    /// </remarks>
    /// <param name="current">当前 Saga 状态</param>
    /// <param name="event">触发事件</param>
    /// <param name="ct">取消令牌</param>
    /// <returns>新的 Saga 状态</returns>
    public async ValueTask<TState> ProcessEventAsync(TState current, object @event, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(@event);

        var eventType = @event.GetType();

        // 查找实际命中的注册步骤：精确匹配 (state, eventType)，通配匹配 (state, null)。
        // 2026-10-21：元组查找替代 "State|EventName" 字符串构造，每事件少一次字符串分配。
        var match = FindStep(current, eventType);
        if (match is null)
            return current; // P3-SRC-101 宽容语义；注：此路径发生在 SafeObserveStarted 前，观察端零观测（v17 声明的不对称，刻意保留以兼容无匹配静默跳过的既有消费形态）

        var registration = match.Value;
        var stepKey = registration.Key;
        var step = registration.Step;
        var wasCompleted = current.Status == SagaStatus.Completed;

        // 记录实际命中步骤的开始时间，用于精确超时计算。
        // ⚠️ v17 边界声明：StepStartedAt 只写不清、重入不刷新——状态回流到已执行步骤并滞留
        // 超期时会再次命中 IsTimedOut 触发兜底补偿（"滞留→补偿"宣称语义的自然延伸，
        // 与三十四轮中断态纳入同设计）。重入场景需要刷新时间戳的调用方请自行管理。
        if (!current.StepStartedAt.TryGetValue(stepKey, out var startedAt))
        {
            startedAt = Clock.GetUtcNow();
            current.StepStartedAt[stepKey] = startedAt;
        }
        // M1：当前步骤开始后立即刷新到期时间；步骤返回的新状态在 RecordExecutedStep 再算一次。
        UpdateNextCheckAt(current);

        var observer = SagaExecutionObserver.Current;

        // M1-09：Saga 真实状态转换 span（低基数：Saga 类型名 + from/to 状态名；无监听器短路零分配）。
        var activity = PalActivitySource.StartSagaTransition(GetType().Name, current.CurrentState, current.CurrentState);
        try
        {
            TState result;

            // ── 分发：根据 DispatchKind 选择执行路径 ──
            switch (step.DispatchKind)
            {
                case StepDispatchKind.FanOut:
                    result = await ExecuteFanOutStepAsync(
                        current, stepKey, step, wasCompleted, startedAt, observer, ct).ConfigureAwait(false);
                    break;

                case StepDispatchKind.ChildSaga:
#pragma warning disable IL2026, IL3050 // ChildSaga dispatch uses reflection; safe in non-AOT scenarios
                    result = await ExecuteChildSagaStepAsync(
                        current, stepKey, step, wasCompleted, startedAt, observer, ct).ConfigureAwait(false);
#pragma warning restore IL2026, IL3050
                    break;

                case StepDispatchKind.Interrupt:
                    // v29 P3：wasCompleted 死参数移除——ExecuteInterruptStep 挂起语义不产出 Completed
                    // 终态（置 AwaitingHumanDecision），其余分发路径用于 Completed 指标判重的该参数
                    // 在本路径从未被读取；私有方法单调用点，签名同步收敛
                    result = ExecuteInterruptStep(
                        current, stepKey, (InterruptStep)step, startedAt, observer);
                    break;

                case StepDispatchKind.Dynamic:
                    result = await ExecuteDynamicStepAsync(
                        current, stepKey, (DynamicStep)step, @event, wasCompleted, startedAt, observer, ct).ConfigureAwait(false);
                    break;

                default:
                    // Normal — 标准重试循环
                    result = await ExecuteNormalStepAsync(
                        current, stepKey, step, @event, wasCompleted, startedAt, observer, ct).ConfigureAwait(false);
                    break;
            }

            activity?.SetTag("pal.saga.to", result.CurrentState);
            return result;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.GetType().Name);
            throw;
        }
        finally
        {
            activity?.Dispose();
        }
    }

    private void RecordExecutedStep(TState current, TState result, string stepKey, DateTimeOffset startedAt)
    {
        // R3（P1-3）：TryAdd 单哈希查找替代 ContainsKey+索引器双查（语义等价：已存在不覆盖）
        result.StepStartedAt.TryAdd(stepKey, startedAt);

        // A6（S1 轮，2026-10-15）：同实例合轨守卫——六调用点中五处传 (current, current)
        // （FanOut/ChildSaga/Interrupt/Dynamic 立即车道等，步骤原地改状态），旧形态对每个
        // 已执行 key 做一次线性 Contains（同实例下必然命中、零添加），k 次执行累计 O(k²)
        // 次字符串比较。同实例时只剩 stepKey 的存在性判定。
        // 跨实例合并（Normal/Dynamic 车道 result 为新实例）改 HashSet 去重——O(k) 替代
        // O(k²)，该路径非常态（每 saga 每步一次），一次分配换平方级比较下降。
        if (!ReferenceEquals(current, result))
        {
            var existing = new HashSet<string>(result.ExecutedStepKeys, StringComparer.Ordinal);
            foreach (var key in current.ExecutedStepKeys)
                if (existing.Add(key))
                    result.ExecutedStepKeys.Add(key);
            // R14：同步合并前序步骤开始时间——原实现只 TryAdd 当前步骤，跨实例路径下前序
            // 时间戳全部丢失 → ComputeNextCheckAt 返回 null → NextCheckAt 写哨兵，超时兜底静默关闭。
            foreach (var pair in current.StepStartedAt)
                result.StepStartedAt.TryAdd(pair.Key, pair.Value);
        }

        if (!result.ExecutedStepKeys.Contains(stepKey))
            result.ExecutedStepKeys.Add(stepKey);

        // M1：步骤完成后的状态可能已切换；按新状态/新步骤重算到期时间，终态写 null。
        UpdateNextCheckAt(result);
    }

    // ═══════════════════════════════════════════════════════════════
    // Normal 步骤执行（标准重试 + 补偿）
    // ═══════════════════════════════════════════════════════════════

    // ─────────────────────────────────────────────────────────────
    // ITM-212：Observer best-effort 安全调用——Sink 异常不影响业务结果
    // ─────────────────────────────────────────────────────────────

    // ── SafeObserve 族边界声明（v17 补文，四方法共用；R08 修订）──
    // R08（2026-12-15 评审）：此前 catch 过滤 `when (obsEx is not OCE)` 让 Sink 的 OCE 传播，
    // 被 RunRetryLaneAsync 误判为业务步骤失败（重试一次并补偿，步骤执行两次）。现全部隔离
    // （含 OCE）——观察者是 best-effort 通道，任何观察异常都不得重放业务步骤或改变结果。
    // 外部取消仍由步骤自身响应取消令牌（ct）传播 OCE，与观察者无关。
    // 派生 saga 的 RetryBackoffPolicy（protected set）同理无守卫——置 null 属程序化配置错误，
    // 框架不防（v34 P3 勘正：null 策略经 ComputeRetryDelaySafely 降级守卫静默 1s，无异常
    // 暴露——配置错误检测靠调用方启动期校验（ValidateOnStart 模式）与步骤异常复现，非 NRE）。
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "R08：观察者 best-effort 通道，任何异常（含 OCE）都必须隔离，不得重放业务步骤或替换原始异常。")]
    private static async ValueTask SafeObserveCompletedAsync(
        SagaExecutionObserver? observer, PalUlid sagaId, string stepKey, TimeSpan elapsed, CancellationToken ct)
    {
        if (observer is null) return;
        try
        {
            await observer.OnStepCompleted(sagaId, stepKey, elapsed, ct).ConfigureAwait(false);
        }
        catch (Exception obsEx)
        {
            // R08（2026-12-15 评审）：观察者异常全部隔离（含 OCE）。修前放过 OCE，Sink 抛
            // TaskCanceledException 会被 RunRetryLaneAsync 当成业务失败重试并补偿——业务已
            // 成功执行两次。观察者是 best-effort 通道，任何异常都不得重放业务步骤。
            System.Diagnostics.Activity.Current?.AddEvent(new(
                "saga.observer.step-completed-failed",
                tags: new System.Diagnostics.ActivityTagsCollection { ["error"] = obsEx.Message, ["step"] = stepKey }));
        }
    }

    // 三十八轮 P3 修复（ITM-212 防护补全）：OnStepStarted/OnStepFailed 原为直调——Sink 抛异常
    // 会使步骤未执行即失败 / 替换遮蔽原始步骤异常，与 ISagaEventSink "尽力语义"不符。
    // 对齐 SafeObserveCompletedAsync 同款隔离。

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "R08：观察者 best-effort 通道，任何异常（含 OCE）都必须隔离，不得重放业务步骤或替换原始异常。")]
    private static async ValueTask SafeObserveStartedAsync(
        SagaExecutionObserver? observer, PalUlid sagaId, string stepKey, CancellationToken ct)
    {
        if (observer is null) return;
        try
        {
            await observer.OnStepStarted(sagaId, stepKey, ct).ConfigureAwait(false);
        }
        catch (Exception obsEx)
        {
            System.Diagnostics.Activity.Current?.AddEvent(new(
                "saga.observer.step-started-failed",
                tags: new System.Diagnostics.ActivityTagsCollection { ["error"] = obsEx.Message, ["step"] = stepKey }));
        }
    }

    /// <summary>必须在原步骤异常继续向上传播的调用点调用（catch 块内，或抛出前——
    /// v43 P3 Dynamic 路由拒绝路径）——观察者异常被吞，原始异常继续向上传播。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "R08：观察者 best-effort 通道，任何异常（含 OCE）都必须隔离，不得重放业务步骤或替换原始异常。")]
    private static async ValueTask SafeObserveFailedAsync(
        SagaExecutionObserver? observer, PalUlid sagaId, string stepKey, Exception stepError, CancellationToken ct)
    {
        if (observer is null) return;
        try
        {
            await observer.OnStepFailed(sagaId, stepKey, stepError, ct).ConfigureAwait(false);
        }
        catch (Exception obsEx)
        {
            System.Diagnostics.Activity.Current?.AddEvent(new(
                "saga.observer.step-failed-notify-error",
                tags: new System.Diagnostics.ActivityTagsCollection { ["error"] = obsEx.Message, ["step"] = stepKey }));
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // 四车道共享重试-补偿骨架（decision-2026-09-17 Option A，2026-09-19 抽取）
    // ═══════════════════════════════════════════════════════════════

    /// <summary>四车道共享的重试-补偿控制流（Normal/FanOut/ChildSaga/Dynamic 的
    /// for-attempt 循环与 catch 族唯一实现）。车道差异全部经委托参数化：执行体（attempt）、
    /// 耗尽文案（exhaustedMessage）、补偿目标（compensateTarget——Dynamic 传路由目标的
    /// (matchedKey, matchedStep)，其余车道传 (stepKey, step)）。
    /// <para>
    /// P3 修复（十七轮）·补偿失败嵌套的唯一权威出处（原四份复制收敛于此）：补偿自身抛出
    /// 会替换原步骤失败异常向上传播，步骤根因（failures）丢失——catch 后把补偿异常并入
    /// failures 抛出，外层 AggregateException 同时携带步骤失败与补偿失败（文案后缀
    /// "and compensation also failed"）。原三份车道内指针注释随本次收敛删除。
    /// </para>
    /// <para>
    /// 观察点边界：SafeObserveStarted 在骨架外（Dynamic 在 Route/未知 key 检查之后、
    /// ITM-069 dispatch 校验之前发射——路由失败不产生 Started 事件；被 ITM-069 拒绝的
    /// 路径有 Started，由 v43 P3 补发配对 Failed）；SafeObserveCompleted 在 attempt 委托内
    /// （各车道的计时对象与记录键不同——Dynamic 的 Record 用 matchedKey、observe 用 stepKey）；
    /// SafeObserveFailed 在骨架内（四车道同构 stepKey 归因，含 P3-SRC-603 声明）。
    /// </para>
    /// </summary>
    private async ValueTask<TState> RunRetryLaneAsync(
        TState current, string stepKey,
        SagaExecutionObserver? observer,
        Func<CancellationToken, ValueTask<TState>> attempt,
        Func<int, string> exhaustedMessage,
        (string Key, SagaStep Step) compensateTarget,
        CancellationToken ct)
    {
        // R3（P1-3，2026-10-14 性能实施轮）：failures 惰性建——成功路径（常态）原每次调用
        // 无条件分配空 List（~32B/步），首个失败再建；throw 点此前必有 Add，非空可证。
        List<Exception>? failures = null;
        for (int attemptNo = 0; attemptNo <= MaxRetries; attemptNo++)
        {
            try
            {
                return await attempt(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // T0-02（2026-12-12 审计）：只有外部取消才直接逃逸。修前任意 OCE 都被当
                // 关停——步骤内部 linked-CTS 超时（TaskCanceledException）既不重试也不补偿，
                // 与「瞬时失败」语义相悖。非外部取消的 OCE 落入下方重试/补偿车道。
                throw;
            }
            catch (Exception ex) when (attemptNo < MaxRetries)
            {
                // 失败但还有重试次数 — 等待后继续
                // 使用 Clock（TimeProvider）控制延迟，测试中可注入 FakeTimeProvider 实现确定性重试时序
                (failures ??= []).Add(ex);
                await Task.Delay(ComputeRetryDelaySafely(attemptNo + 1), Clock, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 所有重试耗尽 — 补偿所有已成功执行的步骤（含当前步骤如果有补偿）
                // T0-02：过滤放宽为全部异常——外部取消已被上一 catch 拦截，此处残留的
                // OCE 只可能是非外部取消（超时），须与普通失败同样进入补偿。
                (failures ??= []).Add(ex);

                // 三十八轮 P3：观察者异常被吞，原始步骤异常 ex 继续传播
                await SafeObserveFailedAsync(observer, current.SagaId, stepKey, ex, ct).ConfigureAwait(false);

                try
                {
                    await CompensateExecutedStepsAsync(current, compensateTarget.Key, compensateTarget.Step, ct).ConfigureAwait(false);
                }
                catch (Exception compensationEx) when (compensationEx is not OperationCanceledException)
                {
                    failures.Add(compensationEx);
                    throw new AggregateException(
                        exhaustedMessage(attemptNo) + " and compensation also failed. See inner exceptions.",
                        failures);
                }
                throw new AggregateException(
                    exhaustedMessage(attemptNo) + ". See inner exceptions for each attempt.",
                    failures);
            }
        }
        return current;
    }

    private async ValueTask<TState> ExecuteNormalStepAsync(
        TState current, string stepKey, SagaStep step, object @event,
        bool wasCompleted, DateTimeOffset startedAt,
        SagaExecutionObserver? observer, CancellationToken ct)
    {
        await SafeObserveStartedAsync(observer, current.SagaId, stepKey, ct).ConfigureAwait(false);

        return await RunRetryLaneAsync(current, stepKey, observer,
            attempt: async token =>
            {
                // R3（P1-3）：GetTimestamp/GetElapsedTime 静态对替代 Stopwatch.StartNew——
                // 后者每步骤执行分配一个 Stopwatch 对象（~40B），计时语义逐字等价
                var startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                var result = (TState)await step.ExecuteAsync(current, @event, token).ConfigureAwait(false);
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(startTimestamp);

                if (!wasCompleted && result.Status == SagaStatus.Completed)
                    PalMetrics.SagaCompleted.Add(1);

                RecordExecutedStep(current, result, stepKey, startedAt);

                // ITM-212：Observer best-effort——Sink 异常不重放业务步骤
                await SafeObserveCompletedAsync(observer, current.SagaId, stepKey, elapsed, token).ConfigureAwait(false);

                return result;
            },
            exhaustedMessage: attemptNo =>
                $"Saga step '{stepKey}' failed after {attemptNo + 1} attempts (MaxRetries={MaxRetries})",
            compensateTarget: (stepKey, step), ct).ConfigureAwait(false);
    }

    // ═══════════════════════════════════════════════════════════════
    // FanOut 步骤执行
    // ═══════════════════════════════════════════════════════════════

    private async ValueTask<TState> ExecuteFanOutStepAsync(
        TState current, string stepKey, SagaStep step,
        bool wasCompleted, DateTimeOffset startedAt,
        SagaExecutionObserver? observer, CancellationToken ct)
    {
        if (step is not IInternalFanOutStep fanOutStep)
            throw new InvalidOperationException(
                $"Step '{stepKey}' has DispatchKind.FanOut but does not implement IInternalFanOutStep.");

        await SafeObserveStartedAsync(observer, current.SagaId, stepKey, ct).ConfigureAwait(false);

        return await RunRetryLaneAsync(current, stepKey, observer,
            attempt: async token =>
            {
                // R3（P1-3）：GetTimestamp/GetElapsedTime 替代 Stopwatch.StartNew（同 Normal 车道）
                var startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                var result = await fanOutStep.ExecuteFanOutAsync(current, token).ConfigureAwait(false);
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(startTimestamp);

                if (!result.AllSucceeded)
                {
                    // 部分失败——合并异常
                    var aggEx = new AggregateException(
                        $"FanOut step '{stepKey}' had {result.Failed.Count} failures out of {result.Failed.Count + result.Completed.Count} items.",
                        result.Failed.Select(f => f.Error));
                    throw aggEx;
                }

                // 指标修正（三轮评审反弹终结）：FanOut/ChildSaga 步骤不写 Status——
                // saga 完成由用户回调（如 ApplyOutput 设 Completed）或后续步骤决定。
                // 与 Normal 路径同判 current.Status == Completed：用户回调设置了完成态
                // 则计数；FanOutStep 从不写 Status 时本指标不触发是正确行为。
                if (!wasCompleted && current.Status == SagaStatus.Completed)
                    PalMetrics.SagaCompleted.Add(1);

                RecordExecutedStep(current, current, stepKey, startedAt);

                await SafeObserveCompletedAsync(observer, current.SagaId, stepKey, elapsed, token).ConfigureAwait(false);

                return current;
            },
            exhaustedMessage: attemptNo =>
                $"FanOut step '{stepKey}' failed after {attemptNo + 1} attempts (MaxRetries={MaxRetries})",
            compensateTarget: (stepKey, step), ct).ConfigureAwait(false);
    }

    // ═══════════════════════════════════════════════════════════════
    // ChildSaga 步骤执行
    // ═══════════════════════════════════════════════════════════════

    private async ValueTask<TState> ExecuteChildSagaStepAsync(
        TState current, string stepKey, SagaStep step,
        bool wasCompleted, DateTimeOffset startedAt,
        SagaExecutionObserver? observer, CancellationToken ct)
    {
        if (step is not IInternalChildSagaStep childStep)
            throw new InvalidOperationException(
                $"Step '{stepKey}' has DispatchKind.ChildSaga but does not implement IInternalChildSagaStep.");

        var childStateType = childStep.ChildStateType;

        // Resolve the child saga orchestrator through the step's compiled-in delegate.
        var resolved = childStep.ResolveChildSaga(static () => null);
        if (resolved is null)
            throw new InvalidOperationException(
                $"Child saga orchestrator for state type '{childStateType.Name}' could not be resolved. "
                + "Override ResolveChildSaga<T>() or provide a child saga factory to the step.");

        // P3-SRC-401 声明（保留）：子 saga 含 InterruptStep 且未显式设 SagaManager 时，中断条目
        // 落入其临时 DefaultSagaManager 实例（执行完丢弃），滞留中断态无警告；含 Interrupt 的
        // 子 saga 必须显式设 SagaManager（见 InterruptStep 的 HITL 设计注释）。

        await SafeObserveStartedAsync(observer, current.SagaId, stepKey, ct).ConfigureAwait(false);

        return await RunRetryLaneAsync(current, stepKey, observer,
            attempt: async token =>
            {
                // 每 attempt 重建 child state（decision §1.4-6 行为锁定：失败重试不复用
                // 旧实例——创建位于循环体内是刻意设计，表征测试在案）
                var childState = childStep.CreateChildState();
                var input = childStep.ExtractInput(current);

                // Execute child saga via non-generic dispatch (avoids dynamic keyword)
                var childEvent = new ChildSagaInputEvent(input);
                // R3（P1-3）：GetTimestamp/GetElapsedTime 替代 Stopwatch.StartNew（Normal 车道同款）
                // T3-01/T3-02（2026-12-13/14）：非泛型分派经 IChildSagaRuntime
                // （ChildSagaStep 编译期特化实现，零反射）；旧反射分派已删除。
                var startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                var finalChildState = await childStep.ExecuteAsync(
                    resolved, childState, childEvent, token).ConfigureAwait(false);
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(startTimestamp);

                // R14 F3：子 Saga 停在 AwaitingHumanDecision（含 InterruptStep 的子流程）时
                // 既未完成也未失败；原实现直接 ApplyOutput + RecordExecutedStep，把父步骤记为
                // 成功并继续后续步骤——静默越过未获人工批准的审批子流程。子 Saga 的中断条目
                // 挂在 manager 内且子状态不持久化，父继续后无法再恢复它，故必须失败可见。
                // 只拦 AWD：正常成功的子 Saga 保持 Active（终态由用户回调决定），不能按
                // Completed 判定，否则误伤现有 ChildSaga 成功路径。
                if (finalChildState.Status == SagaStatus.AwaitingHumanDecision)
                {
                    throw new InvalidOperationException(
                        $"Child saga step '{stepKey}' cannot proceed: child saga '{resolved.GetType().Name}' "
                        + $"is AwaitingHumanDecision (parent saga '{current.SagaId}'). Human-in-the-loop "
                        + "InterruptStep is not supported inside a ChildSagaStep; model the approval at the "
                        + "parent saga level or run the child saga as an independent top-level saga.");
                }

                // Apply child output back to parent
                childStep.ApplyOutput(current, finalChildState);

                // 指标修正（三轮评审反弹终结）：FanOut/ChildSaga 步骤不写 Status——
                // saga 完成由用户回调（如 ApplyOutput 设 Completed）或后续步骤决定。
                // 与 Normal 路径同判 current.Status == Completed：用户回调设置了完成态
                // 则计数；FanOutStep 从不写 Status 时本指标不触发是正确行为。
                if (!wasCompleted && current.Status == SagaStatus.Completed)
                    PalMetrics.SagaCompleted.Add(1);

                RecordExecutedStep(current, current, stepKey, startedAt);

                await SafeObserveCompletedAsync(observer, current.SagaId, stepKey, elapsed, token).ConfigureAwait(false);

                return current;
            },
            exhaustedMessage: attemptNo =>
                $"ChildSaga step '{stepKey}' failed after {attemptNo + 1} attempts (MaxRetries={MaxRetries})",
            compensateTarget: (stepKey, step), ct).ConfigureAwait(false);
    }

    // T3-03：非泛型父步骤不再按运行时子状态类型反射调用 ResolveChildSaga<T>()。
    // 默认回调明确返回 null，ChildSagaStep 的显式工厂成为编译期解析路径；未提供
    // 工厂、且派生父 Saga 也未以兼容回调形式提供子编排器时，执行点 fail-fast。

    /// <summary>
    /// 子 Saga 输入事件——包装 <see cref="ChildSagaStep{TChildState, TInput, TOutput}"/> 的 inputSelector 提取值
    /// 传递给子 Saga。
    /// </summary>
    /// <remarks>
    /// v35 P2 修复：internal→public——原 internal 使子 Saga（通常位于用户程序集）无法以
    /// 本类型作 <c>When&lt;ChildSagaInputEvent&gt;</c> 泛型参数（精确 key 永不可注册，仅能
    /// 通配注册且通配回调解包不了 internal 类型），inputSelector 提取的输入对子 Saga 用户
    /// 代码不可达——输入通道被封死（ChildSagaStep 测试覆盖 0% 掩盖至今）。公开后子 Saga
    /// 可精确注册路由并读取 <see cref="Input"/>。
    /// </remarks>
    // v35 P3（P3 修复代编译修复）：CA1034——子 Saga 输入事件与 Saga&lt;TState&gt; 的
    // When/inputSelector 契约强内聚，提升为顶层反而弱化归属并扩大 API 面
    //（镜像 MessageConsumeContext 同款抑制先例）
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1034",
        Justification = "子 Saga 输入事件与 Saga<TState> 的 When/inputSelector 契约强内聚，提升为顶层反而弱化归属并扩大 API 面。")]
    public sealed class ChildSagaInputEvent
    {
        public object? Input { get; }
        public ChildSagaInputEvent(object? input) => Input = input;
    }

    // ═══════════════════════════════════════════════════════════════
    // Interrupt 步骤执行
    // ═══════════════════════════════════════════════════════════════

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "R08：观察者 best-effort 通道，任何异常（含 OCE）都必须隔离，不得重放业务步骤或替换原始异常。")]
    private TState ExecuteInterruptStep(
        TState current, string stepKey, InterruptStep step,
        DateTimeOffset startedAt,
        SagaExecutionObserver? observer)
    {
        // v28 P3 修复：注册前移到状态变更之前——原顺序先改状态（AWD + RecordExecutedStep）
        // 后注册，RegisterInterrupted 抛 IOE（v27 失效集拒绝：Saga 已被超时补偿失效）时
        // 状态污染无回滚（内存实体滞留 AWD 但中断条目未建立）。前移后注册成功才改状态，
        // 失效拒绝路径状态零污染。时序评估：ResumeDispatch 闭包捕获的是 current 实例引用、
        // 延迟到人工决策（ResumeAsync）时才调用，届时状态已改；RecordExecutedStep 为纯
        // 内存写（注册后执行不抛）；OnStatusChanged 仍在注册后发射——对外语义不变。
        // 注册到 ISagaManager（T3-16 接口化）
        // P3 声明（十七轮）：SagaManager 为 null 时本块跳过——下方把状态置为
        // AwaitingHumanDecision，但中断条目无处注册，人工决策无人消费，saga 永久滞留
        // 中断态（详见 SagaManager 属性 XML doc 的后果声明）。非 null 但未实现
        // RegisterInterrupted 的 manager 由接口 DIM 在本次调用显式抛 NotSupportedException
        //（修前以 is DefaultSagaManager 特判，外部实现被静默排除且注册点不可达）。
        // P2 修复（八轮）：闭包捕获恢复派发——ResumeAsync 到达决策时以决策为事件重新
        // 进入 ProcessEventAsync 管线（此前仅暂存决策且无人消费）。
        SagaManager?.RegisterInterrupted(
            current.SagaId,
            async (decision, dispatchCt) =>
                await ProcessEventAsync(current, decision, dispatchCt).ConfigureAwait(false));

        // 挂起 Saga：设置 AwaitingHumanDecision 状态
        var oldStatus = current.Status;
        current.Status = SagaStatus.AwaitingHumanDecision;
        current.InterruptReason = step.InterruptReason;

        RecordExecutedStep(current, current, stepKey, startedAt);

        // Emit status change via observer（能力实证轮 v12 补隔离——原 fire-and-forget 只抑制了
        // CA2012 警告，Sink 同步抛异常仍会逃逸，违背 :280 "ITM-212 观察者异常不影响业务结果"——
        // 对齐 SafeObserve 族第五个观察点；此上下文无法 await（Interrupt 同步），catch 后记
        // Activity 事件，与 fire-and-forget 的尽力语义一致）
        if (observer is not null)
        {
#pragma warning disable CA2012 // ValueTask 不应被忽略——Interrupt 步骤为同步执行
            try
            {
                var vt = observer.OnStatusChanged(current.SagaId, oldStatus, SagaStatus.AwaitingHumanDecision, CancellationToken.None);
                // v13 异步半面补全（CAP-2 完整闭环）：同步 try-catch 只捕半面——真异步 Sink 故障
                // 落入被丢弃的 ValueTask 无任何观测。Preserve 后挂 OnlyOnFaulted 延续记 Activity
                // （尽力观测，不阻塞 Interrupt 同步路径）。
                if (!vt.IsCompletedSuccessfully)
                    _ = vt.Preserve().AsTask().ContinueWith(
                        t => RecordObserverFault(t.Exception!.GetBaseException()),
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted,
                        TaskScheduler.Default); // v14 修正：漏传 OnlyOnFaulted——原版每次正常完成也执行延续，t.Exception 为 null 时延续内 NRE 被静默吞掉
            }
            catch (Exception obsEx)
            {
                RecordObserverFault(obsEx);
            }
#pragma warning restore CA2012
        }

        return current;

        // v13：观察者故障的统一记录点（同步 catch 与异步 OnlyOnFaulted 延续共用）
        static void RecordObserverFault(Exception obsEx)
        {
            System.Diagnostics.Activity.Current?.AddEvent(new(
                "saga.observer.status-changed-failed",
                tags: new System.Diagnostics.ActivityTagsCollection { ["error"] = obsEx.Message }));
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // Dynamic 步骤执行
    // ═══════════════════════════════════════════════════════════════

    private async ValueTask<TState> ExecuteDynamicStepAsync(
        TState current, string stepKey, DynamicStep step, object @event,
        bool wasCompleted, DateTimeOffset startedAt,
        SagaExecutionObserver? observer, CancellationToken ct)
    {
        // P3-SRC-603（R45）声明：观察者 OnStepStarted/Completed/Failed 上报的是 DynamicStep
        // 注册键（stepKey 参数）而非路由目标键（matchedKey）——实际执行体与计时对象是 matchedKey。
        // 耗时/失败在观察端归因到 Dynamic 入口名下属刻意设计（跟踪 Dynamic 分发总量）。
        // 路由到目标步骤 key
        // v40/v41 勘正：Route 求值失败按 fail-fast 直接抛出（AggregateException 包装
        // 提升 router 异常的可定位性 + OCE 过滤防关停信号被吞）——不进下段重试/补偿
        // 管线（throw 位于重试循环之前，v40 注释曾误称"补偿链消费"，A 片复核证伪）。
        // 前序已执行步骤的 ExecutedStepKeys 消费由 SagaTimeoutProcessor 超时兜底或
        // 调用方 catch 后自行处理；嵌套子 Saga 场景经反射包装为步骤失败可获父级重试
        string targetKey;
        try
        {
            targetKey = step.Route(current);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // EPSL 地毯审计 2026-10-16 A 批 #12：失败列表惰性建——成功路径（常态）原每次
            // 分发无条件分配空 List（~32B/步），Dynamic 车道是 R3 四车道共享骨架惰性化
            //（同文件 failures 先例）的漏格姊妹；失败列表只在 catch 内构建。
            List<Exception> routeFailures = [ex];
            throw new AggregateException(
                $"DynamicStep '{step.Name}' 路由函数执行失败", routeFailures);
        }

        // 在已注册步骤中查找（动态路由以完整 key 为输入，走字符串索引）
        var dict = GetFrozenByStringKey();
        if (!dict.TryGetValue(targetKey, out var routedStep))
        {
            // P3-SRC-101 设计意图声明：未注册 key 静默返回 current 为刻意宽容——对比下方
            // ITM-069 对"路由到特殊步骤"的显式拒绝：路由表可演进（滚动发布窗口期新事件
            // 先到、旧版本未注册新步骤 key），未知 key 容忍使 saga 停留当前状态等待后续
            // 事件，而非炸掉整条管线；特殊步骤分发则是结构性错误（execute 为 null!，必
            // NRE），故显式拒绝。两种处置的差异是刻意的
            return current;
        }

        await SafeObserveStartedAsync(observer, current.SagaId, stepKey, ct).ConfigureAwait(false);

        // 递归分发到路由步骤（可能也是特殊步骤）
        // 使用 HandleEventAsync 的查找逻辑，但走的是当前状态+事件类型的匹配
        var (matchedKey, matchedStep) = (targetKey, routedStep);

        // ITM-069：特殊步骤（FanOut/Interrupt/Dynamic/ChildSaga）的 execute 为 null!，
        // 直接路由分发会 NRE 且错误信息不指向真实原因。显式拒绝并给出可定位的错误。
        if (matchedStep.DispatchKind != StepDispatchKind.Normal)
        {
            // v43 P3：补观测链——SafeObserveStartedAsync（上方）已发射而拒绝路径直接
            // throw 无 OnStepFailed，观察端看到步骤开始后无终态事件（观测链悬空）。
            // 构造异常先观测后抛出（镜像骨架 catch 内 SafeObserveFailedAsync 形态；
            // stepKey 用 Dynamic 注册键，对齐 P3-SRC-603 归因声明）。
            var dispatchEx = new InvalidOperationException(
                $"DynamicStep 路由目标 '{matchedKey}' 是 {matchedStep.DispatchKind} 类型步骤，不支持事件路由分发；路由目标必须是普通步骤。");
            await SafeObserveFailedAsync(observer, current.SagaId, stepKey, dispatchEx, ct).ConfigureAwait(false);
            throw dispatchEx;
        }

        // 记录动态步骤本身（ITM-775 修复：原位置在校验**之前**——被 ITM-069 拒绝的 dispatch
        // 尚未执行任何步骤，却已由 RecordExecutedStep 写入 ExecutedStepKeys（该函数无条件追加
        // stepKey），而 SagaCompensation 的契约是「只补偿实际已执行的步骤，避免补偿未执行步骤」
        //（SagaCompensation.cs:29-30、:85）→ 拒绝路径会让补偿补偿一个从未执行的步骤。
        // 移到校验之后：拒绝路径不再污染轨迹；正常路径记录时机不变（仍在执行循环之前）。
        //
        // ⚠️ 失败路径的轨迹语义（2026-09-20 审计 A2 回应，非缺陷）：本键在**执行前**记录，故路由目标
        // 重试耗尽失败时 dynKey 仍在 ExecutedStepKeys 中，CompensateExecutedStepsAsync 会连带调用
        // DynamicStep 自身的 compensate（目标步骤补偿优先，见 :466 的 failedStep 优先回滚）。这是
        // 刻意设计而非疏漏：DynamicStep 不执行业务动作，其 compensate 的语义是回滚 router 路由决策
        // 的副作用；P3-SRC-603 双键轨迹的完整形态由表征测试
        // DynamicLaneTests.Exhausted_CompensatesTarget_ObserverSeesDynamicKey 锁定（断言
        // CompensationLog 含 target-compensated 与 dyn-compensated 两项）。「失败路径不记 dynKey」
        // 的改向已由 DECISION-2026-10-27-saga-dynkey-trajectory 定案**维持现状**（删 dynKey 会让
        // 路由决策副作用的回滚静默消失，漏补偿无兜底；见 docs/review/ 对应决策文档）。
        RecordExecutedStep(current, current, stepKey, startedAt);

        return await RunRetryLaneAsync(current, stepKey, observer,
            attempt: async token =>
            {
                // R3（P1-3）：GetTimestamp/GetElapsedTime 替代 Stopwatch.StartNew（同 Normal 车道）
                var startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                var result = (TState)await matchedStep.ExecuteAsync(current, @event, token).ConfigureAwait(false);
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(startTimestamp);

                if (!wasCompleted && result.Status == SagaStatus.Completed)
                    PalMetrics.SagaCompleted.Add(1);

                // P3-SRC-603 的轨迹面：Record 用 matchedKey（实际执行体），
                // 观察事件用 stepKey（Dynamic 入口归因）——与上方 RecordExecutedStep
                // 记 stepKey 共同构成双键轨迹（表征测试 Success_RecordsBothKeys 在案）
                RecordExecutedStep(current, result, matchedKey, startedAt);

                // ITM-212：Observer best-effort——Sink 异常不重放业务步骤
                // P3-SRC-214：删除冗余 observer null 包裹——SafeObserveCompletedAsync 内部
                // 已判 null，对齐 Normal/FanOut/ChildSaga 三路径的直调形态
                await SafeObserveCompletedAsync(observer, current.SagaId, stepKey, elapsed, token).ConfigureAwait(false);

                return result;
            },
            exhaustedMessage: attemptNo =>
                $"Dynamic step '{stepKey}' routed to '{matchedKey}' failed after {attemptNo + 1} attempts (MaxRetries={MaxRetries})",
            compensateTarget: (matchedKey, matchedStep), ct).ConfigureAwait(false);
    }

    // ═══════════════════════════════════════════════════════════════
    // HandleEventAsync（无重试无补偿，直接执行）
    // ═══════════════════════════════════════════════════════════════

    /// <summary>处理事件 — 查找匹配的状态转换并执行（无重试，无补偿）</summary>
    /// <remarks>
    /// v25 P3 行为族 B4（契约声明）：经本入口执行的步骤不记录
    /// <see cref="SagaState.ExecutedStepKeys"/>/<see cref="SagaState.StepStartedAt"/>——
    /// 后续 <see cref="ProcessEventAsync"/> 失败触发的补偿范围不含此步骤；
    /// 需要参与补偿轨迹的步骤应走 <see cref="ProcessEventAsync"/>。
    /// </remarks>
    public async ValueTask<TState> HandleEventAsync(TState current, object @event, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(@event);

        var match = FindStep(current, @event.GetType());
        if (match is null) return current;

        // 修复覆盖残留（ITM-069 只守卫了 ProcessEventAsync 路由路径）：本入口同样
        // 不支持特殊步骤（FanOut/ChildSaga/Interrupt/Dynamic 的 execute 为 null! 契约）
        if (match.Value.Step.DispatchKind != StepDispatchKind.Normal)
            throw new InvalidOperationException(
                $"HandleEventAsync 命中步骤 '{match.Value.Key}' 是 {match.Value.Step.DispatchKind} 类型，仅支持在编排器 When(...) 注册的普通步骤上直接事件处理；特殊步骤须走 ProcessEventAsync。");

        var activity = PalActivitySource.StartSagaTransition(GetType().Name, current.CurrentState, current.CurrentState);
        try
        {
            var result = (TState)await match.Value.Step.ExecuteAsync(current, @event, ct).ConfigureAwait(false);
            activity?.SetTag("pal.saga.to", result.CurrentState);
            return result;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.GetType().Name);
            throw;
        }
        finally
        {
            activity?.Dispose();
        }
    }

    /// <summary>查找匹配步骤（不执行）：先精确匹配 (state, eventType)，再通配 (state, null)。</summary>
    private SagaStepRegistration? FindStep(TState current, Type eventType)
    {
        // R09（2026-12-15 评审）：终态不重开——补偿流程只迁移 Status 不覆写 CurrentState
        //（补偿后 CurrentState 可能仍为失败前的状态名），普通事件再次送达会命中同一步骤
        // 重放业务并重复补偿。终态 Saga 的新一轮业务须由调用方显式创建新 Saga（带新操作号）。
        if (current.Status is SagaStatus.Completed or SagaStatus.Compensated or SagaStatus.CompensationFailed)
            return null;

        var dict = GetFrozen();

        if (dict.TryGetValue((current.CurrentState, eventType.Name), out var exact))
            return exact;

        return dict.TryGetValue((current.CurrentState, null), out var wildcard)
            ? wildcard
            : null;
    }

    // ═══════════════════════════════════════════════════════════════
    // 补偿
    // ═══════════════════════════════════════════════════════════════

    private async ValueTask CompensateExecutedStepsAsync(
        TState state, string failedStepKey, SagaStep failedStep, CancellationToken ct)
    {
        var observer = SagaExecutionObserver.Current;
        // v9 P2-1 修复：OnCompensationStarted 原为直 await——Sink 抛异常时下方真实补偿被跳过，
        // 且异常被外层 catch (compensationEx) 误并入"补偿也失败"聚合（补偿实际未执行却报失败）。
        // 对齐 SafeObserve 族（ITM-212 姊妹补全）：观察者异常隔离为 Activity 事件，补偿照常执行。
        await SafeObserveCompensationStartedAsync(observer, state.SagaId, failedStepKey, ct).ConfigureAwait(false);

        await Compensation.CompensateExecutedStepsAsync(state, failedStepKey, failedStep, ct).ConfigureAwait(false);
    }

    /// <summary>补偿开始观察的隔离版（v9 P2-1）——Sink 异常不得阻断真实补偿（ISagaEventSink 尽力语义）。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "R08：观察者 best-effort 通道，任何异常（含 OCE）都必须隔离，不得重放业务步骤或替换原始异常。")]
    private static async ValueTask SafeObserveCompensationStartedAsync(
        SagaExecutionObserver? observer, PalUlid sagaId, string stepKey, CancellationToken ct)
    {
        if (observer is null) return;
        try
        {
            await observer.OnCompensationStarted(sagaId, stepKey, ct).ConfigureAwait(false);
        }
        catch (Exception obsEx)
        {
            System.Diagnostics.Activity.Current?.AddEvent(new(
                "saga.observer.compensation-started-failed",
                tags: new System.Diagnostics.ActivityTagsCollection { ["error"] = obsEx.Message, ["step"] = stepKey }));
        }
    }

    /// <inheritdoc cref="SagaCompensation{TState}.CompensateAllAsync"/>
    public async ValueTask CompensateAsync(TState state, CancellationToken ct = default)
        => await Compensation.CompensateAllAsync(state, ct).ConfigureAwait(false);

    // ═══════════════════════════════════════════════════════════════
    // 超时检测
    // ═══════════════════════════════════════════════════════════════

    /// <inheritdoc cref="SagaTimeoutDetector{TState}.IsTimedOut"/>
    public bool IsTimedOut(TState state, DateTimeOffset now, out IReadOnlyList<SagaStep> timedOutSteps)
        => TimeoutDetector.IsTimedOut(state, now, out timedOutSteps);

    // ═══════════════════════════════════════════════════════════════
    // 内部辅助
    // ═══════════════════════════════════════════════════════════════

    private FrozenDictionary<(string State, string? EventName), SagaStepRegistration> GetFrozen()
        => _frozen ??= _stepsByKey.ToFrozenDictionary();

    /// <summary>持久化 key 索引（动态路由用）——注册期写入，首次使用时冻结。</summary>
    private FrozenDictionary<string, SagaStep> GetFrozenByStringKey()
        => _frozenByStringKey ??= _stepsByStringKey.ToFrozenDictionary(StringComparer.Ordinal);
}
