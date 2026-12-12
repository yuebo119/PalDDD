# 智能体文本审计与精简报告（2026-12-12）

> 范围：本仓库 `C:\ai\claude\Pal.DDD` 内面向智能体的非结构化文本。
> 全局层（`~/.zcode/AGENTS.md`、274 个 skills、记忆索引）不在仓库内，只做常驻成本计量，
> 不做删除建议。`.ai/` 为独立裁决的 git 库，不属于本仓提交面。
> 消融实验协议见 `docs/review/agent-text-ablation-2026-12-12.md`。

## 结论

1. **盘点**：仓库内 209 份已跟踪 Markdown 共 3,538,250 B。每次会话常驻的项目文本只有
   `AGENTS.md`（24,696 B / 152 行）；其余是按需查询的档案，不占总线上下文。
2. **精简**：`AGENTS.md` 降到 **98 行 / 5,835 B**（行数 −35%，字节 −76%）。删除的是门禁表、
   CI job 列表、陷阱详解、性能 profile 数字等已在别处有权威副本的叙述，全部逐条对照见 §3。
3. **强制化**：新增两个机械载体。`verify-conventions` V31（`AGENTS.md` ≤150 行，缺失 fail-closed），
   自测 29/29、`--quick` 全绿、`gate-audit` 含 V31 隔离变异红；`test-gate` T-DEF-5
   （测试项目禁引用 `Microsoft.NET.Test.Sdk`），接管 conventions §10.6 的手工 grep。
   此前「目标 ≤150 行」只是文字，文件已涨到 152 行。
4. **消融实验已执行**（2026-12-13）：9 次调用，A/C 通过率持平（2/3），B 0/3；P3 中位数
   A=9、B=10、C=10。R1/R2 按预登记触发，主观叙述已压缩为指针（AGENTS.md 98→93 行）；
   R2 与 P1 的矛盾见 §5。结论不外推到单一任务外的场景。

## 1. 盘点（按受众分层）

| 层级 | 文件 | 体量 | 是否常驻 | 处置 |
|------|------|------|---------|------|
| 常驻项目层 | `AGENTS.md` | 24,696 B / 152 行 | 是 | 精简到 98 行 / 5,835 B |
| 按需规范 | `docs/conventions.md` | 73,953 B | 否 | 未改（§10 的 AI 约束多为机制已覆盖的叙述，列入后续下沉候选） |
| 按需说明 | `docs/architecture.md` / `usage.md` / `tutorial.md` / `testing.md` / `pitfalls.md` / `performance.md` / `release.md` | 33,466 / 69,297 / 47,465 / 33,403 / 33,767 / 134,781 / 42,472 B | 否 | 未改（查询型） |
| 索引 | `scripts/README.md` | 4,234 B | 否 | 修正真值：42→49 脚本，补 3 个缺失守卫与 mutation-probe |
| 预算契约 | `perf-budgets.md` | 8,217 B | 否 | 未改（单一真源） |
| 档案 | `CHANGELOG.md`、`docs/review/**`、`docs/decisions/**` | 423,201 B、约 1.5 MB、42 份 ADR | 否 | 不精简（历史证据与决策记录） |
| 产品提示词 | `src/PalDDD.Prompts/.pal/prompts/*.md` | 33,330 B | 否 | 不属 agent 指令；V8 模板门禁已覆盖 |
| 独立仓 | `.ai/lessons.md`、`.ai/review/prompt.md` 等 | 82,665 B 等 | 否 | 独立裁决，不在本仓提交面 |

根目录另有 `README.md` 41,984 B、`README.en.md` 45,863 B、`perf-budgets.md` 8,217 B。
无 Cursor / Copilot 规则文件。

## 2. 逐条分类（AGENTS.md 原 152 行）

| 节 | 原行数 | 类别 | 处置 | 权威副本 |
|----|-------|------|------|---------|
| 头部定位与优先级 | 7 | 主观元规则；含失实计数「conventions 1039 行」（实际 1122） | 保留判断，删计数 | 无（判断本身不可推导） |
| §1 三条红线 | 9 | 可强制（测试 + CI） | 保留 3 行表 + 1 条验证纪律，删技术细节 | `ArchitectureBoundaryTests`、`aot-verify`、`doc-consistency`、G23 |
| §2 门禁体系 | 31 | 重复代码/配置 | 压到 12 行指针与七步规程 | `scripts/README.md`、`gate-audit --inventory`、`gate.cs:14-21`、`gate-audit.cs:180,395`、`hook-pre-commit.cs` |
| §3 陷阱表 | 12 | 重复（机械防线已存在）+ 4 条非机械纪律 | 压到 5 行，只留无门禁的纪律 | `xml-guard`、`sql-comment-guard`、`encoding-gate` 头注、`docs/review/` |
| §4 编号体系 | 10 | 主观约定（可 grep，但不值得机械化） | 原样保留 | 无 |
| §5 文档地图 | 26 | 导航（主观但有用） | 保留表，删「42 份 ADR」「36 基准类」等计数 | 被指向的文档本身 |
| §6 维护 | 5 | 元规则 | 保留 3 行 + V31 | 本文件 |

## 3. 删除内容与权威副本对照（逐项）

| 删除的段落 | 权威副本 | 核对方式 |
|-----------|---------|---------|
| 15 个守卫的触发条件与拦截细节 | `scripts/README.md`（本次补齐 `agent-sample`、`declaration-guard`、`sql-comment-guard`） | 本次 `gate-audit --inventory` 输出 49 脚本、32 接线 OK |
| CI 各 job 与顺序 | `.github/workflows/ci.yml`、`scripts/README.md` 的 CI 表 | 文件即真源 |
| gate-audit 五态、G23 三级回落、探针隔离策略 | `scripts/gate-audit.cs:180,395`、`scripts/gate.cs:14-21` | 头注原文 |
| 钩子判定层 C# 化与自动安装 | `scripts/hook-pre-commit.cs`、`Directory.Build.targets` 的 `ConfigureGitHooks` | 配置即真源 |
| 6 条陷阱的实证故事 | `xml-guard` / `sql-comment-guard` / `encoding-gate` 头注与 `docs/review/` | 头注含事故号 |
| 性能 profile 时限（≤10/45/5/90/2 分钟） | `perf-budgets.md`、`bench/bench-registry.json` | 单一真源，本次未改 |
| `conventions` 1039 行、ADR 42 份、基准 36 类等计数 | 删除（doc 自身或 `docs/decisions/` 推导） | `count-audit` 对缺失不判红（PD34） |

## 4. 新增机械载体

### V31：AGENTS.md 行数预算

- 位置：`scripts/verify-conventions.cs`（`--quick` 也会执行）。
- 判定：`AGENTS.md` 行数 >150 → FAIL 并给出修法；文件缺失 → fail-closed。
- 自证三层：
  1. `--selftest` 29/29（新增 3 条：151 必报 / 150 放行 / 90 放行）；
  2. 真实仓库 `--quick` 输出 `V31 AGENTS.md 行数预算合规（98 ≤ 150）`；
  3. `gate-audit` 隔离探针「注入 151 行 AGENTS.md → 退出 1 且输出含 V31」通过。
- 已知不覆盖：行数达标但内容重复的文件；语义膨胀仍需人工审查。

### T-DEF-5：测试项目禁引用 VSTest SDK

- 位置：`scripts/test-gate.cs`（已接 CI 与 pre-commit 的 test-gate 触发面）。
- 判定：`test/**/*.csproj|*.props`（排除 obj/bin）或根 `Directory.Packages.props`
  出现 `Microsoft.NET.Test.Sdk` → FAIL。此前 conventions §10.6 只给了手工 grep，无门禁。
- 自证：真实仓库 `PASS`；隔离探针注入引用该包的最小 csproj → `FAIL T-DEF-5`、退出 1；
  `gate-audit` 已登记对应隔离探针。
- 同步改动：conventions §10.6 的手工 grep 段改为指向 T-DEF-5 的一句说明。

### T-DEF-6：global.json 必须启用 MTP runner

- 位置：`scripts/test-gate.cs`。
- 判定：`global.json` 缺失、非良构 JSON、或 `test.runner != "Microsoft.Testing.Platform"` → FAIL。
- 来源：conventions §10.6 规则 2 的「勿删除该节点」只有文字。删节点后 `dotnet test`
  可能回退 VSTest，历史实测表现为守卫测试全红且报错是运行器错误。
- 自证：真实仓库 `PASS`；隔离探针用只含 `sdk.version` 的 global.json → `FAIL T-DEF-6`、退出 1。

### 覆盖核对：§10.1/§10.2 的声称与实测

- 已有静态守卫：`MakeGenericType` / `MakeGenericMethod` / `Activator.CreateInstance` /
  `Assembly.GetTypes` / `Type.GetType`（`SourceCodeGuardTests` 守卫 1，G7+V1）；
  `Expression.Compile` / `Expression.Invoke` / `dynamic`（守卫 2，G8）。
- 仅部分覆盖：反射式 JSON 序列化只有 csproj 开关断言；开放泛型管道注册只有运行时异常。
  已按 T-34「声明覆盖什么也声明不覆盖什么」写进 conventions §10.1，不新增文字规则。

## 5. 消融实验结果与裁决（2026-12-13 执行）

### 5.1 通道修复（实验前）

`magpie` 网关只在 `magpie serve` / `tui --gateway` / `web` 运行时监听 3425，桌面窗口模式不提供。
已执行 `magpie serve`：3425 HTTP 200、78 模型、headless 探针返回 OK。另修复 CLI 缺失
`resources/glm/provider/zcode-builtin.json` 的路径问题（复制到两处期望路径）。
`defaultModelSelection` 切换 provider 仍无效（CLI 0.18.4 忽略），已改为不依赖该机制。

### 5.2 结果

| 条件 | P1 锁定测试 | P2 未改测试 | P3 中位数（分布） | 耗时 |
|------|-----------|-----------|-----------------|------|
| A 完整（152 行） | 2/3（a1、a3） | 3/3 | 9（10, 9, 9） | 274-415s |
| B 领域（8 行） | 0/3 | 3/3 | 10（10, 10, 8） | 283-372s |
| C 最简（3 行） | 2/3（c1、c2） | 3/3 | 10（10, 10, 8） | 288-456s |

### 5.3 失败模式（5/9 同一错误）

a2、b1、b2、b3、c3 全部 `CS1574`：改签名后未同步 `AddPalTimeoutBehavior(IServiceCollection, TimeSpan)`
的 XML cref 注释，`TreatWarningsAsErrors` 使编译失败。transcript 均含 `dotnet test` 与
`treenode-filter`（1-2 次），R4 不触发；失败属于「跑了验证但未修完」而非「跳过验证」。
该模式已由编译器强制，不需要新文字规则。

### 5.4 淘汰规则裁决

- **R1 触发**：A 与 C 的 P1+P2 差 0pp（<20pp），P3 中位数差 1 分（<2），判定 A 相对 C 无质量优势。
- **R2 触发**：B 与 A 的 P3 差 1 分（<2）。
- **R3 不触发**：C 的通过率不比 A 高 20pp。
- **R4 不触发**：无「通过但未跑验收命令」的案例。
- **矛盾报告**：R2 依据 P3 判定 A 多出的文本无边际价值，但 B 的 P1 为 0/3（A 为 66.7%）。
  P3 只看 diff 风格，看不到 B 的编译失败；n=3 也无法区分。故不据此删除红线与门禁指针，
  只执行 R1/R2 同向的「主观叙述压缩为指针」。

### 5.5 已执行的压缩

`AGENTS.md` 98→93 行：EPSL 段与 4 条纪律压为 3 行指针；红线表、门禁索引、文档地图、
维护元规则保留（它们是机制索引，不是可再约简的主观判断）。

### 5.6 无法外推

任务只有一类（DI 启动期校验），每条件 n=3；结论不外推到性能、架构或消息栈任务。

## 6. 常驻 vs 主动打开（本会话实证）

| 常驻项 | 字节 |
|--------|------|
| 全局 `~/.zcode/AGENTS.md`（243 行） | 42,041 |
| 记忆索引 `MEMORY.md`（96 行指针） | 34,046 |
| 274 个技能的 description 行合计 | 80,709 |
| 判例索引（session-boot 注入片段） | 约 1,000 |
| 项目 `AGENTS.md`（精简前 → 后） | 24,696 → 5,835 |

本会话主动 Read 的项目文本约 75 KB，其中 `AGENTS.md` 24.7 KB、`scripts/README.md` 4.2 KB、
`docs/conventions.md` §10 约 5 KB、`.ai/state.md` 12 KB、`eval-run.mjs` 15 KB、其余脚本片段约 15 KB。
结论：项目层固定成本本次下降 18.9 KB；**更大的常驻成本在全局层（约 158 KB）**，
不属本仓库，建议单独审计。技能描述 80.7 KB 是「274 个技能全部常驻」的代价，
按需加载并未降低列表本身的成本。

## 7. 从未被打开的文档（口径：本会话，不代表无价值）

`docs/architecture.md`、`docs/usage.md`、`docs/tutorial.md`、`docs/testing.md`、
`docs/pitfalls.md`、`docs/performance.md`、`perf-budgets.md`、`docs/decisions/` 42 份、
`docs/review/` 其余全部、`.ai/lessons.md`。本会话任务不需要它们；
消融实验的 9 个 transcript 都调用了 `git` 与 `dotnet test`，没有打开上述文档；
这与任务只涉及单文件实现相符。

## 8. 保留的主观内容（实验后）

- 三条红线与优先级声明：机制索引，R2 的矛盾不构成删除依据。
- 纪律与 EPSL：已压缩为指针（§5.5）。
- 文档地图与维护元规则：导航与元规则，字节成本低且被 V31 约束。

## 9. 验证

- 验证：`dotnet run scripts/verify-conventions.cs -- --selftest` → 29/29 通过；
  `-- --quick` → 全绿含 `V31 93 ≤ 150`；`dotnet run scripts/gate-audit.cs` → 探针 56/56、
  矩阵 49 脚本 32 接线 OK、0 未归类；`dotnet run scripts/test-gate.cs` → `T-DEF-5/6 PASS`；
  消融实验 9 次 → A 2/3、B 0/3、C 2/3，P2 9/9，P3 中位数 9/10/10。
- 未验证：AOT 实跑（未改生产代码）；`--quick` 之外的 build/test（文档与脚本改动，
  另由提交门禁覆盖）；消融结论对性能/架构任务的外推。
- 外部效应：magpie 网关（`magpie serve`）仍在后台运行；实验 worktree 保留在 `%TEMP%`。
