# Pal.DDD 项目级规则（agent 操作层）

> **规则优先级**：全局 `~/.zcode/AGENTS.md` > 本文件 > 任务上下文。
> **本文件的定位**：只写「在本仓库操作必须知道、而全局文件与 `docs/` 里没有」的东西。
> 编码规范（AOT / 注释 / 命名 / 工程结构 / 测试）的权威出处是
> [docs/conventions.md](docs/conventions.md)（1039 行）——**本文件不复制它，只指路**。
> 保持精简：目标 ≤ 150 行。规则膨胀即失效（写进脚本的规则才是硬规则）。

---

## 1. 三条硬红线（违反即不可合并）

| 红线 | 具体要求 | 机械防线 |
|------|---------|---------|
| **AOT 硬约束** | `IsAotCompatible`/`IsTrimmable`/`VerifyReferenceAotCompatibility`/`JsonSerializerIsReflectionEnabledByDefault=false`；不支持 AOT 的项目（EF Core / Kafka / RabbitMQ / MemoryPack）显式覆盖为 `false` | `ArchitectureBoundaryTests` 断言覆盖；CI `aot-verify` job 真发布 AOT 并运行二进制 |
| **零反射** | 生产代码零容忍：`MakeGenericType` / `Activator.CreateInstance` / `Assembly.GetTypes()` / `Type.GetType(string)` | `ArchitectureBoundaryTests` 源码扫描 |
| **三方一致** | 改公共 API / 签名 / 行为 / 计数 / 配置 / 命令，必须**同一次提交**同步 代码 + 文档（README、docs/**）+ 注释 | `scripts/doc-consistency.cs`（CI 跑）；计数锚见 `docs/review/`（PD34 去数字化口径） |

> `IsAotCompatible=true` + 0 警告 ≠ 运行时安全。声称 AOT 兼容前必须有 `PublishAot` + 运行实测。

---

## 2. 门禁体系

### 提交时（`.githooks/pre-commit`，`core.hooksPath=.githooks`）

> **判定层已 C# 化（2026-10-08）**：钩子文件是 3 行 shell 启动器（git hook 机制要求可执行文件由 shell 引导），全部编排逻辑在 `scripts/hook-pre-commit.cs`（触发条件判定 + 门禁序列）；pre-push 同构（`scripts/hook-pre-push.cs`）。

> **钩子安装是自动的**：`core.hooksPath` 是 git 本地配置（不进版本库），新 clone 默认无钩子。
> 根 `Directory.Build.targets` 的 `ConfigureGitHooks` 目标在**首次构建时**为本 clone 配置它
> （仅在其未设置时写入，不覆盖开发者既有配置；非 git 环境跳过；CI 跳过——CI 不提交，且并发构建会争用 `.git/config` 锁）。故「clone 后构建一次」即获得全部本地守卫，
> 无需手动 `git config`。跳过单次提交：`git commit --no-verify`。

| # | 守卫 | 触发条件 | 拦截什么 |
|---|------|---------|---------|
| 1 | `secret-scan` | 每次 | 受跟踪文件里的高置信硬编码凭据 |
| 2 | `encoding-gate` | 每次 | E1 CRLF(.sh/.py) · E2 BOM(.cs) · E3 mojibake(.cs) · E4 .verified 非 LF · E5 源文件裸 LF(.md/.cs/.csproj/.targets 等,2026-09-14 增) |
| 3 | `verify-ai` | 检测到 `.ai/` 目录时每次 | V1–V30 系统一致性（账本/传感器台账/提示词/死引用/命令形态 + V30 知识层锚点对账）。2026-09-22 T-35 增：`.ai` 裁决为独立 git 库 ⇒ 永不进 CI，此前无任何自动执行路径 |
| 4 | `guard.cs` | `.cs` 入暂存集 | 8 道守卫测试 + 守卫命名类（`*GateTests`/`*GuardTests`/`ArchitectureBoundaryTests`）注册完整性核查 |
| 5 | `test-change-guard` | `test/` 有修改或删除 | 只改测试不改 `src/`（改测试修绿签名）。豁免：`ALLOW_TEST_ONLY_CHANGE=1` |
| 6 | `xml-guard` | xml 系扩展名入暂存集 | XML 非良构（`.csproj/.props/.slnx/.targets/.xml`） |
| 7 | `verify-conventions --quick` | `.md` 入暂存集 | V5 TODO 扫描 · V8 `.pal/prompts/` 模板必填段 · V9 文档命令引用的脚本须存在 · V11 决策文档三必填段与锚点格式（2026-09-18 增） |
| 8 | `dapper-param-guard` | `src/PalDDD.Dapper*/` 入暂存集 | 匿名 Dapper 参数枚举直传（Dapper.AOT 拦截器直传驱动，PG 拒绝——CI #94 根因，2026-09-14 增） |
| 9 | `config-policy` | `.github/dependabot.yml`、`.github/workflows/**`、`Directory.Build.*` 或 `ci/requirements-*.txt` 入暂存 | A dependabot `groups`/`ignore` 双词表混用 + `versions`/`labels`/`prefix`/`interval` 缺失或空（报行号）；B 根 `Directory.Build.*` 的 `<Exec>` 无 `IgnoreExitCode` 且所属 Target 无 `GITHUB_ACTIONS` 跳过；C workflows 的 `uses:` 非 40 位 commit SHA 或缺 `# vX.Y.Z` 版本注释（本地动作与 `docker://` 跳过）；D CI requirements 的 Windows 专用依赖（pywin32 等）缺 `; sys_platform == "win32"` 标记（Linux runner 装不上）。dependabot.yml 已于 2026-10-26 移除（单一版权裁决，升级转人工核新），A 项降为再引入防线（文件缺失即 SKIP，规则与探针保留）。四事故实证：词表错值只在默认分支由 Dependabot 报出 + Exec 副作用经 `-warnaserror` 打断 v3.1.0 发布链 + 可变 major 标签可被上游移动 + Windows 生成的 hash 锁带入 pywin32 致 CI semgrep 安装失败（2026-09-25 / 2026-10-18 / 2026-10-19 增） |
| 10 | `license-policy` | `Directory.Packages.props` 或任一 `*.csproj` 入暂存 | 依赖许可：非白名单 SPDX 表达式（deny-by-default）· 包级禁令命中（`Verify`/`Verify.TUnit` ≥ 33，SponsorCheck 商业门——nuspec 仍是 MIT 故只有禁令能拦）· gap 台账到期未处置 · nuspec 缺失/推不出标识的 fail-closed。退出码 0/1/2（2=自测失败）。裁决 2026-09-25「所有引用的库必须是开源的许可，不使用商业许可」（2026-09-25 增） |
| 11 | `count-audit` | `README*.md` 或 `docs/**` 入暂存 | 文档计数声明与源码推导一致：16 项推导真值（可打包包数/项目数/prompt/遥测计数器/诊断 ID/ADR/踩坑条目/断言点/源文件数等，推导表在脚本内=单一真源，不建第二台账）↔ 扫描面（README*/AGENTS.md/docs，排除 `review`/`decisions`/`migration`/`design` 历史目录）声明核对——写了必须与推导一致、缺失不算错（PD34），失实报 `文件:行号：声明 X vs 推导 Y`；推导 0 值/异常/依赖文件缺失 fail-closed。退出码 0/1/2（2=自测失败）。2026-09-25 增 |
| 12 | `new-skip-guard` | `test/**.cs` 入暂存 | 新增 Skip 标注拦截（以 Skip 修绿的隐性形态，test-change-guard 抓不到——正常 TDD 节奏下新增 Skip 完全绕行）：`[Skip(` / `Skip = "` / `.Skip("` / `Skip.If(` 四形态按**净增口径**判定（增删相抵放行，修改既有 Skip 的 reason 不误伤）；LINQ `.Skip(1)` 零误伤（形态 3 要求引号实参）。豁免：`ALLOW_NEW_SKIP=1` + 提交信息写理由与**到期日**（对齐 T-24 观察态纪律，无到期日的临时 Skip 就是审计实证 Skip 9→16 的积累路径）。CI 无补偿（`git diff --cached` 语义在 CI checkout 不存在，与 test-change-guard 同口径，残余风险=--no-verify）。Pal 会话审计 2026-09-25 立法（2026-09-25 增） |
| 13 | `agent-sample` | `samples/PalDDD.AgentSample/` 入暂存 | 参考样本断言回归（ADR-030/031 接线漂移）：`dotnet run --project` 退出码非零即拦截，失败断言名随输出透传。此前样本只在本地人工运行，`grep AgentSample scripts/ .github/` 零命中（2026-11-01 增） |
| 14 | `declaration-guard` | `src/**.cs` 有修改或删除 | 决策声明注释净删除拦截：`//` 行注释与块注释续行内的「P定案 / 勘正 / 取舍 / 联动约束 / 登记延后 / 暂不优化 / 禁止删除」，按**净删除口径**判定（改措辞/移动注释增删相抵放行）；暂存集含 `docs/decisions/*.md` 或 `docs/review/decision-*.md` 即放行（回应声明优先），否则豁免 `ALLOW_DECLARATION_REMOVAL=1` + 提交信息写理由。**ADR 编号引用不计入**（索引非声明，属人工层 grep 职责；收窄理由见脚本头注）。实证：M3-3 删 `SagaState.CloneForLease` 的 P3 勘正声明致失败模式静默翻转（2026-11-25 增） |
| 15 | `sql-comment-guard` | `src/**.cs` 有改动 | SQL 字符串内嵌 `--` 注释自噬扫描（扫全树 267 文件，不只暂存集）：普通/逐字/插值/多行 raw 字面量内 `--` 后跟空白，或同字面量含 SQL 关键字即拦截；`a--b` 形态记 WARN 不阻断（零误伤方向）。实证：v72 勘正注释写进单行 SQL，`--` 吞掉 `AND locked_until` 致租约 fencing 丢失（P3→P1）。上线首跑抓出 3 处存量（2 处 DDL 列注释 + 1 处 raw string 尾行决策说明），已全部移出 SQL 字面量（2026-11-25 增） |

> **TOOL 类脚本**（不进门禁表，按需人工运行）：`scripts/review-coverage-report.cs` 沉寂面报告——差分评审对长期未变更文件结构性失明（审计实证：28 处门禁存量假绿全部集中在 MIG-012 后未动的文件），发布 tag 前/大迁移收尾后运行，对 Top 沉寂文件定向抽查（见 `docs/release.md` §4.1 步骤 5.6）。
>
> `scripts/nuget-freshness.cs` 依赖核新一站式工具（2026-12-11 增，PalORM 7.6.0 当日漏报实证立法）：盘点 → `--today` 今日上架（nupkg Last-Modified 判据，覆盖「查询之后才上架」的窗口）→ `--upgrade` 升级写入（major/预发布/`--ignore` 策略挡板）→ `--verify` 编译验证；`--selftest` 22 例。建议每次核新任务开始与提交前各跑一次，或由 Cron 每日跑 `--today`。

### CI（`.github/workflows/ci.yml`）

`build-and-test`（vuln-scan → restore → build → **perf-smoke**（`--smoke` 分配预算，6 项；2026-10-18 从人工 TOOL 转每提交门禁） → **format-verify**（`dotnet format style --verify-no-changes`，8e97e9c 增） → test → secret-scan → dapper-param-guard → doc-consistency → config-policy → license-policy → count-audit → encoding-gate/tech-debt/test-gate 循环 → `gate.cs`（G22/G23/G24）→ `gate-audit --inventory` → gate-lite。**2026-09-22 T-02/T-04**：`.ai` 恒假分支已删，主仓门禁全部无条件执行；`verify-ai`/`template-gate` 因 `.ai` 独立裁决永不进 CI，改由 pre-commit 与 `.ai` 仓钩子承担）· `aot-verify`（PublishAot + 运行两个样本）· `dapper-aot-probe`（2026-10-21 R8 增：PublishAot + 真库实跑 Dapper 六组件探针，SQLite/PG/MySQL 三方言各 33 项）· **`coverage`（CI 阈值 0.70 + 单模块降幅 ±5pp；无 Docker 本机自动 LOCAL 口径 0.65、跳过降幅门禁，`--local`/`--ci` 可显式指定；先 `dotnet tool restore` 取 reportgenerator）** · `dialect-probe`（Testcontainers PG/MySQL；job 内含 Path gate 路径过滤步骤，仅 Store/SQL/DDL/映射面变更触发——非独立 job）· `quality-analyzers`（第三方分析器基线 0 棘轮）· `semgrep`（p/csharp + p/security-audit，0 findings + 29 规则 canary + SARIF artifact）· 独立 `mutation.yml`（每周 schedule + 手动（周一 04:00 UTC），Stryker 5.0.0 MTP runner，break 95，artifact 上传）· `build-and-test` 的 Test 之后跑 `samples/PalDDD.AgentSample` 构建产物（参考样本断言回归，2026-11-01 增）。

### 门禁可信度（改动或新增门禁后必跑）

```bash
dotnet run scripts/gate-audit.cs              # 静态矩阵 + 隔离式变异探针
dotnet run scripts/gate-audit.cs -- --inventory   # 仅矩阵（快）
```

矩阵五态：`OK`（接线且有自证）· `UNVERIFIED`（接线但无自证 = 退化无人知）· `TOOL`（未接线但按设计手工调用）· `UNWIRED-GATE`（应接线未接 = 真缺口）· `REVIEW`（未接线且未归类，须归入前两者之一）。
**新增脚本必须归入 TOOL 或 UNWIRED-GATE**——`REVIEW` 桶非空即表示有脚本未经分类。
**退出码（2026-09-22 T-03 增）**：`REVIEW` 桶非空 → 退出 1，已接 CI（矩阵自身的退化防线）。此前矩阵恒 `return 0`，退化只能靠人工读。`UNWIRED-GATE` 单列不阻断——待接门禁属人工裁决，登记 `intendedWire` 或改判 `TOOL`。
**G23 判定口径（2026-09-25 修订为发布语义）**：`gate.cs` 的 G23（公共 API 快照 ↔ CHANGELOG 同步，BINC-1 三真源）变更集按发布范围取——暂存集（pre-commit 语义）优先；否则 HEAD 可达的最近 `v*` tag 到 HEAD 之间的全部提交（`git describe --tags --abbrev=0 --match v*`，describe 而非全局 `git tag --sort`：只认 HEAD 可达的"最近"tag，旧分支上取全局最高版本会拿到不可达基线）；取不到 tag（孤儿/浅克隆/无 tag）回落 `HEAD~1..HEAD`，皆不可解析则显式 SKIP。判定为**逐提交同集耦合**：窗口内任一提交改了快照而未**同一提交**改 `CHANGELOG.md` 即 FAIL。修前口径（只看最后一次提交的合计）可被"补一个只改 CHANGELOG 的提交"无条件洗白——本仓实证：v3.0.0→v3.1.0 窗口 `11a4f2d` 只改快照、`b0feaa7` 只补 CHANGELOG，旧口径在补记提交上转绿。G22 仍按工作树判定、G24 同步扩到同一窗口（WARN 级，净差新增行）。
**接线判定口径（2026-09-22 T-36 修）**：按「可执行调用形态」匹配且要求名字边界——修前 `encoding-gate.cs` 会把 `gate` 误判为已接线（子串假阳性），即"检测假接线的工具自身有假接线"。
**探针隔离策略（2026-09-22 T-05 增）**：两种根解析策略决定门禁能否被隔离探针覆盖——**CWD 系**（`secret-scan`/`test-change-guard`/`verify-conventions`/`dapper-param-guard`/`config-policy`/`license-policy`）直接从隔离目录运行即可；**CallerFilePath 系**（`gate`/`tech-debt`/`doc-consistency`/`test-gate`）按**源文件位置**向上找仓库根，直接跑会扫到脚本所在的真实仓库、注入被完全忽略（实测：注入未跟踪文件与 TODO 注释后三门禁仍全绿）。此类探针须置 `CopyScriptIntoIsolation: true`，夹具会复制脚本进隔离目录并暂存（暂存是必需的：否则复制件自己就是"未跟踪 1"，会让 `gate` 的 G22 在干净输入下也变红，正向探针假绿）。
**已提交历史夹具（2026-09-25 增，服务 G23）**：判定对象是提交历史而非暂存集时，探针还须置 `CommitBeforeRun: true`——夹具先落基座提交（slnx + .gitignore + gate.cs 复制件），再把注入文件单独提交为最后一次提交。不先提交会让 `gate` 的「暂存优先」口径把复制件与未提交注入都当变更集，注入的提交路径反而不可见。

### 新增/修改门禁的规程

1. 写 `scripts/<name>.cs`（file-based app，零 package 依赖），声明 `退出码` 语义。
2. 带 `--selftest`：判定逻辑抽成纯函数，自测含**正例与负例**（防「判定恒真」的假绿）。
3. 用变异验证自测**能红**：翻转判定 → 跑 `--selftest` → 确认 FAIL → 恢复。
4. 向 `scripts/gate-audit.cs` 追加隔离式探针（注入坏输入 → 断言非零退出），登记 `probedGates`，**并在 `gateForms` 声明本门禁覆盖哪些形态**（T-34，2026-09-22 增；未声明即矩阵 ERROR 退出 2）。形态声明的价值是同时声明**不覆盖什么**——V25 实证：一个已接线、能红、报错精确到行的门禁，对它本该抓的形态（裸文件名）完全失明，T-26 补上后当场抓出 46 处。探针的隔离方式取决于门禁的根解析策略（见下「探针隔离策略」）。
5. 接入 `.githooks/pre-commit`（带触发条件，避免无谓耗时）与/或 `ci.yml`。
6. 同提交更新 `docs/conventions.md` 或本文件的门禁表。
7. **对真实仓库跑一次变异**（2026-09-21 实践新增，第 3 步只验自测、本步验门禁）：把仓库里某个真实数据改坏 → 跑门禁 → 确认 FAIL 且报错精确 → 还原。
   实证：V25 的 selftest 全过，但对真实 `.ai/` 首跑即抓 **32 处**失实——selftest 用注入样本，真实数据的形态复杂度（一行多引用、跨文件计数、历史标记混排）只有真跑才暴露。**两步不可互相替代**。

---

## 3. 已知陷阱（均为本仓实证，非推测）

| 陷阱 | 现象 | 规避 |
|------|------|------|
| **XML 注释含 `--`** | `21549d3` 在 `.csproj` 注释写 `--verify-persist` → MSB4025，**全仓构建失败** | 注释里不写 `--`；`xml-guard` 已守卫 |
| **`git add -A` + `dotnet run` 产物** | file-based app 的 runfile 产物落在 CWD 相对 `dotnet/`，`-A` 会暂存它们（实测被扫文件数 2 → 32） | 隔离脚本用**显式 `git add <file>`**；`.gitignore` 加 `dotnet/` |
| **`cmd \| tail` / `tee` 掩码退出码** | GitHub bash 默认无 pipefail，管道退出码取末段 → 门禁假绿（本仓已发生 5 次，最近 ITM-648） | 取 `${PIPESTATUS[0]}`；CI 里 `set -o pipefail` 必须在**首个管道之前** |
| **「退出码 0」≠ 任务成功** | 我曾以 `\| tail` 运行覆盖率脚本，脚本实际构建失败却报 exit 0 | 判定门禁结果时读**输出内容**，不只看退出码 |
| **覆盖率门禁形态** | 脚本 `scripts/ci-coverage.cs` 已接入 CI（独立 coverage job）+ 阈值 0.70（2026-09-14 实测校准）；合并 glob 曾因 MTP 双层落点缺陷卡死（`277bc34` 修复为递归 glob） | 状态与阈值见 [docs/test-coverage-baseline.md](docs/test-coverage-baseline.md) §门禁阈值 |
| **Agent 脚本默认 C#，禁止 python**（2026-09-14 用户裁决） | Agent 曾用系统 python 重写源文件 → CRLF 写成纯 LF（两轮三犯：`4a64fba` 修 1543 处 .cs、`277bc34` 修 255 处）；本仓已全 C# 化（0 个 .py），工具链不得再引入 Python 面。**Write 工具新建文件默认 LF**——新建后须跑行尾修复（`dotnet run %TEMP%/fix-eol.cs <path>` 或字节级校验） | **默认 `dotnet run <file>.cs`**（file-based app，与 scripts/ 同标准）；临时脚本放 `%TEMP%`（不继承根 props 的 TreatWarningsAsErrors）；机械编辑优先 **Edit/Write 工具**；**任何写文件后做字节级验证**（CRLF 计数 == LF 计数，见 `.ai` OPS-9） |
| **审计/扫描条目命中代码内声明注释**（2026-09-19 增，M3-3 实证） | 审计 2026-09-17 的 M3-3 评「风险: 低」并实施——但它命中的 `SagaState.CloneForLease` 有 v26 P3 勘正声明（浅拷贝共享是有意取舍：僵尸执行过的步骤必须能被后继者补偿），实施时**删掉了声明而非回应声明**，失败模式被静默翻转（并发写可抛 → 漏补偿无兜底），且 `init`→`set` 公共 API 破坏对快照不可见。2026-09-19 已回滚（含勘正注释） | 改动前 grep 目标代码的声明注释（「P定案 / 勘正 / ADR / 取舍 / 联动约束」字样）；命中即**先落 `docs/review/decision-*.md`**（V11 门禁管其结构）回应该声明的理由，同提交再改代码；**禁止删除声明注释来"通过"**。机械层已接线：`declaration-guard`（2026-11-25，§2 #14——净删除且暂存集无决策文档即拦截） |
| **SQL 字符串内嵌 `--` 注释自噬**（2026-09-25 增，会话审计实证；XML 版 B3.1 的 SQL 同族） | 勘正注释 `-- v72：删…谓词` 写进单行 SQL 字符串字面量内 → `--` 到语句尾全部被数据库当注释，`AND locked_until` 双条件守卫退化为单条件，租约 fencing 丢失（P3 → P1 回归） | 勘正/变更说明禁入 SQL 字符串字面量；改 SQL 时 diff 必须核对谓词完整性；机械扫描已接线：`sql-comment-guard`（2026-11-25，§2 #15——扫全树而非仅暂存集，存量与新增同等对待） |
| **测试面板/Skip 排除不披露**（2026-09-25 增，会话审计实证） | 「12 项目面板全绿」未声明 PalORM.Tests（45 个 Testcontainers 测试）长期排除；Skip 16 个报成 9 个；方言测试本地 Skip 使「全绿」口径漂移（PD38 同族） | 声称全绿必须同时披露 Skip 数与排除面板；CI test 步骤已聚合 skipped 计数（2026-09-25 增）；新增 Skip 标注由 `new-skip-guard` 净增拦截（豁免须带到期日）；验证修复须指认锁定测试（红→绿），面板全绿不可替代 |

---

## 4. 编号体系（提交信息与文档引用）

| 前缀 | 含义 | 示例 |
|------|------|------|
| `ITM-<n>` | 待办/缺陷项编号 | `ITM-671`（pre-commit hook） |
| `MIG-<n>` | 迁移批次（bash/Python → C# file-based app） | `MIG-012`（27 个 app 替代 25 个 .sh） |
| `ADR-<n>` | 架构决策记录，落 `docs/decisions/` | `ADR-020`、`ADR-022` |
| `PD<n>` | 实践纪律条目（多出现在口径讨论中） | `PD29`、`PD34` |

提交信息格式（中文）：`类型：描述`，类型含 `修复/测试/文档/构建/决策/实验/审计/升级/卫生/合并/调查/勘正`。

---

## 5. 文档地图（先读这里，再动手）

| 想知道什么 | 读 |
|-----------|-----|
| 编码/命名/注释/工程结构规范 | `docs/conventions.md` |
| 架构与分层 | `docs/architecture.md` |
| AOT 现状与约束 | `docs/aot.md`、`docs/design/` |
| 用法与教程 | `docs/usage.md`、`docs/tutorial.md` |
| 测试策略与基线 | `docs/testing.md`、`docs/test-coverage-baseline.md` |
| **性能预算契约（EPSL）** | `perf-budgets.md`（根目录；分配判定层预算，与既有 `--smoke` 断言对齐） |
| **性能台账（勿重开/明确不做）** | `.ai/perf-ledger.md`（提性能建议前必查，防重复提案） |
| **性能实测记录** | `docs/performance.md`（36 基准类，2026-12-12 口径；真库车道、统计有效性自评） |
| 已定的架构决策（含被否决方案） | `docs/decisions/`（42 份 ADR，2026-12-12 ADR-042 增） |
| 历轮评审与清单 | `docs/review/`（含 `NAMING.md` 命名约定与索引） |
| 迁移与发布 | `docs/migration/`、`docs/release.md` |
| 已知坑 | `docs/pitfalls.md` |
| 门禁可信度 | `dotnet run scripts/gate-audit.cs` 的矩阵输出 |

### 性能工程（EPSL v1.7，2026-10-11 接入；2026-10-19 全量运行对账）

- 性能深挖只按触发条件启动（门禁红 / 量级 10× / 新负载类型 / SLO 烧穿 / 阶段边界 / 项目完成），其余场合禁全量地毯扫描；触发后按四阶段 SOP：门禁先行 → 自动归因 → 分片深读 → 强制收敛（方案 `~/.zcode/references/EXTREME_PERF_SYSTEM.md`；SOP 独立件 `~/.zcode/perf-template/audit/carpet-audit-sop.md`）。
- AI 性能分析四红线：抽查"核实/无一处"论断；负结论带检索口径；过 ADR 与 perf-ledger 比对；继承论断独立复验。**两条计量红线**：净效果（端到端旧/新差 + 同族遗留副本检索，防假闭环）；归属（残余成本先排除基准替身/BDN/BCL，再立项）。
- 决策载体三处：ADR + `.ai/perf-ledger.md` + 代码注释里的「登记延后/暂不优化」；提性能建议前比全部三处，注释命中须呈报用户裁决。
- 量具分层与项目既有体系同构：分配可作判定、计时只作趋势（两轮跨 SDK 实证，`docs/performance.md`）。
- 门禁与对账：`--smoke` 已接 CI（`perf-smoke`）；EPSL 全局对账跑 `node ~/.zcode/scripts/eps-perf-check.mjs --project .`（版本 / 模板引用 / 预算基准类数 / 基准类是否接入 Program.cs）；车道注册表覆盖跑 `dotnet run scripts/perf-registry-check.cs`（类/方法/case/profile/预算，漏注册与重复跑类即红）。
- 车道注册表：`bench/bench-registry.json` 是车道、profile、超时、每类采样档的单一真源；`Program.cs` 选 BDN job，`eps-run.cs` 编排 profile，禁止恢复第二份硬编码车道表。采样档语义见 `docs/conventions.md` §12.5。
- profile 预算：`--profile standard` ≤10 分钟（常规夜间）、`--full` ≤45 分钟（16 条执行车道，persist-medium 为聚焦别名）、`--profile remote-smoke` ≤5 分钟、`--profile remote-full` ≤90 分钟（含本地）；`--quick` ≤2 分钟、smoke 约 1 秒。
- 全量编排：`dotnet run scripts/eps-run.cs -- --quick|--full|--profile standard|--lane <name>`（`--full` 要求工作树干净且独占，失败默认重试一次，日志与 summary.md/summary.json 落 `bench/logs/eps-run-*`；`--skip-build` 带二进制新鲜度检查；并发 build/test/bench 下 BDN InProcess 会随机 exit 1，先复测再判回归）。

---

## 6. 本文件的维护

- **规则要下沉**：本文件里的规则一旦可脚本化，就改成脚本 + 在 §2 表格登记，本文件只留一行指针。
- **不写已有出处的规则**：`docs/conventions.md` 覆盖的内容不在此重复（复制必然漂移）。
- **改动本文件须同步**：§2 门禁表随 `.githooks/` 与 `ci.yml` 变更同提交更新。
