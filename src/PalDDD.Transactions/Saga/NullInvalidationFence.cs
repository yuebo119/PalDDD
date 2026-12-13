// ─────────────────────────────────────────────────────────────
// NullInvalidationFence — 空失效栅栏
// ─────────────────────────────────────────────────────────────
// ISagaManager.AcquireInvalidationFenceAsync 的默认返回：无进程内中断条目语义的
// manager（外部持久化实现）无物可失效，直接放行。
// ─────────────────────────────────────────────────────────────

namespace PalDDD.Transactions;

/// <summary>
/// 空失效栅栏——ISagaManager.AcquireInvalidationFenceAsync 的 DIM 默认实现返回值：
/// 无进程内中断条目语义的 manager（外部持久化实现）无物可失效，直接放行。
/// </summary>
internal sealed class NullInvalidationFence : IAsyncDisposable
{
    public static readonly NullInvalidationFence Instance = new();

    private NullInvalidationFence() { }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
