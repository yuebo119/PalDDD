using System.Text.RegularExpressions;

namespace PalDDD.Core.Tests;

// ─────────────────────────────────────────────────────────────
// T2-12（2026-12-12 优化方案）：遥测工厂的无监听器短路
// ─────────────────────────────────────────────────────────────
// 通用 Start 辅助的 params 元组数组在实参构造期分配，即使无监听器也会付一次数组分配。
// 修后 8 个带标签的公共 Start* 方法在调用辅助之前先判 Source.HasListeners()（三元真分支
// 才求值实参），无监听器时零分配。类内已有 3 处（StartOutboxProcess / StartEventLogAppend /
// StartBrokerHop）。HasListeners 的状态受全局监听器影响、进程内不可隔离，故用源码级
// 不变式锁定形态（对齐 PalOrmEventLogPrimaryReadTests 先例）。

/// <summary>遥测工厂短路形态（T2-12 锁定）。</summary>
public sealed class PalDiagnosticsShortCircuitTests
{
    /// <summary>8 个带标签的工厂必须前置 HasListeners；br 两跳与 int 装箱三处为既有形态。</summary>
    [Test]
    public async Task TaggedFactories_ShortCircuitBeforeBuildingTagArguments()
    {
        var text = await File.ReadAllTextAsync(Path.Combine(
            FindRepoRoot(), "src", "PalDDD.Core", "PalDiagnostics.cs"));

        string[] tagged =
        [
            "StartCommandDispatch",
            "StartEventDispatch",
            "StartSagaTransition",
            "StartInboxProcess",
            "StartIdempotencyExecute",
            "StartProjectionRebuild",
            "StartEventReplayRead",
            "StartStreamQuery",
        ];

        foreach (var method in tagged)
        {
            var pattern = $@"public static Activity\? {method}\([^)]*\)\s*=>\s*Source\.HasListeners\(\)";
            await Assert.That(Regex.IsMatch(text, pattern))
                .IsTrue()
                .Because($"{method} 必须在构造标签参数之前判 Source.HasListeners()（无监听器零分配）");
        }
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "PalDDD.slnx")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("未定位仓库根（PalDDD.slnx）");
    }
}
