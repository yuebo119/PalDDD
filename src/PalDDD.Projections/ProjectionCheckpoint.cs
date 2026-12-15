namespace PalDDD.Projections;

// ─────────────────────────────────────────────────────────────
// 投影检查点实体
// ─────────────────────────────────────────────────────────────

public enum ProjectionCheckpointStatus
{
    Processing = 0,
    Completed = 1,
    Failed = 2
}

public sealed class ProjectionCheckpoint
{
    public ProjectionCheckpoint(
        string projectionName,
        string sourceName,
        string position,
        ProjectionCheckpointStatus status,
        DateTimeOffset updatedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(position);

        ProjectionName = projectionName;
        SourceName = sourceName;
        Position = position;
        Status = status;
        UpdatedAt = updatedAt;
    }

    public static ProjectionCheckpoint Rehydrate(
        string projectionName,
        string sourceName,
        string position,
        ProjectionCheckpointStatus status,
        DateTimeOffset updatedAt,
        DateTimeOffset leaseUntil,
        long revision,
        string? error,
        long generation = 0)
    {
        if (revision < 0)
            throw new ArgumentOutOfRangeException(nameof(revision), "Revision 不能小于 0。");

        return new ProjectionCheckpoint(projectionName, sourceName, position, status, updatedAt)
        {
            LeaseUntil = leaseUntil,
            Revision = revision,
            Error = error,
            Generation = generation
        };
    }

    public string ProjectionName { get; }

    public string SourceName { get; }

    public string Position { get; }

    public ProjectionCheckpointStatus Status { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>租约过期时间戳。<c>&lt;= UpdatedAt</c> 表示租约已过期（失活）。</summary>
    public DateTimeOffset LeaseUntil { get; private set; }

    /// <summary>乐观并发令牌 — 单调递增，替代基于时间的并发令牌。</summary>
    /// <remarks>
    /// <c>long</c> 避免了 <c>DateTimeOffset</c> 作为并发令牌时的精度歧义：<br/>
    /// 同一毫秒内的两次并发写入必然因 <c>Revision</c> 值的差异而产生冲突，<br/>
    /// 从而防止静默覆写。
    /// </remarks>
    public long Revision { get; private set; }

    public string? Error { get; private set; }

    /// <summary>
    /// R10（2026-12-15 评审）：投影与源的持久代号（代）。Reset 递增代号；租用、续期、
    /// 完成、失败的条件更新同时比较代号与 <see cref="Revision"/>，重置前的旧租约请求
    /// 不得确认重置后的新工作。0 为未启用代号（旧库/未建代号表）的缺省值。
    /// </summary>
    public long Generation { get; init; }

    public void MarkProcessing(DateTimeOffset startedAt, TimeSpan processingTimeout)
    {
        // v65 P3：补负值守卫（对齐 Store 层 TryStartAsync 口径）——负值使 LeaseUntil < startedAt
        // 即刻过期，僵尸抢占语义退化。注意<b>不禁止 TimeSpan.Zero</b>：方言探针
        //（DialectProbeTests Checkpoint 族）以 default 租约验证"超时接管可重入"，
        // Store 层守卫同样仅拒负值（与 DapperInboxStore 路径对齐）。
        if (processingTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(processingTimeout), "processingTimeout must not be negative.");

        Status = ProjectionCheckpointStatus.Processing;
        UpdatedAt = startedAt;
        LeaseUntil = startedAt + processingTimeout;
        Error = null;
        Revision++;
    }

    /// <summary>R12 C-02：续租——只更新租约/更新时间，不推进 Revision（保持调用方令牌有效）。</summary>
    internal void RenewLease(DateTimeOffset now, TimeSpan processingTimeout)
    {
        if (processingTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(processingTimeout), "processingTimeout must not be negative.");

        UpdatedAt = now;
        LeaseUntil = now + processingTimeout;
    }

    public void MarkCompleted(DateTimeOffset completedAt)
    {
        Status = ProjectionCheckpointStatus.Completed;
        UpdatedAt = completedAt;
        Error = null;
        Revision++;
    }

    public void MarkFailed(string error, DateTimeOffset failedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);

        Status = ProjectionCheckpointStatus.Failed;
        UpdatedAt = failedAt;
        Error = error;
        Revision++;
    }
}
