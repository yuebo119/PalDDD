namespace PalDDD.EventLog;

// ─────────────────────────────────────────────────────────────
// 🌊 EventLogWatermark — 事件日志提交水位（T2-01，ADR-042 勘正版）
// ─────────────────────────────────────────────────────────────

/// <summary>
/// 事件日志的提交水位：已提交追加所覆盖的最大 <c>GlobalPosition</c>。
/// </summary>
/// <remarks>
/// <para>
/// <c>global_position</c> 由数据库自增列在写入事务内分配，提交顺序由数据库决定。并发写者中
/// 先取号的事务可能后提交，读者读到更大号并推进续读游标后，小号事件永久漏读。水位记录
/// 「全部可见前缀」的终点：每次追加成功后以 <c>GREATEST</c> 推进到本批最大位置，读侧只返回
/// <c>GlobalPosition &lt;= Watermark</c> 的行。在途写者已取号未提交时，水位不会到达它的号段。
/// </para>
/// <para>
/// 单行表，<see cref="SingletonId"/> 为固定键。决策与被否方案见
/// <c>docs/decisions/042-eventlog-position-commit-order.md</c>。
/// </para>
/// </remarks>
public sealed class EventLogWatermark
{
    /// <summary>单例水位行的标识符。</summary>
    public const string SingletonId = "default";

    /// <summary>创建单例水位行（首次推进时使用）。</summary>
    public static EventLogWatermark Create(long watermark) => new()
    {
        Id = SingletonId,
        Watermark = watermark,
    };

    /// <summary>行标识符，固定为 <see cref="SingletonId"/>。</summary>
    public string Id { get; set; } = SingletonId;

    /// <summary>已提交追加覆盖的最大全局位置。</summary>
    public long Watermark { get; set; }
}
