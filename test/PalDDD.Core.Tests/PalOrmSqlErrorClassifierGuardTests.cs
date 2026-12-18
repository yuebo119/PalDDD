using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace PalDDD.Core.Tests;

// ═══════════════════════════════════════════════════════════════
// 6.0.0 单栈收敛：SQL 唯一约束分类器守卫收敛到 PalORM
// （原 DapperClassifierGuardTests 随 Dapper 栈删除；本测试锁定 PalORM 分类器保持
//  AOT 安全的 DbException 虚属性/类型名判定，不直接引用 provider 程序集类型）
// ═══════════════════════════════════════════════════════════════
public sealed class PalOrmSqlErrorClassifierGuardTests
{
    [Test]
    public async Task Classifier_UsesTypeNameAndDbException_NotProviderAssemblyReferences()
    {
        var text = File.ReadAllText(FindClassifierFile());

        await Assert.That(text).DoesNotContain("using Npgsql");
        await Assert.That(text).DoesNotContain("using MySqlConnector");
        await Assert.That(text).DoesNotContain("using Microsoft.Data.Sqlite");
        await Assert.That(text).Contains("DbException");
        await Assert.That(text).Contains("SqlState");
        await Assert.That(text).Contains("ErrorCode");

        var root = CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Latest)).GetRoot();
        var typeofNames = root.DescendantNodes().OfType<TypeOfExpressionSyntax>()
            .Select(static t => t.Type.ToString())
            .ToList();
        await Assert.That(typeofNames.Any(n => n is "PostgresException" or "MySqlException" or "SqliteException" or "SqlException")).IsFalse();
    }

    [Test]
    public async Task Classifier_CoversAllThreeDialectProviders()
    {
        var text = File.ReadAllText(FindClassifierFile());
        await Assert.That(text).Contains("\"PostgresException\"");
        await Assert.That(text).Contains("\"MySqlException\"");
        await Assert.That(text).Contains("\"SqliteException\"");
        await Assert.That(text).Contains("23505");
        await Assert.That(text).Contains("1062");
    }

    private static string FindClassifierFile()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "PalDDD.PalORM", "Stores", "SqlErrorClassifier.cs");
            if (File.Exists(candidate))
                return candidate;
        }
        throw new InvalidOperationException("未找到 src/PalDDD.PalORM/Stores/SqlErrorClassifier.cs——仓库根定位失败。");
    }
}
