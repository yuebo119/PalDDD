// ============================================================================
// aot-matrix.cs——AOT 组件矩阵与 PalDDD.Aot 元包一致性门禁（T3-10）
//
// 动机（T3-09/T3-10，优化方案 §3/§8）：路线 A 用 PalDDD.Aot 元包聚合
// AOT 核心包集，排除 EF Core 五包、Kafka/RabbitMQ 与全量 Extension。
// 矩阵若只写在文档里，包变更时必然漂移：元包悄悄引用一个不支持 AOT 的包，
// 或新增项目从未归类，发布出去后才在消费方 PublishAot 炸掉。
//
// 判定（fail-closed）：
//   1. src/ 下每个 *.csproj 在 docs/aot-matrix.json 中恰好一条记录，矩阵不得有死条目；
//   2. 元包 ProjectReference 集 == 矩阵 aggregate=true 集；
//   3. aggregate=true 的条目状态必须为 supported/conditional，且不得是 unsupported；
//   4. 每个条目的 declaration 必须与 csproj 实际 IsAotCompatible（true/false/继承）一致；
//   5. 元包引用任何非 aggregate 条目（尤其 unsupported）即红。
//
// 用法（仓库根执行）：
//   dotnet run scripts/aot-matrix.cs                 # 校验真实仓库
//   dotnet run scripts/aot-matrix.cs -- --selftest  # 自测（6 个正负例）
//
// 退出码：0 = 通过；1 = 矩阵漂移/元包违规；2 = 自测失败。
// ============================================================================

// Justification: CA1303 要求 UI 文案走资源表；门禁输出是固定协议行（PASS/FAIL/明细），
// 由人工与 grep 消费，非用户可配文案——沿 count-audit.cs / xml-guard.cs 先例整文件抑制。
#pragma warning disable CA1303

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

Console.OutputEncoding = Encoding.UTF8;

if (args.Contains("--selftest"))
    return SelfTest();

var root = FindRepoRoot();
if (root is null)
{
    Console.Error.WriteLine("FAIL aot-matrix：仓库根定位失败（向上未找到 PalDDD.slnx）——矩阵校验 fail-closed");
    return 1;
}

var (errors, summary) = Evaluate(root);
foreach (var line in summary)
    Console.WriteLine(line);

if (errors.Count > 0)
{
    foreach (var error in errors)
        Console.Error.WriteLine($"FAIL {error}");
    return 1;
}

Console.WriteLine("PASS aot-matrix：矩阵完整、元包依赖集一致");
return 0;

// ══════════════ 核心判定 ══════════════

static (List<string> Errors, List<string> Summary) Evaluate(string root)
{
    var errors = new List<string>();
    var summary = new List<string>();

    var matrixPath = Path.Combine(root, "docs", "aot-matrix.json");
    if (!File.Exists(matrixPath))
    {
        errors.Add($"矩阵文件缺失：{ToPosix(Path.GetRelativePath(root, matrixPath))}");
        return (errors, summary);
    }

    JsonObject? document;
    try
    {
        document = JsonNode.Parse(File.ReadAllText(matrixPath), documentOptions: new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false,
        }) as JsonObject;
    }
    catch (JsonException ex)
    {
        errors.Add($"矩阵 JSON 解析失败：{ex.Message}");
        return (errors, summary);
    }

    if (document is null)
    {
        errors.Add("矩阵根节点不是 JSON 对象");
        return (errors, summary);
    }

    var metapackageRel = document["metapackage"]?.GetValue<string>();
    if (string.IsNullOrWhiteSpace(metapackageRel))
    {
        errors.Add("矩阵缺少 metapackage 字段");
        return (errors, summary);
    }

    var packageNodes = document["packages"] as JsonArray;
    if (packageNodes is null || packageNodes.Count == 0)
    {
        errors.Add("矩阵 packages 为空——不得以空矩阵报绿");
        return (errors, summary);
    }

    var entries = new List<Entry>();
    foreach (var node in packageNodes)
    {
        if (node is not JsonObject package)
        {
            errors.Add("packages 中存在非对象条目");
            continue;
        }

        var project = package["project"]?.GetValue<string>();
        var status = package["status"]?.GetValue<string>();
        var declaration = package["declaration"]?.GetValue<string>();
        var routeA = package["routeA"]?.GetValue<bool>() ?? false;
        var aggregate = package["aggregate"]?.GetValue<bool>() ?? false;

        if (string.IsNullOrWhiteSpace(project) || string.IsNullOrWhiteSpace(status) || string.IsNullOrWhiteSpace(declaration))
        {
            errors.Add("矩阵条目缺少 project/status/declaration 字段");
            continue;
        }

        entries.Add(new Entry(project, status, declaration, routeA, aggregate));
    }

    var duplicateProjects = entries.GroupBy(e => e.Project, StringComparer.Ordinal)
        .Where(g => g.Count() > 1)
        .Select(g => g.Key)
        .ToList();
    foreach (var duplicate in duplicateProjects)
        errors.Add($"矩阵条目重复：{duplicate}");

    var validStatuses = new HashSet<string>(["supported", "conditional", "unsupported", "tooling", "metapackage"], StringComparer.Ordinal);
    foreach (var entry in entries)
    {
        if (!validStatuses.Contains(entry.Status))
            errors.Add($"{entry.Project}：未知 status「{entry.Status}」");
        if (entry.Declaration is not ("inherit" or "true" or "false"))
            errors.Add($"{entry.Project}：declaration 必须是 inherit/true/false，实际「{entry.Declaration}」");
    }

    var srcDirectory = Path.Combine(root, "src");
    if (!Directory.Exists(srcDirectory))
    {
        errors.Add("src/ 目录不存在——空输入不得报绿");
        return (errors, summary);
    }

    var srcProjects = Directory.EnumerateFiles(srcDirectory, "*.csproj", SearchOption.AllDirectories)
        .Where(path => !IsUnderBuildArtifact(path))
        .Select(path => Path.GetFileNameWithoutExtension(path)!)
        .ToHashSet(StringComparer.Ordinal);

    if (srcProjects.Count == 0)
    {
        errors.Add("src/ 下未发现任何 *.csproj——推导 fail-closed");
        return (errors, summary);
    }

    var declaredProjects = entries.Select(e => e.Project).ToHashSet(StringComparer.Ordinal);
    foreach (var missing in srcProjects.Where(p => !declaredProjects.Contains(p)).OrderBy(p => p, StringComparer.Ordinal))
        errors.Add($"src 项目未在矩阵归类：{missing}");
    foreach (var dead in declaredProjects.Where(p => !srcProjects.Contains(p)).OrderBy(p => p, StringComparer.Ordinal))
        errors.Add($"矩阵条目在 src 无对应项目（死条目）：{dead}");

    var metapackagePath = Path.Combine(root, metapackageRel.Replace('/', Path.DirectorySeparatorChar));
    if (!File.Exists(metapackagePath))
    {
        errors.Add($"元包不存在：{metapackageRel}");
        return (errors, summary);
    }

    var metapackageReferences = ReadProjectReferences(metapackagePath);
    var aggregateEntries = entries.Where(e => e.Aggregate).ToList();
    var aggregateProjects = aggregateEntries.Select(e => e.Project).ToHashSet(StringComparer.Ordinal);

    foreach (var missingReference in aggregateProjects.Where(p => !metapackageReferences.Contains(p)).OrderBy(p => p, StringComparer.Ordinal))
        errors.Add($"矩阵标 aggregate=true 但元包未引用：{missingReference}");
    foreach (var extraReference in metapackageReferences.Where(p => !aggregateProjects.Contains(p)).OrderBy(p => p, StringComparer.Ordinal))
    {
        var referenced = entries.FirstOrDefault(e => string.Equals(e.Project, extraReference, StringComparison.Ordinal));
        var state = referenced is null ? "矩阵未登记" : $"status={referenced.Status}, aggregate={referenced.Aggregate}";
        errors.Add($"元包引用了非 aggregate 项目：{extraReference}（{state}）——不支持 AOT 的包不得进入 PalDDD.Aot");
    }

    foreach (var entry in aggregateEntries)
    {
        if (entry.Status is not ("supported" or "conditional"))
            errors.Add($"{entry.Project}：aggregate=true 但 status={entry.Status}——元包不得聚合不支持 AOT 的包");
        if (!entry.RouteA)
            errors.Add($"{entry.Project}：aggregate=true 但 routeA=false");
    }

    foreach (var entry in entries)
    {
        if (entry.Status == "unsupported" && entry.RouteA)
            errors.Add($"{entry.Project}：status=unsupported 却标记 routeA=true");

        var csprojPath = Path.Combine(srcDirectory, entry.Project, entry.Project + ".csproj");
        if (!File.Exists(csprojPath))
            continue; // 死条目已在上面报过

        var actualDeclaration = ReadDeclaration(csprojPath);
        if (!string.Equals(actualDeclaration, entry.Declaration, StringComparison.Ordinal))
        {
            errors.Add($"{entry.Project}：矩阵 declaration={entry.Declaration} 与 csproj 实际 IsAotCompatible={actualDeclaration} 不一致");
        }
    }

    summary.Add($"矩阵检查：src 项目 {srcProjects.Count} 个，条目 {entries.Count} 条，元包依赖 {metapackageReferences.Count} 个");
    return (errors, summary);
}

static HashSet<string> ReadProjectReferences(string csprojPath)
{
    var text = StripXmlComments(File.ReadAllText(csprojPath));
    return Regex.Matches(text, @"<ProjectReference\s+Include\s*=\s*""([^""]+)""")
        .Select(match => Path.GetFileNameWithoutExtension(match.Groups[1].Value.Replace('\\', '/')))
        .ToHashSet(StringComparer.Ordinal);
}

static string ReadDeclaration(string csprojPath)
{
    var text = StripXmlComments(File.ReadAllText(csprojPath));
    var match = Regex.Match(text, @"<IsAotCompatible>\s*(true|false)\s*</IsAotCompatible>", RegexOptions.IgnoreCase);
    if (!match.Success)
        return "inherit";
    return match.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase) ? "true" : "false";
}

static string StripXmlComments(string text) => Regex.Replace(text, "<!--.*?-->", "", RegexOptions.Singleline);

static bool IsUnderBuildArtifact(string path) =>
    path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
    || path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);

static string ToPosix(string path) => path.Replace('\\', '/');

static string? FindRepoRoot()
{
    var current = new DirectoryInfo(Environment.CurrentDirectory);
    while (current is not null)
    {
        if (File.Exists(Path.Combine(current.FullName, "PalDDD.slnx")))
            return current.FullName;
        current = current.Parent;
    }

    return null;
}

// ══════════════ 自测（6 个正负例）══════════════

static int SelfTest()
{
    var failures = 0;

    void Case(string name, Func<bool> body)
    {
        var ok = body();
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
        if (!ok) failures++;
    }

    Case("正例：完整矩阵 + 元包依赖一致 → 无错误", () =>
    {
        using var fixture = Fixture.Create(includeKafkaReference: false, includeGhostPackage: false);
        var (errors, _) = Evaluate(fixture.Root);
        return errors.Count == 0;
    });

    Case("负例：元包注入不支持包引用 → 必红", () =>
    {
        using var fixture = Fixture.Create(includeKafkaReference: true, includeGhostPackage: false);
        var (errors, _) = Evaluate(fixture.Root);
        return errors.Any(e => e.Contains("PalDDD.Messaging.Kafka", StringComparison.Ordinal)
            && e.Contains("非 aggregate", StringComparison.Ordinal));
    });

    Case("负例：新增 src 项目未归类 → 必红", () =>
    {
        using var fixture = Fixture.Create(includeKafkaReference: false, includeGhostPackage: false);
        fixture.WriteCsproj("PalDDD.Unclassified", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        var (errors, _) = Evaluate(fixture.Root);
        return errors.Any(e => e.Contains("未在矩阵归类", StringComparison.Ordinal) && e.Contains("PalDDD.Unclassified", StringComparison.Ordinal));
    });

    Case("负例：矩阵死条目 → 必红", () =>
    {
        using var fixture = Fixture.Create(includeKafkaReference: false, includeGhostPackage: true);
        var (errors, _) = Evaluate(fixture.Root);
        return errors.Any(e => e.Contains("死条目", StringComparison.Ordinal) && e.Contains("PalDDD.Ghost", StringComparison.Ordinal));
    });

    Case("负例：declaration 与 csproj 实际值不一致 → 必红", () =>
    {
        using var fixture = Fixture.Create(includeKafkaReference: false, includeGhostPackage: false);
        fixture.WriteCsproj("PalDDD.Core", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><IsAotCompatible>false</IsAotCompatible></PropertyGroup></Project>");
        var (errors, _) = Evaluate(fixture.Root);
        return errors.Any(e => e.Contains("PalDDD.Core", StringComparison.Ordinal) && e.Contains("declaration", StringComparison.Ordinal));
    });

    Case("负例：矩阵标 aggregate 但元包未引用 → 必红", () =>
    {
        using var fixture = Fixture.Create(includeKafkaReference: false, includeGhostPackage: false);
        fixture.WriteMetapackage(includeCore: false, includeKafka: false);
        var (errors, _) = Evaluate(fixture.Root);
        return errors.Any(e => e.Contains("aggregate=true 但元包未引用", StringComparison.Ordinal) && e.Contains("PalDDD.Core", StringComparison.Ordinal));
    });

    Console.WriteLine(failures == 0
        ? "✅ aot-matrix --selftest：6/6 通过"
        : $"❌ aot-matrix --selftest：{failures} 项失败");
    return failures == 0 ? 0 : 2;
}

internal sealed record Entry(string Project, string Status, string Declaration, bool RouteA, bool Aggregate);

internal sealed class Fixture : IDisposable
{
    private Fixture(string root) => Root = root;

    public string Root { get; }

    public static Fixture Create(bool includeKafkaReference, bool includeGhostPackage)
    {
        var root = Path.Combine(Path.GetTempPath(), "aot-matrix-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        var fixture = new Fixture(root);
        fixture.Write("PalDDD.slnx", "");
        fixture.WriteCsproj("PalDDD.Core", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        fixture.WriteCsproj("PalDDD.Messaging.Kafka",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><IsAotCompatible>false</IsAotCompatible></PropertyGroup></Project>");
        fixture.WriteMetapackage(includeCore: true, includeKafka: includeKafkaReference);

        var ghostPackage = includeGhostPackage
            ? """
              ,
              {
                "project": "PalDDD.Ghost",
                "status": "supported",
                "declaration": "inherit",
                "routeA": true,
                "aggregate": false,
                "reason": "selftest"
              }
              """
            : string.Empty;

        fixture.Write("docs/aot-matrix.json", $$"""
            {
              "schemaVersion": 1,
              "metapackage": "src/PalDDD.Aot/PalDDD.Aot.csproj",
              "packages": [
                {
                  "project": "PalDDD.Aot",
                  "status": "metapackage",
                  "declaration": "inherit",
                  "routeA": true,
                  "aggregate": false,
                  "reason": "selftest"
                },
                {
                  "project": "PalDDD.Core",
                  "status": "supported",
                  "declaration": "inherit",
                  "routeA": true,
                  "aggregate": true,
                  "reason": "selftest"
                },
                {
                  "project": "PalDDD.Messaging.Kafka",
                  "status": "unsupported",
                  "declaration": "false",
                  "routeA": false,
                  "aggregate": false,
                  "reason": "selftest"
                }{{ghostPackage}}
              ]
            }
            """);
        return fixture;
    }

    public void WriteCsproj(string project, string content) =>
        Write($"src/{project}/{project}.csproj", content);

    public void WriteMetapackage(bool includeCore, bool includeKafka)
    {
        var references = new StringBuilder();
        if (includeCore)
            references.AppendLine("    <ProjectReference Include=\"..\\PalDDD.Core\\PalDDD.Core.csproj\" />");
        if (includeKafka)
            references.AppendLine("    <ProjectReference Include=\"..\\PalDDD.Messaging.Kafka\\PalDDD.Messaging.Kafka.csproj\" />");

        Write("src/PalDDD.Aot/PalDDD.Aot.csproj",
            $"<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n{references}  </ItemGroup>\n</Project>\n");
    }

    public void Write(string relativePath, string content)
    {
        var fullPath = Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content, new UTF8Encoding(false));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // 自测临时目录清理失败不得翻转结论。
        }
    }
}
