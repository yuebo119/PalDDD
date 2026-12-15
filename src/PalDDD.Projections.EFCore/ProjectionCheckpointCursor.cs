namespace PalDDD.Projections;

/// <summary>
/// D1/D2（2026-12-16 评审）：投影与源的持久化连续完成游标——按 (投影, 源) 主键读取，
/// 无新增数据时续读不扫描检查点历史。游标缺失或存在非数值位置时回退旧聚合路径。
/// </summary>
public sealed class ProjectionCheckpointCursor
{
    /// <summary>投影名。</summary>
    public string ProjectionName { get; set; } = string.Empty;

    /// <summary>事件源名。</summary>
    public string SourceName { get; set; } = string.Empty;

    /// <summary>游标所属代号（Reset 后重建）。</summary>
    public long Generation { get; set; }

    /// <summary>最大已完成位置 + 1（尚无已完成位置时为 null）。</summary>
    public long? NextPosition { get; set; }

    /// <summary>最小未完成位置（无未完成区间时为 null）。</summary>
    public long? MinIncomplete { get; set; }

    /// <summary>未完成区间（单点区间）数量。</summary>
    public long IncompleteCount { get; set; }

    /// <summary>是否检测到非数值位置并回退旧聚合路径。</summary>
    public bool Fallback { get; set; }
}

/// <summary>
/// D1/D2（2026-12-16 评审）：未完成区间——当前记录单个未完成位置 [P, P]，
/// 与游标表分离以保持热路径只按主键读取游标。
/// </summary>
public sealed class ProjectionCheckpointIncompleteRange
{
    /// <summary>投影名。</summary>
    public string ProjectionName { get; set; } = string.Empty;

    /// <summary>事件源名。</summary>
    public string SourceName { get; set; } = string.Empty;

    /// <summary>区间所属代号。</summary>
    public long Generation { get; set; }

    /// <summary>区间起点（含）。</summary>
    public long StartPosition { get; set; }

    /// <summary>区间终点（含）。</summary>
    public long EndPosition { get; set; }
}
