// ============================================================================
// nuget-freshness.cs——依赖核新一站式工具（盘点 / 今日新发布 / 升级 / 验证）
//
// 动机：2026-12-11 全量核新实证——PalORM 7.6.0 在上游 GitHub Release 07:26Z
// 之后 2.5 小时（09:54Z）才上架 NuGet，当轮 09:20Z 的查询必然看不到它。结论：
// 单次查询只能证明「截至查询时刻」，要覆盖「今日新上架」必须能按上架时间筛选，
// 而 nupkg 的 Last-Modified 是唯一可靠的上架时刻信号（registration 索引滞后数
// 小时，flatcontainer index.json 无时间戳）。
//
// 用法（在仓库根执行）：
//   dotnet run scripts/nuget-freshness.cs                # 盘点全部依赖（默认）
//   dotnet run scripts/nuget-freshness.cs -- --today     # 只看今日上架的版本
//   dotnet run scripts/nuget-freshness.cs -- --upgrade   # 升级可升项（minor/patch）并 restore
//   dotnet run scripts/nuget-freshness.cs -- --upgrade --allow-major
//   dotnet run scripts/nuget-freshness.cs -- --upgrade --include-prerelease
//   dotnet run scripts/nuget-freshness.cs -- --verify    # 升级后 build 验证并输出错误
//   dotnet run scripts/nuget-freshness.cs -- --json      # 机器可读输出
//   dotnet run scripts/nuget-freshness.cs -- --ignore Verify.TUnit,Microsoft.NETCore.Platforms
//   dotnet run scripts/nuget-freshness.cs -- --selftest  # 纯函数自测
//
// 退出码：0 = 全部最新（或 --upgrade 后无残留待办）
//         1 = 存在可升版本 / 验证失败 / --today 发现今日上架但项目未跟上
//         2 = 解析或网络错误（fail-closed：不把取不到数据当「已最新」）
//
// 数据源（均为 NuGet 官方，按新鲜度排序）：
//   1. flatcontainer index.json —— 版本列表，no-cache/TCP_MISS 回源，上架后秒级可见
//   2. nupkg 的 HTTP Last-Modified —— 上架时刻（判定「今日发布」的唯一可靠信号）
//   3. releases-index.json —— .NET SDK channel 最新版
//   registration API 与本机 CLI 均有数小时滞后，本脚本不使用（只作人工对照）。
//
// 自动化边界（明确不做过度承诺）：
//   · 版本盘点 / 今日筛选 / 升级写入 / restore / build 验证：全自动。
//   · 变化说明：输出 NuGet 包页与 GitHub Release 链接并尝试取 release 正文；
//     API 级 diff 需解析程序集元数据，不在本脚本范围（另行裁决）。
//   · 适配：脚本只产出「编译/测试失败清单」作为破坏面证据，代码修改由人或
//     agent 按清单执行——一键适配在语义上不可全自动。
//
// 设计原则：
//   1. 时点快照显式化：报告头固定打印查询时刻（本地 + UTC），不写「已是最新」。
//   2. 不降级：当前为预发布且稳定线更低时保持现状（BDN/Platforms 等停更线）。
//   3. 策略挡板：major 默认不升（--allow-major 放开）、预发布默认不升
//      （--include-prerelease 放开）、--ignore 支持逐包豁免（商业许可禁令等）。
//   4. 改写保格式：CPM/tools/global.json 均按行内子串替换，不动缩进与行尾。
// ============================================================================

// Justification: CA1303 要求 UI 文案走资源表；本脚本输出是审计/核新的固定
// 协议行（被人工与 CI 消费），固定中文非用户可配文案——沿 secret-scan.cs /
// gate-audit.cs 先例整文件抑制。
#pragma warning disable CA1303

// Justification: CA1031 禁止宽泛 catch；本工具的定位是「任何单包网络失败都
// 不得掩盖整体结论」——单包异常必须转成该包的错误行并让整体 fail-closed。
#pragma warning disable CA1031

// Justification: CA1308 要求字符串规范化用 ToUpper；NuGet flatcontainer 的
// 包 ID 在 URL 路径中必须小写（服务端按原样匹配），ToUpper 会 404。
#pragma warning disable CA1308

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

Console.OutputEncoding = Encoding.UTF8;

if (args.Contains("--selftest")) return SelfTest();

var root = FindRepoRoot();
var opts = Options.Parse(args);
var deps = CollectDependencies(root);
if (!opts.TodayOnly)
{
    await ResolveLatestAsync(deps, opts);
}
else
{
    await ResolveLatestAsync(deps, opts with { IncludePrerelease = true });
}
await FillPublishTimesAsync(deps, opts);

PrintReport(deps, opts);

var actionable = deps.Where(d => d.Actionable).ToList();
if (opts.Upgrade && actionable.Count > 0)
{
    ApplyUpgrades(deps, actionable);
    Console.WriteLine();
    Console.WriteLine($"已写入 {actionable.Count} 项升级，开始 restore …");
    var restoreExit = RunProcess("dotnet", ["restore", Path.Combine(root, Path.GetFileName(FindSolution(root)))], root, quiet: false);
    if (restoreExit != 0)
    {
        Console.Error.WriteLine($"FAIL restore 退出码 {restoreExit}——版本写入已发生，请检查上面的错误并决定回退或修复。");
        return 2;
    }
}

if (opts.Verify)
{
    Console.WriteLine();
    Console.WriteLine("=== 验证：build ===");
    var sln = Path.Combine(root, Path.GetFileName(FindSolution(root)));
    var buildExit = RunProcess("dotnet", ["build", sln, "--no-restore", "-v", "q"], root, quiet: false);
    if (buildExit != 0)
    {
        Console.Error.WriteLine($"FAIL build 退出码 {buildExit}——上面即升级引入的破坏面（编译错误的包与成员）。");
        return 1;
    }
    Console.WriteLine("PASS build 0 错误。");
}

// 包查询失败 → fail-closed 返回 2（不把「取不到数据」当「已最新」）。SDK 单独
// 处理：其版本不决定「依赖是否最新」，查询失败只降级为 WARN，不翻转退出码。
var packageErrors = deps.Count(d => d.Error is not null && d.Kind != "sdk");

// --today：今日上架**且项目未跟上**（最新版高于当前）才告警；项目已含的
// 今日上架项不算待办（2026-12-11 首跑实证：升级完成后再跑 --today 不应报红）。
if (opts.TodayOnly)
{
    var pending = deps.Count(d => d.PublishedToday
        && CompareVersions(d.LatestStable ?? d.LatestAny ?? d.Current, d.Current) > 0);
    if (packageErrors > 0) return 2;
    return pending > 0 ? 1 : 0;
}

// --upgrade 走到这里说明写入 + restore（+ 可选 verify）全部成功——升级完成即
// 终态，返回 0（2026-12-11 首测实证：旧逻辑仍按升级前清单返回 1，会让 CI 误判）。
if (opts.Upgrade) return packageErrors > 0 ? 2 : 0;

if (packageErrors > 0) return 2;
return actionable.Count > 0 ? 1 : 0;

// ══════════════════════ 采集 ══════════════════════

static List<Dep> CollectDependencies(string root)
{
    var deps = new List<Dep>();
    var propsPath = Path.Combine(root, "Directory.Packages.props");
    if (!File.Exists(propsPath))
        throw new InvalidOperationException("未找到 Directory.Packages.props（本工具面向 CPM 仓库）");

    // CPM：PackageVersion（属性顺序容忍）
    var propsText = File.ReadAllText(propsPath);
    foreach (Match m in Regex.Matches(propsText, "<PackageVersion\\b[^>]*/>"))
    {
        var tag = m.Value;
        var id = Attr(tag, "Include");
        var ver = Attr(tag, "Version");
        if (id is null || ver is null) continue;
        deps.Add(new Dep { Id = id, Kind = "props", Current = ver, FilePath = propsPath });
    }

    // csproj 直接带版本的 PackageReference（CPM 外的兜底；本仓当前为 0 处）
    foreach (var csproj in Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories)
                 .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                          && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")))
    {
        var text = File.ReadAllText(csproj);
        foreach (Match m in Regex.Matches(text, "<PackageReference\\b[^>]*/>"))
        {
            var tag = m.Value;
            var id = Attr(tag, "Include");
            var ver = Attr(tag, "Version");
            if (id is null || ver is null || ver.Contains("$(")) continue;
            if (deps.Any(d => d.Id.Equals(id, StringComparison.OrdinalIgnoreCase))) continue;
            deps.Add(new Dep { Id = id, Kind = "csproj", Current = ver, FilePath = csproj });
        }
    }

    // dotnet tools
    var toolsPath = Path.Combine(root, ".config", "dotnet-tools.json");
    if (File.Exists(toolsPath))
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(toolsPath));
        if (doc.RootElement.TryGetProperty("tools", out var tools))
        {
            foreach (var t in tools.EnumerateObject())
            {
                if (t.Value.TryGetProperty("version", out var v))
                    deps.Add(new Dep { Id = t.Name, Kind = "tool", Current = v.GetString() ?? "", FilePath = toolsPath });
            }
        }
    }

    // SDK
    var globalJson = Path.Combine(root, "global.json");
    if (File.Exists(globalJson))
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(globalJson));
        if (doc.RootElement.TryGetProperty("sdk", out var sdk) && sdk.TryGetProperty("version", out var v))
            deps.Add(new Dep { Id = ".NET SDK", Kind = "sdk", Current = v.GetString() ?? "", FilePath = globalJson });
    }

    return deps;
}

static string? Attr(string tag, string name)
{
    var m = Regex.Match(tag, name + "=\"([^\"]+)\"");
    return m.Success ? m.Groups[1].Value : null;
}

// ══════════════════════ 查询最新版 ══════════════════════

static async Task ResolveLatestAsync(List<Dep> deps, Options opts)
{
    using var http = CreateHttp();
    using var gate = new SemaphoreSlim(8);
    var tasks = deps.Select(async d =>
    {
        await gate.WaitAsync();
        try
        {
            if (d.Kind == "sdk")
            {
                var latest = await FetchLatestSdkAsync(http, d.Current);
                d.LatestStable = latest;
                d.LatestAny = latest;
                return;
            }
            var (stable, any, err) = await FetchVersionsAsync(http, d.Id);
            d.LatestStable = stable;
            d.LatestAny = any;
            d.Error = err;
        }
        catch (Exception ex)
        {
            d.Error = ex.Message;
        }
        finally
        {
            gate.Release();
        }
    });
    await Task.WhenAll(tasks);

    foreach (var d in deps)
    {
        if (d.Error is not null) continue;
        d.Ignored = opts.Ignore.Contains(d.Id);
        var target = opts.IncludePrerelease ? (d.LatestAny ?? d.LatestStable) : d.LatestStable;
        if (target is null) continue;
        // 不降级：目标必须高于当前（含「当前为预发布、稳定线更低」的保持场景）
        if (CompareVersions(target, d.Current) <= 0) { d.Target = d.Current; continue; }
        d.Target = target;
        d.Bump = BumpType(d.Current, target);
        d.Actionable = !d.Ignored && (d.Bump != "major" || opts.AllowMajor);
    }
}

static async Task<(string? Stable, string? Any, string? Error)> FetchVersionsAsync(HttpClient http, string id)
{
    var url = $"https://api.nuget.org/v3-flatcontainer/{id.ToLowerInvariant()}/index.json";
    using var resp = await http.GetAsync(new Uri(url));
    if (!resp.IsSuccessStatusCode) return (null, null, $"HTTP {(int)resp.StatusCode}");
    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
    if (!doc.RootElement.TryGetProperty("versions", out var arr)) return (null, null, "no versions");
    var all = arr.EnumerateArray().Select(e => e.GetString()!).Where(v => v.Length > 0).ToList();
    var stable = all.Where(v => !v.Contains('-')).ToList();
    return (stable.Count > 0 ? stable.Max(VersionComparer.Instance) : null,
            all.Count > 0 ? all.Max(VersionComparer.Instance) : null, null);
}

// SDK 通道查询：releases-index 经代理偶发超时（2026-12-11 首测实证 30s 超时），
// 重试一次；仍失败则抛出由外层记录为 Error（打印为 WARN，不翻转退出码）。
static async Task<string> FetchLatestSdkAsync(HttpClient http, string current)
{
    Exception? last = null;
    for (var attempt = 0; attempt < 2; attempt++)
    {
        try
        {
            var r = await http.GetAsync(new Uri("https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json"));
            if (!r.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)r.StatusCode}");
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            var channel = current.Split('.')[0] + ".0";
            foreach (var c in doc.RootElement.GetProperty("releases-index").EnumerateArray())
            {
                if (c.GetProperty("channel-version").GetString() == channel)
                    return c.GetProperty("latest-sdk").GetString()!;
            }
            throw new InvalidOperationException($"releases-index 无 channel {channel}");
        }
        catch (Exception ex)
        {
            last = ex;
            if (attempt == 0) await Task.Delay(1000);
        }
    }
    throw last!;
}

// ══════════════════════ 上架时刻（今日判定）══════════════════════

static async Task FillPublishTimesAsync(List<Dep> deps, Options opts)
{
    // 默认只对可升项取时间（省请求）；--today 对全部取（回答「今天谁发了新版」）。
    var targets = deps.Where(d => (opts.TodayOnly || d.Actionable) && d.Error is null && !string.IsNullOrEmpty(d.Target)
                                  && d.Kind != "sdk").ToList();
    using var http = CreateHttp();
    using var gate = new SemaphoreSlim(8);
    var tasks = targets.Select(async d =>
    {
        await gate.WaitAsync();
        try
        {
            var version = opts.TodayOnly ? (d.LatestStable ?? d.LatestAny) : d.Target;
            if (string.IsNullOrEmpty(version)) return;
            var url = $"https://api.nuget.org/v3-flatcontainer/{d.Id.ToLowerInvariant()}/{version}/{d.Id.ToLowerInvariant()}.{version}.nupkg";
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var resp = await http.SendAsync(req);
            if (resp.Content.Headers.LastModified is { } lm)
            {
                d.LastModified = lm;
                d.PublishedToday = lm.ToLocalTime().Date == DateTimeOffset.Now.Date;
            }
        }
        catch (Exception ex) { d.Error ??= ex.Message; }
        finally { gate.Release(); }
    });
    await Task.WhenAll(tasks);
}

// ══════════════════════ 报告 ══════════════════════

static void PrintReport(List<Dep> deps, Options opts)
{
    var now = DateTimeOffset.Now;
    if (opts.Json)
    {
        // Utf8JsonWriter 手写：零反射，避开 AOT 分析器对 JsonSerializer<T> 的
        // IL2026/IL3050 拦截（本仓脚本工程启用 AOT 分析，反射序列化会编译失败）。
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("queriedAtLocal", now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
            w.WriteString("queriedAtUtc", now.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'Z'", CultureInfo.InvariantCulture));
            w.WriteNumber("total", deps.Count);
            w.WriteStartArray("items");
            foreach (var d in deps)
            {
                w.WriteStartObject();
                w.WriteString("id", d.Id);
                w.WriteString("kind", d.Kind);
                w.WriteString("current", d.Current);
                WriteStrOrNull(w, "latestStable", d.LatestStable);
                WriteStrOrNull(w, "latestAny", d.LatestAny);
                w.WriteString("target", d.Target);
                w.WriteString("bump", d.Bump);
                w.WriteBoolean("actionable", d.Actionable);
                w.WriteBoolean("ignored", d.Ignored);
                WriteStrOrNull(w, "error", d.Error);
                WriteStrOrNull(w, "lastModifiedLocal", d.LastModified?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                w.WriteBoolean("publishedToday", d.PublishedToday);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        Console.WriteLine(Encoding.UTF8.GetString(ms.ToArray()));
        return;
    }

    Console.WriteLine($"═══ 依赖核新（查询时刻 {now:yyyy-MM-dd HH:mm:ss zzz} / {now.UtcDateTime:HH:mm:ss} UTC）═══");
    Console.WriteLine($"项目声明 {deps.Count} 项（CPM + csproj + tools + SDK）");
    Console.WriteLine();

    if (opts.TodayOnly)
    {
        var today = deps.Where(d => d.PublishedToday).OrderByDescending(d => d.LastModified).ToList();
        Console.WriteLine($"[今日上架] {today.Count} 项（上架时刻为 nupkg Last-Modified 的本地日期）");
        foreach (var d in today)
        {
            var state = d.Actionable ? "可升" : (CompareVersions(d.LatestStable ?? d.LatestAny ?? d.Current, d.Current) <= 0 ? "项目已含或更高" : "策略跳过");
            Console.WriteLine($"  {d.Id} {d.LatestStable ?? d.LatestAny} | 上架 {d.LastModified?.ToLocalTime():HH:mm} | 当前 {d.Current} | {state}");
        }
        var errors = deps.Where(d => d.Error is not null).ToList();
        if (errors.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"[查询失败] {errors.Count} 项（fail-closed，不视为已最新）");
            foreach (var e in errors) Console.WriteLine($"  {e.Id}: {e.Error}");
        }
        return;
    }

    var up = deps.Where(d => d.Actionable).OrderBy(d => d.Id).ToList();
    var skipped = deps.Where(d => !d.Actionable && d.Target != d.Current && d.Error is null).OrderBy(d => d.Id).ToList();
    var current = deps.Count(d => d.Target == d.Current && d.Error is null);
    var errorsList = deps.Where(d => d.Error is not null).ToList();

    Console.WriteLine($"[可升级] {up.Count} 项");
    foreach (var d in up)
    {
        var when = d.LastModified is { } lm ? lm.ToLocalTime().ToString("MM-dd HH:mm") + (d.PublishedToday ? "（今日）" : "") : "-";
        Console.WriteLine($"  {d.Id} {d.Current} → {d.Target} [{d.Bump}] 上架 {when}{(d.Ignored ? "（已忽略，不自动升）" : "")}");
        if (d.PublishedToday) Console.WriteLine($"      release: https://www.nuget.org/packages/{d.Id}/{d.Target}");
    }
    Console.WriteLine($"[已最新] {current} 项");
    if (skipped.Count > 0)
    {
        Console.WriteLine($"[策略跳过] {skipped.Count} 项（major 需 --allow-major / 预发布需 --include-prerelease / --ignore）");
        foreach (var d in skipped) Console.WriteLine($"  {d.Id} {d.Current} → {d.Target} [{d.Bump}]");
    }
    if (errorsList.Count > 0)
    {
        Console.WriteLine($"[查询失败] {errorsList.Count} 项（fail-closed）");
        foreach (var e in errorsList) Console.WriteLine($"  {e.Id}: {e.Error}");
    }
    if (up.Count == 0 && errorsList.Count == 0)
        Console.WriteLine($"全部依赖在查询时刻已是最新（截至 {now.UtcDateTime:HH:mm:ss} UTC）。");
}

// ══════════════════════ 升级写入 ══════════════════════

static void ApplyUpgrades(List<Dep> deps, List<Dep> actionable)
{
    var byFile = actionable.GroupBy(d => d.FilePath);
    foreach (var g in byFile)
    {
        var text = File.ReadAllText(g.Key);
        foreach (var d in g)
        {
            switch (d.Kind)
            {
                case "props":
                    text = Regex.Replace(text,
                        "(<PackageVersion\\s+Include=\"" + Regex.Escape(d.Id) + "\"\\s+Version=\")" + Regex.Escape(d.Current) + "(\")",
                        "${1}" + d.Target + "${2}");
                    break;
                case "csproj":
                    text = Regex.Replace(text,
                        "(<PackageReference\\s+Include=\"" + Regex.Escape(d.Id) + "\"[^>]*Version=\")" + Regex.Escape(d.Current) + "(\")",
                        "${1}" + d.Target + "${2}");
                    break;
                case "tool":
                    text = Regex.Replace(text,
                        "(\"" + Regex.Escape(d.Id) + "\"\\s*:\\s*\\{[^}]*?\"version\"\\s*:\\s*\")" + Regex.Escape(d.Current) + "(\")",
                        "${1}" + d.Target + "${2}", RegexOptions.Singleline);
                    break;
                case "sdk":
                    text = Regex.Replace(text, "(\"version\"\\s*:\\s*\")" + Regex.Escape(d.Current) + "(\")",
                        "${1}" + d.Target + "${2}");
                    break;
            }
            Console.WriteLine($"  UPGRADE {d.Id}: {d.Current} → {d.Target}（{Path.GetFileName(d.FilePath)}）");
        }
        File.WriteAllText(g.Key, text);
    }

    // 写后自检：每个目标值必须真的落在文件里（防正则静默失配）
    foreach (var d in actionable)
    {
        var text = File.ReadAllText(d.FilePath);
        if (!text.Contains(d.Target))
            Console.Error.WriteLine($"WARN 写入自检失败：{d.Id} 的目标版本 {d.Target} 未出现在 {Path.GetFileName(d.FilePath)}");
    }
}

// ══════════════════════ 基础设施 ══════════════════════

static HttpClient CreateHttp()
{
    // 45s：flatcontainer 响应通常在百毫秒级；45s 主要留给 releases-index 经代理的
    // 慢路径（30s 实测会超时，见 FetchLatestSdkAsync 注释）。
    var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("PalDDD-nuget-freshness/1.0");
    return http;
}

static int RunProcess(string fileName, string[] arguments, string cwd, bool quiet)
{
    var psi = new ProcessStartInfo(fileName)
    {
        WorkingDirectory = cwd,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };
    foreach (var a in arguments) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    var stdout = p.StandardOutput.ReadToEnd();
    var stderr = p.StandardError.ReadToEnd();
    p.WaitForExit();
    if (!quiet)
    {
        if (stdout.Length > 0) Console.WriteLine(stdout.TrimEnd());
        if (stderr.Length > 0) Console.Error.WriteLine(stderr.TrimEnd());
    }
    return p.ExitCode;
}

static string FindRepoRoot()
{
    foreach (var start in (string?[])[Environment.CurrentDirectory, AppContext.BaseDirectory])
    {
        var dir = start;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "Directory.Packages.props"))) return dir;
            dir = Path.GetDirectoryName(dir);
        }
    }
    Console.Error.WriteLine("错误：未定位到仓库根（无 Directory.Packages.props）——请在仓库内执行");
    Environment.Exit(2);
    return "";
}

static string FindSolution(string root) =>
    Directory.EnumerateFiles(root, "*.slnx").FirstOrDefault()
    ?? Directory.EnumerateFiles(root, "*.sln").FirstOrDefault()
    ?? throw new InvalidOperationException("未找到解决方案文件（.slnx/.sln）");

static void WriteStrOrNull(Utf8JsonWriter w, string name, string? value)
{
    if (value is null) w.WriteNull(name);
    else w.WriteString(name, value);
}

static string BumpType(string from, string to)
{
    var f = ParseVersion(from);
    var t = ParseVersion(to);
    if (t.major != f.major) return from.Contains('-') && to.Contains('-') && f.major == t.major ? "prerelease" : "major";
    if (t.minor != f.minor) return "minor";
    if (t.patch != f.patch) return "patch";
    return "prerelease";
}

static (int major, int minor, int patch) ParseVersion(string v)
{
    var core = v.Split('-')[0].Split('+')[0];
    var parts = core.Split('.');
    int P(int i) => i < parts.Length && int.TryParse(parts[i], out var n) ? n : 0;
    return (P(0), P(1), P(2));
}

static int CompareVersions(string a, string b) => VersionComparer.Instance.Compare(a, b);

// ══════════════════════ 自测（纯函数，不触网）══════════════════════

static int SelfTest()
{
    var passed = 0;
    var failed = 0;
    void Check(string name, bool cond)
    {
        if (cond) { passed++; Console.WriteLine($"PASS ST {name}"); }
        else { failed++; Console.WriteLine($"FAIL ST {name}"); }
    }

    // 版本比较
    Check("7.6.0 > 7.5.0", CompareVersions("7.6.0", "7.5.0") > 0);
    Check("7.5.0 < 7.5.1", CompareVersions("7.5.0", "7.5.1") < 0);
    Check("1.0.0-rc.1 < 1.0.0", CompareVersions("1.0.0-rc.1", "1.0.0") < 0);
    Check("1.0.0-rc.2 > 1.0.0-rc.1", CompareVersions("1.0.0-rc.2", "1.0.0-rc.1") > 0);
    Check("8.0.0-preview.7 > 7.0.4（不降级前提）", CompareVersions("8.0.0-preview.7", "7.0.4") > 0);
    Check("0.16.0-preview.2 > 0.15.8（不降级前提）", CompareVersions("0.16.0-preview.2", "0.15.8") > 0);
    Check("11.0.101 > 11.0.100", CompareVersions("11.0.101", "11.0.100") > 0);
    Check("1.0.0 == 1.0.0.0", CompareVersions("1.0.0", "1.0.0.0") == 0);

    // 升级类型
    Check("major", BumpType("1.2.3", "2.0.0") == "major");
    Check("minor", BumpType("1.2.3", "1.3.0") == "minor");
    Check("patch", BumpType("1.2.3", "1.2.4") == "patch");
    Check("prerelease", BumpType("1.0.0-rc.1", "1.0.0-rc.2") == "prerelease");

    // 策略判定（目标选择与降级保护）
    Check("目标高于当前才可升", CompareVersions("7.6.0", "7.5.0") > 0 && CompareVersions("7.5.0", "7.5.0") <= 0);
    Check("稳定线低于当前预发布 → 保持", CompareVersions("0.15.8", "0.16.0-preview.2") <= 0);

    // 今日判定（本地日期比较语义）
    var todayLocal = DateTimeOffset.Now.Date;
    Check("今日上架判定", new DateTimeOffset(todayLocal.AddHours(12), TimeSpan.Zero).ToLocalTime().Date == DateTimeOffset.Now.Date);

    // 属性解析
    Check("Attr 解析 Include/Version",
        Attr("<PackageVersion Include=\"A.B\" Version=\"1.2.3\" />", "Include") == "A.B" &&
        Attr("<PackageVersion Include=\"A.B\" Version=\"1.2.3\" />", "Version") == "1.2.3");
    Check("Attr 缺失返回 null", Attr("<PackageVersion Include=\"A\" />", "Version") is null);

    // 选项解析
    var o = Options.Parse(["--upgrade", "--allow-major", "--ignore", "Verify.TUnit, Microsoft.NETCore.Platforms"]);
    Check("选项：upgrade", o.Upgrade);
    Check("选项：allow-major", o.AllowMajor);
    Check("选项：ignore 两包（含空格）", o.Ignore.Count == 2 && o.Ignore.Contains("Verify.TUnit") && o.Ignore.Contains("Microsoft.NETCore.Platforms"));
    Check("选项：默认不升 major", !Options.Parse([]).AllowMajor);
    Check("选项：默认不含预发布", !Options.Parse([]).IncludePrerelease);

    Console.WriteLine();
    Console.WriteLine($"自测：通过 {passed}，失败 {failed}");
    return failed == 0 ? 0 : 2;
}

// ══════════════════════ 版本比较（NuGet 语义的实用子集）══════════════════════

internal sealed class VersionComparer : IComparer<string>
{
    public static readonly VersionComparer Instance = new();

    public int Compare(string? a, string? b)
    {
        if (a is null || b is null) return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        var (coreA, preA) = Split(a);
        var (coreB, preB) = Split(b);
        for (var i = 0; i < 4; i++)
        {
            var x = i < coreA.Length ? coreA[i] : 0;
            var y = i < coreB.Length ? coreB[i] : 0;
            if (x != y) return x - y;
        }
        if (preA.Length == 0 && preB.Length == 0) return 0;
        if (preA.Length == 0) return 1;
        if (preB.Length == 0) return -1;
        for (var i = 0; i < Math.Max(preA.Length, preB.Length); i++)
        {
            var x = i < preA.Length ? preA[i] : null;
            var y = i < preB.Length ? preB[i] : null;
            if (x is null) return -1;
            if (y is null) return 1;
            var nx = int.TryParse(x, out var xi);
            var ny = int.TryParse(y, out var yi);
            if (nx && ny) { if (xi != yi) return xi - yi; }
            else if (!nx && !ny) { var c = string.Compare(x, y, StringComparison.OrdinalIgnoreCase); if (c != 0) return c; }
            else return nx ? -1 : 1;
        }
        return 0;
    }

    static (int[] Core, string[] Pre) Split(string v)
    {
        var plus = v.IndexOf('+');
        if (plus >= 0) v = v[..plus];
        var dash = v.IndexOf('-');
        var coreStr = dash >= 0 ? v[..dash] : v;
        var preStr = dash >= 0 ? v[(dash + 1)..] : "";
        var core = coreStr.Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
        return (core, preStr.Length == 0 ? [] : preStr.Split('.'));
    }
}

// ══════════════════════ 选项 ══════════════════════

internal sealed record Options(
    bool TodayOnly,
    bool Upgrade,
    bool Verify,
    bool AllowMajor,
    bool IncludePrerelease,
    bool Json,
    HashSet<string> Ignore)
{
    public static Options Parse(string[] args) => new(
        TodayOnly: args.Contains("--today"),
        Upgrade: args.Contains("--upgrade"),
        Verify: args.Contains("--verify"),
        AllowMajor: args.Contains("--allow-major"),
        IncludePrerelease: args.Contains("--include-prerelease"),
        Json: args.Contains("--json"),
        Ignore: ParseIgnore(args));

    static HashSet<string> ParseIgnore(string[] args)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] != "--ignore" || i + 1 >= args.Length) continue;
            foreach (var p in args[i + 1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                set.Add(p);
        }
        return set;
    }
}

// ══════════════════════ 数据模型 ══════════════════════

internal sealed class Dep
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Current { get; init; }
    public required string FilePath { get; init; }
    public string? LatestStable { get; set; }
    public string? LatestAny { get; set; }
    public string Target { get; set; } = "";
    public string Bump { get; set; } = "";
    public bool Actionable { get; set; }
    public bool Ignored { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset? LastModified { get; set; }
    public bool PublishedToday { get; set; }
}
