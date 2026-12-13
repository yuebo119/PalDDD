namespace PalDDD.Transactions.Tests;

// ─────────────────────────────────────────────────────────────
// T2-12（2026-12-12 优化方案）：Outbox 投递能力标志的构造期缓存（DIM 短路）
// ─────────────────────────────────────────────────────────────
// IMessageBroker.SupportsRawPublish / SupportsConcurrentPublish 是接口默认实现（DIM，
// 返回 false），CanPublishRaw 在每条消息的发布路径上读取。修前每次走一次接口调用；
// 修后在构造时把两个 init-only 能力标志缓存到字段，热路径读字段。
// 形态用源码级不变式锁定（能力标志的读取次数在运行时不可从公共面观测）。

/// <summary>Outbox 能力标志缓存形态（T2-12 锁定）。</summary>
public sealed class OutboxDeliveryCapabilityTests
{
    [Test]
    public async Task CapabilityFlags_AreCachedAtConstruction()
    {
        var text = await File.ReadAllTextAsync(Path.Combine(
            FindRepoRoot(), "src", "PalDDD.Transactions", "Outbox", "OutboxBatchProcessor.cs"));

        await Assert.That(text).Contains("_supportsRawPublish = broker.SupportsRawPublish;")
            .Because("raw 发布能力必须在构造时缓存");
        await Assert.That(text).Contains("_supportsConcurrentPublish = broker.SupportsConcurrentPublish;")
            .Because("并发发布能力必须在构造时缓存");
        await Assert.That(text).Contains("=> _supportsRawPublish")
            .Because("CanPublishRaw 热路径必须读缓存字段");
        await Assert.That(text).DoesNotContain("_broker.SupportsRawPublish")
            .Because("不得残留每条消息一次的接口调用");
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "PalDDD.slnx")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("未定位仓库根（PalDDD.slnx）");
    }
}
