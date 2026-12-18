// ============================================================================
// bench-compare.cs——外来对比基准按需运行器（MediatR / DotNetCore.CAP）
//
// 背景与约束（2026-12-16 用户裁决）：性能/功能对比测试用的第三方库与当前项目
// 无关，不得以 PackageReference 形式写入仓库随源码提交；改为运行时在系统临时
// 目录生成独立项目、用 NuGet 临时拉包执行，跑完清理临时项目。
//   - 对比包版本钉扎在本脚本内：MediatR 12.5.0（13.x 起转商业许可，12.x 是最后
//     Apache-2.0 开源线）、DotNetCore.CAP ×3 10.1.0（MIT）；许可口径与
//     license-policy 的「禁商业许可」裁决一致。
//   - 仓库既有 PackageReference（BenchmarkDotNet / MySqlConnector / RabbitMQ.Client）
//     从 Directory.Packages.props 现场读取当前版本，避免与主仓依赖漂移。
//   - 对比源码作为模板内嵌在本脚本内（仓库不出现第三方 API 的工程引用）；
//     运行结果/Bdn 报告落 gitignored 的 bench/logs/compare-<timestamp>/。
//   - MediatR 对比默认运行；CAP 对比需环境变量 opt-in：
//       PALDDD_BENCH_CAP_MYSQL  = Server=...;Database=palddd_bench_cap;...
//       PALDDD_BENCH_CAP_RABBIT = host:port:user:pass
//
// 用法（在仓库根执行）：
//   dotnet run scripts/bench-compare.cs
//   dotnet run scripts/bench-compare.cs -- --strict   # MediatR 采样档 auto → strict
//   dotnet run scripts/bench-compare.cs -- --keep     # 保留临时项目目录供排查
//   dotnet run scripts/bench-compare.cs -- --selftest
//
// 退出码：0=成功；1=对比基准运行失败（子进程非零或 BDN 报告失败）；
//         2=参数/环境/生成/还原失败。
// ============================================================================

// Justification: CA1303——固定中文协议行（人读/grep 消费），沿 eps-run.cs 先例。
#pragma warning disable CA1303
// Justification: 本工具是开发者脚本，非 AOT 发布物；解析主仓 props 用 XDocument/
// JsonDocument 显式解析，无反射序列化依赖。CLR 反射分析器在此工具进程不适用。
#pragma warning disable IL2026, IL3050

using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

Console.OutputEncoding = Encoding.UTF8;

if (args.Contains("--selftest", StringComparer.OrdinalIgnoreCase))
    return SelfTest();

var keep = args.Contains("--keep", StringComparer.OrdinalIgnoreCase);
var strict = args.Contains("--strict", StringComparer.OrdinalIgnoreCase);
var unknown = args.Where(static a => a is not "--keep" and not "--strict").ToArray();
if (unknown.Length > 0)
{
    Console.Error.WriteLine($"ERROR: 未知参数 {string.Join(' ', unknown)}（支持 --strict / --keep / --selftest）");
    return 2;
}

string root;
try
{
    root = FindRepoRoot();
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine($"ERROR: {ex.Message}");
    return 2;
}

var registryPath = Path.Combine(root, "bench", "bench-registry.json");
if (!File.Exists(registryPath))
{
    Console.Error.WriteLine($"ERROR: 缺少注册表 {registryPath}");
    return 2;
}

var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
var tempDir = Path.Combine(Path.GetTempPath(), $"palddd-bench-compare-{stamp}-{Guid.NewGuid():N}");
var artifactsDir = Path.Combine(root, "bench", "logs", $"compare-{stamp}");

string csprojPath;
string programPath;
string comparisonPath;
try
{
    Directory.CreateDirectory(tempDir);
    csprojPath = Path.Combine(tempDir, "PalDDD.BenchCompare.csproj");
    programPath = Path.Combine(tempDir, "Program.cs");
    comparisonPath = Path.Combine(tempDir, "ComparisonBenchmarks.cs");
    var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    File.WriteAllText(csprojPath, BuildCsproj(root), utf8NoBom);
    File.WriteAllText(programPath, EmbeddedTemplates.ProgramTemplate, utf8NoBom);
    File.WriteAllText(comparisonPath, EmbeddedTemplates.ComparisonTemplate, utf8NoBom);
    Directory.CreateDirectory(artifactsDir);
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Xml.XmlException)
{
    Console.Error.WriteLine($"ERROR: 生成临时对比项目失败：{ex.Message}");
    return 2;
}

var env = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["PALDDD_BENCH_REPO_ROOT"] = root,
    ["PALDDD_BENCH_REGISTRY"] = registryPath,
    ["PALDDD_BENCH_ARTIFACTS"] = artifactsDir,
};

Console.WriteLine($"[bench-compare] 临时项目：{tempDir}");
Console.WriteLine("[bench-compare] 从 NuGet 还原对比依赖（MediatR 12.5.0 / DotNetCore.CAP 10.1.0 ×3；仓库零 PackageReference）...");
var restoreExit = RunProcess("dotnet", ["restore", csprojPath, "--nologo"], root, env);
if (restoreExit != 0)
{
    Console.Error.WriteLine($"[bench-compare] NuGet 还原失败（退出码 {restoreExit}）；临时项目保留：{tempDir}");
    return 2;
}

if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PALDDD_BENCH_CAP_MYSQL"))
    || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PALDDD_BENCH_CAP_RABBIT")))
{
    Console.WriteLine("[bench-compare] CAP 对比未启用（未设置 PALDDD_BENCH_CAP_MYSQL / PALDDD_BENCH_CAP_RABBIT）");
}

var runArgs = new List<string> { "run", "--project", csprojPath, "-c", "Release", "--no-restore", "--" };
if (strict) runArgs.Add("--strict");
var runExit = RunProcess("dotnet", runArgs, root, env);

Console.WriteLine($"[bench-compare] 对比结果产物：{artifactsDir}");
if (runExit == 0 && !keep)
{
    TryDelete(tempDir);
}
else
{
    Console.WriteLine($"[bench-compare] 临时项目保留：{tempDir}（--keep 或运行失败）");
}
return runExit == 0 ? 0 : 1;

// ══════════════════════════ 项目生成 ══════════════════════════

static string BuildCsproj(string repoRoot)
{
    var bdn = RequiredRepoVersion(repoRoot, "BenchmarkDotNet");
    var mysql = RequiredRepoVersion(repoRoot, "MySqlConnector");
    var rabbit = RequiredRepoVersion(repoRoot, "RabbitMQ.Client");
    var projects = new[] { "PalDDD.Core", "PalDDD.CQRS", "PalDDD.Serialization", "PalDDD.Transactions", "PalDDD.PalORM.MySql" };

    var sb = new StringBuilder();
    sb.AppendLine("<Project Sdk=\"Microsoft.NET.Sdk\">");
    sb.AppendLine("  <PropertyGroup>");
    sb.AppendLine("    <OutputType>Exe</OutputType>");
    sb.AppendLine("    <TargetFramework>net11.0</TargetFramework>");
    sb.AppendLine("    <Nullable>enable</Nullable>");
    sb.AppendLine("    <ImplicitUsings>enable</ImplicitUsings>");
    sb.AppendLine("    <LangVersion>latest</LangVersion>");
    sb.AppendLine("    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>");
    sb.AppendLine("    <IsAotCompatible>false</IsAotCompatible>");
    sb.AppendLine("    <IsTrimmable>false</IsTrimmable>");
    sb.AppendLine("    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>");
    sb.AppendLine("    <JsonSerializerIsReflectionEnabledByDefault>true</JsonSerializerIsReflectionEnabledByDefault>");
    sb.AppendLine("  </PropertyGroup>");
    sb.AppendLine("  <ItemGroup>");
    foreach (var project in projects)
    {
        var path = SecurityElement.Escape(Path.Combine(repoRoot, "src", project, project + ".csproj"));
        sb.AppendLine($"    <ProjectReference Include=\"{path}\" />");
    }
    sb.AppendLine("  </ItemGroup>");
    sb.AppendLine("  <ItemGroup>");
    sb.AppendLine($"    <FrameworkReference Include=\"Microsoft.AspNetCore.App\" />");
    sb.AppendLine($"    <PackageReference Include=\"BenchmarkDotNet\" Version=\"{SecurityElement.Escape(bdn)}\" />");
    sb.AppendLine($"    <PackageReference Include=\"MySqlConnector\" Version=\"{SecurityElement.Escape(mysql)}\" />");
    sb.AppendLine($"    <PackageReference Include=\"RabbitMQ.Client\" Version=\"{SecurityElement.Escape(rabbit)}\" />");
    sb.AppendLine($"    <PackageReference Include=\"MediatR\" Version=\"{EmbeddedTemplates.MediatRVersion}\" />");
    sb.AppendLine($"    <PackageReference Include=\"DotNetCore.CAP\" Version=\"{EmbeddedTemplates.CapVersion}\" />");
    sb.AppendLine($"    <PackageReference Include=\"DotNetCore.CAP.RabbitMQ\" Version=\"{EmbeddedTemplates.CapVersion}\" />");
    sb.AppendLine($"    <PackageReference Include=\"DotNetCore.CAP.MySql\" Version=\"{EmbeddedTemplates.CapVersion}\" />");
    sb.AppendLine("  </ItemGroup>");
    sb.AppendLine("</Project>");
    return sb.ToString();
}

static string RequiredRepoVersion(string repoRoot, string packageId)
{
    var props = XDocument.Load(Path.Combine(repoRoot, "Directory.Packages.props"));
    var node = props.Descendants().FirstOrDefault(e =>
        e.Name.LocalName == "PackageVersion"
        && string.Equals(e.Attribute("Include")?.Value, packageId, StringComparison.OrdinalIgnoreCase));
    var version = node?.Attribute("Version")?.Value;
    if (string.IsNullOrWhiteSpace(version))
        throw new InvalidOperationException($"Directory.Packages.props 缺少 {packageId} 的 PackageVersion");
    return version;
}

// ══════════════════════════ 运行 ══════════════════════════

static int RunProcess(string fileName, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string> environment)
{
    var psi = new ProcessStartInfo
    {
        FileName = fileName,
        WorkingDirectory = workingDirectory,
        UseShellExecute = false,
    };
    foreach (var arg in arguments) psi.ArgumentList.Add(arg);
    foreach (var kv in environment) psi.Environment[kv.Key] = kv.Value;
    using var process = Process.Start(psi)
        ?? throw new InvalidOperationException($"无法启动进程 {fileName}");
    process.WaitForExit();
    return process.ExitCode;
}

static void TryDelete(string dir)
{
#pragma warning disable CA1031 // Justification: 临时目录清理失败不应改写对比基准结论；失败时保留目录并告知路径。
    try { Directory.Delete(dir, recursive: true); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Console.WriteLine($"[bench-compare] 临时目录清理失败（{ex.GetType().Name}），保留：{dir}");
    }
#pragma warning restore CA1031
}

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "PalDDD.slnx"))) return dir.FullName;
        dir = dir.Parent;
    }
    throw new InvalidOperationException("未找到 PalDDD.slnx——请在仓库根或子目录运行");
}

// ══════════════════════════ 自测 ══════════════════════════

static int SelfTest()
{
    var failures = new List<string>();
    var passed = 0;
    void Check(string name, bool ok)
    {
        if (ok) passed++;
        else failures.Add(name);
    }

    Check("MediatR 版本钉扎 12.5.0 开源线", EmbeddedTemplates.MediatRVersion == "12.5.0");
    Check("CAP 版本钉扎 10.1.0", EmbeddedTemplates.CapVersion == "10.1.0");
    Check("含 MediatR 对比类模板", EmbeddedTemplates.ComparisonTemplate.Contains("class MediatRComparisonBenchmarks", StringComparison.Ordinal));
    Check("含 CAP 对比类模板", EmbeddedTemplates.ComparisonTemplate.Contains("class CapComparisonBenchmarks", StringComparison.Ordinal));
    Check("含 CAP 前置检查门", EmbeddedTemplates.ComparisonTemplate.Contains("CAP 对比前置检查失败", StringComparison.Ordinal));
    Check("Program 读注册表模式", EmbeddedTemplates.ProgramTemplate.Contains("PALDDD_BENCH_REGISTRY", StringComparison.Ordinal));
    Check("Program 按报告成功判定退出码", EmbeddedTemplates.ProgramTemplate.Contains("Reports.Any(r => !r.Success)", StringComparison.Ordinal));

    string root;
    try { root = FindRepoRoot(); }
    catch (InvalidOperationException ex) { Console.Error.WriteLine($"FAIL selftest：{ex.Message}"); return 2; }

    var csproj = BuildCsproj(root);
    XDocument parsed;
    try { parsed = XDocument.Parse(csproj); }
    catch (System.Xml.XmlException) { parsed = null!; }
    Check("生成的 csproj XML 良构", parsed is not null);
    Check("临时项目关闭 CPM", csproj.Contains("<ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>", StringComparison.Ordinal));
    Check("MediatR PackageReference 钉扎", csproj.Contains($"Include=\"MediatR\" Version=\"{EmbeddedTemplates.MediatRVersion}\"", StringComparison.Ordinal));
    Check("CAP 三包 PackageReference 钉扎",
        csproj.Contains($"Include=\"DotNetCore.CAP\" Version=\"{EmbeddedTemplates.CapVersion}\"", StringComparison.Ordinal)
        && csproj.Contains($"Include=\"DotNetCore.CAP.RabbitMQ\" Version=\"{EmbeddedTemplates.CapVersion}\"", StringComparison.Ordinal)
        && csproj.Contains($"Include=\"DotNetCore.CAP.MySql\" Version=\"{EmbeddedTemplates.CapVersion}\"", StringComparison.Ordinal));
    Check("引用 5 个 PalDDD 源项目",
        parsed is not null && parsed.Descendants().Count(e => e.Name.LocalName == "ProjectReference") == 5);
    Check("仓库无第三方对比 PackageReference（不变量）", !HasForbiddenComparisonReferences(root));
    var allProjectsExist = true;
    foreach (var p in new[] { "PalDDD.Core", "PalDDD.CQRS", "PalDDD.Serialization", "PalDDD.Transactions", "PalDDD.PalORM.MySql" })
        allProjectsExist &= File.Exists(Path.Combine(root, "src", p, p + ".csproj"));
    Check("源项目路径均存在", allProjectsExist);

    if (failures.Count == 0)
    {
        Console.WriteLine($"PASS selftest：{passed} 项");
        return 0;
    }
    foreach (var f in failures) Console.Error.WriteLine($"FAIL selftest：{f}");
    Console.Error.WriteLine($"FAIL selftest：{failures.Count} 项失败 / {passed} 项通过");
    return 2;
}

static bool HasForbiddenComparisonReferences(string repoRoot)
{
    var skipDirs = new HashSet<string>([".git", ".ai", ".serena", ".zcode", ".codebuddy", "bin", "obj", "tmp", "nupkgs", "research", "BenchmarkDotNet.Artifacts"], StringComparer.OrdinalIgnoreCase);
    var stack = new Stack<string>();
    stack.Push(repoRoot);
    while (stack.Count > 0)
    {
        var dir = stack.Pop();
        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            var name = Path.GetFileName(sub);
            if (skipDirs.Contains(name)) continue;
            stack.Push(sub);
        }
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            var name = Path.GetFileName(file);
            if (!string.Equals(name, "Directory.Packages.props", StringComparison.OrdinalIgnoreCase)
                && !name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                continue;
            XDocument doc;
            try { doc = XDocument.Load(file); }
            catch (Exception ex) when (ex is System.Xml.XmlException or IOException or UnauthorizedAccessException) { continue; }
            foreach (var element in doc.Descendants().Where(e => e.Name.LocalName is "PackageReference" or "PackageVersion"))
            {
                var id = element.Attribute("Include")?.Value ?? "";
                if (string.Equals(id, "MediatR", StringComparison.OrdinalIgnoreCase)
                    || id.StartsWith("DotNetCore.CAP", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
    }
    return false;
}

// ══════════════════════════ 内嵌模板 ══════════════════════════
static class EmbeddedTemplates
{
    public const string MediatRVersion = "12.5.0";
    public const string CapVersion = "10.1.0";

// 对比源码内嵌在脚本里：仓库不提交任何引用第三方对比 API 的工程文件；
// 运行时原样写入系统临时目录，与 NuGet 拉取的 MediatR/CAP 一起编译执行。

public const string ProgramTemplate = """
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;
using PalDDD.Benchmarks;
using Perfolizer.Horology;
using System.Text.Json;

var strict = args.Contains("--strict", StringComparer.OrdinalIgnoreCase);
var registryPath = Environment.GetEnvironmentVariable("PALDDD_BENCH_REGISTRY")
    ?? throw new InvalidOperationException("缺少 PALDDD_BENCH_REGISTRY（由 scripts/bench-compare.cs 注入）");
var modes = LoadModes(registryPath);
var artifactsRoot = Environment.GetEnvironmentVariable("PALDDD_BENCH_ARTIFACTS");
if (string.IsNullOrWhiteSpace(artifactsRoot)) artifactsRoot = AppContext.BaseDirectory;

ManualConfig ModeConfig(string modeName)
{
    if (!modes.TryGetValue(modeName, out var mode))
        throw new InvalidOperationException($"未知采样档「{modeName}」");
    var job = Job.MediumRun.WithToolchain(InProcessEmitToolchain.Default)
        .WithWarmupCount(mode.Warmup)
        .WithLaunchCount(mode.Launch)
        .WithIterationCount(mode.Iterations);
    if (mode.Invocation is int invocation)
        job = job.WithInvocationCount(invocation).WithUnrollFactor(1);
    if (mode.IterationTimeMs is int iterationTimeMs)
    {
        job = job
            .WithIterationTime(TimeInterval.FromMilliseconds(iterationTimeMs))
            .WithMinIterationCount(mode.MinIterations ?? 3)
            .WithMaxIterationCount(mode.MaxIterations ?? 5);
    }
    var artifactsName = modeName is "medium" ? "artifacts-medium"
        : modeName is "strict" ? "artifacts-strict"
        : "artifacts-" + modeName;
    return ManualConfig.Create(DefaultConfig.Instance)
        .AddJob(job)
        .AddDiagnoser(MemoryDiagnoser.Default)
        .WithArtifactsPath(Path.Combine(artifactsRoot, artifactsName));
}

var mediatrSummary = BenchmarkRunner.Run<MediatRComparisonBenchmarks>(ModeConfig(strict ? "strict" : "auto"));
if (mediatrSummary.Reports.Any(r => !r.Success))
{
    Console.Error.WriteLine("FAIL MediatR 对比基准存在失败报告");
    return 1;
}

var capMysql = Environment.GetEnvironmentVariable("PALDDD_BENCH_CAP_MYSQL");
var capRabbit = Environment.GetEnvironmentVariable("PALDDD_BENCH_CAP_RABBIT");
if (!string.IsNullOrWhiteSpace(capMysql) && !string.IsNullOrWhiteSpace(capRabbit))
{
    var capSummary = BenchmarkRunner.Run<CapComparisonBenchmarks>(ModeConfig("medium"));
    if (capSummary.Reports.Any(r => !r.Success))
    {
        Console.Error.WriteLine("FAIL CAP 对比基准存在失败报告");
        return 1;
    }
}
else
{
    Console.WriteLine("CAP 对比跳过（需 PALDDD_BENCH_CAP_MYSQL + PALDDD_BENCH_CAP_RABBIT 环境变量，见 CapComparisonBenchmarks 头注）");
}
return 0;

static Dictionary<string, Mode> LoadModes(string registryPath)
{
    using var doc = JsonDocument.Parse(File.ReadAllText(registryPath));
    var result = new Dictionary<string, Mode>(StringComparer.Ordinal);
    foreach (var prop in doc.RootElement.GetProperty("modes").EnumerateObject())
    {
        var m = prop.Value;
        int? OptInt(string name) => m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
        result[prop.Name] = new Mode(
            Warmup: m.GetProperty("warmup").GetInt32(),
            Launch: m.GetProperty("launch").GetInt32(),
            Iterations: OptInt("iterations") ?? 5,
            Invocation: OptInt("invocation"),
            IterationTimeMs: OptInt("iterationTimeMs"),
            MinIterations: OptInt("minIterations"),
            MaxIterations: OptInt("maxIterations"));
    }
    return result;
}

sealed record Mode(int Warmup, int Launch, int Iterations, int? Invocation, int? IterationTimeMs, int? MinIterations, int? MaxIterations);
""";

public const string ComparisonTemplate = """
using System.Data.Common;
using System.Text.Json.Serialization;
using BenchmarkDotNet.Attributes;
using DotNetCore.CAP;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using PalDDD.CQRS;
using PalDDD.PalORM.MySql;
using PalORM;
using PalORM.MySql;
using PalDDD.Serialization;
using PalDDD.Serialization.Json;
using PalDDD.Transactions;
using MediatRBehavior = MediatR.IPipelineBehavior<PalDDD.Benchmarks.MediatRCommand, PalDDD.Benchmarks.MediatRResult>;
using MediatRHandlerIface = MediatR.IRequestHandler<PalDDD.Benchmarks.MediatRCommand, PalDDD.Benchmarks.MediatRResult>;
using PalBehavior = PalDDD.CQRS.IPipelineBehavior<PalDDD.Benchmarks.CmpCommand, PalDDD.Benchmarks.CmpResult>;
using PalHandlerIface = PalDDD.CQRS.ICommandHandler<PalDDD.Benchmarks.CmpCommand, PalDDD.Benchmarks.CmpResult>;

namespace PalDDD.Benchmarks;

// 对比契约（命名空间层级：using 别名需要完整类型名，嵌套私有类不可达）
public sealed record CmpCommand(string Name, decimal Amount) : PalDDD.CQRS.ICommand<CmpResult>;
public sealed record CmpResult(Guid Id);
public sealed record MediatRCommand(string Name, decimal Amount) : MediatR.IRequest<MediatRResult>;
public sealed record MediatRResult(Guid Id);

// ─────────────────────────────────────────────────────────────
// MediatR 对比：同进程同 harness 四点对照，公平性口径见下。
// MediatR 锚定 12.5.0：13.0.0 起转商业许可，对齐本仓「所有引用的库必须开源」裁决。
// 命名空间注：两框架各有 IRequest<>/IPipelineBehavior<,>——碰撞处以别名/全限定引用。
// ⚠️ 引用须带完整口径：MediatR 是纯进程内分发器（无 Outbox/Saga/EventLog），
// 此对比只回答「分发层开销」。
// ─────────────────────────────────────────────────────────────
[MemoryDiagnoser]
public class MediatRComparisonBenchmarks
{
    private PalDDD.CQRS.Dispatcher _palNoBehavior = null!;
    private PalDDD.CQRS.Dispatcher _palOneBehavior = null!;
    private IMediator _mediatrNoBehavior = null!;
    private IMediator _mediatrOneBehavior = null!;
    private static readonly CmpCommand Command = new("cmp", 42m);
    private static readonly MediatRCommand MrCmd = new("cmp", 42m);

    [GlobalSetup]
    public void Setup()
    {
        var plain = new ServiceCollection();
        plain.AddSingleton<PalHandler>();
        _palNoBehavior = new Dispatcher(plain.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
        _palNoBehavior.Register<CmpCommand, CmpResult, PalHandler>();

        var withBehavior = new ServiceCollection();
        withBehavior.AddSingleton<PalHandler>();
        withBehavior.AddSingleton<PalBehavior, PalPassThrough>();
        _palOneBehavior = new Dispatcher(withBehavior.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
        _palOneBehavior.Register<CmpCommand, CmpResult, PalHandler>();

        var mrPlain = new ServiceCollection();
        mrPlain.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(MediatRCommand).Assembly));
        _mediatrNoBehavior = mrPlain.BuildServiceProvider().GetRequiredService<IMediator>();

        var mrBehavior = new ServiceCollection();
        mrBehavior.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(MediatRCommand).Assembly));
        mrBehavior.AddTransient<MediatRBehavior, MrPassThrough>();
        _mediatrOneBehavior = mrBehavior.BuildServiceProvider().GetRequiredService<IMediator>();
    }

    [Benchmark(Baseline = true)]
    public ValueTask<CmpResult> PalDDD_NoBehavior() => _palNoBehavior.SendAsync(Command);

    [Benchmark]
    public ValueTask<CmpResult> PalDDD_OneBehavior() => _palOneBehavior.SendAsync(Command);

    [Benchmark]
    public Task<MediatRResult> MediatR_NoBehavior() => _mediatrNoBehavior.Send(MrCmd, default);

    [Benchmark]
    public Task<MediatRResult> MediatR_OneBehavior() => _mediatrOneBehavior.Send(MrCmd, default);

    public sealed class MrHandler : MediatRHandlerIface
    {
        public Task<MediatRResult> Handle(MediatRCommand request, CancellationToken ct)
            => Task.FromResult(new MediatRResult(Guid.NewGuid()));
    }

    public sealed class MrPassThrough : MediatRBehavior
    {
        public async Task<MediatRResult> Handle(MediatRCommand request, MediatR.RequestHandlerDelegate<MediatRResult> next, CancellationToken ct)
            => await next();
    }

    public sealed class PalHandler : PalHandlerIface
    {
        public ValueTask<CmpResult> HandleAsync(CmpCommand cmd, CancellationToken ct)
            => ValueTask.FromResult(new CmpResult(Guid.NewGuid()));
    }

    public sealed class PalPassThrough : PalBehavior
    {
        public ValueTask<CmpResult> HandleAsync(CmpCommand request, CancellationToken ct, Func<ValueTask<CmpResult>> next)
            => next();
    }
}

// ─────────────────────────────────────────────────────────────
// CAP 对比（DotNetCore.CAP 10.1.0，MIT）——「本地消息表写入 + 异步投递入队」口径。
// 公平性口径：两侧同为「同步写消息表 + 后台异步送 broker」——CAP.PublishAsync 内联
// 写 cap.published 行并入队后台 sender；PalDDD 侧为「序列化 + outbox_messages 写行」
//（broker 投递由 OutboxProcessor 后台负责，语义对位 CAP 的 sender）。
// 环境变量 opt-in：
//   PALDDD_BENCH_CAP_MYSQL  = Server=...;Database=palddd_bench_cap;...（CAP 建自有表，应用侧 DDL 另行注入）
//   PALDDD_BENCH_CAP_RABBIT = host:port:user:pass
// ─────────────────────────────────────────────────────────────
[MemoryDiagnoser]
public class CapComparisonBenchmarks
{
    private ServiceProvider _provider = null!;
    private ICapPublisher _cap = null!;
    private MySqlOutboxStore _palOutbox = null!;
    private DataSession<MySqlProvider> _palSession = null!;
    private DbConnection _keeper = null!;

    [GlobalSetup]
    public async Task GlobalSetupAsync()
    {
        var mysql = Environment.GetEnvironmentVariable("PALDDD_BENCH_CAP_MYSQL")
            ?? throw new InvalidOperationException("CAP 对比需 PALDDD_BENCH_CAP_MYSQL");
        var rabbit = Environment.GetEnvironmentVariable("PALDDD_BENCH_CAP_RABBIT")
            ?? throw new InvalidOperationException("CAP 对比需 PALDDD_BENCH_CAP_RABBIT");
        var rabbitParts = rabbit.Split(':');
        var (host, port, user, pass) = (rabbitParts[0], int.Parse(rabbitParts[1], System.Globalization.CultureInfo.InvariantCulture), rabbitParts[2], rabbitParts[3]);

        // 前置检查门（2026-10-10 全量复跑实录）：rabbit 凭据竞态（env 用户未生效/节点未就绪
        // 即 add_user 失败被吞）曾使 CAP 侧以「连接重试风暴」形态产出 3s/op 的静默垃圾数字
        // 且 exit 0——无效环境必须快速失败。此处用真实 AMQP 连接预检认证，失败抛指向
        // runbook 的异常（BDN 对 GlobalSetup 抛异常的基准报错非零退出）。
        var preflight = new RabbitMQ.Client.ConnectionFactory
        {
            HostName = host,
            Port = port,
            UserName = user,
            Password = pass,
            AutomaticRecoveryEnabled = false,
        };
        try
        {
            await using var probe = await preflight.CreateConnectionAsync("palddd-bench-cap-preflight").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"CAP 对比前置检查失败：rabbit {host}:{port} 认证不可达（{ex.GetType().Name}: {ex.Message}）。"
                + "既证 runbook：容器 env 建用户 → 节点就绪后 rabbitmqctl change_password 重置 → authenticate_user 验证"
                + "（详见 CapComparisonBenchmarks 类头注）。本检查门使无效环境快速失败，不产出重试风暴形态的无效数字。");
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCap(x =>
        {
            x.UseMySql(mysql);
            x.UseRabbitMQ(r => { r.HostName = host; r.Port = port; r.UserName = user; r.Password = pass; });
        });
        _provider = services.BuildServiceProvider();
        foreach (var hosted in _provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>())
            await hosted.StartAsync(default);

        _cap = _provider.GetRequiredService<ICapPublisher>();

        // PalDDD 侧（同库写 outbox_messages——应用侧 DDL 注入）
        _keeper = new MySqlConnector.MySqlConnection(mysql);
        await _keeper.OpenAsync(default);
        await using (var check = _keeper.CreateCommand())
        {
            check.CommandText = "SELECT 1 FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'outbox_messages'";
            if (await check.ExecuteScalarAsync(default) is null)
            {
                var ddlPath = FindSchemaFile("docs/sql/mysql/000_schema.sql");
                await using var cmd = _keeper.CreateCommand();
                cmd.CommandText = await File.ReadAllTextAsync(ddlPath, default);
                await cmd.ExecuteNonQueryAsync(default);
            }
        }
        _palSession = await DataSession<MySqlProvider>.CreateAsync(DbOptions.Development(mysql), default);
        _palOutbox = new MySqlOutboxStore(_palSession);
    }

    [GlobalCleanup]
    public async Task GlobalCleanupAsync()
    {
        foreach (var hosted in _provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().Reverse())
            await hosted.StopAsync(default);
        await _provider.DisposeAsync();
        await _palSession.DisposeAsync();
        _keeper.Dispose();
    }

    [IterationSetup]
    public async Task Setup()
    {
        try
        {
            await using var cmd = _keeper.CreateCommand();
            cmd.CommandText = "DELETE FROM cap.published; DELETE FROM outbox_messages";
            await cmd.ExecuteNonQueryAsync(default);
        }
        catch (MySqlConnector.MySqlException)
        {
            // cap.published 未建（首次 IterationSetup 早于 CAP 惰性建表）——跳过清场，CAP 建表后自然恢复
        }
    }

    [Benchmark(Baseline = true)]
    public async Task Cap_PublishAsync()
        => await _cap.PublishAsync("bench.cap.v1", new CapPayload(Guid.NewGuid(), "cmp", 42m), callbackName: null, default);

    [Benchmark]
    public async Task PalDDD_SerializeAndOutboxAdd()
    {
        var payload = _serializer.Serialize(new QpsChainPlaced(Guid.NewGuid(), "cmp", 42m));
        await _palOutbox.AddMessageAsync(new OutboxMessage
        {
            Type = "bench.cap.v1",
            Payload = payload.ToArray(),
            ContentType = "application/json"
        });
    }

    private readonly JsonMessageSerializer _serializer = CreateSerializer();

    private static JsonMessageSerializer CreateSerializer()
    {
        var builder = new MessageCatalogBuilder();
        builder.Add<QpsChainPlaced>(QpsJsonContext.Default.QpsChainPlaced, "bench.cap.v1");
        return new JsonMessageSerializer(builder.Build());
    }

    public sealed record CapPayload(Guid OrderId, string Name, decimal Amount);

    private static string FindSchemaFile(string relative)
    {
        var repoRoot = Environment.GetEnvironmentVariable("PALDDD_BENCH_REPO_ROOT");
        if (!string.IsNullOrWhiteSpace(repoRoot))
        {
            var candidate = Path.Combine(repoRoot, relative);
            if (File.Exists(candidate)) return candidate;
        }
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, relative)))
            dir = dir.Parent!;
        if (dir is null)
            throw new InvalidOperationException($"未找到 {relative}——设置 PALDDD_BENCH_REPO_ROOT 指向仓库根");
        return Path.Combine(dir.FullName, relative);
    }
}

[JsonSerializable(typeof(QpsChainPlaced))]
internal sealed partial class QpsJsonContext : JsonSerializerContext
{
}

internal sealed record QpsChainPlaced(Guid OrderId, string Name, decimal Amount);
""";
}
