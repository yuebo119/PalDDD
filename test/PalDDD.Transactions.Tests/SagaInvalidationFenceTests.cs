using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.Transactions.Tests;

// ─────────────────────────────────────────────────────────────
// T1-05（2026-12-12 全量审计 P1）：Manager 失效栅栏的取消窗口
// ─────────────────────────────────────────────────────────────
// 修前 AcquireInvalidationFenceAsync 先写失效集再 WaitAsync(ct)：取消/关停窗口抛 OCE 时
// 补偿从未执行、状态未迁移，但失效集已永久写入——该 Saga 的后续决策与中断注册被永久拒绝。
// 修后先取门（取消在门外抛出，零副作用）再写失效集。

/// <summary>失效栅栏的取消窗口语义（T1-05 锁定）。</summary>
public sealed class SagaInvalidationFenceTests
{
    /// <summary>栅栏获取在等待期被取消：不得留下失效标记（可重试语义）。</summary>
    [Test]
    public async Task AcquireInvalidationFence_CanceledWhileWaiting_LeavesNoInvalidation()
    {
        var manager = new DefaultSagaManager();
        var sagaId = PalUlid.New();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.That(async () => await manager.AcquireInvalidationFenceAsync(sagaId, cts.Token))
            .Throws<OperationCanceledException>();

        await Assert.That(manager.InvalidatedCount).IsEqualTo(0)
            .Because("取消窗口（补偿未执行）不得永久失效该 Saga（修前先写失效集，计数 +1 且不可恢复）");
    }

    /// <summary>成功获取栅栏即写入失效标记；释放栅栏不撤销标记（补偿完成语义）。</summary>
    [Test]
    public async Task AcquireInvalidationFence_Acquired_InvalidatesUntilCompensationCompletes()
    {
        var manager = new DefaultSagaManager();
        var sagaId = PalUlid.New();

        var fence = await manager.AcquireInvalidationFenceAsync(sagaId, CancellationToken.None);
        await Assert.That(manager.InvalidatedCount).IsEqualTo(1);

        await fence.DisposeAsync();
        await Assert.That(manager.InvalidatedCount).IsEqualTo(1)
            .Because("释放栅栏是补偿完成（或失败终态）的语义，失效标记保持");
    }
}
