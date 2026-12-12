# Pal.DDD 项目级规则（agent 操作层）

> **优先级**：全局 `~/.zcode/AGENTS.md` > 本文件 > 任务上下文。
> **定位**：只写本仓库特有、且自动化检查抓不到的判断与指针。编码规范权威是
> [docs/conventions.md](docs/conventions.md)；门禁真值以 `gate-audit` 矩阵与各脚本头注为准。
> **预算**：≤150 行，由 `verify-conventions` V31 强制（2026-12-12 增）。

---

## 1. 三条硬红线（违反即不可合并）

| 红线 | 机械防线 |
|------|---------|
| **AOT 硬约束**：`IsAotCompatible` / `IsTrimmable` / `VerifyReferenceAotCompatibility` / `JsonSerializerIsReflectionEnabledByDefault=false`；不支持 AOT 的组件显式覆盖为 `false` | `ArchitectureBoundaryTests`；CI `aot-verify` 真发布并运行 |
| **零反射**：生产代码禁 `MakeGenericType` / `Activator.CreateInstance` / `Assembly.GetTypes()` / `Type.GetType(string)` | `ArchitectureBoundaryTests` 源码扫描 |
| **三方一致**：改公共 API / 行为 / 计数 / 配置 / 命令，同一提交同步代码、文档、注释 | `doc-consistency`；`gate` G23 快照与 CHANGELOG 同提交；`count-audit` |

> `IsAotCompatible=true` 加 0 警告不等于运行时安全；声称兼容前必须有 `PublishAot` 实测。

---

## 2. 门禁体系（细节不在本文件）

- 提交时钩子：`.githooks/pre-commit`，判定层在 `scripts/hook-pre-commit.cs`；由根
  `Directory.Build.targets` 在首次构建时自动配置，无需手动 `git config`。
- 守卫清单、触发条件、脚本职责：`scripts/README.md`。
- 权威矩阵（接线 / 自证 / 五态 / 覆盖形态）：`dotnet run scripts/gate-audit.cs -- --inventory`；
  两份不一致时以矩阵为准。改门禁后必跑 `dotnet run scripts/gate-audit.cs`（含隔离变异探针）。
- CI：`.github/workflows/ci.yml`、`.github/workflows/mutation.yml`。
- **新增/修改门禁的七步规程**：file-based C# 脚本；`--selftest` 纯函数含正负例；变异验证自测能红；
  `gate-audit` 隔离探针加 `gateForms` 形态声明；接 hook 或 CI；同提交改文档；对真实仓库跑一次变异。
  selftest 全绿不等于门禁能红：V25 首跑真实数据即抓出多处失实（`scripts/gate-audit.cs` 头注）。
- G23 口径、五态定义、探针隔离策略：`scripts/gate.cs:14-21`、`scripts/gate-audit.cs:180`、`scripts/gate-audit.cs:395`。

---

## 3. 已知陷阱（机械类已守卫，这里只留非机械纪律）

- XML 注释含 `--` 与 SQL 字面量内嵌 `--` 已由 `xml-guard` / `sql-comment-guard` 守卫；
  file-based app 产物靠 `.gitignore` 的 `dotnet/`；管道或 `tail` 掩码退出码无门禁，纪律是
  取 `${PIPESTATUS[0]}`、CI 里 `set -o pipefail` 放在首个管道之前；Write 新建文件裸 LF 由
  `encoding-gate` E5 守卫。事故号与根因见脚本头注与 `docs/review/` 历史审计。
- **Agent 脚本默认 C#**（2026-09-14 用户裁决）：本仓不维护 Python 工具链；
  全局 `code-economy-check` 只提示不拦截。
- **审计命中代码内声明注释**（P定案 / 勘正 / 取舍 / 登记延后）：先落 `docs/review/decision-*.md`
  回应声明，再改代码。`declaration-guard` 只拦净删除，拦不住绕过声明。
- **声称全绿**：必须同时披露 Skip 数与排除面板。`new-skip-guard` 只拦新增 Skip，不拦口径漂移。
- **修复验证**：必须指认锁定测试（修复前红、修复后绿）。面板全绿不可替代。

---

## 4. 编号体系

| 前缀 | 含义 | 示例 |
|------|------|------|
| `ITM-<n>` | 待办/缺陷项 | `ITM-671` |
| `MIG-<n>` | 迁移批次（bash/Python → C# file-based app） | `MIG-012` |
| `ADR-<n>` | 架构决策记录，落 `docs/decisions/` | `ADR-020` |
| `PD<n>` | 实践纪律条目 | `PD29`、`PD34` |

提交信息格式（中文）：`类型：描述`，类型含 `修复/测试/文档/构建/决策/实验/审计/升级/卫生/合并/调查/勘正`。

---

## 5. 文档地图

| 想知道什么 | 读 |
|-----------|-----|
| 编码 / 命名 / 注释 / 工程结构规范 | `docs/conventions.md` |
| 架构与分层 | `docs/architecture.md` |
| AOT 现状与约束 | `docs/aot.md`、`docs/design/` |
| 用法与教程 | `docs/usage.md`、`docs/tutorial.md` |
| 测试策略与基线 | `docs/testing.md`、`docs/test-coverage-baseline.md` |
| 性能预算契约 | `perf-budgets.md` |
| 性能台账（勿重开 / 明确不做） | `.ai/perf-ledger.md` |
| 性能实测记录 | `docs/performance.md` |
| 架构决策（含被否决方案） | `docs/decisions/` |
| 历轮评审与清单 | `docs/review/`（命名见 `docs/review/NAMING.md`） |
| 迁移与发布 | `docs/migration/`、`docs/release.md` |
| 已知坑 | `docs/pitfalls.md` |
| 门禁可信度 | `dotnet run scripts/gate-audit.cs` 的矩阵输出 |

### 性能工程（EPSL）

- 深挖只按触发条件启动：门禁红 / 量级 10× / 新负载类型 / SLO 烧穿 / 阶段边界 / 项目完成；
  其余场合禁全量地毯扫描。
- 提性能建议前必查三处决策载体：ADR、`.ai/perf-ledger.md`、代码内「登记延后 / 暂不优化」注释。
- 单一真源：预算 `perf-budgets.md`、车道 `bench/bench-registry.json`；编排 `scripts/eps-run.cs`；
  对账 `scripts/perf-registry-check.cs` 与 `node ~/.zcode/scripts/eps-perf-check.mjs --project .`。
- 量具分层：分配可作判定，计时只作趋势。

---

## 6. 本文件维护

- 规则能脚本化的，改成脚本并在 `scripts/README.md` 登记，本文件只留指针。
- `docs/conventions.md` 已覆盖的内容不在此重复。
- 改动本文件须同提交更新 §2 指针与 `scripts/README.md`；行数由 V31 强制。
