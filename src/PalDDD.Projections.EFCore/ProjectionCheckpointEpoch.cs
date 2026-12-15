namespace PalDDD.Projections;

/// <summary>
/// R10（2026-12-15 评审）：投影与源的持久代号（代）。<c>ResetAsync</c> 递增代号；
/// 租用、续期、完成、失败的条件更新同时比较代号与 <see cref="ProjectionCheckpoint.Revision"/>。
/// <para>
/// 解决「重置前的完成请求确认重置后的工作」：重置删行后新租约的 Revision 从 1 重新开始，
/// 旧代对象的 Revision=1 与新代对象数值相同；代号不同使条件更新失配、旧请求静默失效。
/// </para>
/// </summary>
public sealed class ProjectionCheckpointEpoch
{
    /// <summary>投影名。</summary>
    public string ProjectionName { get; set; } = string.Empty;

    /// <summary>事件源名。</summary>
    public string SourceName { get; set; } = string.Empty;

    /// <summary>当前代号（单调递增，初始 0）。</summary>
    public long Generation { get; set; }
}
