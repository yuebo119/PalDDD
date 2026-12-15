using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.Transactions;

// ─────────────────────────────────────────────────────────────
// 内存发件箱存储 — 测试和开发用
// ─────────────────────────────────────────────────────────────
//
// 💡 租约模式：
//   ｜ LeasePendingMessagesAsync 原子地获取消息处理权并设置 LockedBy + LockedUntil。
//   ｜ 其他实例在租约未过期前无法获取相同消息——实现多实例去重。
//   ｜
// 💡 RetryCount 递增：
//   ｜ ReleaseForRetry 内递增计数——确保与状态变更在同一逻辑操作中原子化。
//   ｜ 调用方（OutboxBatchProcessor）无需单独维护计数。
//
// 💡 2026-11-26 性能轮（结构重写，行为逐条保持）：
//   ｜ 原实现每次租约都对全表做「LINQ 排序 + 建全表引用索引表」，每次批量标记都建
//   ｜ 「全表引用索引集合」再 RemoveAll——成本随积压线性增长。实测（本机 .NET 11）：
//   ｜ 积压 1 千 7 µs / 53 KB，1 万 1,380 µs / 1.2 MB，10 万 12,761 µs / 17 MB，
//   ｜ 50 万 69,829 µs / 79 MB（单批 Lease(100)+MarkProcessedBatch）。
//   ｜ 现改为「主存储 Dictionary<Id, 当前实例> + 到期优先队列」：
//   ｜ 租约 O(批大小 × log n)、批量标记 O(批大小)、单条标记 O(1)，与积压规模基本解耦。
//   ｜ 优先队列按键 (到期时刻, 创建时刻, 序号) 排序，序号保证同键 FIFO（等价原 OrderBy 的稳定序）。
//   ｜ 队列允许残留过期项（实例被 successor 替换/已终态/已移除），出队时按引用与状态校验丢弃；
//   ｜ 残留超过阈值时整表重建，保证队列有界。
// ─────────────────────────────────────────────────────────────

/// <summary>内存发件箱存储 — 用于测试和单进程原型。</summary>
/// <remarks>
/// 💡 <b>时间抽象</b>：构造时可选注入 <see cref="TimeProvider"/>（默认 <see cref="TimeProvider.System"/>），
/// 测试中可传入 <c>FakeTimeProvider</c> 实现确定性租约过期/重试时序，
/// 与 <c>OutboxBatchProcessor</c>、<c>SagaTimeoutProcessor</c>、<c>OutboxDbContext.GetUtcNow()</c> 的时间抽象设计对齐。
/// <para>
/// 💡 <b>Processed 终态例外（FIX-013，2026-11-08）</b>：本栈在 <see cref="MarkProcessedAsync"/>
/// 移除 Processed 消息（R1 P2-7 性能修复，避免内存无界 + 全表扫描劣化），故
/// <see cref="GetByStatusAsync"/> 对 <c>Processed</c> 返回空——与持久化栈（保留至 Retention）
/// 的契约例外，由测试显式断言。
/// </para>
/// </remarks>
public sealed class InMemoryOutboxStore : IPalOutboxStore, IImmediateWriteOutboxStore, IBatchMarkOutboxStore
{
    /// <inheritdoc />
    public bool RequiresSaveAfterMark => false;

    /// <summary>租约前的到期队列残留重建阈值（见类头「队列有界」）。</summary>
    private const int QueueCompactionSlack = 64;

    private readonly Lock _lock = new();
    // 主存储：Id → 当前实例（successor 替换即改写此表，旧引用自此不再是持有者）。
    private readonly Dictionary<PalUlid, OutboxMessage> _byId = [];
    // 到期优先队列：键 (到期时刻, 创建时刻, 序号)；序号保证同键 FIFO（原 OrderBy 稳定序等价）。
    // R17（2026-12-15 评审）：队列项携带调度代号（每次入队分配新 token = ++_seq），出队时
    // 对照当前代号——重排/释放/死信重入后旧队列项失效（修前旧项与同一实例重排后仍可被租出）。
    private readonly PriorityQueue<QueueItem, (DateTimeOffset Due, DateTimeOffset Created, long Seq)> _dueQueue = new();
    private readonly Dictionary<PalUlid, long> _scheduleTokens = [];
    // R18（2026-12-15 评审）：因重试上限当前不满足而跳过的 Pending 消息单独索引——配置
    // 调高后重新入队（修前弹出的队列项永久丢失，只能靠队列压缩恢复）。
    private readonly HashSet<PalUlid> _limitBlocked = [];
    private long _seq;

    private readonly record struct QueueItem(OutboxMessage Message, long Token);
    private readonly TimeProvider _timeProvider;
    private readonly IOutboxWakeUpSignal? _wakeUpSignal;

    /// <summary>创建内存发件箱存储。</summary>
    /// <param name="timeProvider">时间提供者（默认 <see cref="TimeProvider.System"/>），测试中可注入 <c>FakeTimeProvider</c></param>
    /// <param name="wakeUpSignal">可选唤醒信号（2026-10-22 性能轮）——写入成功后通知 <see cref="OutboxProcessor"/> 立即续批；null 时保持纯轮询</param>
    public InMemoryOutboxStore(TimeProvider? timeProvider = null, IOutboxWakeUpSignal? wakeUpSignal = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _wakeUpSignal = wakeUpSignal;
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<OutboxMessage>> GetPendingMessagesAsync(
        int batchSize,
        int maxRetryCount,
        CancellationToken ct)
    {
        // ITM-204 修复（三十一轮）：ct 对齐姊妹（同文件 LeasePendingMessagesAsync:57 与
        // InMemoryIdempotencyStore.GetAsync 均检查）——已取消请求不返回批次快照。
        ct.ThrowIfCancellationRequested();
        lock (_lock)
            return ValueTask.FromResult<IReadOnlyList<OutboxMessage>>(
                QueryPending(batchSize, maxRetryCount));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// 批次 C（2026-11-04）：读侧补齐。全量扫主存储后按 id 排序截断——
    /// 本方法是运维查询，不在每 tick 路径上；<c>GetPending</c>/<c>Lease</c> 的既有形态不变。
    /// </remarks>
    public ValueTask<IReadOnlyList<OutboxMessage>> GetByStatusAsync(
        OutboxStatus status,
        int maxCount,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);
        // 过滤值本身也校验：未定义状态应可见失败，而不是返回空列表让调用方误判「无数据」。
        StatusFilterGuard.EnsureDefined(status, nameof(OutboxStatus));
        ct.ThrowIfCancellationRequested();

        lock (_lock)
            return ValueTask.FromResult<IReadOnlyList<OutboxMessage>>(
                _byId.Values.Where(m => m.Status == status)
                    .OrderBy(static m => m.Id)
                    .Take(maxCount)
                    .ToList());
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<OutboxMessage>> LeasePendingMessagesAsync(
        int batchSize,
        string owner,
        TimeSpan leaseDuration,
        int maxRetryCount,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ct.ThrowIfCancellationRequested();

        lock (_lock)
        {
            // v36 P3：now 在 lock 外取值——与姊妹 InMemoryOutboxStore.LeasePendingMessagesAsync
            //（lock 内取）不一致；fencing 正确性不受影响（仅 leasedUntil 时间戳微早），
            // 保留现状并声明（对齐 InMemoryOutboxStore.RequeueDeadAsync 的 lock 外声明先例）。
            // 到期路径用调用方 now 作为租约起点，保证过滤与 LeasedUntil 同源。
            // （2026-11-26：到期扫描改为优先队列后 now 仍在 lock 内取一次，语义不变。）
            var now = _timeProvider.GetUtcNow();
            var leasedUntil = now.Add(leaseDuration);

            // R18：重试上限解除后重排之前被上限挡下的消息（配置调高即恢复）。
            RequeueLimitBlockedLocked(maxRetryCount);

            var leased = new List<OutboxMessage>(Math.Min(batchSize, _byId.Count));
            while (leased.Count < batchSize && _dueQueue.TryPeek(out var peekedItem, out var key))
            {
                if (key.Due > now)
                    break; // 最早到期项尚未到期：本轮没有可租消息

                _dueQueue.Dequeue();
                var peeked = peekedItem.Message;

                // 残留项判定（零副作用丢弃）：实例已被 successor 替换 / 已移除 / 已终态 /
                // 调度代号过期（R17：释放/重排/重新入队后旧队列项失效）。旧实现用全表索引表 +
                // LINQ 谓词达成同一语义。
                if (!_byId.TryGetValue(peeked.Id, out var current) || !ReferenceEquals(current, peeked))
                    continue;
                if (!_scheduleTokens.TryGetValue(peeked.Id, out var currentToken) || currentToken != peekedItem.Token)
                    continue;
                if (current.Status != OutboxStatus.Pending)
                    continue;
                if (current.RetryCount >= maxRetryCount)
                {
                    // R18：受配置限制的消息单独索引（不丢弃）——配置调高后由
                    // RequeueLimitBlockedLocked 重新入队。
                    _limitBlocked.Add(current.Id);
                    continue;
                }
                // R17：实际到期时间复核——字段与实际调度不一致时按实际到期时刻重排。
                if (current.NextAttemptAt is { } actualDue && actualDue > now)
                {
                    EnqueueLocked(current);
                    continue;
                }

                // ITM-174 修复（二十九轮）：successor 替换——对齐 InMemoryInboxStore/
                // InMemoryIdempotencyStore 模式（ITM-105）。原实现原地改写并返回同一实例：
                // worker A 租约到期后 worker B 重租同一实例，A 的 MarkProcessed/MarkDead
                // 无任何校验即可覆盖 B 的活跃租约（僵尸标记）。替换后旧引用不再是列表
                // 持有者，其 Mark 被 IsCurrentLeaseHolder 守卫忽略。
                var successor = new OutboxMessage
                {
                    Id = peeked.Id,
                    Type = peeked.Type,
                    Payload = peeked.Payload,
                    ContentType = peeked.ContentType,
                    SchemaVersion = peeked.SchemaVersion,
                    CorrelationId = peeked.CorrelationId,
                    CausationId = peeked.CausationId,
                    TraceParent = peeked.TraceParent,
                    TraceState = peeked.TraceState,
                    CreatedAt = peeked.CreatedAt,
                    RetryCount = peeked.RetryCount,
                    Status = OutboxStatus.Pending,
                    LockedBy = owner,
                    LockedUntil = leasedUntil,
                    NextAttemptAt = leasedUntil,
                    Error = null,
                    ProcessedAt = null
                };
                _byId[peeked.Id] = successor;
                EnqueueLocked(successor);
                leased.Add(successor);
            }

            CompactQueueIfNeededLocked();
            return ValueTask.FromResult<IReadOnlyList<OutboxMessage>>(leased);
        }
    }

    /// <inheritdoc/>
    public ValueTask AddMessageAsync(OutboxMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        lock (_lock)
        {
            message.NextAttemptAt = message.NextAttemptAt ?? _timeProvider.GetUtcNow();
            _byId[message.Id] = message;
            EnqueueLocked(message);
        }

        _wakeUpSignal?.Notify();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask<int> AddMessagesAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        lock (_lock)
        {
            // v25 P3 行为族 B2：两段式——先全量校验再添加。原单循环边校验边添加，
            // 中途遇 null 条目抛出时前面条目已写入（部分写入残留），调用方重试整批
            // 会产生重复消息；校验前置后失败批次零写入（全有全无语义）。
            // v30 P3（重复 Id 防护）：同批次内重复 Id（典型形态：同一 OutboxMessage 实例
            // Add 两次）在 LeasePending 的引用索引表（indexMap.TryAdd 保留首索引）下产生
            // 错位租约——successor 覆盖首位置后，重复条目的第二位置残留 Pending 原始引用，
            // 下轮 Lease 再次租出 → 重复发布。对齐 DB 栈 PK 约束行为（Ulid 主键冲突拒绝
            // 写入）：批内 Id 去重失败即抛 ArgumentException，零写入。
            // ⚠️ 边界声明：仅校验批内重复（最小修复）；跨批次重复（AddMessage 后再
            // AddMessagesAsync 同 Id）需全表 Id 索引，超出本修复范围——本栈定位为
            // 测试/单进程原型，批内拒绝已兜住主流误用形态。
            var seenIds = new HashSet<PalUlid>(messages.Count * 2);
            foreach (var msg in messages)
            {
                // v13 姊妹对称：单条 null 对齐同文件 AddMessage 的 ThrowIfNull——null 延迟到
                // QueryPending lambda 的 NRE 更难定位
                if (msg is null)
                    throw new ArgumentNullException(nameof(messages), "The messages collection contains a null element.");
                if (!seenIds.Add(msg.Id))
                    throw new ArgumentException(
                        $"Duplicate OutboxMessage id '{msg.Id}' in the messages batch (Id must be unique, mirroring the DB primary-key constraint).",
                        nameof(messages));
            }
            var now = _timeProvider.GetUtcNow();
            foreach (var msg in messages)
            {
                msg.NextAttemptAt = msg.NextAttemptAt ?? now;
                _byId[msg.Id] = msg;
                EnqueueLocked(msg);
            }
        }
        _wakeUpSignal?.Notify();
        return ValueTask.FromResult(messages.Count);
    }

    /// <inheritdoc/>
    public ValueTask MarkProcessedAsync(OutboxMessage message, DateTimeOffset processedAt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        // P2 修复：三个状态变更方法与同文件其余 7 个方法对齐持锁，
        // 不再依赖字段书写顺序这一隐式契约保证可见性
        lock (_lock)
        {
            // ITM-174 修复（二十九轮）：所有权守卫——仅当前持有者可标记
            // （对齐 InMemoryInboxStore.IsCurrentLeaseHolder）。被 successor 替换后的
            // 旧引用（租约被其他 worker 重租）标记静默忽略，不覆盖新持有者状态。
            if (!IsCurrentLeaseHolder(message))
                return ValueTask.CompletedTask;

            message.ProcessedAt = processedAt;
            message.Status = OutboxStatus.Processed;
            message.Error = null;
            message.NextAttemptAt = null;
            message.LockedBy = null;
            message.LockedUntil = null;

            // R1（P2-7，2026-10-14 性能实施轮）：Processed 终态清除——本栈定位测试/单进程，
            // 原实现 Processed/Dead 永久滞留使消息无界增长且每次租约的全表扫描随历史处理量
            // 线性劣化。Processed 是只读终态（拾取谓词永不再命中、RequeueDeadAsync 只作用于
            // Dead），移除安全；Dead 保留（运维重排入口依赖）。
            // 2026-11-26：主存储改 Id 字典后移除为 O(1)；队列残留项由出队校验丢弃。
            _byId.Remove(message.Id);
            _scheduleTokens.Remove(message.Id);
            _limitBlocked.Remove(message.Id);
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    /// <summary>批量标记发布成功（R4/P0-2，ADR-027）——契约见 <see cref="IBatchMarkOutboxStore"/>；
    /// 本栈按 <see cref="IsCurrentLeaseHolder"/> 逐条守卫（与逐条路径等价 fencing），全命中才
    /// 计入返回值；死信/重试路径仍走逐条方法。</summary>
    public ValueTask<int> MarkProcessedBatchAsync(IReadOnlyList<OutboxMessage> messages, DateTimeOffset processedAt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ct.ThrowIfCancellationRequested();
        if (messages.Count == 0) return ValueTask.FromResult(0);

        // 2026-10-21 评审 F9/F11：契约前提校验前移到任何变更之前——null 元素、未租约批、
        // 混合租约批在该处抛异常时 store 与入参均保持原状（对齐 EF/Dapper/PalORM 三真实栈）。
        foreach (var message in messages)
        {
            if (message is null)
                throw new ArgumentNullException(nameof(messages), "The messages collection contains a null element.");
        }

        var owner = messages[0].LockedBy;
        var until = messages[0].LockedUntil;
        if (owner is null || until is null)
            throw new InvalidOperationException(
                "MarkProcessedBatchAsync requires leased messages (LockedBy/LockedUntil non-null) — batch inputs must come from a single LeasePendingMessagesAsync result.");
        foreach (var message in messages)
        {
            if (message.LockedBy != owner || message.LockedUntil != until)
                throw new InvalidOperationException(
                    "MarkProcessedBatchAsync requires a single-lease batch — all messages must share the same LockedBy/LockedUntil (mixed-lease batches are not supported).");
        }

        var affected = 0;
        lock (_lock)
        {
            // 2026-11-26：逐条 O(1) 守卫（原实现先建「全表引用索引集合」+ 另一集合再 RemoveAll，
            // O(n+m) 但 n 是整表规模）。此处只需按入参批次判定：仍是当前持有者且 Pending 且未重复。
            // 重复元素判定用引用集合（规模 = 批大小）。
            HashSet<OutboxMessage>? marked = null;
            foreach (var message in messages)
            {
                if (!IsCurrentLeaseHolder(message))
                    continue;
                marked ??= new HashSet<OutboxMessage>(ReferenceEqualityComparer.Instance);
                if (!marked.Add(message))
                    continue;
                affected++;
            }

            // 全命中才回写入参六字段；部分拒绝时只移除 store 内条目、不改入参对象
            //（对齐三真实栈的“部分接受零回写”契约）。
            if (affected == messages.Count)
            {
                foreach (var message in messages)
                {
                    message.ProcessedAt = processedAt;
                    message.Status = OutboxStatus.Processed;
                    message.Error = null;
                    message.NextAttemptAt = null;
                    message.LockedBy = null;
                    message.LockedUntil = null;
                }
            }

            if (marked is not null)
            {
                foreach (var message in marked)
                {
                    _byId.Remove(message.Id);
                    _scheduleTokens.Remove(message.Id);
                    _limitBlocked.Remove(message.Id);
                }
            }
        }
        return ValueTask.FromResult(affected);
    }

    public ValueTask MarkDeadAsync(OutboxMessage message, string failureReason, DateTimeOffset deadAt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(failureReason);
        lock (_lock)
        {
            if (!IsCurrentLeaseHolder(message))
                return ValueTask.CompletedTask;

            message.ProcessedAt = deadAt;
            message.Status = OutboxStatus.Dead;
            message.Error = failureReason;
            message.NextAttemptAt = null;
            message.LockedBy = null;
            message.LockedUntil = null;
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask ReleaseForRetryAsync(OutboxMessage message, string failureReason, DateTimeOffset nextAttemptAt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(failureReason);
        lock (_lock)
        {
            if (!IsCurrentLeaseHolder(message))
                return ValueTask.CompletedTask;

            message.RetryCount++;
            message.Status = OutboxStatus.Pending;
            message.ProcessedAt = null;
            message.Error = failureReason;
            message.NextAttemptAt = nextAttemptAt;
            message.LockedBy = null;
            message.LockedUntil = null;
            // 2026-11-26：到期时刻变化必须进队列（旧实现每次租约全表重扫，天然覆盖）。
            EnqueueLocked(message);
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask<int> RequeueDeadAsync(PalUlid messageId, DateTimeOffset nextAttemptAt, string retriedBy, CancellationToken ct)
    {
        // ITM-215 修复（三十二轮）：ct 对齐（同 GetPending/Lease 的 :45/:60——ITM-204 修复时漏本成员）
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(retriedBy);
        // ITM-216 修复（三十二轮）：retriedBy 截断兜底——Error 列上限 2048（同款于
        // OutboxDbContext.RequeueDeadAsync 的 2040 截断族）——v22 勘正：此处实际截 256（内存列上限声明不适用，
        // 与 2040 族的差异为防御性收窄：retriedBy 是运维标识不会接近 2048）
        // v30 P3：改经 FailureReason.Truncate 共享收口（项目全局别名 Core.）——裸 [..256]
        // 切片可能切半 UTF-16 代理对（超长含 emoji 的操作者标识），四栈 retriedBy 截断点同款
        var owner = Core.FailureReason.Truncate(retriedBy, 256);
        // v17 声明：now 取值在 lock 外——与 lock 内使用有微 TOCTOU，但仅影响审计时间戳精度
        // （不影响 fencing/token 正确性，对齐 Lease 路径可随统一重构处理）。
        var now = _timeProvider.GetUtcNow();
        lock (_lock)
        {
            if (!_byId.TryGetValue(messageId, out var msg) || msg.Status != OutboxStatus.Dead)
                return ValueTask.FromResult(0);
            // 📐 P2 定案（三轮评审裁决）：retry_count 保留失败历史不重置（既有测试固化 +
            // PalORM 版 PD14 对齐）。语义：RequeueDeadAsync 是运维干预 API——重排后
            // GetPendingMessagesAsync 的 RetryCount < maxRetryCount 过滤仍生效，调用方
            // （运维工具）需确保 maxRetryCount > 消息当前 RetryCount 才能被拾取。
            msg.Status = OutboxStatus.Pending;
            msg.ProcessedAt = null;
            msg.Error = $"requeued by {owner} at {now:O}";
            msg.NextAttemptAt = nextAttemptAt;
            msg.LockedBy = null;
            msg.LockedUntil = null;
            EnqueueLocked(msg);
            return ValueTask.FromResult(1);
        }
    }

    /// <summary>
    /// 判定传入 message 是否可被标记（仍为主存储内的当前实例）。
    /// 对齐 InMemoryInboxStore.IsCurrentLeaseHolder 守卫强度：引用一致（未被 successor
    /// 替换）——不校验 LockedUntil 是否过期：真库语义
    /// （DapperOutboxStore.MarkProcessed 仅 WHERE id AND locked_by）允许处理时长超过
    /// 租约期限时仍标记（须在 <see cref="_lock"/> 内调用）。
    /// <para>
    /// <b>T-15（2026-09-22）：不再要求 LockedBy 非空</b>——原条件使 InMemory **拒绝三栈
    /// 都接受的输入**（未租约消息）。三栈对未租约直呼的行为一致为"放行"（PalORM/Dapper 的
    /// owner-null SQL 分支命中即 UPDATE；EF 的 `OutboxDbContext.cs:110-114` 明写该路径是
    /// **运维/测试路径**的有意能力并配双守卫）。InMemory 是测试替身，比生产更严格会制造
    /// "测试红而生产绿"的反向偏差——替身应接受生产会接受的。ITM-174 的僵尸标记保护
    /// 由「主存储内为同一引用」承载：successor 替换后旧引用不在表中，仍被门控。保留
    /// `Status == Pending`（对齐 EF 的终态守卫）。
    /// 矩阵与决策依据见 `docs/review/three-stack-contract-matrix-2026-09-22.md`。
    /// </para>
    /// <para>
    /// 2026-11-26：主存储改 Id 字典后本判据为 O(1)（原为列表引用扫描 O(n)）。
    /// </para>
    /// </summary>
    private bool IsCurrentLeaseHolder(OutboxMessage message)
        // P3-SRC-105（R44 ITM-280 勘正动机）：O(1) 谓词前置短路——实际命中场景是终态重复
        // Mark 与未租约引用（Status≠Pending 或 LockedBy=null 的 O(1) 拒绝）。原注释"僵尸引用
        // 在此 O(1) 短路"不成立：successor 替换换的是列表元素，旧引用自身字段冻结在租约快照
        //（Pending+非空 LockedBy），仍需走到 Contains 拒绝。
        // 2026-11-26 性能轮：主存储由 List 改为 Id 字典后，上述「仍须 Containers 拒绝」的
        // 语义由 `_byId.TryGetValue(Id)` + `ReferenceEquals(current, message)` 承接——
        // 既保持僵尸引用必被拒（旧实例已不在表中），又把判定降为 O(1)。
        // v74 P3（P4-S2 收口）：引用相等语义显式化——原默认比较器依赖 OutboxMessage 永不
        // 重写 Equals 的外部契约（一旦改 record/加值相等，successor 替换后旧引用按 Id 值
        // 相等命中，旧 worker 覆盖新持有者——ITM-174 僵尸标记守卫静默击穿）。现以
        // ReferenceEquals 显式表达，对齐姊妹 InMemoryInboxStore/InMemoryIdempotencyStore/
        // InMemoryProjectionCheckpointStore 的引用守卫形态。
        => message.Status == OutboxStatus.Pending
            && _byId.TryGetValue(message.Id, out var current)
            && ReferenceEquals(current, message);

    /// <summary>入队一项（须在 <see cref="_lock"/> 内）：键 = (到期, 创建, 序号)；token 换代。</summary>
    private void EnqueueLocked(OutboxMessage message)
    {
        var due = message.NextAttemptAt ?? message.CreatedAt;
        var token = ++_seq;
        _scheduleTokens[message.Id] = token;
        _limitBlocked.Remove(message.Id);
        _dueQueue.Enqueue(new QueueItem(message, token), (due, message.CreatedAt, token));
    }

    /// <summary>
    /// R18：重排受重试上限限制的消息（须在 lock 内）——仍在库且 Pending 但当前配置允许
    /// （RetryCount &lt; maxRetryCount）时重新入队；已终态/已移除的清理出索引。
    /// </summary>
    private void RequeueLimitBlockedLocked(int maxRetryCount)
    {
        if (_limitBlocked.Count == 0)
            return;
        List<PalUlid>? toEnqueue = null;
        List<PalUlid>? toRemove = null;
        foreach (var id in _limitBlocked)
        {
            if (!_byId.TryGetValue(id, out var msg) || msg.Status != OutboxStatus.Pending)
            {
                (toRemove ??= []).Add(id);
                continue;
            }
            if (msg.RetryCount < maxRetryCount)
                (toEnqueue ??= []).Add(id);
        }
        if (toRemove is not null)
        {
            foreach (var id in toRemove)
                _limitBlocked.Remove(id);
        }
        if (toEnqueue is not null)
        {
            foreach (var id in toEnqueue)
            {
                if (_byId.TryGetValue(id, out var msg))
                    EnqueueLocked(msg);
            }
        }
    }

    /// <summary>
    /// 队列残留压缩（须在 lock 内）：残留超过「主存储规模 × 2 + 余量」时按主存储重建，
    /// 保证长跑原型下队列不随终态/重试历史无界增长。
    /// </summary>
    /// <remarks>
    /// 2026-11-26：判定用 O(1) 的 <c>_dueQueue.Count</c> 与 <c>_byId.Count</c>——原草稿按
    /// 「活跃项数」精确判定，但那次遍历本身就是 O(n)，把租约成本重新拉回积压规模
    /// （实测积压 50 万时 2.6ms/批）。只有真正重建时才遍历。
    /// </remarks>
    private void CompactQueueIfNeededLocked()
    {
        if (_dueQueue.Count <= (_byId.Count * 2) + QueueCompactionSlack)
            return;

        _dueQueue.Clear();
        _scheduleTokens.Clear();
        foreach (var message in _byId.Values)
        {
            if (message.Status == OutboxStatus.Pending)
                EnqueueLocked(message);
        }
    }

    private List<OutboxMessage> QueryPending(int batchSize, int maxRetryCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize); // v22 A 批：对齐 InMemorySagaStateStore :27/:50
        // v35 P3（EA3）行为声明：maxRetryCount 经 Options 每 tick 热读取——运行时调小后，
        // RetryCount >= 新值的 Pending 消息被本谓词永久过滤（既不派发也不转 Dead：Dead
        // 仅在 OutboxBatchProcessor 发布失败路径产生），消息滞留无出口；RequeueDeadAsync
        // 只处理 Dead 状态同样不可达。运维止血后需手工清理或调回 MaxRetryCount（声明见
        // OutboxOptions.MaxRetryCount）。本行为与 DB 栈（Dapper/EF 的同款拾取谓词）对齐，
        // 接口签名与行为不变。本方法为观测入口（不在每 tick 路径上）。
        var now = _timeProvider.GetUtcNow();
        return _byId.Values
            .Where(m => m.Status == OutboxStatus.Pending
                && m.RetryCount < maxRetryCount
                && m.NextAttemptAt.HasValue
                && m.NextAttemptAt <= now)
            .OrderBy(m => m.NextAttemptAt)
            .ThenBy(m => m.CreatedAt)
            .Take(batchSize)
            .ToList();
    }

    /// <inheritdoc/>
    public ValueTask<int> SaveChangesAsync(CancellationToken ct)
        => ValueTask.FromResult(0);
}
