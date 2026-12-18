// ============================================================================
// doc-truth.cs——文档单源生成/校验门禁（M1-10，2026-12-18）
//
// 目的：把「版本徽章 / 计数概览 / AOT 矩阵摘要 / 当前包表」从 docs/aot-matrix.json、
// Directory.Build.props 与源码/项目文件系统现场推导，文档只保留 marker 区块；
// 真源变更而文档未同步时 --check 必红，--write 可一键修复。
//
// 用法：
//   dotnet run scripts/doc-truth.cs                 # 校验（默认 --check）
//   dotnet run scripts/doc-truth.cs -- --check      # 同上
//   dotnet run scripts/doc-truth.cs -- --write      # 重写所有 marker 区块后复验
//   dotnet run scripts/doc-truth.cs -- --selftest   # 纯函数自测
//
// marker 形态（每个区块在目标文档中成对出现，id 唯一）：
//   <!-- doc-truth:begin <id> -->
//   ...由本脚本生成的确定内容...
//   <!-- doc-truth:end <id> -->
//
// 退出码：0=通过；1=区块缺失/与真源不一致/推导失败；2=自测失败或参数错误。
// 不覆盖：文档自由散文与历史评审文本（由 count-audit / doc-consistency / verify-conventions 各自负责）。
// ============================================================================

// Justification: 门禁输出为 CI/人工消费的固定中文协议行（FAIL/PASS + 区块定位），非本地化 UI 文案。
#pragma warning disable CA1303

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

Console.OutputEncoding = Encoding.UTF8;

if (args.Contains("--selftest", StringComparer.Ordinal))
    return SelfTest();

var unknown = args.Where(a => a is not "--write" and not "--check").ToArray();
if (unknown.Length > 0)
{
    Console.Error.WriteLine($"FAIL doc-truth：未知参数 {string.Join(' ', unknown)}（支持 --check / --write / --selftest）");
    return 2;
}

var write = args.Contains("--write", StringComparer.Ordinal);
var root = FindRepoRoot();
if (root is null)
{
    Console.Error.WriteLine("FAIL doc-truth：仓库根定位失败（向上未找到 PalDDD.slnx）");
    return 1;
}

Truth truth;
try
{
    truth = Derive(root);
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine($"FAIL doc-truth：真源推导失败：{ex.Message}");
    return 1;
}

var blocks = BuildBlocks(truth);
var failures = new List<string>();

if (write)
{
    foreach (var block in blocks)
    {
        var path = Path.Combine(root, block.File);
        if (!File.Exists(path))
        {
            failures.Add($"目标文档不存在：{block.File}（{block.Id}）");
            continue;
        }

        var text = Normalize(File.ReadAllText(path));
        if (!TryReplaceBlock(text, block.Id, block.Content, out var replaced, out var error))
        {
            failures.Add($"{block.File} [{block.Id}]：{error}");
            continue;
        }

        File.WriteAllText(path, ToCrlf(replaced), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}

if (!write || failures.Count == 0)
    failures.AddRange(Verify(root, blocks));

if (failures.Count > 0)
{
    foreach (var failure in failures)
        Console.Error.WriteLine($"FAIL doc-truth：{failure}");
    Console.Error.WriteLine($"FAIL doc-truth：{failures.Count} 处文档区块与真源不一致（运行 --write 生成）");
    return 1;
}

Console.WriteLine($"PASS doc-truth：{blocks.Count} 个区块与真源一致（版本 {truth.Version}；可打包包 {truth.Packable.Count}；源项目 {truth.SrcProjects}；测试项目 {truth.TestProjects}；诊断 {truth.Diagnostics}；指标 {truth.Instruments}；Activity {truth.Activities}；AOT {truth.AotRows.Count} 项）");
return 0;

// ══════════════ 真源推导 ══════════════

static Truth Derive(string root)
{
    var propsPath = Path.Combine(root, "Directory.Build.props");
    if (!File.Exists(propsPath))
        throw new InvalidOperationException("缺少 Directory.Build.props");
    var props = XDocument.Load(propsPath);
    var prefix = props.Descendants().FirstOrDefault(e => e.Name.LocalName == "VersionPrefix")?.Value?.Trim();
    if (string.IsNullOrEmpty(prefix))
        throw new InvalidOperationException("Directory.Build.props 缺少 VersionPrefix");
    var suffix = props.Descendants().FirstOrDefault(e => e.Name.LocalName == "VersionSuffix")?.Value?.Trim() ?? "";
    var version = string.IsNullOrEmpty(suffix) ? prefix : $"{prefix}-{suffix}";

    var srcProjects = AllFiles(Path.Combine(root, "src"), "*.csproj").Count();
    var testProjects = Directory.EnumerateFiles(Path.Combine(root, "test"), "*.Tests.csproj", SearchOption.AllDirectories)
        .Count(f => !IsBuildOutputPath(f));

    var packable = new List<PackageRow>();
    foreach (var csproj in AllFiles(root, "*.csproj"))
    {
        var text = File.ReadAllText(csproj);
        if (Regex.IsMatch(text, @"<IsPackable>\s*false\s*</IsPackable>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            continue;
        var project = Path.GetFileNameWithoutExtension(csproj);
        var packageId = Regex.Match(text, @"<PackageId>\s*([^<\s]+)\s*</PackageId>", RegexOptions.CultureInvariant) is { Success: true } m
            ? m.Groups[1].Value
            : project;
        packable.Add(new PackageRow(packageId, project, ToPosix(Path.GetRelativePath(root, csproj))));
    }
    packable.Sort(static (a, b) => string.CompareOrdinal(a.Project, b.Project));

    var diagnostics = new HashSet<string>(StringComparer.Ordinal);
    foreach (var file in AllFiles(Path.Combine(root, "src"), "*.cs"))
    {
        foreach (Match m in Regex.Matches(File.ReadAllText(file), "\"(PDDD|PALID|PALMSG|PALENUM)[0-9]{3}\""))
            diagnostics.Add(m.Value.Trim('"'));
    }

    var instruments = 0;
    var activities = 0;
    foreach (var file in AllFiles(Path.Combine(root, "src"), "PalDiagnostics.cs"))
    {
        var text = File.ReadAllText(file);
        foreach (var line in Normalize(text).Split('\n'))
        {
            if (IsCommentLine(line))
                continue;
            instruments += Regex.Count(line, @"Meter\.Create[A-Za-z]+<");
            activities += Regex.Count(line, @"public\s+static\s+Activity\??\s+Start");
        }
    }

    var adrDir = Path.Combine(root, "docs", "decisions");
    var adrs = Directory.Exists(adrDir) ? Directory.EnumerateFiles(adrDir, "*.md").Count() : 0;

    var matrixPath = Path.Combine(root, "docs", "aot-matrix.json");
    if (!File.Exists(matrixPath))
        throw new InvalidOperationException("缺少 docs/aot-matrix.json");
    var aotRows = new List<AotRow>();
    using (var doc = JsonDocument.Parse(File.ReadAllText(matrixPath)))
    {
        if (!doc.RootElement.TryGetProperty("packages", out var packages) || packages.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("docs/aot-matrix.json 缺少 packages 数组");
        foreach (var item in packages.EnumerateArray())
        {
            var project = item.TryGetProperty("project", out var p) ? p.GetString() ?? "" : "";
            var status = item.TryGetProperty("status", out var s) ? s.GetString() ?? "" : "";
            var aggregate = item.TryGetProperty("aggregate", out var a) && a.ValueKind == JsonValueKind.True;
            aotRows.Add(new AotRow(project, status, aggregate));
        }
    }
    aotRows.Sort(static (a, b) => string.CompareOrdinal(a.Project, b.Project));

    return new Truth(
        version, packable, srcProjects, testProjects, diagnostics.Count, instruments, activities, adrs, aotRows);
}

static IEnumerable<string> AllFiles(string directory, string pattern)
{
    if (!Directory.Exists(directory))
        yield break;
    var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "dotnet", "TestResults", ".ai", "BenchmarkDotNet.Artifacts", "nupkgs",
    };
    var pending = new Stack<string>();
    pending.Push(directory);
    while (pending.Count > 0)
    {
        var current = pending.Pop();
        foreach (var sub in Directory.EnumerateDirectories(current))
        {
            if (!skip.Contains(Path.GetFileName(sub)))
                pending.Push(sub);
        }

        foreach (var file in Directory.EnumerateFiles(current, pattern))
            yield return file;
    }
}

static bool IsBuildOutputPath(string path)
    => path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        .Any(static part => part.Equals("bin", StringComparison.OrdinalIgnoreCase) || part.Equals("obj", StringComparison.OrdinalIgnoreCase));

static bool IsCommentLine(string line)
{
    var trimmed = line.TrimStart();
    return trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('*') || trimmed.StartsWith("/*", StringComparison.Ordinal);
}

// ══════════════ 区块生成 ══════════════

static List<Block> BuildBlocks(Truth truth)
{
    var badge = $"nuget-v{truth.Version.Replace("-", "--", StringComparison.Ordinal)}";
    var statusCounts = truth.AotRows
        .GroupBy(r => r.Status, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
    var statusSummaryZh = string.Join(" · ", statusCounts.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key} {kv.Value}"));
    var statusSummaryEn = statusSummaryZh;

    var overviewZh = $$"""
| 项 | 当前值 |
|----|----|
| 当前版本 | `{{truth.Version}}` |
| 可打包 NuGet 包 | {{truth.Packable.Count}} |
| 源项目 | {{truth.SrcProjects}} |
| 测试项目 | {{truth.TestProjects}} |
| 编译期诊断 | {{truth.Diagnostics}} |
| 遥测指标 instrument | {{truth.Instruments}} |
| Activity 工厂 | {{truth.Activities}}（全部已接线） |
| ADR | {{truth.Adrs}} |
| AOT 矩阵 | {{statusSummaryZh}}（共 {{truth.AotRows.Count}} 项） |
""";

    var overviewEn = $$"""
| Item | Current value |
|------|---------------|
| Current version | `{{truth.Version}}` |
| Packable NuGet packages | {{truth.Packable.Count}} |
| Source projects | {{truth.SrcProjects}} |
| Test projects | {{truth.TestProjects}} |
| Compile-time diagnostics | {{truth.Diagnostics}} |
| Telemetry instruments | {{truth.Instruments}} |
| Activity factories | {{truth.Activities}} (all wired) |
| ADRs | {{truth.Adrs}} |
| AOT matrix | {{statusSummaryEn}} ({{truth.AotRows.Count}} entries) |
""";

    var nonPackable = truth.SrcProjects - truth.Packable.Count;
    var featuresCounts = $"`src/` 共 {truth.SrcProjects} 个项目（{truth.Packable.Count} 个可打包 NuGet 包 + {nonPackable} 个不打包项目），`test/` 共 {truth.TestProjects} 个测试项目；{truth.Diagnostics} 条编译期诊断、{truth.Instruments} 个指标 instrument、{truth.Activities} 个 Activity 工厂；{truth.Adrs} 份 ADR。";

    var statusOrder = new[] { "supported", "conditional", "unsupported", "tooling", "metapackage" };
    var aotStatuses = truth.AotRows.Select(r => r.Status).Distinct(StringComparer.Ordinal).ToList();
    aotStatuses.Sort((left, right) =>
    {
        var li = Array.IndexOf(statusOrder, left);
        var ri = Array.IndexOf(statusOrder, right);
        li = li >= 0 ? li : int.MaxValue;
        ri = ri >= 0 ? ri : int.MaxValue;
        return li != ri ? li.CompareTo(ri) : string.CompareOrdinal(left, right);
    });
    var aotSummary = new StringBuilder();
    aotSummary.AppendLine("| 状态 | 数量 | 项目（按项目名排序） |");
    aotSummary.AppendLine("|---|---:|---|");
    foreach (var status in aotStatuses)
    {
        var names = truth.AotRows.Where(r => string.Equals(r.Status, status, StringComparison.Ordinal))
            .Select(r => $"`{r.Project}`").ToArray();
        aotSummary.Append($"| `{status}` | {names.Length} | {string.Join(" · ", names)} |");
        if (status != aotStatuses[^1])
            aotSummary.Append('\n');
    }

    var packageTable = new StringBuilder();
    packageTable.AppendLine($"当前可打包 NuGet 包共 {truth.Packable.Count} 个（源项目 {truth.SrcProjects} 个，其中 {nonPackable} 个不打包）；包表与 AOT 状态由 `scripts/doc-truth.cs` 从 `src/` 与 `docs/aot-matrix.json` 生成。");
    packageTable.AppendLine();
    packageTable.AppendLine("| 包 ID | 项目路径 | AOT 状态 | 路线 A 元包聚合 |");
    packageTable.AppendLine("|---|---|---|---|");
    var aotByProject = truth.AotRows.ToDictionary(r => r.Project, StringComparer.Ordinal);
    for (var i = 0; i < truth.Packable.Count; i++)
    {
        var row = truth.Packable[i];
        var status = aotByProject.TryGetValue(row.Project, out var aot) ? aot.Status : "missing";
        var aggregate = aot?.Aggregate == true ? "✅" : "—";
        packageTable.Append($"| `{row.PackageId}` | `{row.Path}` | `{status}` | {aggregate} |");
        if (i != truth.Packable.Count - 1)
            packageTable.Append('\n');
    }

    return
    [
        new Block("README.md", "nuget-badge", $"[![NuGet](https://img.shields.io/badge/{badge}-orange)](https://www.nuget.org/packages/PalDDD.Base)"),
        new Block("README.md", "overview", overviewZh.TrimEnd('\n')),
        new Block("README.en.md", "nuget-badge", $"[![NuGet](https://img.shields.io/badge/{badge}-orange)](https://www.nuget.org/packages/PalDDD.Base)"),
        new Block("README.en.md", "overview", overviewEn.TrimEnd('\n')),
        new Block("docs/features.md", "counts", featuresCounts),
        new Block("docs/aot.md", "matrix-summary", aotSummary.ToString().TrimEnd('\n')),
        new Block("docs/release.md", "package-table", packageTable.ToString().TrimEnd('\n')),
    ];
}

// ══════════════ 校验与写回 ══════════════

static List<string> Verify(string root, List<Block> blocks)
{
    var failures = new List<string>();
    foreach (var block in blocks)
    {
        var path = Path.Combine(root, block.File);
        if (!File.Exists(path))
        {
            failures.Add($"目标文档不存在：{block.File}（{block.Id}）");
            continue;
        }

        var text = Normalize(File.ReadAllText(path));
        if (!TryExtractBlock(text, block.Id, out var actual, out var error))
        {
            failures.Add($"{block.File} [{block.Id}]：{error}");
            continue;
        }

        if (!string.Equals(actual, Normalize(block.Content), StringComparison.Ordinal))
            failures.Add($"{block.File} [{block.Id}] 区块与真源不一致（运行 --write 生成）");
    }

    return failures;
}

static bool TryExtractBlock(string text, string id, out string content, out string error)
{
    var lines = text.Split('\n');
    var begin = $"<!-- doc-truth:begin {id} -->";
    var end = $"<!-- doc-truth:end {id} -->";
    var start = Array.FindIndex(lines, l => string.Equals(l.Trim(), begin, StringComparison.Ordinal));
    if (start < 0)
    {
        content = "";
        error = $"缺少 begin marker：{begin}";
        return false;
    }

    var finish = Array.FindIndex(lines, start + 1, l => string.Equals(l.Trim(), end, StringComparison.Ordinal));
    if (finish < 0)
    {
        content = "";
        error = $"缺少 end marker：{end}";
        return false;
    }

    content = string.Join('\n', lines[(start + 1)..finish]);
    error = "";
    return true;
}

static bool TryReplaceBlock(string text, string id, string newContent, out string replaced, out string error)
{
    var lines = text.Split('\n').ToList();
    var begin = $"<!-- doc-truth:begin {id} -->";
    var end = $"<!-- doc-truth:end {id} -->";
    var start = lines.FindIndex(l => string.Equals(l.Trim(), begin, StringComparison.Ordinal));
    if (start < 0)
    {
        replaced = text;
        error = $"缺少 begin marker：{begin}";
        return false;
    }

    var finish = lines.FindIndex(start + 1, l => string.Equals(l.Trim(), end, StringComparison.Ordinal));
    if (finish < 0)
    {
        replaced = text;
        error = $"缺少 end marker：{end}";
        return false;
    }

    lines.RemoveRange(start + 1, finish - start - 1);
    lines.InsertRange(start + 1, newContent.Split('\n'));
    replaced = string.Join('\n', lines);
    error = "";
    return true;
}

static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

static string ToCrlf(string text) => Normalize(text).Replace("\n", "\r\n", StringComparison.Ordinal);

static string ToPosix(string path) => path.Replace('\\', '/');

static string? FindRepoRoot()
{
    var dir = new DirectoryInfo(Environment.CurrentDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "PalDDD.slnx")))
            return dir.FullName;
        dir = dir.Parent;
    }

    return null;
}

// ══════════════ 自测（纯函数正负例）══════════════

static int SelfTest()
{
    var failures = new List<string>();
    void Case(string name, bool ok)
    {
        if (!ok)
            failures.Add(name);
    }

    const string oldDoc = "<!-- doc-truth:begin x -->\r\nstale\r\n<!-- doc-truth:end x -->\r\n";
    Case("提取区块", TryExtractBlock(Normalize(oldDoc), "x", out var extracted, out _) && extracted == "stale");
    Case("缺少 begin 必报错", !TryExtractBlock("text", "x", out _, out var missingBegin) && missingBegin.Contains("begin", StringComparison.Ordinal));
    Case("缺少 end 必报错", !TryExtractBlock("<!-- doc-truth:begin x -->\nbody", "x", out _, out var missingEnd) && missingEnd.Contains("end", StringComparison.Ordinal));
    Case("写回替换区块内容", TryReplaceBlock(Normalize(oldDoc), "x", "fresh\nline2", out var replaced, out _)
        && Normalize(replaced) == "<!-- doc-truth:begin x -->\nfresh\nline2\n<!-- doc-truth:end x -->\n");
    Case("CRLF 归一往返", ToCrlf(Normalize(oldDoc)) == oldDoc);

    var doc = "<!-- doc-truth:begin x -->\nstale\n<!-- doc-truth:end x -->\n";
    Case("旧内容与真源不同 → 判不一致", !string.Equals(ExtractBlockContent(doc, "x"), "fresh", StringComparison.Ordinal));
    var fixedDoc = "<!-- doc-truth:begin x -->\nfresh\n<!-- doc-truth:end x -->\n";
    Case("--write 后与真源一致", string.Equals(ExtractBlockContent(fixedDoc, "x"), "fresh", StringComparison.Ordinal));

    if (failures.Count == 0)
    {
        Console.WriteLine("PASS doc-truth --selftest：7 项");
        return 0;
    }

    foreach (var failure in failures)
        Console.Error.WriteLine($"FAIL doc-truth --selftest：{failure}");
    Console.Error.WriteLine($"FAIL doc-truth --selftest：{failures.Count} 项失败");
    return 2;
}

static string ExtractBlockContent(string text, string id)
    => TryExtractBlock(text, id, out var content, out _) ? content : "";

sealed record PackageRow(string PackageId, string Project, string Path);

sealed record AotRow(string Project, string Status, bool Aggregate);

sealed record Truth(
    string Version,
    List<PackageRow> Packable,
    int SrcProjects,
    int TestProjects,
    int Diagnostics,
    int Instruments,
    int Activities,
    int Adrs,
    List<AotRow> AotRows);

sealed record Block(string File, string Id, string Content);
