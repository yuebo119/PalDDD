// ============================================================================
// gate-audit.cs——门禁可信度审计（静态接线矩阵 + 隔离式变异探针）
//
// 动机：AGENTS.md「验证验证者（Verifying the Verifier）」要求任何门禁在信任其
// 输出前，必须见过它拒绝坏输入。本仓库已有两次「门禁假绿」实案（vuln-scan v53
// 为 exit-0 no-op；secret-scan 因 pipefail 缺位被 tee 掩码），但两者的修复都是
// 一次性人工探针，未沉淀为可重复的机械验证。本脚本把该动作自动化。
//
// 用法（在仓库根执行）：
//   dotnet run scripts/gate-audit.cs              静态矩阵 + 变异探针（默认）
//   dotnet run scripts/gate-audit.cs -- --inventory  仅静态矩阵（快，不跑探针）
//   dotnet run scripts/gate-audit.cs -- --selftest   自测（判定逻辑单元验证）
//
// 退出码：0=静态矩阵产出且全部探针通过；1=有门禁未拒绝已知坏输入（探针失败）；
//         2=仓库根定位失败。
//
// 矩阵三维（每维度都是「看起来启用 vs 实际可用」的问题）：
//   WIRED   是否被 .githooks/ 或 .github/workflows/ 引用——未接线的门禁即使能
//           拒绝也永远不会触发（观察态门禁，即覆盖率门禁当前的形态）。
//   SELFTEST  是否自带 --selftest——无自证能力的门禁，退化时无人知道。
//   PROBED  本次是否被实际注入过坏输入并确认拒绝。
//
// 探针隔离纪律（2026-09-13 实测教训）：探针仓库建在系统临时目录，且**只显式
// git add 目标文件**——不得用 `git add -A`。原因：file-based app 的 dotnet
// runfile 构建产物会落在 CWD 相对的 dotnet/ 路径，`-A` 会把它一并暂存，使被
// 扫描文件数与预期不符（实测 2 → 32），探针随即不可信。隔离仓库另置
// .gitignore（dotnet/, bin/, obj/）作第二道保险。
//
// 探针必须在真实仓库之外运行：绝不在仓库索引内注入假凭据（P0 #1 防泄露，
// 且避免并行工作时污染他人暂存区）。
// ============================================================================

// Justification: CA1303 要求 UI 文案走资源表本地化；本脚本输出是审计门禁的
// 固定协议行（MATRIX/PROBE 被人工与 grep 消费），固定中文非用户可配文案——
// 沿 secret-scan.cs / verify-ai.cs 先例整文件抑制。
#pragma warning disable CA1303

// Justification: CA1031 禁止宽泛 catch；探针执行的定位是「任何异常都不得逃逸
// 掩盖探针结论」——探针内部异常必须转成 FAIL 明细返回，而非中断整个审计。
// 清理路径同理（临时目录删除失败不得翻转为探针失败）。限定在探针封装内。
#pragma warning disable CA1031

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

Console.OutputEncoding = Encoding.UTF8;

// ─── 参数路由 ───
if (args.Contains("--selftest"))
{
    return SelfTest();
}

var inventoryOnly = args.Contains("--inventory");
var root = FindRepoRoot();
var scriptsDir = Path.Combine(root, "scripts");

// ══════════════ 1. 静态矩阵 ══════════════

var gateFiles = Directory.GetFiles(scriptsDir, "*.cs")
    .Select(Path.GetFileNameWithoutExtension)
    .Where(n => n is not null)
    .Select(n => n!)
    .OrderBy(n => n, StringComparer.Ordinal)
    .ToList();

if (gateFiles.Count == 0)
{
    Console.Error.WriteLine($"ERROR: {scriptsDir} 下未发现任何 .cs 门禁脚本");
    return 2;
}

var wiredNames = CollectWiredNames(root);

// 本次实际探测的门禁——矩阵 PROBED 列与下方探针列表由本数组单向对齐，
// 并在跑探针前断言一致（防两处清单漂移，同 E1/E2 目录清单教训）。
string[] probedGates = ["secret-scan", "encoding-gate", "gate-lite", "verify-conventions", "ci-coverage",
    "gate", "tech-debt", "doc-consistency", "test-gate", "verify-ai", "config-policy", "license-policy", "count-audit",
    "quality-baseline", "review-freshness", "xml-guard", "vuln-scan", "test-change-guard", "new-skip-guard", "perf-registry-check",
    "changelog-check", "declaration-guard", "sql-comment-guard", "release-notes", "aot-matrix", "doc-truth"];

// 门禁覆盖形态声明（T-34，2026-09-22）：每个**已探针**门禁必须在此声明它覆盖哪些形态。
// 为什么是机械要求而非文档建议：V25 的实证——一个已接线、能红、报错精确到行的门禁，
// 对它本该抓的形态（裸文件名）**完全失明**（T-26 补上后当场抓出 46 处）。加门禁 ≠ 加覆盖面，
// 声明覆盖形态 = 同时声明**不覆盖什么**。
// 断言：probedGates 每项必须在此有条目（缺失即 ERROR 退出），故新增探针时无法绕过本声明。
var gateForms = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["secret-scan"] = "硬编码凭据模式（含零可扫描文件 fail-closed；ITM-694 扩：gho_/sk-proj-/AIza/xapp- 前缀族、URI user:pass@、环境变量 KEY=VALUE、AccountKey、扩展名 .pem/.key/.pfx/.sql/.razor/.resx、白名单子串收紧为整段）",
    ["encoding-gate"] = "E1-E5 编码形态（CRLF/BOM/mojibake/verified LF/源文件裸 LF）",
    ["gate-lite"] = "根目录快速门禁（缺 src/ fail-closed）",
    ["verify-conventions"] = "V5 TODO / V8 模板段 / V9 命令引用 / V10 文档互链 / V11 决策文档 / V12 私网 IP / V31 AGENTS.md 行数预算（隔离探针：151 行必红）",
    ["ci-coverage"] = "覆盖率阈值比较方向 / NaN / 合并报告缺失（三者 fail-closed）；探针显式 --ci 固定 0.70 口径；**不覆盖**：本地 0.65 口径的 Docker 自动探测（由 ci-coverage --selftest 覆盖阈值分档）",
    ["gate"] = "G22 工作树清洁 / G23 快照↔CHANGELOG 同提交耦合（暂存/发布窗口/HEAD~1 三级变更集口径，含快照在更早提交而末提交只补 CHANGELOG 的跨提交洗白形态） / G24 路径分隔符归一化",
    ["tech-debt"] = "Obsolete / TODO-HACK-FIXME / Console 于 src / 空 catch / tab / 超长行 / 测试数 / 版本统一 / slnx 成员",
    ["doc-consistency"] = "D7 .ai/README.md 文件地图（其余 D1-D6/D8-D12 已下沉 C# 测试）",
    ["test-gate"] = "T1-T12 测试规范 / T-DEF-1 薄壳缺失 / T-DEF-4 CI job timeout / OSC 同测试翻转",
    ["verify-ai"] = "V1-V30 系统一致性（V1-V25 含命令形态三子类：bash-.cs / 带前缀死引用 / 裸名死引用；V26-V29 版本对账/test spec/pipefail/复发督办；V30 知识层锚点对账：ADR/边界测试规模/快照程序集与路径/根脚本数/V 上限 == 运行时推导，历史时点行豁免。V30 隔离探针注入陈旧 ADR 声明必红）",
    ["config-policy"] = "A dependabot groups/ignore 双词表混用 / versions·labels·prefix·interval 缺失或空 / 未知上下文且注释不误报；B Directory.Build Exec 缺 IgnoreExitCode 且 Target 无 GITHUB_ACTIONS 跳过；C workflows 的 uses 非 40 位 SHA / 缺版本注释（行式校验，非完整 YAML 解析器；本地动作与 docker:// 跳过）；D ci/requirements-*.txt 的 Windows 专用依赖（pywin32 等）缺 sys_platform 标记（Linux CI 安装失败）",
    // license-policy 的两极由隔离探针钉住（禁令命中必红 / 白名单放行必绿）；其余判定面
    // 只在 selftest 覆盖——隔离目录没有真实 nuspec 缓存，构造不出「非白名单许可」的夹具，
    // 故如实声明为不覆盖，不拿探针数量冒充覆盖面（T-34 的本意）。
    ["license-policy"] = "隔离探针覆盖两极：禁令命中（包+版本下限，与许可字符串正交）必红、白名单放行必绿（负向对照）；**不覆盖**：非白名单表达式 / 文件型许可未登记 gap / gap 到期 三类 FAIL，以及空输入·依赖图失败·nuspec 缺失三条 fail-closed 路径——这些由 --selftest 的 59 断言覆盖",
    ["count-audit"] = "README*/docs 计数声明失实（16 推导项 × 数字+关键词声明形态正则，扫描面排除 review·decisions·migration·design；fail-closed：推导 0 值/异常/缺依赖文件即红、扫描面零声明即红）；**不覆盖**：测试用例数（需 dotnet test 实测）、架构测试方法数 37（D12a 反射锚已守）、pitfalls 分章统计行与 CHANGELOG 历史数字、PAL 子系列区间（由总数项间接覆盖）",
    ["quality-baseline"] = "构建日志警告计数 + 基线比较（--from-log 正反例：超基线必红/等于基线放行）；**不覆盖**：实际 dotnet build 执行与 analyzer 版本差异（由 CI quality-analyzers job 真跑承担）",
    ["review-freshness"] = "review 债双层新鲜度与豁免判定（stale + 无豁免阻断 / stale + 有效豁免放行 / fresh 放行 / 维护轮新鲜但全量超 90 天阻断；--today/--src-date 夹具）；**不覆盖**：真实 git 提交日期读取（由 pre-push 实跑承担）",
    ["xml-guard"] = "暂存 XML 良构性（畸形 .csproj 必红；正例由现有 clean 探针覆盖）",
    ["vuln-scan"] = "dotnet list package --vulnerable JSON 的已知漏洞（含 transitive；正例/空输入 selftest 覆盖）",
    ["test-change-guard"] = "暂存集只改 test/** 不改 src/** 的拦截（新增测试放行 / 删除与修改拦截 / ALLOW_TEST_ONLY_CHANGE 豁免；selftest 覆盖 Decide 纯函数）",
    // new-skip-guard 的隔离探针钉住两极（净增拦截 / 干净放行）+ 对称判定的洗白形态
    // （删 1 加 1 改 reason = 净 0 放行）。**不覆盖**：字符串字面量内的 Skip 文本
    // （元测试形态，diff 对称与豁免兜底）；行内 // 剥除的漏报路径（方向安全）——
    // 由 --selftest 的 13 断言覆盖。
    ["new-skip-guard"] = "test/**.cs 新增 Skip 标注形态（[Skip( / Skip = \" / .Skip(\" / Skip.Test( / Skip.Unless( / Skip.When(）净增拦截；干净文件放行；删 1 加 1 的 reason 修改放行（对称判定，防搬掩护洗白）；LINQ .Skip(1) 与 Skip.If（非 TUnit 形态）不误伤；**不覆盖**：字符串字面量内 Skip 文本（豁免兜底）",
    ["changelog-check"] = "隔离探针覆盖两极：目标版本对账失配（顶部段 ≠ props/参数版本）必红（C6，2026-10-26 接线 release.yml 后的阻断形态）/ 干净 CHANGELOG 放行必绿（负向对照，防恒红）；**不覆盖**：C8 tag 提交日比对（夹具无 tag——由真实仓库 v* tag 的本地/CI 运行承担）、C1–C5 既有检查（生产运行多月，selftest 16 断言另覆盖 C6–C10 判定函数）",
    ["declaration-guard"] = "src/**.cs 决策声明注释净删除（P定案/勘正/取舍/联动约束/登记延后/暂不优化/禁止删除，位于 // 行注释或块注释续行）且暂存集无决策文档（docs/decisions/*.md、docs/review/decision-*.md）；隔离探针钉「净删除必红」与「纯新增放行」两极；豁免 ALLOW_DECLARATION_REMOVAL=1；**不覆盖**：ADR 编号引用（属人工层 grep 职责，机械层收窄理由见脚本头注）、raw string 内的声明字样、字符串字面量内字样、docs/test 内文字增删、整文件删除的「有意命中」不单列探针（与净删除同路径）",
    ["sql-comment-guard"] = "src/**.cs 字符串字面量（普通/逐字/插值/多行 raw）内 `--` 后跟空白，或同字面量含 SQL 关键字（SELECT/INSERT/UPDATE/DELETE/WHERE/FROM/JOIN/VALUES/INTO/SET/LIMIT/ORDER BY/GROUP BY）；隔离探针钉「SQL 字面量内嵌 -- 必红」与「干净 SQL 放行」两极；`a--b` 形态记 WARN 不阻断；**不覆盖**：跨表达式常量折叠（`sql + \"-- x\"`）、.sql 资源文件与 docs 示例、其他数据库注释分隔符（`#`）",
    ["release-notes"] = "从 CHANGELOG 顶部版本段派生 Release body（头条 ≤80 字 / 每条短标题 / 体量 ≤1400）；隔离探针钉「缺头条或无短标题必红」与「头条+短标题齐全放行」两极（--check，unreleased 段）；**不覆盖**：包清单实际产物推导（夹具无 release-packages，回退锚点包链接——由 release.yml 真跑承担）、标题格式/日期/tag 对账（属 changelog-check C1-C10）",
    ["aot-matrix"] = "docs/aot-matrix.json ↔ src csproj 分类完备性（漏归类/死条目/重复条目）、declaration 与实际 IsAotCompatible 对账、元包 ProjectReference 集 == aggregate=true 集、元包引用非 aggregate（尤其 unsupported）即红——隔离探针钉「注入 Kafka 引用必红」与「干净夹具放行」两极；**不覆盖**：真实 PublishAot 编译与运行（由 CI aot-verify 的 PalDDD.AotMetapackageSample 承担）",
    ["doc-truth"] = "文档 marker 区块单源：版本徽章、README 概览计数、features 计数、AOT 矩阵摘要、release 当前包表；隔离探针钉「过期区块必红」与「--write 修复放行」两极；**不覆盖**：文档自由散文、历史评审文本与测试计数（分别由 count-audit/doc-consistency/CI 测试承担）",
    ["perf-registry-check"] = "bench/bench-registry.json ↔ --list flat 的类/方法/case/profile/预算/重复跑类/过滤器方法对账（--from-flat 隔离探针）；**不覆盖**：真实 bench 工程构建与 Program.cs 接线（由 eps-perf-check 与 CI 构建承担）",
};

// ─── 未接线脚本的分类（2026-09-13 增）───
// 此前矩阵对一切未接线者判「OBSERVE 未接线——永远不触发」，实测 17 个中 16 个是
// **按设计手工调用的工具**（定位是「按需运行并读输出」，非「不通过则阻断」），
// 一律报成问题属虚假告警——17 次狼来了之后，真缺口（ci-coverage）会被淹没。
// 故逐条登记理由。判据：该脚本是否被设计为某个流程中的人工步骤。
var manualTools = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["changelog-facts"] = "发布流程 Phase 1 事实收集，按 need 运行",
    ["changelog-check"] = "发布流程 Phase 4 结构校验（本地打 tag 前 + release.yml pack 前，2026-10-26 接线 CI 后本条目仅作回退登记）",
    ["check-all"] = "开发者全量自检（format+CA+编译），按需运行",
    ["fix-completeness"] = "修复提交前运行的姊妹轴覆盖验证",
    ["fix-orchestrator"] = "guard 失败时输出的修复指引入口",
    ["flaky-parse"] = "抖动测试日志分析，按需运行",
    ["gate-audit"] = "门禁审计工具自身（本脚本），按需运行",
    ["osc-check"] = "由 test-gate 调用的 OSC 翻转检测器",
    ["probe-template"] = "探针模板生成，按需运行",
    ["refine-scan"] = "精炼扫描，按需运行",
    ["review-gate"] = "评审轮次路由决策（全量/增量/跳过）",
    ["review-scope"] = "评审范围计算，评审前运行",
    ["review-snapshot"] = "评审快照——评审报告须粘贴其输出（R0 可信度锚）",
    ["sibling-map"] = "姊妹文件映射，评审辅助",
    ["sister-axis"] = "姊妹轴对称核查，评审辅助",
    ["verify-action-items"] = "按参数校验指定清单文件，按需运行",
    ["review-coverage-report"] = "沉寂面报告（2026-09-25 增，Pal 会话审计立法）：git 沉寂时长推导定向抽查池，发布前/大迁移收尾后人工运行并读数字——报告工具无「失败」语义，退出码恒 0",
    ["mutation-probe"] = "变异门禁可信度探针（v4 批 F，2026-11-07；R16 2026-11-24 提升为 mutation.yml 权威门禁）：向被测源码注入语义存活体、跑目标测试项目、断言必须转红——证明「拒绝过吗」轴；不跑 Stryker、不计算 mutation score，批 A/B/C 的 Messaging/CQRS/Transactions.EFCore 文件零覆盖（两份 stryker-config 均不含）。Stryker 因个位数基数无区分度降为趋势观察（continue-on-error），本探针是唯一通过条件；「覆盖了多少」仍未解决",
    // 2026-10-08 C# 化增补：hook-pre-commit/hook-pre-push 由 .githooks 启动器引用（接线扫描
    // 识别为 WIRED，不进本表）；template-gate 无 .githooks/CI 引用点（.ai 侧文档引用不算接线），按设计人工按需。
    ["template-gate"] = "AI 模板编译探针门禁（2026-10-08 自 .ai/scripts/template-gate.sh C# 化迁入；.pal/prompts 模板改动后人工运行——.ai 独立裁决不进 CI）",
    ["eps-run"] = "EPSL 快速/全量编排器（2026-10-19 增；--full 为独占长跑，--quick 为核心门禁，按设计人工调用）",
    ["nuget-freshness"] = "依赖核新一站式工具（2026-12-11 增，PalORM 7.6.0 当日漏报实证立法）：CPM/csproj/tools/SDK 全量盘点 → flatcontainer 最新版对比 → nupkg Last-Modified 判「今日上架」→ 策略挡板（major/预发布/ignore）下升级写入 + restore + build 验证。TOOL 类暂不接 CI schedule（定时接线属人为裁决）；自证由 --selftest 22 例承担（版本比较/升级类型/策略挡板/选项解析）；**不覆盖**：release notes 的 API 级 diff（只输出包页与 Release 链接）、适配代码修改（只输出编译错误清单作为破坏面证据）、registration/CLI 滞后端点（刻意不用，flatcontainer 是判据）",
    ["bench-compare"] = "外部对比基准按需运行器（2026-12-16 增）：在系统临时目录生成独立项目，从 NuGet 拉取 MediatR 12.5.0 / DotNetCore.CAP 10.1.0 执行横向对比——仓库零 PackageReference（第三方对比库不随源码入库），结果落 gitignored bench/logs/compare-*；TOOL 类按需人工运行；自证由 --selftest 14 例承担（含「仓库无第三方对比 PackageReference」不变量）",
};

// 应接线而未接线的（真缺口）——逐条登记原因与解锁条件
var intendedWire = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["ci-coverage"] = "阈值未校准（本机 Docker 缺失致全局 line-rate 不可测）——前置见 docs/test-coverage-baseline.md §门禁阈值",
};

var rows = gateFiles
    .Select(name =>
    {
        var text = File.ReadAllText(Path.Combine(scriptsDir, name + ".cs"), new UTF8Encoding(false, false));
        return new Row(
            Name: name,
            Wired: wiredNames.Contains(name),
            SelfTest: HasSelfVerification(text),
            DeclaresExitCode: text.Contains("退出码"),
            Probed: probedGates.Contains(name, StringComparer.Ordinal));
    })
    .ToList();

Console.WriteLine("=== 门禁可信度矩阵 ===");
Console.WriteLine($"{"门禁",-24} {"WIRED",-7} {"SELFTEST",-9} {"PROBED",-8} {"退出码",-7} 判定");
Console.WriteLine(new string('-', 92));
foreach (var r in rows)
{
    // OK=接线且有自证；UNVERIFIED=接线但无自证；TOOL=按设计手工调用；
    // UNWIRED-GATE=应接线未接（真缺口）；REVIEW=未接线也未归类（须归类，不放过新脚本）
    var verdict = ClassifyVerdict(r.Wired, r.SelfTest, manualTools.ContainsKey(r.Name), intendedWire.ContainsKey(r.Name));
    Console.WriteLine($"{r.Name,-24} {(r.Wired ? "yes" : "-"),-7} {(r.SelfTest ? "yes" : "-"),-9} {(r.Probed ? "yes" : "-"),-8} {(r.DeclaresExitCode ? "yes" : "-"),-7} {verdict}");
}

var wired = rows.Where(r => r.Wired).ToList();
var wiredUnverified = wired.Where(r => !r.SelfTest).ToList();
var unwiredTools = rows.Where(r => !r.Wired && manualTools.ContainsKey(r.Name)).ToList();
var unwiredGaps = rows.Where(r => !r.Wired && intendedWire.ContainsKey(r.Name)).ToList();
var unclassified = rows.Where(r => !r.Wired && !manualTools.ContainsKey(r.Name) && !intendedWire.ContainsKey(r.Name)).ToList();

Console.WriteLine();
Console.WriteLine($"合计 {rows.Count} 个脚本：接线 {wired.Count} · 未接线 {rows.Count - wired.Count}");
Console.WriteLine($"接线且有自证（OK）：{wired.Count - wiredUnverified.Count}");
Console.WriteLine($"接线但无自证（UNVERIFIED）：{wiredUnverified.Count}");
Console.WriteLine($"未接线·工具（按设计）：{unwiredTools.Count}");
Console.WriteLine($"未接线·应接未接（缺口）：{unwiredGaps.Count}");
Console.WriteLine($"未接线·未归类（须归类）：{unclassified.Count}");
foreach (var g in unwiredGaps) Console.WriteLine($"  缺口：{g.Name} —— {intendedWire[g.Name]}");
foreach (var u in unclassified) Console.WriteLine($"  未归类：{u.Name}（登记进 manualTools 或 intendedWire）");

// 2026-09-22 T-03：矩阵自身的退化防线。原实现恒 return 0，导致「新脚本未归类」这类退化
// 在 CI 中不可见（矩阵只能人工读＝观察态无 owner）。口径：REVIEW 桶非空即红——"不放过新
// 脚本"本就是下方 ClassifyVerdict 的既有承诺。UNWIRED-GATE 单列为缺口但暂不阻断：部分
// 门禁按设计待接，登记 intendedWire 或改判 TOOL 属人工裁决，机械面不替人做这个决定。
var matrixExit = MatrixExitCode(unclassified.Count);
if (matrixExit != 0)
    Console.Error.WriteLine($"FAIL 门禁矩阵存在 {unclassified.Count} 个未归类脚本——REVIEW 桶非空，须归入 manualTools 或 intendedWire。");

if (inventoryOnly)
{
    Console.WriteLine();
    Console.WriteLine("（--inventory 模式：跳过探针）");
    return matrixExit;
}

// ══════════════ 2. 变异探针（隔离仓库，真实注入坏输入）══════════════

Console.WriteLine();
Console.WriteLine("=== 变异探针（隔离仓库，不触碰本仓库索引）===");

var probes = new List<Probe>
{
    new(
        Name: "secret-scan 拒绝已知密钥格式",
        Gate: "secret-scan",
        ExpectExit: 1,
        MustContainInStdout: "bad.cs",
        Setup: dir =>
        {
            // 「自指陷阱」规避（沿 encoding-gate E3 先例：指纹字符以 \uXXXX 转义书写，
            // 否则本文件自身会命中被检查的模式）。此处探针内容必须命中 secret-scan 的
            // 已知密钥前缀模式，但字面写入本文件会让本文件自己被 secret-scan 命中
            // （实测：pre-commit 在 scripts/gate-audit.cs:138 拦截过本提交），故运行期拼接。
            var fakeKey = string.Concat("AK", "IA", "IOSFODNN7EXAMPLE");
            File.WriteAllText(Path.Combine(dir, "bad.cs"), $"var k = \"{fakeKey}\";\n");
            return ["bad.cs"];
        }),
    new(
        // ITM-694（2026-10-27 清零轮）：新增形态探针——URI 内嵌密码（原「Host+Password
        // 同行」形态之外的user:pass@），自指规避同上（含真实形态长密码，运行期拼接）。
        Name: "secret-scan 拒绝 URI 内嵌密码（ITM-694 新形态）",
        Gate: "secret-scan",
        ExpectExit: 1,
        MustContainInStdout: "conn.env",
        Setup: dir =>
        {
            var longPwd = string.Concat("Real", "Pass", "w0rd", "X9mQ2", "zK7pL");
            File.WriteAllText(Path.Combine(dir, "conn.env"),
                $"DB_URL=postgres://admin:{longPwd}@db.internal:5432/prod\n");
            return ["conn.env"];
        }),
    new(
        Name: "secret-scan 放行干净输入（负向对照）",
        Gate: "secret-scan",
        ExpectExit: 0,
        MustContainInStdout: "PASS",
        Setup: dir =>
        {
            File.WriteAllText(Path.Combine(dir, "clean.cs"), "var k = \"hello\";\n");
            return ["clean.cs"];
        }),
    // 全仓扫描修复的 fail-closed 路径探针：暂存集里只有**不可扫描扩展名**的文件时
    // （harness 建的 PalDDD.slnx 自 2026-09-20 起已进入 secret-scan 扫描面，故此处
    // 显式注入一个 .png 占位文件把可扫描集压到零），原实现打印 PASS + exit 0——
    // 门禁没真正执行却报「干净」；修复后必须非零退出并给出显式 FAIL。
    new(
        Name: "secret-scan 空输入 fail-closed（零可扫描文件不得报 PASS）",
        Gate: "secret-scan",
        ExpectExit: 1,
        MustContainInStdout: "输入为空",
        SkipSlnxStaging: true,
        Setup: _ => []),
    // 全仓扫描修复的 fail-closed 路径探针：无 src/ 时 G1-G3 计数恒为 0，
    // 原实现给出三个 ✅ + exit 0（空输入假绿）；修复后必须非零退出。
    new(
        Name: "gate-lite 缺 src/ fail-closed（计数恒 0 不得判绿）",
        Gate: "gate-lite",
        ExpectExit: 1,
        MustContainInStdout: "前置失败",
        Setup: _ => []),
    new(
        Name: "encoding-gate 拒绝 src/ 下 .cs UTF-8 BOM（核心判定）",
        Gate: "encoding-gate",
        ExpectExit: 1,
        MustContainInStdout: "bom.cs",
        Setup: dir =>
        {
            // E2：头 3 字节 EF BB BF 即违规（*.g.cs 与 obj/bin 除外，故用普通名）
            Directory.CreateDirectory(Path.Combine(dir, "src"));
            File.WriteAllBytes(Path.Combine(dir, "src", "bom.cs"),
                [0xEF, 0xBB, 0xBF, .. "var x = 1;\n"u8.ToArray()]);
            return ["src/bom.cs"];
        }),
    new(
        Name: "encoding-gate 覆盖 scripts/ 范围（范围回归——2026-09-13 修复前盲区）",
        Gate: "encoding-gate",
        ExpectExit: 1,
        MustContainInStdout: "bom.cs",
        Setup: dir =>
        {
            Directory.CreateDirectory(Path.Combine(dir, "scripts"));
            File.WriteAllBytes(Path.Combine(dir, "scripts", "bom.cs"),
                [0xEF, 0xBB, 0xBF, .. "var x = 1;\n"u8.ToArray()]);
            return ["scripts/bom.cs"];
        }),
    new(
        Name: "encoding-gate 拒绝源文件裸 LF（E5 行尾漂移——2026-09-14 增）",
        Gate: "encoding-gate",
        ExpectExit: 1,
        MustContainInStdout: "drifted.md",
        Setup: dir =>
        {
            // E5：.md 纯 LF（或混合）即违规——CRLF 是仓库规范（.gitattributes/.editorconfig）
            File.WriteAllBytes(Path.Combine(dir, "drifted.md"), "纯 LF 文档\n第二行\n"u8.ToArray());
            return ["drifted.md"];
        }),
    new(
        Name: "verify-conventions 拒绝缺段决策文档（V11——2026-09-18 增）",
        Gate: "verify-conventions",
        ExpectExit: 1,
        MustContainInStdout: "decision-bad.md",
        Setup: dir =>
        {
            // V11 形态回归：三必填段全缺——决策文档「落盘即免检」缺口的机械拦截
            //（2026-09-17 decision 文档实证：无锚引用 + 不在任何评审触发面）。
            // 注：探针以无参（full 模式）运行，隔离目录空 slnx 的 build 失败同为
            // exit 1，但 stdout 含 decision-bad.md 仅当 V11 真拦截——断言语义完整。
            Directory.CreateDirectory(Path.Combine(dir, "docs", "review"));
            File.WriteAllText(Path.Combine(dir, "docs", "review", "decision-bad.md"),
                "# 决策论证：探针\n\n## 结论\n无必填段。\n");
            return ["docs/review/decision-bad.md"];
        }),
    // ── ci-coverage 隔离式探针（2026-09-20 增，审计 T4）───
    // 背景：ci-coverage 历史上真实发生过两次 fail-open——阈值 NaN/Infinity 恒假比较
    // （scripts/ci-coverage.cs:191-192 注释记录）与 line-rate NaN（:214-215），修复后
    // 只有构造最小 XML 的单元式 selftest，没有「注入坏输入 → 断言非零退出」的隔离探针。
    // 若阈值判定逻辑再被改坏（比较方向反转、NaN 防护被删），CI 只会看到绿灯。
    // 探针形态：预置合并后的 Cobertura 报告 + 空 TestResults 模块目录，令脚本跳过
    // 其前段（dotnet test / reportgenerator 合并）直达第 5 步阈值判定。
    new(
        Name: "ci-coverage 低于阈值必须 fail-closed（比较方向回归）",
        Gate: "ci-coverage",
        ExpectExit: 1,
        MustContainInStdout: "below threshold",
        ExtraArgs: "--enforce-only --ci",
        Setup: dir =>
        {
            // 预置合并报告：line-rate=0.10，阈值默认 0.70 → 必须判 FAIL 退出 1。
            // 若判定被改成 `>` 或恒真比较，此探针转绿即暴露退化。
            var reportDir = Path.Combine(dir, "TestResults", "coverage-report");
            Directory.CreateDirectory(reportDir);
            File.WriteAllText(Path.Combine(reportDir, "Cobertura.xml"),
                "<?xml version=\"1.0\"?><coverage line-rate=\"0.10\"></coverage>\n");
            return ["TestResults/coverage-report/Cobertura.xml"];
        }),
    new(
        Name: "ci-coverage line-rate 非数字必须 fail-closed（NaN 回归）",
        Gate: "ci-coverage",
        ExpectExit: 1,
        MustContainInStdout: "could not parse line-rate",
        ExtraArgs: "--enforce-only --ci",
        Setup: dir =>
        {
            // 历史 fail-open 形态：line-rate 为 NaN 时旧 double 比较恒假 → 放行。
            // 现必须解析失败并显式 FAIL。
            var reportDir = Path.Combine(dir, "TestResults", "coverage-report");
            Directory.CreateDirectory(reportDir);
            File.WriteAllText(Path.Combine(reportDir, "Cobertura.xml"),
                "<?xml version=\"1.0\"?><coverage line-rate=\"NaN\"></coverage>\n");
            return ["TestResults/coverage-report/Cobertura.xml"];
        }),
    new(
        Name: "ci-coverage 合并报告缺失必须 fail-closed（不是报绿）",
        Gate: "ci-coverage",
        ExpectExit: 1,
        MustContainInStdout: "merged cobertura report not found",
        ExtraArgs: "--enforce-only --ci",
        Setup: _ => []),

    // ── T-05（2026-09-22）：补 6 个门禁的隔离变异探针 ──
    // 前 4 条为 CallerFilePath 系（需 CopyScriptIntoIsolation，理由见 RunProbe 注释）；
    // 后 2 条为 CWD 系，直接跑即可。末条为负向对照（防探针因错误原因变绿）。
    new(
        Name: "gate 拒绝未跟踪改动（G22）",
        Gate: "gate",
        ExpectExit: 1,
        MustContainInStdout: "PDDD-G22",
        CopyScriptIntoIsolation: true,
        Setup: dir =>
        {
            File.WriteAllText(Path.Combine(dir, "loose.txt"), "untracked\n");
            return [];   // 故意不暂存 → G22 命中
        }),
    new(
        Name: "gate 拒绝快照变更无同提交 CHANGELOG（G23——跨提交洗白形态，2026-09-25 增）",
        Gate: "gate",
        ExpectExit: 1,
        MustContainInStdout: "PDDD-G23",
        CopyScriptIntoIsolation: true,
        CommitBeforeRun: true,
        Setup: dir =>
        {
            // 构造「快照变更 + CHANGELOG 未变更 + 事件只发生在最后一次提交」的
            // **已提交**夹具（G23 已提交路径的判定对象）：
            //   提交1 仅基座（slnx + .gitignore + gate.cs 复制件——复制件若留在暂存集，
            //     gate 的暂存优先口径会连它一起当变更集，注入的快照提交反而看不到）；
            //   提交2 只加公共 API 快照（test/.../Snapshots/core-packages-public-api.txt），
            //     CHANGELOG 不出现——HEAD~1..HEAD 树差里快照在、CHANGELOG 不在。
            // 注意不打 tag：隔离夹具无版本 tag 时 gate 回落 HEAD~1..HEAD（第三次回落），
            // 覆盖「取不到 tag」分支；tag 优先分支由 selftest 的 ResolveChangeRange
            // 正例钉住（纯函数，无需 git 夹具）。
            var snapDir = Path.Combine(dir, "test", "PalDDD.Core.Tests", "Snapshots");
            Directory.CreateDirectory(snapDir);
            File.WriteAllText(Path.Combine(snapDir, "core-packages-public-api.txt"),
                "PalDDD public API snapshot (probe fixture)\n");
            return ["test/PalDDD.Core.Tests/Snapshots/core-packages-public-api.txt"];
        }),
    new(
        Name: "gate 放行干净输入（负向对照）",
        Gate: "gate",
        ExpectExit: 0,
        MustContainInStdout: "失败：0",
        CopyScriptIntoIsolation: true,
        Setup: _ => []),
    new(
        Name: "tech-debt 拒绝 src 内 TODO 注释",
        Gate: "tech-debt",
        ExpectExit: 1,
        MustContainInStdout: "TODO/HACK/FIXME",
        CopyScriptIntoIsolation: true,
        Setup: dir =>
        {
            var src = Path.Combine(dir, "src");
            Directory.CreateDirectory(src);
            File.WriteAllText(Path.Combine(src, "Probe.cs"), "// TODO: gate-audit 探针注入\n");
            return ["src/Probe.cs"];
        }),
    new(
        Name: "doc-consistency 拒绝文件地图死链（D7）",
        Gate: "doc-consistency",
        ExpectExit: 1,
        MustContainInStdout: "D7",
        CopyScriptIntoIsolation: true,
        Setup: dir =>
        {
            var ai = Path.Combine(dir, ".ai");
            Directory.CreateDirectory(ai);
            File.WriteAllText(Path.Combine(ai, "README.md"), "gate/nonexistent.md\n");
            return [".ai/README.md"];
        }),
    new(
        Name: "test-gate 拒绝测试项目引用 Microsoft.NET.Test.Sdk（T-DEF-5，2026-12-12 增）",
        Gate: "test-gate",
        ExpectExit: 1,
        MustContainInStdout: "T-DEF-5",
        CopyScriptIntoIsolation: true,
        Setup: dir =>
        {
            // 最小夹具下 T9/T12/T-DEF-1/T-DEF-4 也会红（bench/slnx/薄壳/ci.yml 缺失），
            // 探针只断言 T-DEF-5 的检出面；退出码语义是 failCount>0 → 1。
            var t = Path.Combine(dir, "test", "Fake.Tests");
            Directory.CreateDirectory(t);
            File.WriteAllText(Path.Combine(t, "Fake.Tests.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"17.0.0\" /></ItemGroup></Project>\n");
            return ["test/Fake.Tests/Fake.Tests.csproj"];
        }),
    new(
        Name: "test-gate 拒绝缺 MTP runner 的 global.json（T-DEF-6，2026-12-12 增）",
        Gate: "test-gate",
        ExpectExit: 1,
        MustContainInStdout: "T-DEF-6",
        CopyScriptIntoIsolation: true,
        Setup: dir =>
        {
            // 最小夹具下 T9/T12/T-DEF-1/T-DEF-4 也会红；探针只断言 T-DEF-6 的检出面。
            File.WriteAllText(Path.Combine(dir, "global.json"), "{\"sdk\":{\"version\":\"11.0.101\"}}\n");
            return ["global.json"];
        }),
    new(
        Name: "test-gate 在缺 ci.yml 时 fail-closed（T-DEF-4）",
        Gate: "test-gate",
        ExpectExit: 1,
        MustContainInStdout: "T-DEF-4",
        CopyScriptIntoIsolation: true,
        Setup: _ => []),
    new(
        Name: "verify-ai 在缺 .ai 时 fail-closed（V1）",
        Gate: "verify-ai",
        ExpectExit: 1,
        MustContainInStdout: "FAIL V1",
        Setup: _ => []),
    new(
        Name: "verify-ai 拒绝过期的知识层锚点（V30——2026-10-18 增）",
        Gate: "verify-ai",
        ExpectExit: 1,
        MustContainInStdout: "FAIL V30",
        CopyScriptIntoIsolation: true,
        Setup: dir =>
        {
            // 夹具：2 个 ADR 文件但 README 声明 1 → V30 必须报红。
            // 其余 V 项在夹具里也会失败（缺 .ai 全套文件），探针只断言 V30 的检出面。
            Directory.CreateDirectory(Path.Combine(dir, "docs", "decisions"));
            Directory.CreateDirectory(Path.Combine(dir, "scripts"));
            Directory.CreateDirectory(Path.Combine(dir, "test", "X", "Snapshots"));
            Directory.CreateDirectory(Path.Combine(dir, ".ai"));
            File.WriteAllText(Path.Combine(dir, "docs", "decisions", "001-a.md"), "# a\n");
            File.WriteAllText(Path.Combine(dir, "docs", "decisions", "002-b.md"), "# b\n");
            File.WriteAllText(Path.Combine(dir, "scripts", "a.cs"), "// a\n");
            File.WriteAllText(Path.Combine(dir, "test", "X", "ArchitectureBoundaryTests.cs"),
                "[Test]\nvoid A() { }\n");
            File.WriteAllText(Path.Combine(dir, "test", "X", "PublicApiSnapshotTests.cs"), "// s\n");
            File.WriteAllText(Path.Combine(dir, "test", "X", "Snapshots", "core-packages-public-api.txt"),
                "# PalDDD.Core\n");
            File.WriteAllText(Path.Combine(dir, ".ai", "README.md"), "ADR 001-001（现行 1）\n");
            return [];
        }),
    new(
        Name: "verify-conventions 拒绝文档中的死脚本引用（V9——T-30/M11 增）",
        Gate: "verify-conventions",
        ExpectExit: 1,
        MustContainInStdout: "probe-deadref.md",
        Setup: dir =>
        {
            // M11（复核报告 §3.5）：修前本门禁的探针只有 V11 一条——V9 的 glob 或排除列表
            // 若被改坏，12/12 探针依旧全绿。本探针注入一条命令形态死引用，锁住 V9 的拦截能力。
            // 同 V11 探针：以无参（full 模式）运行，隔离目录空 slnx 的 build 失败同为 exit 1，
            // 但 stdout 含注入文件名仅当 V9 真拦截——断言语义完整。
            var docs = Path.Combine(dir, "docs");
            Directory.CreateDirectory(docs);
            File.WriteAllText(Path.Combine(docs, "probe-deadref.md"),
                "# 探针文档\n\n执行 `dotnet run scripts/nonexistent-probe.cs` 完成校验。\n");
            return ["docs/probe-deadref.md"];
        }),
    // ── config-policy 隔离探针（2026-09-25 增，两事故实践出处：dependabot 双
    // schema 词表混用只在默认分支现身 + 构建期 Exec 副作用经 -warnaserror 打断
    // v3.1.0 发布链）。CWD 系门禁（FindRepoRoot 以 Environment.CurrentDirectory
    // 优先）→ 直接在隔离目录跑，无需 CopyScriptIntoIsolation。三探针分别钉住：
    // A 词表拦截、B 豁免缺失拦截、干净输入放行（负向对照，防因错误原因变绿）。
    new(
        Name: "config-policy 拒绝 groups 词表混用 ignore 词表（dependabot 两处 schema 不同）",
        Gate: "config-policy",
        ExpectExit: 1,
        MustContainInStdout: ".github/dependabot.yml",
        Setup: dir =>
        {
            var gh = Path.Combine(dir, ".github");
            Directory.CreateDirectory(gh);
            File.WriteAllText(Path.Combine(gh, "dependabot.yml"),
                "version: 2\nupdates:\n  - package-ecosystem: nuget\n    directory: \"/\"\n    schedule:\n      interval: weekly\n    labels:\n      - dependencies\n    groups:\n      bad:\n        patterns:\n          - \"*\"\n        update-types:\n          - version-update:semver-patch\n");
            // B 的载体文件必须合法——否则违规清单混入 B，"因 A 而红"的断言语义失真
            File.WriteAllText(Path.Combine(dir, "Directory.Build.props"), "<Project>\n</Project>\n");
            File.WriteAllText(Path.Combine(dir, "Directory.Build.targets"), "<Project>\n</Project>\n");
            return [".github/dependabot.yml", "Directory.Build.props", "Directory.Build.targets"];
        }),
    new(
        Name: "config-policy 拒绝无 IgnoreExitCode 且 Target 无 CI 跳过的 Exec",
        Gate: "config-policy",
        ExpectExit: 1,
        MustContainInStdout: "Directory.Build.targets",
        Setup: dir =>
        {
            var gh = Path.Combine(dir, ".github");
            Directory.CreateDirectory(gh);
            // A 的载体配置必须合法（labels/interval 齐备、无 ignore/groups）
            File.WriteAllText(Path.Combine(gh, "dependabot.yml"),
                "version: 2\nupdates:\n  - package-ecosystem: nuget\n    schedule:\n      interval: weekly\n    labels:\n      - dependencies\n");
            File.WriteAllText(Path.Combine(dir, "Directory.Build.props"), "<Project>\n</Project>\n");
            File.WriteAllText(Path.Combine(dir, "Directory.Build.targets"),
                "<Project>\n  <Target Name=\"Bad\" BeforeTargets=\"Build\">\n    <Exec Command=\"git config --local core.hooksPath .githooks\" />\n  </Target>\n</Project>\n");
            return [".github/dependabot.yml", "Directory.Build.props", "Directory.Build.targets"];
        }),
    new(
        Name: "config-policy 放行干净配置（负向对照）",
        Gate: "config-policy",
        ExpectExit: 0,
        MustContainInStdout: "PASS",
        Setup: dir =>
        {
            var gh = Path.Combine(dir, ".github");
            Directory.CreateDirectory(Path.Combine(gh, "workflows"));
            File.WriteAllText(Path.Combine(gh, "dependabot.yml"),
                "version: 2\nupdates:\n  - package-ecosystem: nuget\n    schedule:\n      interval: weekly\n    labels:\n      - dependencies\n    commit-message:\n      prefix: \"依赖\"\n");
            File.WriteAllText(Path.Combine(gh, "workflows", "ci.yml"),
                "jobs:\n  build:\n    steps:\n      - uses: actions/checkout@11d5960a326750d5838078e36cf38b85af677262 # v4.4.0\n");
            File.WriteAllText(Path.Combine(dir, "Directory.Build.props"), "<Project>\n</Project>\n");
            File.WriteAllText(Path.Combine(dir, "Directory.Build.targets"),
                "<Project>\n  <Target Name=\"ConfigureGitHooks\" Condition=\"'$(GITHUB_ACTIONS)' != 'true'\">\n    <Exec Command=\"git config --local core.hooksPath .githooks\" />\n  </Target>\n</Project>\n");
            return [".github/dependabot.yml", ".github/workflows/ci.yml", "Directory.Build.props", "Directory.Build.targets"];
        }),
    new(
        Name: "config-policy 拒绝可变标签 uses（Actions 供应链）",
        Gate: "config-policy",
        ExpectExit: 1,
        MustContainInStdout: "C1",
        Setup: dir =>
        {
            var gh = Path.Combine(dir, ".github");
            Directory.CreateDirectory(Path.Combine(gh, "workflows"));
            File.WriteAllText(Path.Combine(gh, "dependabot.yml"),
                "version: 2\nupdates:\n  - package-ecosystem: nuget\n    schedule:\n      interval: weekly\n    labels:\n      - dependencies\n");
            File.WriteAllText(Path.Combine(gh, "workflows", "bad.yml"),
                "jobs:\n  build:\n    steps:\n      - uses: actions/checkout@v4 # v4.4.0\n");
            File.WriteAllText(Path.Combine(dir, "Directory.Build.props"), "<Project>\n</Project>\n");
            File.WriteAllText(Path.Combine(dir, "Directory.Build.targets"), "<Project>\n</Project>\n");
            return [".github/dependabot.yml", ".github/workflows/bad.yml", "Directory.Build.props", "Directory.Build.targets"];
        }),
    new(
        Name: "config-policy 拒绝无平台标记的 Windows 专用 CI 依赖",
        Gate: "config-policy",
        ExpectExit: 1,
        MustContainInStdout: "ci/requirements-semgrep.txt",
        Setup: dir =>
        {
            // A/B/C 载体保持合法——违规必须来自 D，否则「因 D 而红」的断言语义失真
            var gh = Path.Combine(dir, ".github");
            Directory.CreateDirectory(gh);
            File.WriteAllText(Path.Combine(gh, "dependabot.yml"),
                "version: 2\nupdates:\n  - package-ecosystem: nuget\n    schedule:\n      interval: weekly\n    labels:\n      - dependencies\n");
            File.WriteAllText(Path.Combine(dir, "Directory.Build.props"), "<Project>\n</Project>\n");
            File.WriteAllText(Path.Combine(dir, "Directory.Build.targets"), "<Project>\n</Project>\n");
            var ci = Path.Combine(dir, "ci");
            Directory.CreateDirectory(ci);
            File.WriteAllText(Path.Combine(ci, "requirements-semgrep.txt"),
                "pywin32==311 \\\n    --hash=sha256:abc\n");
            return [".github/dependabot.yml", "Directory.Build.props", "Directory.Build.targets", "ci/requirements-semgrep.txt"];
        }),
    // ── license-policy 隔离探针（2026-09-25 增，裁决「所有引用的库必须是开源的许可」
    // 落成机械门禁的两极）。CWD 系门禁（FindRepoRootOrNull 以 Environment.CurrentDirectory
    // 优先向上找 PalDDD.slnx）→ 直接在隔离目录跑，无需 CopyScriptIntoIsolation。
    // 排序是语义的一部分：禁令判定排在 `dotnet list` **之前**——隔离夹具的 slnx 是
    // 空文件，`dotnet list` 在那里必然退化成还原失败（exit 1），先判禁令才能断言
    // 「这次拒绝来自许可策略」而不是「来自 I/O 失败」（否则正向探针假绿）。
    new(
        Name: "license-policy 拒绝禁令包（Verify.TUnit 33+ · SponsorCheck 商业门）",
        Gate: "license-policy",
        ExpectExit: 1,
        MustContainInStdout: "FAIL [禁令]",
        Setup: dir =>
        {
            File.WriteAllText(Path.Combine(dir, "Directory.Packages.props"),
                "<Project>\n  <ItemGroup>\n    <PackageVersion Include=\"Verify.TUnit\" Version=\"33.0.1\" />\n  </ItemGroup>\n</Project>\n");
            return ["Directory.Packages.props"];
        }),
    // 负向对照：防正向探针因「门禁对任何输入都失败」而变绿。夹具两处细节：
    // ① 空 slnx 换成合法空解决方案——否则 `dotnet list` 还原失败，门禁恒红；
    // ② 包取 Microsoft.Extensions.DependencyInjection 的**当前中央钉扎版本**（动态读
    //    Directory.Packages.props）并带显式版本——判定集非空、nuspec 可离线取证（restore
    //    后必在缓存），门禁才真跑通到判定结束。
    new(
        Name: "license-policy 放行白名单许可（负向对照）",
        Gate: "license-policy",
        ExpectExit: 0,
        MustContainInStdout: "全部通过",
        Setup: dir =>
        {
            var depVersion = ReadPinnedVersion(root, "Microsoft.Extensions.DependencyInjection");
            File.WriteAllText(Path.Combine(dir, "PalDDD.slnx"), "<Solution></Solution>\n");
            Directory.CreateDirectory(Path.Combine(dir, "lib"));
            File.WriteAllText(Path.Combine(dir, "lib", "Lib.csproj"),
                "<Project>\n  <ItemGroup>\n    <PackageReference Include=\"Microsoft.Extensions.DependencyInjection\" Version=\"" + depVersion + "\" />\n  </ItemGroup>\n</Project>\n");
            return ["PalDDD.slnx", "lib/Lib.csproj"];
        }),
    // ── count-audit 隔离探针（2026-09-25 增，2026-09-25 文档清扫实证「计数静默漂移
    // 只能靠 165 次人工工具调用发现」的机械防线）。CWD 系门禁（FindRepoRoot 以
    // Environment.CurrentDirectory 优先向上找 PalDDD.slnx）→ 直接在隔离目录跑，
    // 无需 CopyScriptIntoIsolation。正向钉「与推导不一致的声明必红且报出真值差」，
    // 负向对照钉「真值一致的声明放行」——防探针因「门禁对任何输入都失败」而变绿。
    // 夹具必须让 16 项推导全部 >0（fail-closed 语义下任一推导为 0 都会先红，
    // 正向探针就会因错误原因变绿），细节见 SetupCountAuditFixture 注释。
    new(
        Name: "count-audit 拒绝与推导不一致的计数声明（999 vs 1）",
        Gate: "count-audit",
        ExpectExit: 1,
        MustContainInStdout: "声明 999 vs 推导 1",
        Setup: dir => SetupCountAuditFixture(dir, injectFalseClaim: true)),
    new(
        Name: "count-audit 放行与推导一致的计数声明（负向对照）",
        Gate: "count-audit",
        ExpectExit: 0,
        MustContainInStdout: "PASS count-audit",
        Setup: dir => SetupCountAuditFixture(dir, injectFalseClaim: false)),
    // ── doc-truth 隔离探针（M1-10 增）：负向钉沉积区块必红，正向钉 --write 可修复。
    //    两探针共用最小真源夹具；复用 CWD 系仓库根定位，无需 CopyScriptIntoIsolation。
    new(
        Name: "doc-truth 拒绝与真源不一致的生成区块",
        Gate: "doc-truth",
        ExpectExit: 1,
        MustContainInStdout: "FAIL doc-truth",
        Setup: dir => SetupDocTruthFixture(dir)),
    new(
        Name: "doc-truth --write 修复过期区块并放行（负向对照）",
        Gate: "doc-truth",
        ExpectExit: 0,
        MustContainInStdout: "PASS doc-truth",
        ExtraArgs: "-- --write",
        Setup: dir => SetupDocTruthFixture(dir)),
    // ── quality-baseline 隔离探针（2026-10-18 审计 P1：新控制必须被证明会红）。
    // CWD 系（FindRepoRoot 向上找 PalDDD.slnx），用 --from-log 跳过真实构建；
    // 正例钉“超基线必红”，负向对照钉“等于基线放行”——不拿 selftest 冒充端到端。
    new(
        Name: "quality-baseline 拒绝超出基线的警告（1 vs 0）",
        Gate: "quality-baseline",
        ExpectExit: 1,
        MustContainInStdout: "FAIL 分析器警告",
        ExtraArgs: "-- --from-log warnings.log",
        Setup: dir =>
        {
            Directory.CreateDirectory(Path.Combine(dir, "scripts"));
            File.WriteAllText(Path.Combine(dir, "scripts", "quality-analyzer-baseline.txt"), "baseline=0\n");
            File.WriteAllText(Path.Combine(dir, "warnings.log"),
                "src/Probe.cs(1,1): warning MA0001: probe warning\n");
            return [];
        }),
    new(
        Name: "quality-baseline 放行等于基线的警告（负向对照）",
        Gate: "quality-baseline",
        ExpectExit: 0,
        MustContainInStdout: "PASS 分析器警告",
        ExtraArgs: "-- --from-log warnings.log",
        Setup: dir =>
        {
            Directory.CreateDirectory(Path.Combine(dir, "scripts"));
            File.WriteAllText(Path.Combine(dir, "scripts", "quality-analyzer-baseline.txt"), "baseline=0\n");
            File.WriteAllText(Path.Combine(dir, "warnings.log"), "Build succeeded.\n");
            return [];
        }),
    // ── review-freshness 隔离探针（2026-10-18 审计 P1：review 阻断必须被证明会红）。
    // 用 --today/--src-date 构造时间夹具，不依赖真实 git 历史。
    new(
        Name: "review-freshness 拒绝过期 metrics 且无豁免",
        Gate: "review-freshness",
        ExpectExit: 1,
        MustContainInStdout: "FAIL review 债",
        ExtraArgs: "-- --today 2026-10-18 --src-date 2026-10-01",
        Setup: dir =>
        {
            Directory.CreateDirectory(Path.Combine(dir, ".ai", "review"));
            File.WriteAllText(Path.Combine(dir, ".ai", "review", "metrics.md"),
                "| v91 | 2026-09-01 | 全量 |\n");
            return [];
        }),
    new(
        Name: "review-freshness 放行过期 metrics + 有效豁免",
        Gate: "review-freshness",
        ExpectExit: 0,
        MustContainInStdout: "有效豁免",
        ExtraArgs: "-- --today 2026-10-18 --src-date 2026-10-01",
        Setup: dir =>
        {
            Directory.CreateDirectory(Path.Combine(dir, ".ai", "review"));
            File.WriteAllText(Path.Combine(dir, ".ai", "review", "metrics.md"),
                "| v91 | 2026-09-01 | 全量 |\n");
            File.WriteAllText(Path.Combine(dir, ".ai", "review", "review-exemption.json"),
                "{\"owner\":\"probe\",\"expires\":\"2026-11-15\",\"reason\":\"probe\"}\n");
            return [];
        }),
    new(
        Name: "review-freshness 放行新鲜 metrics（负向对照）",
        Gate: "review-freshness",
        ExpectExit: 0,
        MustContainInStdout: "PASS review 新鲜度",
        ExtraArgs: "-- --today 2026-10-18 --src-date 2026-10-01",
        Setup: dir =>
        {
            Directory.CreateDirectory(Path.Combine(dir, ".ai", "review"));
            File.WriteAllText(Path.Combine(dir, ".ai", "review", "metrics.md"),
                "| v92 | 2026-10-18 | 维护轮 |\n");
            return [];
        }),
    new(
        Name: "review-freshness 维护轮新鲜但全量超 90 天阻断",
        Gate: "review-freshness",
        ExpectExit: 1,
        MustContainInStdout: "最近全量",
        ExtraArgs: "-- --today 2026-10-18 --src-date 2026-10-01",
        Setup: dir =>
        {
            Directory.CreateDirectory(Path.Combine(dir, ".ai", "review"));
            File.WriteAllText(Path.Combine(dir, ".ai", "review", "metrics.md"),
                "| v92 | 2026-10-18 | 质量系统维护轮 |\n| v91 | 2026-05-01 | 全仓运行 |\n");
            return [];
        }),
    // ── xml-guard / vuln-scan 隔离探针（2026-10-18 审计 P1：补齐旧有 PROBED '-'）。
    new(
        Name: "xml-guard 拒绝畸形 XML（bad.csproj）",
        Gate: "xml-guard",
        ExpectExit: 1,
        MustContainInStdout: "bad.csproj",
        Setup: dir =>
        {
            File.WriteAllText(Path.Combine(dir, "PalDDD.slnx"), "<Solution></Solution>\n");
            File.WriteAllText(Path.Combine(dir, "bad.csproj"), "<Project><\n");
            return ["PalDDD.slnx", "bad.csproj"];
        }),
    new(
        Name: "vuln-scan 拒绝含已知漏洞的 JSON",
        Gate: "vuln-scan",
        ExpectExit: 1,
        MustContainInStdout: "Foo@1.0.0",
        ExtraArgs: "vuln.json",
        Setup: dir =>
        {
            File.WriteAllText(Path.Combine(dir, "vuln.json"),
                "{\"projects\":[{\"frameworks\":[{\"framework\":\"net11.0\",\"topLevelPackages\":[{\"id\":\"Foo\",\"resolvedVersion\":\"1.0.0\",\"vulnerabilities\":[{\"severity\":2}]}]}]}]}\n");
            return [];
        }),
    new(
        Name: "test-change-guard 拒绝只改 test/ 的暂存集",
        Gate: "test-change-guard",
        ExpectExit: 1,
        MustContainInStdout: "FAIL 检测到",
        CommitBeforeRun: true,
        Setup: dir =>
        {
            var d = Path.Combine(dir, "test", "A.Tests");
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, "X.cs"), "// original\n");
            return ["test/A.Tests/X.cs"];
        },
        SetupAfterBase: dir =>
        {
            File.WriteAllText(Path.Combine(dir, "test", "A.Tests", "X.cs"), "// modified\n");
            return ["test/A.Tests/X.cs"];
        }),
    // ── new-skip-guard 隔离探针（2026-09-25 增，Pal 会话审计立法：Skip 修绿的静态拦截）。
    // CWD 系门禁（FindRepoRoot 以 cwd 向上找 PalDDD.slnx）→ 隔离目录直接跑。
    new(
        Name: "new-skip-guard 拒绝 test/** 新增 [Skip 标注（净增）",
        Gate: "new-skip-guard",
        ExpectExit: 1,
        MustContainInStdout: "FAIL 检测到 test/** 新增 Skip 标注",
        Setup: dir =>
        {
            var d = Path.Combine(dir, "test", "Fake.Tests");
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, "SkippedProbe.cs"),
                "[Skip(\"flaky 排查\")]\npublic class SkippedProbe { }\n");
            return ["test/Fake.Tests/SkippedProbe.cs"];
        }),
    new(
        Name: "new-skip-guard 放行无 Skip 的干净测试文件（负向对照）",
        Gate: "new-skip-guard",
        ExpectExit: 0,
        MustContainInStdout: "PASS",
        Setup: dir =>
        {
            var d = Path.Combine(dir, "test", "Fake.Tests");
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, "CleanProbe.cs"),
                "public class CleanProbe\n{\n    [Test]\n    public void Ok() { Assert.That(1).IsEqualTo(1); }\n}\n");
            return ["test/Fake.Tests/CleanProbe.cs"];
        }),
    // 对称判定探针：删 1 加 1（改 reason）= 净 0 必须放行——防「搬掩护」绕过：
    // 若判定只看新增不看删除，把 [Skip("a")] 改成 [Skip("b")] 会被误拦，反之
    // 若只看数量相等会被「删 1 加 3」洗白（selftest 已覆盖净增侧，此探针钉住放行侧）。
    // 基座文件须先落提交：RunProbe 对返回列表只 add 不 commit，无基座提交时
    // 暂存 diff 是全量新增（净 +1）而非修改（净 0），探针形态构造不出来。
    new(
        Name: "new-skip-guard 放行 reason 修改（删 1 加 1 净 0）",
        Gate: "new-skip-guard",
        ExpectExit: 0,
        MustContainInStdout: "PASS",
        Setup: dir =>
        {
            var d = Path.Combine(dir, "test", "Fake.Tests");
            Directory.CreateDirectory(d);
            var p = Path.Combine(d, "RenamedSkip.cs");
            File.WriteAllText(p, "[Skip(\"old reason\")]\npublic class RenamedSkip { }\n");
            RunGit(dir, "add -- test/Fake.Tests/RenamedSkip.cs");
            RunGit(dir, "commit -q -m skip-base");
            File.WriteAllText(p, "[Skip(\"new reason\")]\npublic class RenamedSkip { }\n");
            return ["test/Fake.Tests/RenamedSkip.cs"];
        }),
    // ── V31 隔离探针（2026-12-12 增）：AGENTS.md 行数预算。
    //    FindRepoRoot 要 PalDDD.slnx；V8 夹具补齐 9 个已登记模板以隔离 V8 噪声，
    //    使唯一失败面为 V31（探针退出码严格等于 1，不是「非零即可」）。
    new(
        Name: "verify-conventions 拒绝超预算 AGENTS.md（V31，2026-12-12 增）",
        Gate: "verify-conventions",
        ExpectExit: 1,
        MustContainInStdout: "V31",
        ExtraArgs: "--quick",
        CopyScriptIntoIsolation: true,
        Setup: dir =>
        {
            File.WriteAllText(Path.Combine(dir, "PalDDD.slnx"), "<Solution />\n");
            var promptDir = Path.Combine(dir, "src", "PalDDD.Prompts", ".pal", "prompts");
            Directory.CreateDirectory(promptDir);
            var requiredSections = new (string File, string[] Sections)[]
            {
                ("aggregate-root.prompt.md", ["角色", "框架约束", "必须遵守", "禁止", "输出格式"]),
                ("bounded-context.prompt.md", ["角色", "框架约束", "必须遵守", "禁止", "项目引用指南"]),
                ("command-handler.prompt.md", ["角色", "框架约束", "必须遵守", "禁止", "输出格式"]),
                ("domain-event.prompt.md", ["角色", "框架约束", "必须遵守", "禁止", "输出格式"]),
                ("projection-handler.prompt.md", ["角色", "框架约束", "必须遵守", "禁止", "输出格式"]),
                ("query-handler.prompt.md", ["角色", "框架约束", "必须遵守", "禁止", "输出格式"]),
                ("saga-orchestrator.prompt.md", ["角色", "框架约束", "必须遵守", "禁止", "输出格式"]),
                ("task-intake.prompt.md", ["角色", "档位判据", "必填字段", "验收断言", "断言清单的设计约束", "拒绝路径", "与既有体系的衔接"]),
                ("value-object.prompt.md", ["角色", "框架约束", "必须遵守", "禁止", "输出格式"]),
            };
            foreach (var (file, sections) in requiredSections)
                File.WriteAllText(Path.Combine(promptDir, file), string.Join("\n", sections.Select(s => "## " + s)) + "\n");
            File.WriteAllText(Path.Combine(dir, "AGENTS.md"), string.Join("\n", Enumerable.Repeat("rule", 151)) + "\n");
            return [];
        }),
    // ── declaration-guard / sql-comment-guard 隔离探针（2026-11-25 增，AGENTS.md §3 两条
    //    待办机械层转正）。两者均为 CWD 系门禁（FindRepoRoot 以 cwd 向上找 PalDDD.slnx）
    //    → 隔离目录直接跑。各自钉「坏输入必红」与「干净输入放行」两极。
    // declaration-guard 的红探针必须在 Setup 内先落基座提交：否则暂存 diff 是全量新增，
    // 不产生删除行，净删除恒 0（形态构造不出来，与 new-skip-guard 的 reason 探针同理）。
    new(
        Name: "declaration-guard 拒绝删除 src 声明注释（净删除且无决策文档）",
        Gate: "declaration-guard",
        ExpectExit: 1,
        MustContainInStdout: "FAIL 检测到 src/** 决策声明注释被删除",
        Setup: dir =>
        {
            var d = Path.Combine(dir, "src", "A");
            Directory.CreateDirectory(d);
            var p = Path.Combine(d, "B.cs");
            File.WriteAllText(p,
                "public static class B\n{\n    // P定案：浅拷贝共享是有意取舍\n    public static void M() { }\n}\n");
            RunGit(dir, "add -- src/A/B.cs");
            RunGit(dir, "commit -q -m decl-base");
            File.WriteAllText(p, "public static class B\n{\n    public static void M() { }\n}\n");
            return ["src/A/B.cs"];
        }),
    new(
        Name: "declaration-guard 放行无声明字样的新增文件（负向对照）",
        Gate: "declaration-guard",
        ExpectExit: 0,
        MustContainInStdout: "PASS",
        Setup: dir =>
        {
            var d = Path.Combine(dir, "src", "A");
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, "Clean.cs"),
                "public static class Clean\n{\n    // 普通实现说明，无决策声明字样\n    public static void M() { }\n}\n");
            return ["src/A/Clean.cs"];
        }),
    new(
        Name: "sql-comment-guard 拒绝 SQL 字面量内嵌 -- 注释",
        Gate: "sql-comment-guard",
        ExpectExit: 1,
        MustContainInStdout: "FAIL 检测到",
        Setup: dir =>
        {
            var d = Path.Combine(dir, "src", "A");
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, "Sql.cs"),
                "internal static class Sql\n{\n    internal const string Q = \"SELECT 1 FROM t WHERE a = 1 -- 备注\";\n}\n");
            return ["src/A/Sql.cs"];
        }),
    new(
        Name: "sql-comment-guard 放行干净 SQL 字面量（负向对照）",
        Gate: "sql-comment-guard",
        ExpectExit: 0,
        MustContainInStdout: "PASS 扫描",
        Setup: dir =>
        {
            var d = Path.Combine(dir, "src", "A");
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, "SqlClean.cs"),
                "internal static class SqlClean\n{\n    internal const string Q = \"SELECT 1 FROM t WHERE a = @a\";\n}\n");
            return ["src/A/SqlClean.cs"];
        }),
    // ── perf-registry-check 隔离探针（2026-10-23）：注册表覆盖门禁的两极。
    // --from-flat + --skip-cases 让探针不依赖真实 bench 工程与 Params 源文件；
    // 正向钉「完整注册表放行」，负向钉「漏注册类必红」。
    new(
        Name: "perf-registry-check 放行完整注册表（负向对照）",
        Gate: "perf-registry-check",
        ExpectExit: 0,
        MustContainInStdout: "PASS perf-registry-check",
        ExtraArgs: "-- --from-flat bench/flat.txt --skip-cases",
        Setup: dir => SetupPerfRegistryFixture(dir, removeCoreLane: false)),
    new(
        Name: "perf-registry-check 拒绝漏注册类",
        Gate: "perf-registry-check",
        ExpectExit: 1,
        MustContainInStdout: "不在任何车道",
        ExtraArgs: "-- --from-flat bench/flat.txt --skip-cases",
        Setup: dir => SetupPerfRegistryFixture(dir, removeCoreLane: true)),

    // 2026-10-26 增：changelog-check 接线 release.yml（pack 前阻断）后的两极探针。
    // CWD 系门禁（读 CWD 的 CHANGELOG.md + Directory.Build.props，无 CallerFilePath），
    // 直接在隔离目录构造夹具即可，无需 CopyScriptIntoIsolation。
    new(
        Name: "changelog-check 拒绝目标版本对账失配（C6）",
        Gate: "changelog-check",
        ExpectExit: 1,
        MustContainInStdout: "FAIL C6",
        Setup: dir =>
        {
            // props 宣告 9.9.9，CHANGELOG 顶部已发布段却是 [9.8.0]——release.yml 从
            // tag 剥 v 传入目标版本时，此形态即「发布段缺失/未转正」，必须在 pack 前转红。
            File.WriteAllText(Path.Combine(dir, "Directory.Build.props"),
                "<Project><PropertyGroup><VersionPrefix>9.9.9</VersionPrefix><VersionSuffix></VersionSuffix></PropertyGroup></Project>\n");
            File.WriteAllText(Path.Combine(dir, "CHANGELOG.md"),
                "# PalDDD 变更日志\n\n## [Unreleased]\n\n- 累积中\n\n## [9.8.0] — 2026-01-01\n\n### Added 新增\n\n- 上一版条目\n");
            return ["Directory.Build.props", "CHANGELOG.md"];
        }),
    new(
        Name: "changelog-check 放行干净 CHANGELOG（负向对照）",
        Gate: "changelog-check",
        ExpectExit: 0,
        MustContainInStdout: "PASS C6",
        Setup: dir =>
        {
            File.WriteAllText(Path.Combine(dir, "Directory.Build.props"),
                "<Project><PropertyGroup><VersionPrefix>9.9.9</VersionPrefix><VersionSuffix></VersionSuffix></PropertyGroup></Project>\n");
            File.WriteAllText(Path.Combine(dir, "CHANGELOG.md"),
                "# PalDDD 变更日志\n\n## [Unreleased]\n\n- 累积中\n\n## [9.9.9] — 2026-01-02\n\n### Added 新增\n\n- 新条目\n");
            return ["Directory.Build.props", "CHANGELOG.md"];
        }),
    // ── release-notes 隔离探针（2026-11-25 增，发布说明单源派生）：两极。CWD 系门禁
    //    （FindRepoRoot 以 cwd 向上找 PalDDD.slnx）→ 隔离目录直接跑，--check 校验形态。
    new(
        Name: "release-notes 拒绝缺头条或短标题的版本段",
        Gate: "release-notes",
        ExpectExit: 1,
        MustContainInStdout: "FAIL Release notes",
        ExtraArgs: "unreleased --check",
        Setup: dir =>
        {
            File.WriteAllText(Path.Combine(dir, "CHANGELOG.md"),
                "# PalDDD 变更日志\n\n## [Unreleased]\n\n### 变更要点\n\n- 一条没有短标题的旧格式条目\n");
            return ["CHANGELOG.md"];
        }),
    new(
        Name: "release-notes 放行头条与短标题齐全的版本段（负向对照）",
        Gate: "release-notes",
        ExpectExit: 0,
        MustContainInStdout: "PASS Release notes 校验通过",
        ExtraArgs: "unreleased --check",
        Setup: dir =>
        {
            File.WriteAllText(Path.Combine(dir, "CHANGELOG.md"),
                "# PalDDD 变更日志\n\n## [Unreleased]\n\n本版一句话概述。\n\n### 变更要点\n\n- **短标题**：细节内容\n");
            return ["CHANGELOG.md"];
        }),
    // ── aot-matrix 隔离探针（2026-12-14 T3-10 增）：两极。T3-10 验收「注入不支持包
    //    引用即红」的直接机械证据；负向夹具在元包注入 Kafka 引用，正向夹具同构但不注入。
    new(
        Name: "aot-matrix 拒绝元包注入不支持 AOT 的包引用",
        Gate: "aot-matrix",
        ExpectExit: 1,
        MustContainInStdout: "PalDDD.Messaging.Kafka",
        Setup: dir => SetupAotMatrixFixture(dir, injectUnsupportedReference: true)),
    new(
        Name: "aot-matrix 放行矩阵与元包一致的干净夹具（负向对照）",
        Gate: "aot-matrix",
        ExpectExit: 0,
        MustContainInStdout: "PASS aot-matrix",
        Setup: dir => SetupAotMatrixFixture(dir, injectUnsupportedReference: false)),
};

// aot-matrix 探针夹具：最小矩阵 + 三个项目（元包 / 支持包 / 不支持包）。
// 负向形态：元包额外引用 Kafka，gate 必须报「非 aggregate」并点名 Kafka。
static string[] SetupAotMatrixFixture(string dir, bool injectUnsupportedReference)
{
    var files = new List<string>();

    void Put(string relativePath, string content)
    {
        var path = Path.Combine(dir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        files.Add(relativePath);
    }

    Put("docs/aot-matrix.json",
        """
        {
          "schemaVersion": 1,
          "metapackage": "src/PalDDD.Aot/PalDDD.Aot.csproj",
          "packages": [
            {"project":"PalDDD.Aot","status":"metapackage","declaration":"inherit","routeA":true,"aggregate":false,"reason":"probe"},
            {"project":"PalDDD.Core","status":"supported","declaration":"inherit","routeA":true,"aggregate":true,"reason":"probe"},
            {"project":"PalDDD.Messaging.Kafka","status":"unsupported","declaration":"false","routeA":false,"aggregate":false,"reason":"probe"}
          ]
        }
        """);
    Put("src/PalDDD.Core/PalDDD.Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>\n");
    Put("src/PalDDD.Messaging.Kafka/PalDDD.Messaging.Kafka.csproj",
        "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><IsAotCompatible>false</IsAotCompatible></PropertyGroup></Project>\n");
    var unsupportedReference = injectUnsupportedReference
        ? "    <ProjectReference Include=\"..\\PalDDD.Messaging.Kafka\\PalDDD.Messaging.Kafka.csproj\" />\n"
        : string.Empty;
    Put("src/PalDDD.Aot/PalDDD.Aot.csproj",
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n"
        + "    <ProjectReference Include=\"..\\PalDDD.Core\\PalDDD.Core.csproj\" />\n"
        + unsupportedReference
        + "  </ItemGroup>\n</Project>\n");
    return [.. files];
}

// perf-registry-check 探针夹具：最小注册表 + 平坦清单。负向夹具删掉核心车道并把
// strict 车道的 classes 清空，使类 A 不在任何车道（full 也随之漏跑 A）。
static string[] SetupPerfRegistryFixture(string dir, bool removeCoreLane)
{
    Directory.CreateDirectory(Path.Combine(dir, "bench"));
    var coreLane = removeCoreLane
        ? ""
        : """
            {"name":"a","flag":"a","profiles":["standard","full"],"mode":"alloc","timeoutMinutes":10,"expectedSeconds":10,"classes":["A"]},
          """;
    var strictClasses = removeCoreLane ? "[]" : """["A"]""";
    File.WriteAllText(Path.Combine(dir, "bench", "bench-registry.json"),
        $$$"""
        {
          "version": 1,
          "targetsSeconds": {"gate":10,"standard":100,"full":200,"remoteSmoke":100,"remoteFull":200,"strict":100},
          "modes": {"alloc":{"warmup":2,"iterations":3,"launch":1,"timing":"none"}},
          "lanes": [
            {"name":"smoke","flag":"smoke","profiles":["gate","standard","full"],"mode":"n/a","timeoutMinutes":5,"expectedSeconds":1,"classes":[]},
            {{{coreLane}}}
            {"name":"r","flag":"r","profiles":["remote-full"],"mode":"alloc","timeoutMinutes":10,"expectedSeconds":10,"remote":true,"classes":["R"]},
            {"name":"rs","flag":"rs","profiles":["remote-smoke"],"mode":"alloc","timeoutMinutes":10,"expectedSeconds":10,"remote":true,"filter":["M2"],"classes":["R"]},
            {"name":"s","flag":"s","profiles":["strict"],"mode":"alloc","timeoutMinutes":10,"expectedSeconds":10,"classes":{{{strictClasses}}}}
          ]
        }
        """);
    File.WriteAllText(Path.Combine(dir, "bench", "flat.txt"),
        "PalDDD.Benchmarks.A.M1\nPalDDD.Benchmarks.R.M2\n");
    return ["bench/bench-registry.json", "bench/flat.txt"];
}

// count-audit 探针夹具：最小可推导仓库（16 项推导全部 >0 才会走到声明扫描）。
// 关键构造：① App.csproj 无 IsPackable=false → 可打包包数 = 1，README 里 999
// 个包的假声明对之失实；② App.Tests.csproj 带 IsPackable=false → 不污染可打包包数；
// ③ PalDiagnostics.cs 含注释行 Meter.CreateCounter<（考注释过滤）+ 真行 +
// 四前缀引号 ID；④ pitfalls.md 一行粗体 ID（一至九章）+ 一行 PALORM-*（第十章）；
// ⑤ ArchitectureBoundaryTests.cs 一处 await Assert.That；⑥ 负向 README 用与真值
// 一致的声明（1 个包）——同时把「扫描面零声明」的 fail-closed 排除在外。
static string[] SetupDocTruthFixture(string dir)
{
    var staged = new List<string>();

    void Put(string rel, string content)
    {
        var path = Path.Combine(dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        staged.Add(rel);
    }

    Put("Directory.Build.props",
        "<Project>\n  <PropertyGroup>\n    <VersionPrefix>1.0.0</VersionPrefix>\n  </PropertyGroup>\n</Project>\n");
    Put("src/Probe/Probe.csproj",
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net11.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n");
    Put("test/Probe.Tests/Probe.Tests.csproj",
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net11.0</TargetFramework>\n    <IsPackable>false</IsPackable>\n  </PropertyGroup>\n</Project>\n");
    Put("src/Probe/Sources.cs", "internal static class Sources { public const string Diag = \"PDDD001\"; }\n");
    Put("src/Probe/PalDiagnostics.cs",
        "using System.Diagnostics;\n"
        + "using System.Diagnostics.Metrics;\n"
        + "internal static class PalDiagnostics\n{\n"
        + "    public static readonly Counter<long> C = Meter.CreateCounter<long>(\"probe\");\n"
        + "    public static Activity? StartProbe() => null;\n"
        + "}\n");
    Put("docs/decisions/001-fixture.md", "# fixture ADR\n");
    Put("docs/aot-matrix.json",
        "{\n  \"schemaVersion\": 1,\n  \"packages\": [\n"
        + "    {\"project\": \"Probe\", \"status\": \"supported\", \"declaration\": \"inherit\", \"aggregate\": true}\n"
        + "  ]\n}\n");
    void Marked(string rel, string body)
    {
        Put(rel, body);
    }

    const string todo = "TODO stale";
    Marked("README.md",
        "# Probe\n\n<!-- doc-truth:begin nuget-badge -->\n" + todo + "\n<!-- doc-truth:end nuget-badge -->\n\n"
        + "<!-- doc-truth:begin overview -->\n" + todo + "\n<!-- doc-truth:end overview -->\n");
    Marked("README.en.md",
        "# Probe\n\n<!-- doc-truth:begin nuget-badge -->\n" + todo + "\n<!-- doc-truth:end nuget-badge -->\n\n"
        + "<!-- doc-truth:begin overview -->\n" + todo + "\n<!-- doc-truth:end overview -->\n");
    Marked("docs/features.md",
        "# Features\n\n<!-- doc-truth:begin counts -->\n" + todo + "\n<!-- doc-truth:end counts -->\n");
    Marked("docs/aot.md",
        "# AOT\n\n<!-- doc-truth:begin matrix-summary -->\n" + todo + "\n<!-- doc-truth:end matrix-summary -->\n");
    Marked("docs/release.md",
        "# Release\n\n<!-- doc-truth:begin package-table -->\n" + todo + "\n<!-- doc-truth:end package-table -->\n");
    return [.. staged];
}

static string[] SetupCountAuditFixture(string dir, bool injectFalseClaim)
{
    var staged = new List<string>();

    void Put(string rel, string content)
    {
        var path = Path.Combine(dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        staged.Add(rel);
    }

    Put("src/App/App.csproj",
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net11.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n");
    Put("test/App.Tests/App.Tests.csproj",
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net11.0</TargetFramework>\n    <IsPackable>false</IsPackable>\n  </PropertyGroup>\n</Project>\n");
    Put("src/App/.pal/prompts/a.prompt.md", "# Prompt\n");
    Put("src/App/PalDiagnostics.cs",
        "using System.Diagnostics.Metrics;\n"
        + "internal static class PalDiagnostics\n"
        + "{\n"
        + "    /// <summary>见 <c>Meter.CreateCounter</c> 文档</summary>\n"
        + "    public static readonly Counter<long> C = Meter.CreateCounter<long>(\"probe\");\n"
        + "    public static Activity? StartFoo() => null;\n"
        + "    private const string A = \"PDDD001\";\n"
        + "    private const string B = \"PALID001\";\n"
        + "    private const string C = \"PALMSG001\";\n"
        + "    private const string D = \"PALENUM001\";\n"
        + "}\n");
    Put("docs/decisions/001-fixture.md", "# 夹具 ADR\n");
    Put("docs/pitfalls.md", "# 夹具踩坑\n\n| # | x |\n|---|---|\n| **E1** | 行 |\n| PALORM-SG1 | 行 |\n");
    Put("test/App.Tests/ArchitectureBoundaryTests.cs",
        "internal sealed class ArchitectureBoundaryTests\n{\n    public async System.Threading.Tasks.Task Fixture()\n    {\n        await Assert.That(true);\n    }\n}\n");
    Put("README.md", injectFalseClaim
        ? "# 夹具\n\n本库以 999 个独立 NuGet 包发布。\n"
        : "# 夹具\n\n本库以 1 个独立 NuGet 包发布。\n");
    return [.. staged];
}

var probeFails = 0;

// 双向对齐断言（2026-09-14 补反向——本守卫开发时实际踩到该缺口）：
// 正向：探针列表的 Gate 必须都在 probedGates 内（防探针测了未登记的门禁）。
// 反向：probedGates 每项**必须被至少一个探针覆盖**——只登记不写探针时，
// 矩阵 PROBED 列显示 yes 而实际从未探测（假绿）。中间态实证：加
// 某门禁登记到 probedGates 后忘插探针，矩阵不报错且 PROBED=yes。
var drift = probes.Select(p => p.Gate).Distinct().Where(g => !probedGates.Contains(g, StringComparer.Ordinal)).ToList();
if (drift.Count > 0)
{
    Console.Error.WriteLine($"ERROR: 探针所测门禁未登记进 probedGates：{string.Join(", ", drift)}——矩阵 PROBED 列会失真");
    return 2;
}
var uncovered = probedGates.Where(g => !probes.Any(p => p.Gate == g)).ToList();
if (uncovered.Count > 0)
{
    Console.Error.WriteLine($"ERROR: probedGates 中以下门禁无对应探针：{string.Join(", ", uncovered)}——PROBED 列将假绿（登记了但从未探测）");
    return 2;
}

// T-34（2026-09-22）：已探针门禁必须声明覆盖形态——未声明即 ERROR（新增探针无法绕过）。
var undeclaredForms = probedGates.Where(g => !gateForms.ContainsKey(g)).ToList();
if (undeclaredForms.Count > 0)
{
    Console.Error.WriteLine($"ERROR: 以下已探针门禁未在 gateForms 声明覆盖形态：{string.Join(", ", undeclaredForms)}——加门禁 ≠ 加覆盖面，声明覆盖形态即声明不覆盖什么");
    return 2;
}

Console.WriteLine();
Console.WriteLine("=== 门禁覆盖形态声明（T-34）===");
foreach (var g in probedGates.OrderBy(x => x, StringComparer.Ordinal))
    Console.WriteLine($"  {g,-22} {gateForms[g]}");

foreach (var probe in probes)
{
    var (ok, detail) = RunProbe(root, probe);
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} PROBE {probe.Name}{(ok ? "" : " —— " + detail)}");
    if (!ok) probeFails++;
}

Console.WriteLine();
Console.WriteLine($"探针 {probes.Count} 项：通过 {probes.Count - probeFails} · 失败 {probeFails}");
if (probeFails > 0)
{
    Console.Error.WriteLine("FAIL 有门禁未拒绝已知坏输入——该门禁当前不可信，修复前不得依赖其输出。");
    return 1;
}

Console.WriteLine("PASS 全部探针通过：被探测门禁已证明能拒绝坏输入。");
Console.WriteLine($"注意：矩阵中 PROBED 为 '-' 的门禁可信度仍未验证（本次仅探测 {probedGates.Length} 个）。加探针＝向 probes 列表追加一条并登记 probedGates。");
return matrixExit;

// ══════════════ 探针执行 ══════════════

static (bool Ok, string Detail) RunProbe(string repoRoot, Probe probe)
{
    var gatePath = Path.Combine(repoRoot, "scripts", probe.Gate + ".cs");
    if (!File.Exists(gatePath)) return (false, $"门禁脚本不存在：{probe.Gate}.cs");

    var tmp = Path.Combine(Path.GetTempPath(), "gate-audit-" + Guid.NewGuid().ToString("N"));
    try
    {
        Directory.CreateDirectory(tmp);
        // 仓库根定位锚（FindRepoRoot 向上找 PalDDD.slnx）
        File.WriteAllText(Path.Combine(tmp, "PalDDD.slnx"), "");
        // 第二道保险：runfile 构建产物不得入索引
        File.WriteAllText(Path.Combine(tmp, ".gitignore"), "dotnet/\nbin/\nobj/\n");

        RunGit(tmp, "init -q");
        RunGit(tmp, "config user.email probe@gate-audit.local");
        RunGit(tmp, "config user.name gate-audit");

        var staged = probe.Setup(tmp);
        // 显式暂存——绝不用 `git add -A`（见文件头隔离纪律）
        // CommitBeforeRun 的探针（G23 已提交路径）例外：Setup 注入文件必须等基座提交后
        // 再单独提交，才能构造「最后一次提交只改该文件」的形态——混进基座会让 gate 的
        // HEAD~1..HEAD 树差里同时出现 slnx/.gitignore/gate.cs 复制件，虽不直接破坏判定，
        // 但"事件只发生在最后一次提交"的语义不纯（旧口径只查 HEAD~1..HEAD，混入即失真）。
        if (!probe.CommitBeforeRun)
            foreach (var f in staged) RunGit(tmp, $"add -- {f}");
        // 仓库根锚默认入索引；SkipSlnxStaging 的探针（如 secret-scan 空输入）需要
        // 可扫描集为空——自 2026-09-20 起 .slnx 已进入 secret-scan 扫描面，不跳过
        // 则该探针的可扫描集恒非 1，"零可扫描文件"场景无法构造。
        if (!probe.SkipSlnxStaging)
        {
            RunGit(tmp, "add -- PalDDD.slnx");
            // T-05（2026-09-22）：夹具写入的 .gitignore 也必须入索引——否则它自己就是
            // "未跟踪 1"，使 gate 的 G22 在**干净输入**下也变红：负向对照恒失败，更糟的是
            // 正向探针（注入未跟踪文件）会因错误原因变绿。实测即此形态（stdout 尾部
            // "外仓有未提交改动（未暂存 0 + 未跟踪 1）" 在无注入时同样出现）。
            RunGit(tmp, "add -- .gitignore");
        }

        // T-05（2026-09-22）：CallerFilePath 系门禁（gate / tech-debt / doc-consistency /
        // test-gate）用**源文件位置**向上找仓库根，与 cwd 无关——直接跑会扫到脚本所在的
        // 真实仓库，注入被完全忽略（实测：在隔离目录注入未跟踪文件与 TODO 注释，三门禁仍全绿）。
        // 把脚本复制进隔离目录再跑，CallerFilePath 即解析到隔离目录。复制件必须进基座提交：
        // 否则它自己就是"未跟踪文件"，会让 gate 的 G22 探针因错误原因变红。
        var effectiveGatePath = gatePath;
        if (probe.CopyScriptIntoIsolation)
        {
            effectiveGatePath = Path.Combine(tmp, Path.GetFileName(gatePath));
            File.Copy(gatePath, effectiveGatePath, overwrite: true);
            RunGit(tmp, $"add -- {Path.GetFileName(gatePath)}");
        }

        // CommitBeforeRun（2026-09-25 增，服务 G23 已提交路径探针）：先把基座（slnx +
        // .gitignore + gate.cs 复制件）落成提交1，再把 Setup 注入文件单独提交为提交2
        // ——gate 的「暂存优先」口径会把任何未提交暂存项当变更集，注入文件若留在暂存集，
        // gate 判定的是暂存内容而不是提交历史；两次提交则保证 HEAD~1..HEAD 树差里
        // **只有**注入文件（"事件只发生在最后一次提交"）。提交身份已在上方 config 配好。
        if (probe.CommitBeforeRun)
        {
            RunGit(tmp, "commit -q -m fixture-base");
            foreach (var f in staged) RunGit(tmp, $"add -- {f}");
            if (staged.Length > 0) RunGit(tmp, "commit -q -m fixture-change");
        }

        // SetupAfterBase（2026-10-18 增，服务 git 暂存态门禁）：在基座/夹具提交后
        // 再修改并暂存文件，构造「已提交文件被暂存修改」形态（test-change-guard 的 M 态）。
        if (probe.SetupAfterBase is not null)
            foreach (var f in probe.SetupAfterBase(tmp)) RunGit(tmp, $"add -- {f}");

        var (exitCode, stdout) = RunGate(effectiveGatePath, tmp, probe.ExtraArgs);

        if (exitCode != probe.ExpectExit)
            return (false, $"退出码 {exitCode} ≠ 期望 {probe.ExpectExit}｜stdout 尾部：{Tail(stdout, 320)}");
        if (!stdout.Contains(probe.MustContainInStdout, StringComparison.Ordinal))
            return (false, $"输出未含「{probe.MustContainInStdout}」——探针可能未真正扫到注入文件｜stdout 尾部：{Tail(stdout, 320)}");

        return (true, "");
    }
    catch (Exception ex)
    {
        return (false, $"探针异常：{ex.GetType().Name} {ex.Message}");
    }
    finally
    {
        try { if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true); } catch { /* 清理失败不掩盖探针结论 */ }
    }
}

// 探针失败时的输出尾部（截断显示）——只报"退出码不符"无法定位门禁为何变红。
static string Tail(string text, int max)
{
    var trimmed = text.Replace("\r", "").TrimEnd();
    return trimmed.Length <= max ? trimmed : "…" + trimmed[^max..];
}

static (int ExitCode, string Stdout) RunGate(string gatePath, string workingDir, string? extraArgs = null)
{
    var psi = new ProcessStartInfo("dotnet", $"run \"{gatePath}\" {extraArgs}".TrimEnd())
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
        UseShellExecute = false,
        WorkingDirectory = workingDir,
    };
    using var p = Process.Start(psi)!;
    var outText = p.StandardOutput.ReadToEnd();
    var errText = p.StandardError.ReadToEnd();
    p.WaitForExit();
    return (p.ExitCode, outText + errText);
}

static void RunGit(string workingDir, string arguments)
{
    var psi = new ProcessStartInfo("git", arguments)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        WorkingDirectory = workingDir,
    };
    using var p = Process.Start(psi)!;
    p.StandardOutput.ReadToEnd();
    p.StandardError.ReadToEnd();
    p.WaitForExit();
}

// ══════════════ 静态判定 ══════════════

// 接线集合：.githooks/* 与 .github/workflows/* 中出现的脚本名。
// 采用「名字出现即视为接线」的宽松口径——CI 的门禁循环用变量插值
// （for g in encoding-gate doc-consistency ...）无法用字面路径匹配，
// 收紧口径反而会漏判真实接线。
// 2026-10-08 增补扫描源两个 hook 真身（scripts/hook-pre-*.cs）：hook 判定层迁入
// scripts/ 后，.githooks 只剩 3 行启动器（仅引用 hook-pre-commit 一个名字）——
// guard/verify-ai 等门禁的接线点变为 hook 真身的 RunGate 调用，不补扫它们会使
// 这些门禁全部误落 REVIEW 桶（迁移当日实测）。口径限定 hook 真身两个文件而非
// 全部 scripts/*.cs 互扫——脚本间任意提及算接线会污染 TOOL 桶（首版实测 40/40
// 全 WIRED，manualTools 语义尽失）。
static HashSet<string> CollectWiredNames(string repoRoot)
{
    var names = new HashSet<string>(StringComparer.Ordinal);
    var files = new List<string>();

    var hooksDir = Path.Combine(repoRoot, ".githooks");
    if (Directory.Exists(hooksDir)) files.AddRange(Directory.GetFiles(hooksDir));

    var wfDir = Path.Combine(repoRoot, ".github", "workflows");
    if (Directory.Exists(wfDir)) files.AddRange(Directory.GetFiles(wfDir, "*.yml"));

    var scriptsDir = Path.Combine(repoRoot, "scripts");
    foreach (var hookReal in (string[])["hook-pre-commit.cs", "hook-pre-push.cs"])
    {
        var p = Path.Combine(scriptsDir, hookReal);
        if (File.Exists(p)) files.Add(p);
    }

    var scripts = Directory.GetFiles(Path.Combine(repoRoot, "scripts"), "*.cs")
        .Select(Path.GetFileNameWithoutExtension)
        .Where(n => n is not null)
        .Select(n => n!);

    var corpus = new StringBuilder();
    foreach (var f in files)
    {
        try { corpus.AppendLine(File.ReadAllText(f, new UTF8Encoding(false, false))); }
        catch (IOException) { /* 不可读文件跳过 */ }
    }
    var text = corpus.ToString();

    foreach (var s in scripts)
    {
        // F-04（2026-09-21，审计 H1）：原实现用全文 `text.Contains(s)` 子串匹配——
        // **注释里提到名字即判接线**。实证：gate-audit 自身仅因 ci.yml 一句注释
        // （原文写"TOOL 手工调用"）即显示 WIRED=yes，矩阵结论与它读取的注释自相矛盾。
        // 现按行剥离注释后匹配三种可执行形态：
        //   ① `dotnet run scripts/<name>.cs`（含引号/--project/-- 参数变体）
        //   ② 循环变量展开：`for x in a b c; do ... dotnet run "scripts/$x.cs"`
        //      （ci.yml 的五门禁循环即此形态——名字以循环项出现，非字面调用）
        //   ③ 钩子中的 `dotnet run scripts/<name>.cs`
        if (AppearsAsExecutableInvocation(text, s)) names.Add(s);
    }

    return names;
}

// F-04：判定脚本名是否以"可执行调用"形态出现（剥离注释后）。
// 匹配形态：① `dotnet run scripts/<name>.cs`（可含引号、--project、-- 分隔的参数）；
// ② 循环变量展开（`for x in a b c` 中名字作为循环项，配合 `dotnet run "scripts/$x.cs"`）；
// ③ 钩子中的 `dotnet run scripts/<name>.cs`。裸名字提及（注释/文档）不算。
static bool AppearsAsExecutableInvocation(string text, string scriptName)
{
    foreach (var rawLine in text.Split('\n'))
    {
        var line = rawLine.TrimEnd('\r');
        // 剥离整行注释
        if (line.TrimStart().StartsWith('#')) continue;
        // 剥离行尾注释（YAML/hook 注释均为 `#`；本仓 CI 无把 `#` 写进字符串的用法，
        // 误剥的后果只是漏判接线，方向安全）
        var commentIdx = line.IndexOf(" #", StringComparison.Ordinal);
        if (commentIdx >= 0) line = line[..commentIdx];

        // 形态①③：dotnet run 直调
        if (line.Contains("dotnet", StringComparison.Ordinal)
            && line.Contains("run", StringComparison.Ordinal)
            && (line.Contains($"scripts/{scriptName}.cs", StringComparison.Ordinal)
                || line.Contains($"scripts\\{scriptName}.cs", StringComparison.Ordinal)
                || HasBareScriptRef(line, scriptName)))
        {
            return true;
        }

        // 形态④（2026-10-08）：C# 编排真身内的调用参数——RunGate("scripts/<name>.cs", …)。
        // hook 判定层迁入 scripts/hook-pre-commit.cs 后，门禁接线点从 bash 的
        // `dotnet run scripts/x.cs` 变为该形态；引号+左括号边界，注释行已剥除不误配。
        if (line.Contains($"(\"scripts/{scriptName}.cs\"", StringComparison.Ordinal)
            || line.Contains($"(\"scripts\\{scriptName}.cs\"", StringComparison.Ordinal))
        {
            return true;
        }

        // 形态②：循环项（`for ai_gate_cs in encoding-gate tech-debt test-gate;`）
        if (line.Contains(" in ", StringComparison.Ordinal) && line.Contains(';'))
        {
            var afterIn = line[(line.IndexOf(" in ", StringComparison.Ordinal) + 4)..];
            var items = afterIn.Split(' ', '\t', StringSplitOptions.RemoveEmptyEntries);
            foreach (var item in items)
            {
                var clean = item.Trim().TrimEnd(';', '"', '\'');
                if (clean == scriptName) return true;
            }
        }
    }
    return false;
}

// T-36（2026-09-22）：裸引用边界判定。F-04 的第三子句原为 `line.Contains($"{scriptName}.cs")`，
// **无边界** ⇒ `encoding-gate.cs` 会把 `gate` 判为已接线（实测：死分支删除后 `gate` 仍显示
// WIRED=yes，唯一来源是 pre-commit 的 encoding-gate 行——检测假接线的工具自身有假接线）。
// 改为要求名字前一个字符不是标识符字符（字母/数字/下划线/连字符）。
static bool HasBareScriptRef(string line, string scriptName)
{
    var needle = scriptName + ".cs";
    var idx = 0;
    while ((idx = line.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
    {
        if (idx == 0) return true;
        var prev = line[idx - 1];
        if (!char.IsLetterOrDigit(prev) && prev != '_' && prev != '-') return true;
        idx += needle.Length;
    }
    return false;
}

// 自证能力：脚本是否处理 --selftest（约定式自测入口）
static bool HasSelfVerification(string gateSource) =>
    gateSource.Contains("--selftest", StringComparison.Ordinal);

// 矩阵判定（纯函数，供 --selftest 覆盖）：接线优先于分类——已接线者只看自证；
// 未接线者按「是否按设计手工调用」分工具/缺口/未归类三态。未归类单列而不并入
// 工具，使新脚本必须被显式归类（不放过新增项）。
static string ClassifyVerdict(bool wired, bool selfTest, bool isTool, bool isIntendedWire) =>
    wired
        ? (selfTest ? "OK" : "UNVERIFIED 已接线但无自证")
        : isTool ? "TOOL 手工调用（按设计）"
        : isIntendedWire ? "UNWIRED-GATE 应接线未接（缺口）"
        : "REVIEW 未接线且未归类（须归入 TOOL 或 UNWIRED-GATE）";

static string FindRepoRoot()
{
    foreach (var start in (string?[])[Environment.CurrentDirectory, AppContext.BaseDirectory])
    {
        var dir = start;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "PalDDD.slnx"))) return dir;
            dir = Path.GetDirectoryName(dir);
        }
    }
    Console.Error.WriteLine("错误：未定位到仓库根（无 PalDDD.slnx）——请在仓库内执行");
    Environment.Exit(2);
    return ""; // 不可达
}

// 读取真实仓库的中央钉扎版本（探针夹具专用）：夹具若写死版本，依赖一升级就失配
// ——2026-12-11 实证：某包升版且缓存清空后，写死的旧版本 nuspec 不存在，
// license-policy 负向对照被 fail-closed 拒，矩阵假红。前提：调用前本仓已 restore
// （gate-audit 的常规运行前提）。
static string ReadPinnedVersion(string repoRoot, string packageId)
{
    var propsPath = Path.Combine(repoRoot, "Directory.Packages.props");
    var text = File.ReadAllText(propsPath);
    var m = Regex.Match(text, "<PackageVersion Include=\"" + Regex.Escape(packageId) + "\" Version=\"([^\"]+)\"");
    if (!m.Success) throw new InvalidOperationException($"Directory.Packages.props 未声明包 {packageId}");
    return m.Groups[1].Value;
}

// ══════════════ 自测（判定逻辑单元验证，不跑探针）══════════════

static int SelfTest()
{
    var passed = 0;
    var total = 0;

    void Case(string name, bool ok)
    {
        total++;
        if (ok) passed++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} SELFTEST {name}");
    }

    // 自证能力判定：正例/反例各一（防「永远返回 true」的假绿判定器）
    Case("HasSelfVerification 识别 --selftest 存在", HasSelfVerification("if (args.Contains(\"--selftest\")) return SelfTest();"));
    Case("HasSelfVerification 对无自证脚本返回 false", !HasSelfVerification("Console.WriteLine(\"hi\"); return 0;"));

    // 接线判定口径：名字出现即接线（含变量插值形态）——R11 F17：两条自测必须调用
    // 生产判定函数本身（原实现只对 corpus 调 string.Contains，把判定改成 return false
    // 自测仍绿，形态②回归无保护）。
    var wiredCorpus = "for g in encoding-gate doc-consistency; do dotnet run scripts/$g.cs; done";
    Case("接线判定命中变量插值形态", AppearsAsExecutableInvocation(wiredCorpus, "encoding-gate"));
    Case("接线判定不误报未出现名", !AppearsAsExecutableInvocation(wiredCorpus, "sibling-map"));

    // T-36（2026-09-22）：子串假阳性——`encoding-gate.cs` 不得把 `gate` 判为已接线。正负例各一。
    Case("接线判定：encoding-gate.cs 不把 gate 判为接线（子串假阳性）",
        !AppearsAsExecutableInvocation("          if ! dotnet run scripts/encoding-gate.cs 2>&1; then", "gate"));
    Case("接线判定：scripts/gate.cs 仍判接线（负向对照）",
        AppearsAsExecutableInvocation("dotnet run scripts/gate.cs -- --allow-dirty", "gate"));
    Case("接线判定：bare 形态 gate.cs 判接线（边界为引号）",
        AppearsAsExecutableInvocation("dotnet run \"gate.cs\"", "gate"));

    // 隔离仓库契约：.gitignore 必须屏蔽 runfile 产物（否则 git add 会夹带构建产物）
    var expectedIgnore = "dotnet/\nbin/\nobj/\n";
    Case("隔离仓库 .gitignore 覆盖 dotnet/", expectedIgnore.Contains("dotnet/", StringComparison.Ordinal));

    // 矩阵判定（五态，防某一态被合并掉）
    Case("判定：接线+自证 → OK", ClassifyVerdict(true, true, false, false) == "OK");
    Case("判定：接线无自证 → UNVERIFIED", ClassifyVerdict(true, false, false, false).StartsWith("UNVERIFIED", StringComparison.Ordinal));
    Case("判定：未接线且为工具 → TOOL", ClassifyVerdict(false, false, true, false).StartsWith("TOOL", StringComparison.Ordinal));
    Case("判定：未接线且应接未接 → UNWIRED-GATE", ClassifyVerdict(false, false, false, true).StartsWith("UNWIRED-GATE", StringComparison.Ordinal));
    Case("判定：未接线且未归类 → REVIEW（不放过新脚本）", ClassifyVerdict(false, false, false, false).StartsWith("REVIEW", StringComparison.Ordinal));
    // 边界：已接线者不受工具/缺口标记影响（分类只在未接线时生效）
    Case("判定：已接线时工具标记不改变结论", ClassifyVerdict(true, true, true, true) == "OK");
    Case("判定：已接线无自证时缺口标记不改变结论", ClassifyVerdict(true, false, false, true).StartsWith("UNVERIFIED", StringComparison.Ordinal));

    // 矩阵退出码（2026-09-22 T-03）：正例/反例各一——防「恒零」的假绿判定器
    Case("退出码：REVIEW 桶非空 → 非零（矩阵退化可红）", MatrixExitCode(1) != 0);
    Case("退出码：REVIEW 桶为空 → 零（负向对照）", MatrixExitCode(0) == 0);

    Console.WriteLine();
    Console.WriteLine($"SELFTEST {passed}/{total} 通过");
    return passed == total ? 0 : 1;
}

// 矩阵退出码（2026-09-22 T-03）：抽为纯函数以便自测覆盖正负例。
// 只对 REVIEW（未归类）判红；UNWIRED-GATE 需人工裁决，不机械阻断。
static int MatrixExitCode(int unclassifiedCount) => unclassifiedCount > 0 ? 1 : 0;

// ══════════════ 类型 ══════════════

internal sealed record Row(string Name, bool Wired, bool SelfTest, bool DeclaresExitCode, bool Probed);

internal sealed record Probe(
    string Name,
    string Gate,
    int ExpectExit,
    string MustContainInStdout,
    Func<string, string[]> Setup,
    string? ExtraArgs = null,
    bool SkipSlnxStaging = false,
    bool CopyScriptIntoIsolation = false,
    bool CommitBeforeRun = false,
    Func<string, string[]>? SetupAfterBase = null);
