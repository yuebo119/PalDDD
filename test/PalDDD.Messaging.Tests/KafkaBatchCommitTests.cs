namespace PalDDD.Messaging.Tests;

// ─────────────────────────────────────────────────────────────
// T2-12（2026-12-12 优化方案）：Kafka 确认位点的批量提交
// ─────────────────────────────────────────────────────────────
// 修前每条确认各发一次 consumer.Commit（批量确认时 N 次往返）。修后按分区聚合最大
// 位点，确认队列排空后一次 Commit 多分区。Commit 次数在客户端不可观测，用源码级
// 不变式锁定形态：提交点位于确认排空循环之外，且提交的是聚合字典的值。

/// <summary>Kafka 批量提交形态（T2-12 锁定）。</summary>
public sealed class KafkaBatchCommitTests
{
    [Test]
    public async Task AckDrain_CommitsOncePerDrainWithAggregatedOffsets()
    {
        var text = await File.ReadAllTextAsync(Path.Combine(
            FindRepoRoot(), "src", "PalDDD.Messaging.Kafka", "KafkaBroker.cs"));

        await Assert.That(text).Contains("Dictionary<TopicPartition, TopicPartitionOffset>? pendingCommits")
            .Because("确认位点必须按分区聚合");
        await Assert.That(text).Contains("consumer.Commit(pendingCommits.Values)")
            .Because("排空后必须一次提交全部聚合位点");
        await Assert.That(text).DoesNotContain("consumer.Commit([advanced])")
            .Because("不得残留逐条 Commit（批量确认时每次一条往返）");
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "PalDDD.slnx")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("未定位仓库根（PalDDD.slnx）");
    }
}
