namespace PalDDD.PalORM.Tests;

// ─────────────────────────────────────────────────────────────
// T1-18（2026-12-12 全量审计 P1）：PalORM EventLog 读主库开关
// ─────────────────────────────────────────────────────────────
// 读路径原全部 readFromReplica: true——配置了 ReadConnectionString 的宿主在副本复制延迟
// 下「写后立即读」可能读不到（写后读不一致）。修后构造可选 readFromPrimary（默认 false
// 保持副本优先），true 时读路径强制主库。
// 行为探针需真实读写分离实例（本机测试配置无副本），与健康位测试同取舍用源码级不变式。

/// <summary>EventLog 读主库开关形态（T1-18 锁定）。</summary>
public sealed class PalOrmEventLogPrimaryReadTests
{
    [Test]
    public async Task ReadPaths_RespectReadFromPrimarySwitch()
    {
        var text = await File.ReadAllTextAsync(Path.Combine(
            FindRepoRoot(), "src", "PalDDD.PalORM", "Stores", "PalOrmEventLog.cs"));

        await Assert.That(text).Contains(
            "public PalOrmEventLog(DataSession<TProvider> session, bool readFromPrimary, TimeProvider? clock = null)")
            .Because("构造必须暴露读主库开关（默认 false 副本优先）");
        await Assert.That(text).Contains("readFromReplica: !_readFromPrimary")
            .Because("全部读路径必须受开关控制（修前硬编码 readFromReplica: true）");
        await Assert.That(text).DoesNotContain("readFromReplica: true")
            .Because("不得残留绕过开关的硬编码副本读");
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "PalDDD.slnx")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("未定位仓库根（PalDDD.slnx）");
    }
}
