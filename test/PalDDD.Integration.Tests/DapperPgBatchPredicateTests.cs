namespace PalDDD.Integration.Tests;

// ═══════════════════════════════════════════════════════════════
// T2-04（2026-12-13）：PG 批量谓词固定模板形态锁定
// ───────────────────────────────────────────────────────────────
// 背景：批量标记的变长 IN 文本使每个批宽生成不同 SQL（服务端逐批 parse/plan，
// 客户端 SQL 缓存无法命中）。PG 分支改为固定模板 = ANY(@ids) + 单数组参数
// （DbType.Object 提示），非 PG 方言无数组参数能力、保留变长 IN。
//
// 为什么用源码级不变式而不是行为断言：PG/MySQL 真库在本机测试夹具结构性不可跑
// （Testcontainers 需 Docker API，wslc 是独立运行时——T-09 裁决见
// docs/review/ 与 test 侧注释）；行为正确性由 samples/PalDDD.DapperAotProbe
// 三方言 35/35 实测（含新增 inbox batch claim/mark 用例）覆盖，本测试只锁
// 「形态不漂移」：删掉数组分支、或把它误用到非 PG 方言，都会使本测试红。
// ═══════════════════════════════════════════════════════════════

/// <summary>Dapper PG 批量谓词形态锁定（T2-04）。</summary>
public sealed class DapperPgBatchPredicateTests
{
    [Test]
    public async Task PgBatchPredicate_UsesArrayTemplate_OnBothBatchMarkPaths()
    {
        var root = FindRepoRoot();
        // 去注释后再断言：注释里同样出现目标词（R18 教训——源码级 Contains 不跳注释会假绿）
        var outbox = StripLineComments(await File.ReadAllTextAsync(
            Path.Combine(root, "src", "PalDDD.Dapper", "DapperOutboxStore.cs")));
        var inbox = StripLineComments(await File.ReadAllTextAsync(
            Path.Combine(root, "src", "PalDDD.Dapper", "DapperInboxStore.cs")));

        foreach (var (name, text) in new[] { ("DapperOutboxStore", outbox), ("DapperInboxStore", inbox) })
        {
            await Assert.That(text).Contains("= ANY(@ids)")
                .Because($"{name} 的 PG 批量谓词必须使用固定模板 = ANY(@ids)");
            await Assert.That(text).Contains("DbType.Object")
                .Because($"{name} 必须用 DbType.Object 显式提示 PG 数组参数类型");
            // 非 PG 分支形态按文件分别锁定：Outbox 的 IN 关键词在前缀常量
            // （SqlTemplates.OutboxMarkProcessedBatchUpdate），代码侧只补括号与占位；
            // Inbox 的 IN 关键词在调用点字符串内。
            var nonPgBranchMarker = name == "DapperOutboxStore" ? "sb.Append('(')" : "sql.Append(\"IN (\")";
            await Assert.That(text).Contains(nonPgBranchMarker)
                .Because($"{name} 的非 PG 方言分支必须保留变长 IN 占位列表（SQLite/MySQL 无数组参数）");
            await Assert.That(text).Contains("_dbType == DapperDbType.PostgreSql")
                .Because($"{name} 的数组分支必须按方言门控，不得无条件启用");
        }
    }

    [Test]
    public async Task PgBatchPredicate_AddsArrayParameterWithExplicitObjectDbType()
    {
        var root = FindRepoRoot();
        var outbox = StripLineComments(await File.ReadAllTextAsync(
            Path.Combine(root, "src", "PalDDD.Dapper", "DapperOutboxStore.cs")));

        // 防止形态退化：数组参数必须是 string[] 块 + DbType.Object，而非逐元素参数
        await Assert.That(outbox).Contains("var chunk = new string[count];")
            .Because("PG 分支必须构建本块 string[] 数组（单参数）");
        await Assert.That(outbox).Contains("dp.Add(\"ids\", chunk, DbType.Object);")
            .Because("数组参数必须以 DbType.Object 添加");
    }

    /// <summary>剔除整行注释（含 XML doc 与行尾缩进注释），只保留代码行。</summary>
    private static string StripLineComments(string source) => string.Join(
        '\n',
        source.Split('\n').Where(static line =>
        {
            var trimmed = line.AsSpan().TrimStart();
            return !trimmed.StartsWith("//", StringComparison.Ordinal);
        }));

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "PalDDD.slnx")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("未定位仓库根（PalDDD.slnx）");
    }
}
