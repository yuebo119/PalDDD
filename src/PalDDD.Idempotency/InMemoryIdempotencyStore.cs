// ─────────────────────────────────────────────────────────────
// 🧪 InMemoryIdempotencyStore — 内存幂等存储（测试/原型）
// ─────────────────────────────────────────────────────────────
namespace PalDDD.Idempotency;

// ─────────────────────────────────────────────────────────────
// 内存幂等存储
// ─────────────────────────────────────────────────────────────

public sealed class InMemoryIdempotencyStore : IIdempotencyStartOrGetStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Key, IdempotencyRecord> _records = [];
    // 幂等记录寿命（2026-12-15 评审）：到期时间增量清理索引——修前过期行只在同键再次
    // 访问时顺带删除，持续使用一次性键时长驻进程的过期记录永不释放。队列项带代号（token）
    // 防止旧索引项删除替换后的新代记录；处理中的活跃租约保留（租约到期后再清理）。
    private const int ExpiryCleanupBatch = 16;
    private readonly PriorityQueue<(Key Key, long Token), DateTimeOffset> _expiryQueue = new();
    private readonly Dictionary<Key, long> _generations = [];
    private long _seq;

    private void EnqueueExpiryLocked(Key key, IdempotencyRecord record)
    {
        var token = ++_seq;
        _generations[key] = token;
        _expiryQueue.Enqueue((key, token), record.ExpiresAt);
    }

    private void CleanupExpiredLocked(DateTimeOffset now)
    {
        for (var steps = 0; steps < ExpiryCleanupBatch && _expiryQueue.TryPeek(out _, out var due); steps++)
        {
            if (due > now)
                break;
            var (key, token) = _expiryQueue.Dequeue();
            if (!_generations.TryGetValue(key, out var currentToken) || currentToken != token)
                continue; // 旧索引项：同键已被新代替换，不得影响当前记录
            if (!_records.TryGetValue(key, out var current) || current.ExpiresAt > now)
                continue;
            if (current.Status == IdempotencyRecordStatus.Processing && current.LockedUntil > now)
            {
                // 保留处理中的活跃租约：租约到期后重新进入清理
                _expiryQueue.Enqueue((key, token), current.LockedUntil);
                continue;
            }
            _records.Remove(key);
            _generations.Remove(key);
        }
    }

    public ValueTask<IdempotencyRecord?> GetAsync(
        string operationName,
        string key,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ValidateKeyParts(operationName, key);

        lock (_lock)
        {
            CleanupExpiredLocked(now);
            var recordKey = new Key(operationName, key);
            if (!_records.TryGetValue(recordKey, out var record))
                return ValueTask.FromResult<IdempotencyRecord?>(null);

            if (record.ExpiresAt <= now)
            {
                // 📐 P2 定案（实现分叉声明）：InMemory 版在读路径即时清除过期记录——
                // 内存字典没有应用侧清理任务，读时顺带清理是唯一的回收时机；
                // EFCore 版刻意不在读路径删（物理清理属应用侧职责，避免读事务副作用）。
                // 两版对外语义一致：过期记录对调用方不可见。
                _records.Remove(recordKey);
                _generations.Remove(recordKey);
                return ValueTask.FromResult<IdempotencyRecord?>(null);
            }

            return ValueTask.FromResult<IdempotencyRecord?>(record);
        }
    }

    public async ValueTask<IdempotencyRecord?> TryStartAsync(
        string operationName,
        string key,
        DateTimeOffset now,
        IdempotencyPolicy policy,
        CancellationToken ct = default)
    {
        var result = await StartOrGetAsync(operationName, key, now, policy, ct).ConfigureAwait(false);
        return result.Outcome == IdempotencyStartOutcome.Started ? result.Record : null;
    }

    /// <inheritdoc />
    public ValueTask<IdempotencyStartResult> StartOrGetAsync(
        string operationName,
        string key,
        DateTimeOffset now,
        IdempotencyPolicy policy,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ct.ThrowIfCancellationRequested();
        ValidateKeyParts(operationName, key);

        lock (_lock)
        {
            CleanupExpiredLocked(now);
            var recordKey = new Key(operationName, key);
            if (_records.TryGetValue(recordKey, out var existing))
            {
                if (existing.ExpiresAt <= now)
                {
                    _records.Remove(recordKey);
                    _generations.Remove(recordKey);
                }
                else if (existing.Status == IdempotencyRecordStatus.Failed
                    || (existing.Status == IdempotencyRecordStatus.Processing && existing.LockedUntil <= now))
                {
                    // P3 修复（二十一轮）：抢占复用实例 → 新实例隔离（镜像 InMemoryProjectionCheckpointStore
                    // 十七轮修法）——原路径对 existing 直接 MarkProcessing 后返回同一引用，被抢占的
                    // 旧持有者仍持同一实例，其 MarkCompletedAsync/MarkFailedAsync 可通过
                    // ReferenceEquals 守卫（守卫对"同一实例"恒放行，抢占失效）。改为：构造后继实例
                    // （拷贝 OperationName/Key，Processing + 新租约/保留窗口；新实例的 Error/ResponsePayload
                    // 天然为 null，等价 MarkProcessing 重置语义）+ 字典替换——旧引用自此不再是字典当前
                    // 持有者，其标记被 IsCurrentLeaseHolder 守卫静默忽略（对齐 EFCore 版隔离语义）。
                    var successor = new IdempotencyRecord(
                        existing.OperationName,
                        existing.Key,
                        IdempotencyRecordStatus.Processing,
                        now.Add(policy.ProcessingTimeout),
                        now.Add(policy.Retention),
                        now);
                    _records[recordKey] = successor;
                    EnqueueExpiryLocked(recordKey, successor);
                    return ValueTask.FromResult(
                        new IdempotencyStartResult(IdempotencyStartOutcome.Started, successor));
                }
                else
                {
                    return ValueTask.FromResult(
                        new IdempotencyStartResult(IdempotencyStartOutcome.Existing, existing));
                }
            }

            var record = new IdempotencyRecord(
                operationName,
                key,
                IdempotencyRecordStatus.Processing,
                now.Add(policy.ProcessingTimeout),
                now.Add(policy.Retention),
                now);
            _records.Add(recordKey, record);
            EnqueueExpiryLocked(recordKey, record);
            return ValueTask.FromResult(
                new IdempotencyStartResult(IdempotencyStartOutcome.Started, record));
        }
    }

    public ValueTask MarkCompletedAsync(
        IdempotencyRecord record,
        ReadOnlyMemory<byte> responsePayload,
        DateTimeOffset completedAt,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ct.ThrowIfCancellationRequested();

        lock (_lock)
        {
            // P3 修复（八轮评审）：所有权/终态守卫——v54 勘正：IdempotencyRecord 已有 Revision
            // 字段（v53 新增），但 InMemory 栈不依赖它（引用一致 + 状态机守卫等价，单进程锁
            // 天然序列化，令牌冗余）：仅字典当前实例且 Processing（本租约持有中）可标记，Completed 终态不可
            // 翻转为 Failed、Failed 待 TryStartAsync 回收；过期清除/替换后的旧引用同样不生效
            // （二十一轮起另含被 TryStartAsync 抢占的僵尸/失败旧持有者——抢占时已换新实例，
            // 见其注释）。
            if (!IsCurrentLeaseHolder(record))
                return ValueTask.CompletedTask;

            record.MarkCompleted(responsePayload, completedAt);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask MarkFailedAsync(
        IdempotencyRecord record,
        string failureReason,
        DateTimeOffset failedAt,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentException.ThrowIfNullOrWhiteSpace(failureReason);
        ct.ThrowIfCancellationRequested();

        lock (_lock)
        {
            // P3 修复（八轮评审）：所有权/终态守卫——同 MarkCompletedAsync（Completed 终态不可翻转为 Failed）
            if (!IsCurrentLeaseHolder(record))
                return ValueTask.CompletedTask;

            record.MarkFailed(failureReason, failedAt);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// 判定传入 record 是否仍为字典当前持有的活跃租约实例
    /// （引用一致 + Processing 状态；须在 <see cref="_lock"/> 内调用）。
    /// </summary>
    private bool IsCurrentLeaseHolder(IdempotencyRecord record)
    {
        var key = new Key(record.OperationName, record.Key);
        return _records.TryGetValue(key, out var current)
            && ReferenceEquals(current, record)
            && current.Status == IdempotencyRecordStatus.Processing;
    }

    private static void ValidateKeyParts(string operationName, string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationName);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
    }

    private readonly record struct Key(string OperationName, string IdempotencyKey);
}
