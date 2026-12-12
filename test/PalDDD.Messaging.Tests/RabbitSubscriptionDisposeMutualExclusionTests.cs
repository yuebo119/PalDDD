namespace PalDDD.Messaging.Tests;

// ─────────────────────────────────────────────────────────────
// T1-16（2026-12-12 全量审计 P1）：Rabbit 订阅注册与 Dispose 的互斥
// ─────────────────────────────────────────────────────────────
// 修前：订阅入口的 _disposed 守卫通过后、注册进 _subscriptions 前，DisposeAsync 可能完成
// 「幂等门 + 遍历 + Clear」——本订阅迟到登记，不在遍历范围：消费者随 channel 释放终结，
// tokenReg 滞留至调用方 ct 生命周期（原注释声明的残留窗口）。
// 修后：注册与 Dispose 的幂等门/快照共享 _subscriptionsLock；已释放时注册方自行释放句柄
// 并抛 ObjectDisposedException。行为探针需真 Rabbit 并发时序（本机仅 Testcontainers 路径），
// 与健康位测试同取舍用源码级不变式锁定实现形态。

/// <summary>Rabbit 订阅与释放的互斥形态（T1-16 锁定）。</summary>
public sealed class RabbitSubscriptionDisposeMutualExclusionTests
{
    [Test]
    public async Task SubscriptionRegistration_AndDisposeSnapshot_ShareLock()
    {
        var path = Path.Combine(
            FindRepoRoot(), "src", "PalDDD.Messaging.RabbitMQ", "RabbitMqBroker.cs");
        var text = await File.ReadAllTextAsync(path);

        await Assert.That(text).Contains("private readonly Lock _subscriptionsLock = new();");
        await Assert.That(text).Contains("registered = _disposed == 0;")
            .Because("订阅注册必须在锁内复查 _disposed（修前守卫与登记之间存在释放窗口）");
        await Assert.That(text).Contains("snapshot = [.. _subscriptions.Values];")
            .Because("Dispose 的幂等门与快照必须在同一锁内");
        await Assert.That(text).Contains("throw new ObjectDisposedException(GetType().FullName);")
            .Because("已释放时注册方必须显式失败（自行释放句柄后抛出，不留无主消费者）");
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "PalDDD.slnx")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("未定位仓库根（PalDDD.slnx）");
    }
}
