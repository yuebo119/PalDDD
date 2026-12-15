// ─────────────────────────────────────────────────────────────
// 🧪 InMemoryProjectionCheckpointStore — 内存 Checkpoint 存储
// ─────────────────────────────────────────────────────────────
namespace PalDDD.Projections;

// ─────────────────────────────────────────────────────────────
// 内存检查点存储
// ─────────────────────────────────────────────────────────────

public sealed class InMemoryProjectionCheckpointStore : IProjectionCheckpointStore, IResumableProjectionCheckpointStore, IProjectionLeaseRenewalStore, IProjectionStartStateStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Key, ProjectionCheckpoint> _checkpoints = [];
    // R10（2026-12-15 评审）：每个 (投影, 源) 的持久代号——Reset 递增；旧代租约对象
    // 的完成/失败/续租请求被 IsCurrentLeaseHolder 的代号比较拒绝。
    private readonly Dictionary<GenerationKey, long> _generations = [];
    // D1/D2（2026-12-16 评审）：连续完成游标与未完成区间——GetResumePosition 只读游标，
    // 不随检查点历史行数增长扫描；非数值位置置 Fallback 保留旧聚合路径。
    private readonly Dictionary<GenerationKey, CursorState> _cursors = [];
    private readonly Dictionary<IncompleteKey, byte> _incomplete = [];

    private sealed class CursorState
    {
        public long Generation { get; init; }
        public long? NextPosition { get; set; }
        public long? MinIncomplete { get; set; }
        public long IncompleteCount { get; set; }
        public bool Fallback { get; set; }
    }

    private readonly record struct IncompleteKey(
        string ProjectionName, string SourceName, long Generation, long Position);

    private long CurrentGeneration(string projectionName, string sourceName)
        => _generations.TryGetValue(new GenerationKey(projectionName, sourceName), out var generation) ? generation : 0;

    public ValueTask<ProjectionCheckpoint?> GetAsync(
        string projectionName,
        string sourceName,
        string position,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ValidateKeyParts(projectionName, sourceName, position);

        lock (_lock)
        {
            _checkpoints.TryGetValue(new Key(projectionName, sourceName, position), out var checkpoint);
            return ValueTask.FromResult(checkpoint);
        }
    }

    public async ValueTask<ProjectionCheckpoint?> TryStartAsync(
        string projectionName,
        string sourceName,
        string position,
        DateTimeOffset startedAt,
        TimeSpan processingTimeout,
        CancellationToken ct = default)
    {
        var result = await TryStartWithOutcomeAsync(
            projectionName, sourceName, position, startedAt, processingTimeout, ct).ConfigureAwait(false);
        return result.Checkpoint;
    }

    /// <summary>T1-06：三态启动（Completed / HeldByOther / Started 的区分即旧 null 语义的两类来源）。</summary>
    public ValueTask<ProjectionStartResult> TryStartWithOutcomeAsync(
        string projectionName,
        string sourceName,
        string position,
        DateTimeOffset startedAt,
        TimeSpan processingTimeout,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ValidateKeyParts(projectionName, sourceName, position);
        // v64 P3：补负值守卫（Checkpoint 家族唯一缺口——EFCore v33/Dapper/PalOrm 均在位；
        // 负值使 LeaseUntil < startedAt 即刻过期，防抢占判定恒假）
        if (processingTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(processingTimeout), "processingTimeout must not be negative.");

        lock (_lock)
        {
            var key = new Key(projectionName, sourceName, position);
            var generation = CurrentGeneration(projectionName, sourceName);
            if (_checkpoints.TryGetValue(key, out var existing))
            {
                // 已完成的位置不再重复处理。
                // ITM-106 修复（声明）：Completed/Processing 检查点刻意保留在字典中——
                // Completed 是去重标记（TryStartAsync 对已完成位置返回 null；GetAsync 仍须
                // 读到已完成检查点供 ReplayAsync 跳过逻辑与测试断言），Processing 是活跃租约
                // （过期由下方抢占复用）。不做"返回 null 时移除"：会破坏上述去重/可读语义
                // （ProjectionTests 断言完成态可读、ReplayAsync 依赖跳过）。内存增长以
                // ResetAsync 显式清理为界；本存储定位测试/原型替身（对齐
                // InMemoryIdempotencyStore/InMemoryEventLog 的语义声明惯例），长生命周期
                // 生产场景应使用 Dapper/EFCore 持久化实现。
                if (existing.Status == ProjectionCheckpointStatus.Completed)
                    return ValueTask.FromResult(new ProjectionStartResult(ProjectionStartOutcome.AlreadyCompleted, null));

                // 正在处理中 — 租约尚未到期。
                if (existing.Status == ProjectionCheckpointStatus.Processing && existing.LeaseUntil > startedAt)
                    return ValueTask.FromResult(new ProjectionStartResult(ProjectionStartOutcome.HeldByOther, null));

                // 僵尸（处理中 + 租约已过期）或失败 — 抢占复用。
                // P3 修复（十七轮）：新实例隔离——原路径直接复用字典内 existing 实例并返回，
                // 被抢占的原持有者仍持同一引用，其 MarkCompleted 可通过 ReferenceEquals 守卫
                // （守卫对"同一实例"恒放行，抢占失效）。改为：Rehydrate 复制字段创建后继实例 +
                // MarkProcessing，字典替换为后继实例——旧引用自此不再是字典当前持有者，
                // 其标记被守卫静默忽略（对齐 EFCore 版 Revision 隔离语义）。
                var successor = ProjectionCheckpoint.Rehydrate(
                    existing.ProjectionName,
                    existing.SourceName,
                    existing.Position,
                    existing.Status,
                    existing.UpdatedAt,
                    existing.LeaseUntil,
                    existing.Revision,
                    existing.Error,
                    generation);
                successor.MarkProcessing(startedAt, processingTimeout);
                _checkpoints[key] = successor;
                UpdateCursorAfterStartLocked(projectionName, sourceName, position, generation);
                return ValueTask.FromResult(new ProjectionStartResult(ProjectionStartOutcome.Started, successor));
            }

            var checkpoint = new ProjectionCheckpoint(
                projectionName,
                sourceName,
                position,
                ProjectionCheckpointStatus.Processing,
                startedAt)
            {
                Generation = generation
            };
            checkpoint.MarkProcessing(startedAt, processingTimeout); // 设置 LeaseUntil + Revision
            _checkpoints.Add(key, checkpoint);
            UpdateCursorAfterStartLocked(projectionName, sourceName, position, generation);
            return ValueTask.FromResult(new ProjectionStartResult(ProjectionStartOutcome.Started, checkpoint));
        }
    }

    /// <summary>R12 C-02：心跳续租（引用一致 + Processing 守卫；不推进 Revision）。</summary>
    public ValueTask<bool> RenewLeaseAsync(
        ProjectionCheckpoint checkpoint,
        DateTimeOffset now,
        TimeSpan processingTimeout,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (processingTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(processingTimeout), "processingTimeout must not be negative.");
        ct.ThrowIfCancellationRequested();

        lock (_lock)
        {
            if (!IsCurrentLeaseHolder(checkpoint))
                return ValueTask.FromResult(false);
            checkpoint.RenewLease(now, processingTimeout);
            return ValueTask.FromResult(true);
        }
    }

    public ValueTask MarkCompletedAsync(
        ProjectionCheckpoint checkpoint,
        DateTimeOffset completedAt,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        ct.ThrowIfCancellationRequested();

        lock (_lock)
        {
            // P3 修复（八轮评审）：所有权/终态守卫——本存储共享同一实例（Revision 数值比对恒等，
            // 等价守卫为引用一致 + 状态机）：字典中非同一实例（Reset 后遗留旧引用；十七轮起另含
            // 被抢占的僵尸/失败旧持有者——TryStartAsync 抢占时已换新实例，见其注释）、或已离开
            // Processing（Completed 终态不可翻转；Failed 待 TryStartAsync 回收）时，被抢占者的
            // 标记不生效，静默返回。
            if (!IsCurrentLeaseHolder(checkpoint))
                return ValueTask.CompletedTask;

            checkpoint.MarkCompleted(completedAt);
            UpdateCursorAfterCompletedLocked(
                checkpoint.ProjectionName, checkpoint.SourceName, checkpoint.Position, checkpoint.Generation);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask MarkFailedAsync(
        ProjectionCheckpoint checkpoint,
        string failureReason,
        DateTimeOffset failedAt,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(failureReason);
        ct.ThrowIfCancellationRequested();

        lock (_lock)
        {
            // P3 修复（八轮评审）：所有权/终态守卫——同 MarkCompletedAsync（Completed 终态不可翻转为
            // Failed；十七轮起另拦截被抢占后残留的旧引用）
            if (!IsCurrentLeaseHolder(checkpoint))
                return ValueTask.CompletedTask;

            checkpoint.MarkFailed(failureReason, failedAt);
            UpdateCursorAfterFailedLocked(
                checkpoint.ProjectionName, checkpoint.SourceName, checkpoint.Position, checkpoint.Generation);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// 判定传入 checkpoint 是否仍为字典当前持有的活跃租约实例
    /// （引用一致 + Processing 状态；须在 <see cref="_lock"/> 内调用）。
    /// </summary>
    private bool IsCurrentLeaseHolder(ProjectionCheckpoint checkpoint)
    {
        var key = new Key(checkpoint.ProjectionName, checkpoint.SourceName, checkpoint.Position);
        return _checkpoints.TryGetValue(key, out var current)
            && ReferenceEquals(current, checkpoint)
            && current.Status == ProjectionCheckpointStatus.Processing
            // R10：代号同时比较——Reset 后旧代对象即使引用/字段巧合匹配也不得生效。
            && checkpoint.Generation == CurrentGeneration(checkpoint.ProjectionName, checkpoint.SourceName);
    }

    public ValueTask ResetAsync(
        string projectionName,
        string sourceName,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(projectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);

        lock (_lock)
        {
            List<Key> keysToRemove = [];
            foreach (var key in _checkpoints.Keys)
            {
                if (key.ProjectionName == projectionName && key.SourceName == sourceName)
                    keysToRemove.Add(key);
            }

            foreach (var key in keysToRemove)
                _checkpoints.Remove(key);

            // R10：重置即新一代——旧代遗留的租约对象不能再确认新代工作。
            var generationKey = new GenerationKey(projectionName, sourceName);
            _generations[generationKey] = CurrentGeneration(projectionName, sourceName) + 1;

            // D2：重置同时清空游标与未完成区间（新代从空状态重新开始）。
            _cursors.Remove(generationKey);
            RemoveIncompleteLocked(projectionName, sourceName);
        }

        return ValueTask.CompletedTask;
    }

    // ── D1/D2 游标维护（全部在 _lock 内调用） ──

    private (CursorState Cursor, bool Initialized) EnsureCursorLocked(
        string projectionName, string sourceName, long generation)
    {
        var key = new GenerationKey(projectionName, sourceName);
        if (_cursors.TryGetValue(key, out var existing) && existing.Generation == generation)
            return (existing, false);

        RemoveIncompleteLocked(projectionName, sourceName);
        var cursor = new CursorState { Generation = generation };
        _cursors[key] = cursor;
        foreach (var (checkpointKey, checkpoint) in _checkpoints)
        {
            if (checkpointKey.ProjectionName != projectionName || checkpointKey.SourceName != sourceName)
                continue;
            if (!long.TryParse(checkpointKey.Position, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var position))
            {
                cursor.Fallback = true;
                cursor.NextPosition = null;
                cursor.MinIncomplete = null;
                cursor.IncompleteCount = 0;
                RemoveIncompleteLocked(projectionName, sourceName);
                return (cursor, true);
            }
            if (checkpoint.Status == ProjectionCheckpointStatus.Completed)
            {
                var next = position + 1;
                cursor.NextPosition = cursor.NextPosition is { } current && current >= next ? current : next;
            }
            else
            {
                AddIncompletePointLocked(cursor, projectionName, sourceName, generation, position);
            }
        }
        return (cursor, true);
    }

    private void UpdateCursorAfterStartLocked(
        string projectionName, string sourceName, string position, long generation)
    {
        var (cursor, initialized) = EnsureCursorLocked(projectionName, sourceName, generation);
        if (initialized || cursor.Fallback)
            return;
        if (!TryParsePosition(position, out var numeric))
        {
            cursor.Fallback = true;
            return;
        }
        AddIncompletePointLocked(cursor, projectionName, sourceName, generation, numeric);
    }

    private void UpdateCursorAfterCompletedLocked(
        string projectionName, string sourceName, string position, long generation)
    {
        var (cursor, initialized) = EnsureCursorLocked(projectionName, sourceName, generation);
        if (initialized || cursor.Fallback)
            return;
        if (!TryParsePosition(position, out var numeric))
        {
            cursor.Fallback = true;
            return;
        }
        var incompleteKey = new IncompleteKey(projectionName, sourceName, generation, numeric);
        if (_incomplete.Remove(incompleteKey))
        {
            cursor.IncompleteCount = Math.Max(0, cursor.IncompleteCount - 1);
            if (cursor.MinIncomplete == numeric)
                cursor.MinIncomplete = FindMinIncompleteLocked(projectionName, sourceName, generation);
        }
        var next = numeric + 1;
        cursor.NextPosition = cursor.NextPosition is { } current && current >= next ? current : next;
    }

    private void UpdateCursorAfterFailedLocked(
        string projectionName, string sourceName, string position, long generation)
    {
        var (cursor, initialized) = EnsureCursorLocked(projectionName, sourceName, generation);
        if (initialized || cursor.Fallback)
            return;
        if (!TryParsePosition(position, out var numeric))
        {
            cursor.Fallback = true;
            return;
        }
        AddIncompletePointLocked(cursor, projectionName, sourceName, generation, numeric);
    }

    private void AddIncompletePointLocked(
        CursorState cursor, string projectionName, string sourceName, long generation, long position)
    {
        if (!_incomplete.TryAdd(new IncompleteKey(projectionName, sourceName, generation, position), 0))
            return;
        cursor.IncompleteCount++;
        cursor.MinIncomplete = cursor.MinIncomplete is { } current && current <= position ? current : position;
    }

    private long? FindMinIncompleteLocked(string projectionName, string sourceName, long generation)
    {
        long? min = null;
        foreach (var key in _incomplete.Keys)
        {
            if (key.ProjectionName == projectionName
                && key.SourceName == sourceName
                && key.Generation == generation
                && (min is null || key.Position < min))
                min = key.Position;
        }
        return min;
    }

    private void RemoveIncompleteLocked(string projectionName, string sourceName)
    {
        List<IncompleteKey> keys = [];
        foreach (var key in _incomplete.Keys)
        {
            if (key.ProjectionName == projectionName && key.SourceName == sourceName)
                keys.Add(key);
        }
        foreach (var key in keys)
            _incomplete.Remove(key);
    }

    private static bool TryParsePosition(string position, out long value)
        => long.TryParse(position, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out value);

    /// <summary>增量回放续读位置（R6/P0-3，ADR-028）——语义见
    /// <see cref="IResumableProjectionCheckpointStore"/>（最小未完成位置 / 最大完成位置 +1 / null 三态；
    /// 非数值 Position 出现即返回 null 回退全量）。</summary>
    public ValueTask<string?> GetResumePositionAsync(
        string projectionName,
        string sourceName,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(projectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);

        lock (_lock)
        {
            // D2：优先只读持久游标（无底行扫描）；回退标记/无游标时保留旧聚合路径。
            if (_cursors.TryGetValue(new GenerationKey(projectionName, sourceName), out var cursor)
                && !cursor.Fallback)
            {
                var fast = cursor.MinIncomplete ?? cursor.NextPosition;
                return ValueTask.FromResult(fast is { } fastValue
                    ? fastValue.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : null);
            }

            long? firstIncomplete = null;
            long? maxAny = null;
            foreach (var key in _checkpoints.Keys)
            {
                if (key.ProjectionName != projectionName || key.SourceName != sourceName)
                    continue;
                // 数值契约：管线内 Position 恒为数值串；非数值（手工构造/异源）→ 回退全量
                if (!TryParsePosition(key.Position, out var position))
                    return ValueTask.FromResult<string?>(null);

                maxAny = maxAny is null || position > maxAny ? position : maxAny;
                if (_checkpoints[key].Status != ProjectionCheckpointStatus.Completed
                    && (firstIncomplete is null || position < firstIncomplete))
                    firstIncomplete = position;
            }

            // 三态：首个未完成洞位 / 全完成时 max+1 / 无行 null
            var resume = firstIncomplete ?? (maxAny is { } max ? max + 1 : (long?)null);
            return ValueTask.FromResult(resume is { } value
                ? value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : null);
        }
    }

    private static void ValidateKeyParts(string projectionName, string sourceName, string position)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(position);
    }

    private readonly record struct Key(string ProjectionName, string SourceName, string Position);

    /// <summary>R10：投影+源的代号键。</summary>
    private readonly record struct GenerationKey(string ProjectionName, string SourceName);
}
