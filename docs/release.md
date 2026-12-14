# Pal.DDD 发布规范（SOP）

> 本规范定义 Pal.DDD 项目从代码变更到 NuGet 发布的标准流程。
> 所有版本发布（含补丁版/小版本/大版本/Preview）必须遵守。
>
> **当前状态**：`VersionPrefix=3.3.0` / `VersionSuffix=`（空——见 `Directory.Build.props`）。**3.3.0 已发布**（tag `v3.3.0` → 本提交，2026-10-08）。**3.2.0 已发布**（tag `v3.2.0` → 本提交，2026-09-25）。**3.1.0 已发布**（tag `v3.1.0`，2026-09-23）。**3.0.0 已发布**（tag `v3.0.0`→`39fff08`，2026-09-20）。**2.2.0 已发布**（2026-09-15）。2.1.0 已于 2026-09-04 发布（tag `v2.1.0`→`0370c30`）。2.0.0 已于 2026-08-23 发布（tag `v2.0.0`→`a115c22`——发布时 CHANGELOG 的 `[Unreleased]` 未转正，内容后并入 `[2.1.0]` 段，**CHANGELOG 先行教训第二次**，见 §9 教训 2）。1.1.0 已于 2026-07-31 发布（tag `v1.1.0`→`b4d532f`；`[1.1.0]` 段为事后回填）。tag 之后的变更累积在 `[Unreleased]`，下个版本发布前需将 `VersionPrefix` 升位。

---

## 目录

1. [版本号管理](#一版本号管理)
2. [公开发布包范围](#二公开发布包范围)
3. [分支与合并流程](#三分支与合并流程)
4. [发布前验证清单](#四发布前验证清单)
5. [触发发布](#五触发发布)
6. [release.yml 工作流规范](#六releaseyml-工作流规范)
7. [发布后验证](#七发布后验证)
8. [回滚与补救](#八回滚与补救)
9. [发布实践教训](#九发布实践教训)
10. [版本发布模板](#十版本发布模板)
11. [CHANGELOG 规范](#十一changelog-规范)
12. [变更日志生成流程](#十二变更日志生成流程sop--发版时按本流程执行)

---

## 一、版本号管理

### 1.1 唯一真源：Directory.Build.props

**所有 src/ 项目的版本由 `Directory.Build.props` 集中管理**，单个 csproj **不得**硬编码 `<Version>`。

```xml
<!-- Directory.Build.props（唯一版本源） -->
<PropertyGroup>
    <VersionPrefix>3.3.0</VersionPrefix>
    <VersionSuffix></VersionSuffix>
    <!-- 最终 Version = 3.3.0 -->
</PropertyGroup>
```

### 1.2 版本号语义（SemVer）

| 版本段 | 何时升级 | 示例 |
|--------|---------|------|
| **Major**（1.x.x） | 破坏性 API 变更、不兼容升级 | v1.0.0 → v2.0.0 |
| **Minor**（x.1.x） | 新增功能、向后兼容 | v1.0.0 → v1.1.0 |
| **Patch**（x.x.1） | bug 修复、向后兼容 | v1.0.0 → v1.0.1 |
| **Preview**（VersionSuffix） | 预发布 | preview.1 → preview.2 |

### 1.3 三方一致验证

升版本时，**同一次提交**内必须同步更新所有引用版本号的位置：

| 位置 | 文件 | 验证命令 |
|------|------|---------|
| 版本真源 | `Directory.Build.props` | `grep "VersionPrefix\|VersionSuffix" Directory.Build.props` |
| README badge | `README.md` | `grep "nuget-v" README.md` |
| tag 名 | git tag | `git tag --list "v*"` |
| CHANGELOG | `CHANGELOG.md` | `grep "^## " CHANGELOG.md` |

---

## 二、公开发布包范围

### 2.1 发布清单（按层级）

DDD 项目分层（对照 conventions §4.2 解决方案分层）：

#### Domain 层（领域纯净层）

| 包 ID | 项目路径 | 公开发布 |
|-------|---------|:------:|
| `PalDDD.Core` | `src/PalDDD.Core/` | ✅ |

#### App-Abstractions 层

| 包 ID | 项目路径 | 公开发布 |
|-------|---------|:------:|
| `PalDDD.Serialization` | `src/PalDDD.Serialization/` | ✅ |
| `PalDDD.Serialization.Evolution` | `src/PalDDD.Serialization.Evolution/` | ✅ |
| `PalDDD.Messaging` | `src/PalDDD.Messaging/` | ✅ |
| `PalDDD.Compression` | `src/PalDDD.Compression/` | ✅ |
| `PalDDD.Compression.Native` | `src/PalDDD.Compression.Native/` | ✅ |

#### App-Core 层

| 包 ID | 项目路径 | 公开发布 |
|-------|---------|:------:|
| `PalDDD.CQRS` | `src/PalDDD.CQRS/` | ✅ |
| `PalDDD.EventLog` | `src/PalDDD.EventLog/` | ✅ |
| `PalDDD.Transactions` | `src/PalDDD.Transactions/` | ✅ |
| `PalDDD.Idempotency` | `src/PalDDD.Idempotency/` | ✅ |
| `PalDDD.Projections` | `src/PalDDD.Projections/` | ✅ |

#### Infra-EFCore 层（非 AOT 适配器）

| 包 ID | 项目路径 | 公开发布 |
|-------|---------|:------:|
| `PalDDD.EntityFrameworkCore` | ~~`src/PalDDD.EntityFrameworkCore/`~~（空目录已删除，见 OBS-068） | ⚠️ 仅旧 preview.1 nupkg |
| `PalDDD.Repository.EFCore` | `src/PalDDD.Repository.EFCore/` | ✅ |
| `PalDDD.Transactions.EFCore` | `src/PalDDD.Transactions.EFCore/` | ✅ |
| `PalDDD.EventLog.EFCore` | `src/PalDDD.EventLog.EFCore/` | ✅ |
| `PalDDD.Idempotency.EFCore` | `src/PalDDD.Idempotency.EFCore/` | ✅ |
| `PalDDD.Projections.EFCore` | `src/PalDDD.Projections.EFCore/` | ✅ |

#### Infra-Dapper 层（⚠️ 声明层 AOT 兼容、运行时反射，见 [aot.md](aot.md)）

| 包 ID | 项目路径 | 公开发布 |
|-------|---------|:------:|
| `PalDDD.Dapper` | `src/PalDDD.Dapper/` | ✅ |
| `PalDDD.Dapper.PostgreSql` | `src/PalDDD.Dapper.PostgreSql/` | ✅ |
| `PalDDD.Dapper.Sqlite` | `src/PalDDD.Dapper.Sqlite/` | ✅ |
| `PalDDD.Dapper.MySql` | `src/PalDDD.Dapper.MySql/` | ✅ |

#### Infra-PalORM 层（真 AOT，推荐）

| 包 ID | 项目路径 | 公开发布 |
|-------|---------|:------:|
| `PalDDD.PalORM` | `src/PalDDD.PalORM/` | ✅ |
| `PalDDD.PalORM.PostgreSql` | `src/PalDDD.PalORM.PostgreSql/` | ✅ |
| `PalDDD.PalORM.MySql` | `src/PalDDD.PalORM.MySql/` | ✅ |
| `PalDDD.PalORM.Sqlite` | `src/PalDDD.PalORM.Sqlite/` | ✅ |

#### PalORM 第三方依赖（独立项目，非 PalDDD src）

| 包 ID | NuGet 版本 | 说明 |
|-------|:--:|------|
| `PalORM.Core` | 7.6.0 | PalORM 引擎核心 |
| `PalORM.SourceGen` | 7.6.0 | PalORM 源生成器 |
| `PalORM.PostgreSql` | 7.6.0 | PG 方言 Provider |
| `PalORM.MySql` | 7.6.0 | MySQL 方言 Provider |
| `PalORM.Sqlite` | 7.6.0 | SQLite 方言 Provider |

#### Infra-Messaging 层（非 AOT 适配器）

| 包 ID | 项目路径 | 公开发布 |
|-------|---------|:------:|
| `PalDDD.Messaging.Kafka` | `src/PalDDD.Messaging.Kafka/` | ✅ |
| `PalDDD.Messaging.RabbitMQ` | `src/PalDDD.Messaging.RabbitMQ/` | ✅ |

#### Infra-Other 层

| 包 ID | 项目路径 | 公开发布 |
|-------|---------|:------:|
| `PalDDD.Serialization.MemoryPack` | `src/PalDDD.Serialization.MemoryPack/` | ✅ |
| `PalDDD.Projections.EventLog` | `src/PalDDD.Projections.EventLog/` | ✅ |

#### Hosting 层

| 包 ID | 项目路径 | 公开发布 |
|-------|---------|:------:|
| `PalDDD.Hosting.AspNetCore` | `src/PalDDD.Hosting.AspNetCore/` | ✅ |
| `PalDDD.DependencyInjection` | `src/PalDDD.DependencyInjection/` | ✅ |

#### 分析器（编译期工具）

| 包 ID | 项目路径 | 公开发布 |
|-------|---------|:------:|
| `PalDDD.Analyzers` | `src/PalDDD.Analyzers/` | ✅ |
| `PalDDD.Analyzers.CodeFixes` | `src/PalDDD.Analyzers.CodeFixes/` | ✅ |
| `PalDDD.Core.SourceGen` | `src/PalDDD.Core.SourceGen/` | ✅（analyzer 包，通过 Base 元包传递） |

#### Metapackages（元包，只含 PackageReference）

| 包 ID | 项目路径 | 公开发布 |
|-------|---------|:------:|
| `PalDDD.Base` | `src/PalDDD.Base/` | ✅（领域+序列化+压缩+分析器 组合） |
| `PalDDD.Extension` | `src/PalDDD.Extension/` | ✅（CQRS+EventLog+Outbox+Saga+Projection+DI 组合） |
| `PalDDD.Aot` | `src/PalDDD.Aot/` | ✅（路线 A：AOT 核心包集聚合；成员与排除项见 `docs/aot-matrix.json`） |
| `PalDDD.Prompts` | `src/PalDDD.Prompts/` | ❌ AI 模板，非运行时库（见 §2.2） |

### 2.2 禁止打包的项目（❌ 永不发布到 NuGet）

以下项目**严禁打包发布**。它们不是运行时库，用户不应 `PackageReference` 引用。
必须在 csproj 中设 `<IsPackable>false</IsPackable>`。

| 项目 | 当前 NuGet 残留 | 禁止原因 | 处置 |
|------|:--:|------|------|
| `PalDDD.EntityFrameworkCore` | 1.1.0（已 Unlist） | 源码未入库（OBS-068），被 PalORM 替代 | 永不打包，NuGet 旧包保持 Unlist |
| `PalDDD.Prompts` | 1.1.0 | AI 代码生成模板，非运行时库 | `<IsPackable>false</IsPackable>`，NuGet 包 Unlist |
| `PalDDD.Testing` | 1.1.0（已 Unlist） | 测试基础设施，仅项目内部用 | `<IsPackable>false</IsPackable>`，NuGet 包保持 Unlist |
| `PalDDD.Hosting.AspNetCore.OutboxHealth` | 5.0.0（随 v5.0.0 发布，**现停发**） | 可选 outbox 健康检查包；2026-11-25 裁决不再发新包，源码/测试保留（API 快照与文档仍引用），`AddPalOutboxHealthCheck()` 入口仅作源码内可选装配 | `<IsPackable>false</IsPackable>`，NuGet 上已发布的 5.0.0 包不可追溯、保持原状 |
| `PalORM.Testing` | 5.0.0（已 Unlist） | PalORM 测试基础设施 | NuGet 包保持 Unlist |
| `PalDDD.AotSample` | 未发布 | 手动 AOT 验证示例（CI aot-verify job 的 publish + 实跑覆盖 PalOrmSample 与 AotSample，见 `.github/workflows/ci.yml`） | `<IsPackable>false</IsPackable>` |
| `PalDDD.AotMetapackageSample` | 未发布 | 路线 A 元包 PublishAot 样本（CI aot-verify 发布并实跑） | `<IsPackable>false</IsPackable>` |
| `PalDDD.ECommerce` | 未发布 | 电商场景示例代码 | `<IsPackable>false</IsPackable>` |

**判定规则**：以下三类项目永不打包——
1. **示例项目**（samples/）：AotSample / ECommerce / PalOrmSample / MinimalApi
2. **测试基础设施**（test/ 共享层）：Testing
3. **非运行时工具**：Prompts（AI 模板）、EntityFrameworkCore（废弃空壳）

### 2.3 包公开发布的判定标准

新增 src/ 项目是否公开发布，按以下顺序判断：

1. **目标消费者**：是否面向 Pal.DDD 项目外的开发者？仅内部测试用 → 不发布。
2. **API 稳定性**：是否提供 semver 承诺？随项目内部需求变更无承诺 → 不发布。
3. **消费场景**：独立消费者是否有合理使用场景？无 → 不发布。
4. **公共 API 面**：发布是否会让消费者困惑？会 → 不发布。

**判定为不发布**：在 csproj 加 `<IsPackable>false</IsPackable>`，并在发布清单中排除。

---

## 三、分支与合并流程

### 3.1 分支保护规则（详见 docs/branch-flow.md）

```
feature/xxx ──PR──▶ dev ──PR──▶ main
    │                 │            │
    └── 开发分支      └── 集成测试   └── 生产发布（含 tag）
```

- **main**：只有维护者账号能推送（ruleset `protect-main-push` 的 bypass 列表）；强推与删分支对所有身份拦截（`protect-main-history` 无 bypass）。合并方向仍限 dev → main，**无强推脚本**（`scripts/publish-main.sh` 已删除），机制细节见 docs/branch-flow.md
- **dev**：接受来自 `feature/*` 的 PR 合并
- **feature/\*\***：从 dev 创建，PR 到 dev

### 3.2 合并权限规则（强制）

| 合并方向 | 谁触发 | 频率 |
|---------|--------|------|
| `feature/*` → `dev` | 贡献者自主（CI 通过后合并） | 每个 feature 完成时 |
| `dev` → `main` | **仅人工确认后**（用户/维护者明确指示"合并到 main"） | **按需**——不是每次 dev 更新都合并 |
| `main` → `dev`（反向同步） | 维护者 | 按需 |

**关键规则**：
- ❌ **禁止 AI/自动化工具自主合并到 main**——dev → main 是发布动作，必须用户明确确认（全局 AGENTS.md 安全红线）
- ❌ **禁止"每次 dev 更新就同步到 main"**——main 应保持稳定，只在准备发版时合并
- ✅ dev 可以自由积累多个 feature，等到准备发布版本时再一次性合并到 main

**tag 可达性与基线选择（2026-10-21 契约盘点 R6）**：发布 tag 打在 main，dev 未做反向同步时**不包含**该 tag 提交。此时在 dev 执行 `git describe --tags --abbrev=0 --match 'v*'` 会解析到更早的可达 tag（实测 v4.0.0 已发布时 dev 解析为 v3.1.0），G23 的「最近 tag 到 HEAD」发布窗口随之放大到包含已发布历史的 N 个提交。核对公共 API/CHANGELOG 窗口时按以下顺序取基线：① 显式指定目标版本 tag（推荐，`git diff v4.0.0..HEAD -- 快照文件`）；② 反向同步 main → dev 后用 `git describe`；③ 两者都不可用时才接受 G23 的回落口径，并在当轮报告中写明所选基线。禁止把「dev 上 describe 的结果」直接当作「上一发布版本」。

### 3.3 PR 类型与 `--delete-branch` 使用

| PR 类型 | base | `--delete-branch` | 说明 |
|---------|------|-------------------|------|
| `feature/*` → `dev` | dev | ✅ 删 feature | 标准 feature 流程 |
| `dev` → `main` 同步 | main | ❌ **不删 dev** | dev 是常驻分支 |
| `fix/*` → `main`（紧急修复） | main | ✅ 删 fix | 跳过 dev 的紧急通道 |

**关键**：`dev` 和 `main` 是常驻分支，合并 PR 时**绝不**用 `--delete-branch` 删除它们。

---

## 四、发布前验证清单

### 4.1 本地必跑

```bash
# 1. 工作树清洁
git status --short

# 2. 全量构建（含所有 src + test 项目，0 警告 0 错误）
dotnet build PalDDD.slnx -c Release --no-incremental -warnaserror

# 3. 单元 + 集成测试全绿
# 逐项目跑（slnx 批量触发 MTP 握手 exit 5——ci.yml 自述实证；v60 勘正原命令不可执行）
for p in $(find test -name "*.Tests.csproj" | sort); do dotnet test "$p" --no-restore --no-build; done # v62：find 生成全 16 项目（原手列 11 项漏 Compression/Core.Abstractions/Messaging.Integration/PalORM/Repository.EFCore）

# 4. 规范验证
dotnet run scripts/verify-conventions.cs

# 5. AI 系统门禁（如使用 .ai/）
dotnet run scripts/gate.cs -- --allow-dirty

# 5.5 变更日志结构门禁（§十二 Phase 4——FAIL 阻断发版）
# C1–C10：[Unreleased] 首位 / tag 对账 / 分类顺序 / 预估措辞 / 术语泄漏 +
# 顶部版本对账 / 标题格式 / 段日期与 tag 提交日一致 / 日期单调 / 条目非空
# （2026-10-26 增 C6–C10，对齐 Pal.ORM；release.yml 已在 pack 前接同一门禁，本地为前置自检）
dotnet run scripts/changelog-check.cs
# 也可显式传目标版本（与 release.yml 从 tag 剥 v 后的调用形态一致）：
#   dotnet run scripts/changelog-check.cs -- 5.0.0

# 5.6 沉寂面抽查（2026-09-25 增，Pal 会话审计立法）：差分评审对长期未变更的
# 文件结构性失明（审计实证：28 处门禁存量假绿全部集中在 MIG-012 后未动的文件，
# 直到一次无锚点全量普查才暴露）。发布 tag 前对 Top 沉寂文件做定向抽查——
# 数字只导航，抽查深度由当轮评审裁决，不必全量普查。
dotnet run scripts/review-coverage-report.cs -- --top 15 --min-days 30

# 6. 本地 pack 验证
rm -rf /tmp/release-preview && mkdir -p /tmp/release-preview
# v2.2.0 发布实测修正：原 `for proj in $(ls src/)` 在输出带 `/` 后缀的 shell 环境
# （Git Bash ls -F 类行为）下拼出错误路径静默空转产出 0 包——改 glob 直接枚举 csproj
for csproj in src/*/*.csproj; do
    dotnet pack "$csproj" -c Release --no-build -o /tmp/release-preview --nologo
done
ls /tmp/release-preview/*.nupkg | wc -l   # 应等于 36（可打包项目数；PalDDD.Prompts 与 PalDDD.Hosting.AspNetCore.OutboxHealth 显式 IsPackable=false）
```

### 4.2 nuspec 元数据检查

每个 nupkg 解压后的 `.nuspec` 必须包含：

```bash
unzip -p /tmp/release-preview/PalDDD.Core.*.nupkg '*.nuspec' | grep -E "<(id|version|projectUrl|repository|releaseNotes|license)"
```

**必须字段**：
- `<id>` 正确（如 `PalDDD.Core`）
- `<version>` 与 `Directory.Build.props` 一致（如 `3.3.0`）
- `<projectUrl>` 指向 `https://github.com/yuebo119/PalDDD`
- `<repository url=... commit=.../>` 含 commit hash（证明 SourceLink 生效）
- `<releaseNotes>` 指向 CHANGELOG.md
- `<license type="expression">Apache-2.0`

---

## 五、触发发布

> release.yml 已就位（commit 7a95bd2 创建，v2.0.0 已用其发布——v60 勘正：原"待创建"声明 stale）。

### 5.1 tag 触发（标准发布）

```bash
# 1. 确认本地 main 与远程一致
git checkout main
git pull origin main
git log -1 --format="%h %s"
# 1.5 确认 tag 将指向的 SHA（即上面 git log -1 的合并提交）已有 completed/success 的
#     build-and-test（PR 全绿 ≠ 该 SHA 绿——PR 检查跑在 head SHA 上，见 §九 教训 6）：
#     gh api repos/yuebo119/PalDDD/commits/<SHA>/check-runs --jq '.check_runs[] | select(.name=="build-and-test") | {status,conclusion}'

# 2. 确认版本号已更新到目标版本 + CHANGELOG 已转正（§十二 Phase 5——未转正禁止打 tag）
grep -E "VersionPrefix|VersionSuffix" Directory.Build.props
grep -E "^## \[" CHANGELOG.md | head -2        # 首行 [Unreleased]，次行 [目标版本]
dotnet run scripts/changelog-check.cs          # 必须 0 FAIL（C8 在本地 tag 存在时校验段日期 == tag 提交日）

# 3. 打 tag（tag 名格式：v + 版本号，如 v3.3.0）
git tag v3.3.0
git push origin v3.3.0

# 4. 观察 Actions 运行
# https://github.com/yuebo119/PalDDD/actions/workflows/release.yml
```

### 5.2 workflow_dispatch（手动补发）

适用场景：tag 触发失败需重发，或预览版发布。

1. 访问 https://github.com/yuebo119/PalDDD/actions/workflows/release.yml
2. 点 **Run workflow**
3. 输入版本号（必须与 Directory.Build.props 完全一致）
4. 点 **Run workflow**

### 5.3 不应触发发布的场景

- ❌ PR 合并到 dev（dev 不发布，仅集成测试）
- ❌ PR 合并到 main 但未打 tag（main 上的代码 ≠ 发布版本）
- ❌ 直接 push 到 main：不触发发布（无 tag），且非维护者会被 ruleset 拒绝

---

## 六、release.yml 工作流规范

### 6.1 触发条件

```yaml
on:
    push:
        tags: ['v*']              # 标准触发：tag 推送
    workflow_dispatch:             # 手动触发：补发/预览
        inputs:
            version: { required: true }
```

### 6.2 必须的 step 顺序

| 顺序 | step | 作用 | 失败处理 |
|------|------|------|---------|
| 1 | Resolve version | 从 tag/input 解析版本号 | 解析失败 → exit |
| 2 | Verify version matches props | tag/input 版本 vs Directory.Build.props 的 VersionPrefix+VersionSuffix **组合全版本**（2026-10-26：preview tag 不再被前缀比对误拒；grep -oP 改 POSIX sed 脱离 PCRE 依赖） | 不一致 → exit（防误发） |
| 3 | Restore + Build | 全量构建，warnings as errors | 编译失败 → exit |
| 4 | Unit + Integration tests | 单步骤全 16 测试项目（含 Testcontainers PG/MySQL/RabbitMQ/Kafka，v62 勘正：原拆两步与 workflow 实态不符） | 测试失败 → exit |
| 5 | AOT publish 验证 | release.yml：PalOrmSample 单入口 `dotnet publish -p:PublishAot=true` + 实跑（ci.yml 的 aot-verify job 另覆盖 AotSample，共双 sample——二者引用图不重叠） | AOT 失败 → exit |
| 5.5 | Verify CHANGELOG entry | `scripts/changelog-check.cs -- <版本>`（2026-10-26 增，对齐 Pal.ORM M1-3：校验前置到 pack/push 之前，此前 release 路径无任何 CHANGELOG 校验）；C1–C10，含顶部版本对账/段日期 == tag 提交日/条目非空 | FAIL → exit（漏转正/日期失实在推送 NuGet 前拦截） |
| 6 | Pack | 全部公开发布项目 | pack 失败 → exit |
| 7 | Verify package count | 断言 nupkg 数 = 发布清单总数 | 数量不对 → exit（防漏发） |
| 7.5 | NuGet login (OIDC) | 2026-11-24 Trusted Publishing：`NuGet/login@v1` 用 `NUGET_USER` + `id-token: write` 换取约 1 小时短期令牌，紧贴 Push 之前（避免令牌过期） | login 失败（缺策略/缺权限/缺 secret）→ Push 步不执行 |
| 8 | Push to NuGet.org | `--skip-duplicate` + 推送计数断言（v60 加）；api-key 用步骤 7.5 输出的 OIDC 令牌，非长期 secret | push 失败/计数不符 → exit |
| 8b | NuGet push skipped | 缺 `NUGET_USER` 且未显式 opt-out 时 fail（防「0 包发布」假成功）；显式 `skip-nuget=true` 时警告放行 | 缺凭证 → exit |
| 9 | Extract Release Notes + Create GitHub Release | 仅 tag 触发时：body = CHANGELOG **当前版本段自动提取** + 动态包表（从实际 nupkg 产物生成）+ 上一版本对比链接；标题 `PalDDD <tag>`（2026-10-26 对齐 Pal.ORM，原 body 为整个 CHANGELOG.md 全文） | 创建失败 → exit |

### 6.3 关键配置

```yaml
environment: production    # 发布审批门（2026-10-26 对齐 Pal.ORM M1-2）：Settings →
                           # Environments 配置 required reviewers 后，推送 NuGet 前
                           # 需人工批准；未配置时无行为变化（§6.4）

concurrency:
    group: release-${{ github.ref }}
    cancel-in-progress: false    # 发布不可中断，防半成品

permissions:
    contents: write              # 创建 GitHub Release 必需

# checkout fetch-depth: 0 ——SourceLink 完整历史 + changelog-check C8 的
# 「段日期 == tag 提交日」比对需要 tag 在 checkout 内可解析
# Testcontainers 必须用 ubuntu-latest（Windows runner 不支持）
runs-on: ubuntu-latest
```

### 6.4 secrets 配置（一次性）

| Secret 名 | 用途 | 获取方式 |
|-----------|------|---------|
| `NUGET_USER` | 推送到 nuget.org（Trusted Publishing OIDC 登录，2026-11-24 迁移） | nuget.org 用户名（**非邮箱**）；配在 `production` environment 的 secret 下。另须在 https://www.nuget.org/account/trustedpublishing 建策略：Repository Owner=`yuebo119` / Repository=`PalDDD` / Workflow File=`release.yml` / Environment=`production` |
| `production` environment | 发布审批门（一次性配置，2026-10-26 增） | GitHub Settings → Environments → New environment → `production` → Required reviewers 勾选维护者；配置后 release.yml 的 publish 在推送 NuGet 前等待人工批准，未配置时直接放行 |

> **2026-11-24 Trusted Publishing 迁移说明**：NuGet 自 2026-08-17 起新 API key 最长 30 天，所有长有效期 key 于 2026-11-01 统一过期（`NUGET_API_KEY` 因此三次 403 阻断 v5.0.0 发布）。现改用 OIDC 短期令牌：工作流加 `id-token: write` 权限，`NuGet/login@v1` 用 `NUGET_USER` 换取约 1 小时有效的令牌，`dotnet nuget push --api-key` 改用该令牌。旧 `NUGET_API_KEY` secret 已于 v5.0.0 发布成功后删除（2026-11-25），仓库现仅保留 production environment 的 `NUGET_USER`。

---

## 七、发布后验证

### 7.1 workflow 运行状态

```bash
gh run list --workflow=release.yml --limit 1
# 应显示 completed/success
```

### 7.2 nuget.org 包页面

逐一访问公开发布包验证（如 https://www.nuget.org/packages/PalDDD.Core）：

- ✅ 新版本号（首次索引可能需 5-15 分钟）
- ✅ License: Apache-2.0
- ✅ Project URL: https://github.com/yuebo119/PalDDD
- ✅ Source Link 标识（Repository 区显示 commit hash）
- ✅ README 渲染正确
- ✅ Dependencies 树正确（如 PalDDD.CQRS 依赖 PalDDD.Core）

### 7.3 GitHub Release

访问 https://github.com/yuebo119/PalDDD/releases：

- ✅ Release 标题 = `PalDDD <tag 名>`（如 `PalDDD v5.0.0`；2026-10-26 对齐 Pal.ORM，原为裸 tag 名）
- ✅ Body = CHANGELOG.md **当前版本段自动提取** + 动态包表 + 与上一版本对比链接（非全文；发布说明唯一真源仍是 CHANGELOG.md）
- ✅ Assets 含全部 nupkg 文件

### 7.4 实际消费测试

```bash
mkdir /tmp/palddd-consumer-test && cd /tmp/palddd-consumer-test
dotnet new console
dotnet add package PalDDD.Base --version 3.3.0
dotnet add package PalDDD.Extension --version 3.3.0
dotnet restore
dotnet build   # 应成功，无警告
```

---

## 八、回滚与补救

### 8.1 发布失败（workflow 报错）

| 失败 step | 补救 |
|----------|------|
| Build/Test 失败 | 修复代码 → 重新合并到 main → 重打 tag（见 8.3） |
| AOT publish 失败 | 检查 AOT 核心层是否引入反射（PDDD-G8 + gate.cs） |
| Pack 失败 | 检查 csproj 改动是否破坏 pack → 修复 → 重打 tag |
| Push 部分失败 | `--skip-duplicate` 会自动跳过已 push 的包；workflow_dispatch 重发即可 |
| GitHub Release 创建失败 | 手动在 https://github.com/yuebo119/PalDDD/releases/new 创建 |

### 8.2 误发布（不该发的版本发出去）

**NuGet 不支持删除已发布版本**，只能 listed=false 隐藏：

1. 访问 https://www.nuget.org/packages/<包名>
2. 点 **Manage package**
3. **Listing** 区域取消 **List in search results**
4. **Save**

效果：
- ✅ nuget.org 搜索结果不显示
- ✅ 直接 URL 仍可访问（已下载项目仍能恢复）
- ✅ `dotnet add package <包名> --version <版本>` 仍工作

### 8.3 重打 tag

```bash
# 删本地+远程旧 tag
git tag -d v1.1.0
git push origin :refs/tags/v1.1.0

# 在最新 main 上重打
git checkout main && git pull origin main
git tag v1.1.0
git push origin v1.1.0
```

---

## 九、发布实践教训

**实测教训清单**：

| # | 教训 | 来源版本 | 预防措施 |
|---|------|---------|---------|
| 1 | 发布时未建 CHANGELOG 段（事后回填） | 1.1.0（2026-07-31） | **CHANGELOG 先行，tag 后打**（§5.1 打 tag 前核对 `[版本号]` 段已转正） |
| 2 | 发布时 `[Unreleased]` 未转正 `[2.0.0]` 段（同款教训第二次）——tag 打完 CHANGELOG 头部仍指向上版 | 2.0.0（2026-08-23） | §5.1 步骤 2 增加核对项：`grep "^## " CHANGELOG.md` 首段必须是 `[Unreleased]` + 新 `[版本号]` 段；升版本同次提交内完成转正（见 2.1.0 发布提交形态） |
| 3 | release.yml pack 阶段 TreatWarningsAsErrors 阻塞（NU5104 preview 依赖/NU5128 元包无 lib 均为预期） | 2.0.0 发布流水线（main a115c22/ae0c912/64c4d3d 三连修） | 构建阶段 `-warnaserror` 与 pack 阶段分离；NoWarn 命令行属性保底（Directory.Build.props 的 NoWarn 在 CI pack 阶段偶不生效） |
| 4 | Dapper 四包 + EFCore 五包 + DependencyInjection 共 10 项目曾因 NU5104 未 pack（包数断言抓出） | 同上 | §6.2 step 7 包数量断言 36（防漏发的机械防线；source of truth 为 count-audit 的 packable 推导） |
| 5 | §4.1 #6 pack 循环 `for proj in $(ls src/)` 在输出带 `/` 后缀的 shell 环境（Git Bash `ls -F` 类行为）下拼错路径**静默空转 0 包**（无报错、无失败计数） | 2.2.0（2026-09-15） | 命令改 glob 直接枚举 `src/*/*.csproj`（不依赖 `ls` 行为）；**教训 4 的包数断言正是本次空转的探测器**（当时 0 ≠ 35 暴露） |
| 6 | PR 检查绿在 head SHA，但 tag 打在**合并提交**（新 SHA）上，该 SHA 的 build-and-test 尚未跑完 → release.yml「Verify CI passed」步查 0 条已完成检查而拒绝发布（M2-3 防线按设计生效，零包推送、无半成品；API 重跑该 run 即过） | 3.2.0（2026-09-25 首发被拒，同日重跑成功） | §5.1 步骤 1.5：打 tag 前确认 **tag 将指向的 SHA**（合并后的 main HEAD）已有 `completed/success` 的 build-and-test——PR 全绿 ≠ 该 SHA 绿；等 CI 收敛再打 tag，或首发被拒后重跑 run（无需动 tag） |

预期可能踩的坑（基于 ORM 项目经验预判）：

| # | 预期教训 | 预防措施 |
|---|---------|---------|
| 1 | Testcontainers 容器缺失（PG/MySQL/RabbitMQ/Kafka） | §6.2 step 4（Testcontainers 由测试项目自起 Docker，无需 workflow services 配置；v64 勘正引用失锚+实态） |
| 2 | `ContinuousIntegrationBuild=true` 触发路径归一化（dotnet/roslyn#55860） | ArchitectureBoundaryTests 的 `FindRepositoryRoot()` 已处理；新增 src 目录扫描需复核 |
| 3 | git diff --check 对 Windows CRLF 行为不一致 | ci.yml gate 的 `git diff --check` 失败降级为 warning |
| 4 | `gh pr merge --delete-branch` 会删主分支 | §3.3 表格明确：dev/main 是常驻分支 |
| 5 | 内部测试库不应公开发布 | `test/PalDDD.Testing` 显式 `<IsPackable>false</IsPackable>`（v64 勘正：早已设置，原"待声明"系残留） |
| 6 | 首次 tag 应基于已过 CI 的 commit | §4.1 本地必跑清单 + §5.1 tag 前确认 main 已过 CI |
| 7 | dev → main 合并必须人工确认 | §3.2 合并权限规则（禁止 AI 自主合并） |
| 8 | 多包同步发布易漏发 | §6.2 step 7 断言 nupkg 数量（v64 勘正引用失锚） |

---

## 十、版本发布模板

### 10.1 Preview 版（preview.1 → preview.2）

```bash
# 1. 创建 feature 分支
git checkout dev && git pull origin dev
git checkout -b feature/xxx

# 2. 修改代码 + 测试
# ... 编辑代码 ...
dotnet build PalDDD.slnx --no-incremental
# 逐项目跑（slnx 批量触发 MTP 握手 exit 5——ci.yml 自述实证；v60 勘正原命令不可执行）
for p in $(find test -name "*.Tests.csproj" | sort); do dotnet test "$p" --no-restore --no-build; done # v62：find 生成全 16 项目（原手列 11 项漏 Compression/Core.Abstractions/Messaging.Integration/PalORM/Repository.EFCore）

# 3. 升版本（同一次提交）
# 编辑 Directory.Build.props: <VersionSuffix></VersionSuffix> → preview.2
# 编辑 README.md badge
# 编辑 CHANGELOG.md
git add Directory.Build.props README.md CHANGELOG.md
git commit -m "功能：xxx + 升版本 preview.2"

# 4. PR 流程：feature → dev → main
# 5. 重打 tag：git tag v1.0.0-preview.2 && git push origin v1.0.0-preview.2
```

### 10.2 补丁版（1.0.0 → 1.0.1）

```bash
# 移除 VersionSuffix，升 VersionPatch
# <VersionPrefix>1.0.0</VersionPrefix> → 1.0.1
# 删除 <VersionSuffix>preview.N</VersionSuffix>
```

### 10.3 小版本（1.0.1 → 1.1.0）

新增功能时，除 §10.2 步骤外：

```bash
# 升版本前更新 CHANGELOG.md（新增 Features 段落）
# 检查新增 API 是否需要补充 README 示例
# 检查新增 src/ 项目是否需要加入发布清单（§2.3 判定）
```

### 10.4 大版本（1.x → 2.0.0）

破坏性 API 变更时，除 §10.3 步骤外：

```bash
# 在 docs/decisions/ 新增 ADR 记录破坏性变更决策
# README 加迁移指南
# 考虑是否保留 v1.x 的 LTS 分支
```

---

## 十一、CHANGELOG 规范

> **真源**：`CHANGELOG.md`（仓库根）。它是三处输出的唯一来源：CHANGELOG 版本段、GitHub Release Body（由 `scripts/release-notes.cs` 派生）、NuGet 包 `<releaseNotes>`。禁止手写第二份变更内容。
> 格式基线：[Keep a Changelog 1.1](https://keepachangelog.com/zh-CN/1.1.0/) 精神 + 三段式轻量化取舍。
> **2026-11-25 改版**：由"分类层 + 附录层"双层结构（9 分类）改为"头条 + 破坏性/行为变更 按需 + 变更要点"三段式，与 Pal.ORM 发布规范对齐；历史版本段冻结不回改（见 11.6）。

### 11.1 两套规范的分工

| 规范 | 管什么 | 本仓执行方式 |
|------|--------|-------------|
| SemVer 2.0.0 | 只规定版本号格式与递增规则，不涉及日志格式 | §1.2 版本号语义 + `changelog-check` C6-C10 |
| 本节（变更日志规范） | 版本段怎么写、哪些必须显式标注、哪些数字必须实测 | `changelog-check` + `release-notes.cs --check` |

不存在"按 SemVer 重新生成 CHANGELOG"——SemVer 不定义日志格式。

### 11.2 版本号语义

见 [§1.2 版本号语义](#12-版本号语义semver)。行为变更加 破坏性/行为变更 段并按 MINOR 处置；真正的签名破坏仍必须升 MAJOR。

### 11.3 三段式结构（强制）

每个版本段：**头条 + 可选 破坏性/行为变更 段 + 变更要点**。

| 段 | 内容 | 进 Release 页 |
|----|------|--------------|
| 头条 | 版本标题下第一段，≤80 字，本版主体变化，不分行 | 是（首行） |
| `### 破坏性/行为变更` | 仅在有签名破坏或行为变更时出现，位置在头条之下、变更要点之前 | 是（取短标题 + 首句） |
| `### 变更要点` | 其余全部条目（新增/修复/性能/依赖/文档/验证） | 是（短标题 + 首句摘要） |

条目必须带短标题：`- **短标题**：细节`，短标题 2~32 字符。短标题进 Release 页，冒号后的细节只留在 CHANGELOG。

### 11.4 条目规则

1. **短标题强制**——写成 `- **短标题**：细节`；无短标题的条目 `release-notes --check` 判 FAIL。
2. **内部条目标 〔内部〕**——测试断言搬迁、基准工具、探针、门禁脚本等仅面向维护者的条目，在细节末尾加 `〔内部〕`；保留在 CHANGELOG 供审计，但不进 Release 页。
3. **数字必须实测**——测试数写面板实测值，计数口径标注来源；"约"仅允许"基线约 N"（历史口径）。`changelog-check` C4 拦其余预估措辞。
4. **每条一个事实**——禁止"修复了若干问题"式概括；修复条目写清"之前会怎样"。**冒号后第一句面向包消费者**：写"升级后你能做什么/要注意什么"，不要照搬实现细节；类型名、调用路径、审计编号、测试名放第一句之后的段落（Release 页只取第一句）。
5. **锚点**——类型名/方法名/文件名至少其一。
6. **CHANGELOG 先行**——`[Unreleased]` 在变更合入 dev 时即时累积；发布时与版本三件套同次提交转正，先于 tag（§九教训 1/2）。

### 11.5 版本段模板

见 [docs/发布模板.md](发布模板.md)（填写速查卡，含模板与逐条核对表）。要点：标题 `## [X.Y.Z] — YYYY-MM-DD`（长破折号 `—`，日期等于 tag 提交日）。

### 11.6 历史段冻结

格式改版（2026-11-25 三段式、2026-09-04 双层结构）**不回改历史版本段**。`changelog-check` 只校验顶部段（`[Unreleased]` 或最新版本段），历史段保留原有结构与叙事。

### 11.7 机械门禁

| 校验项 | 执行位置 | 失败后果 |
|--------|---------|---------|
| 首段 = [Unreleased] / 顶部版本对账 / 标题格式 / 段日期 == tag / 日期单调 / 条目非空 | `changelog-check.cs` C1-C10 | exit 1，禁止打 tag |
| 顶部段结构（三段式：破坏性/行为变更 唯一且在变更要点之前，无非法段标题） | `changelog-check.cs` C3 | exit 1 |
| 预估措辞（变更要点内测试数字） | `changelog-check.cs` C4 | WARN |
| 短标题含内部术语且未标〔内部〕 | `changelog-check.cs` C5 | WARN |
| 头条存在且 ≤80 字 / 每条带短标题 / body ≤4000 字符 | `release-notes.cs --check`（本地 + release.yml pack 前） | exit 1 |

### 11.8 Release Body 生成（唯一路径）

Release body 一律由 `scripts/release-notes.cs` 从 CHANGELOG 版本段派生，本地预览 = CI 产物：

```bash
dotnet run scripts/release-notes.cs -- <版本号|unreleased> --check          # 形态校验（头条/短标题/体量）
dotnet run scripts/release-notes.cs -- <版本号|unreleased>                  # 预览 body
dotnet run scripts/release-notes.cs -- <版本号> --write body.md --packages-dir release-packages  # 落盘（CI 用）
```

派生形态：头条 + 升级须知（破坏性/行为变更 短标题 + 首句）+ 本版变更（短标题 + 首句摘要）+ 包清单一行 + 页脚。`〔内部〕` 与 `### 附录` 条目不上页。禁止在 Release 页面手工编辑变更条目。

### 11.9 反面案例（勿再犯）

- ❌ 按"v8/v9/v10…评审轮次"组织条目——读者无法回答"对我的影响"；轮次是过程不是变更。
- ❌ 条目无短标题（缺 `- **标题**：` 形态）——Release 页无法提取。
- ❌ 分类层出现 `ITM-163`/`S3 双向验证` 编号且未标 `〔内部〕`——内部术语会漏进 Release 页。
- ❌ "净增约 200 个测试"与实测 149 矛盾——发布前用面板实测值校准（v2.1.0 实测：1053 → 1202）。
- ❌ [Unreleased] 残留到 tag 打完（v2.0.0）——见 §九教训 2。
- ❌ Release body 直接嵌入整段 CHANGELOG 原文——体量失控（2026-11-25 改为派生，见 11.8）。

---

## 十二、变更日志生成流程（SOP · 发版时按本流程执行）

> **定位**：§十一管"写成什么样"（格式），本节管"怎么生成"（流程）。**以后每次发版都按本流程执行。**
> **核心原则**：事实与措辞分离——机械脚本收集可验证事实，撰写者只做分类与措辞；每条目可回溯到事实源；转正先于 tag。
> **工具**（2026-09-04 起）：`scripts/changelog-facts.cs`（Phase 1 事实收集）/ `scripts/changelog-check.cs`（Phase 4 结构门禁，挂 §4.1 与 §5.1）。

### 12.0 流程总览

```
常态（Phase 0）          发布启动（Phase 1-5，一次性）           发布（Phase 6）      事后（Phase 7）
行为变更合入 dev    →    P1 事实收集 → P2 事实核验 → P3 起草  →   P5 转正 → P6 tag   →   P7 事后同步
[Unreleased] 即时累积    （changelog-facts.cs） （逐条锚点）  （§11.4 模板）  （check+三件套同次提交）  （workflow 生成 Release body）
```

### 12.1 Phase 0——常态累积（行为变更合入 dev 时）

| 项 | 内容 |
|----|------|
| 触发 | 行为级代码变更（API/守卫/SQL/依赖）的提交合入 dev |
| 动作 | 同次提交（或当批次收尾提交）更新 `CHANGELOG.md` 的 `[Unreleased]`：按 §11.3 三段式（头条 + 破坏性/行为变更 + 变更要点）归位，锚点与触发语义**当场写**——事后回忆是失实的最大来源 |
| 豁免 | 纯 docs/注释/测试内部调整可暂不记（转正时由事实清单兜底）；公共 API 变更不可豁免（快照会变） |

### 12.2 Phase 1——事实收集（发布启动时）

```bash
dotnet run scripts/changelog-facts.cs -- <上一版tag> [HEAD]     # 例: changelog-facts <tag> v2.1.0
```

产出 9 段事实清单：范围与提交分布 / 公共 API 快照 diff / 新增诊断 / 脚本与工作流增删 / 废弃扫描 / ADR 与文档增删 / 依赖变更 / 测试面板实测占位 / 当前 [Unreleased] 原料。
**纪律：条目来源仅限事实清单 + [Unreleased] 原料 + metrics 账本；清单之外"凭记忆补充"= 编造，禁止。**

### 12.3 Phase 2——事实核验（三问，逐候选条目过）

1. **数字有来源吗**——测试数 = 面板实测输出（§4.1 命令）；计数 = 机械账本逐轮求和或快照 diff 行数；"基线约 N"允许约数（历史口径），其余禁"约"。
2. **API 条目在快照 diff 里吗**——变更要点里每个新增/移除的类型/成员应能在段 2 输出中指认（Analyzers 诊断 ID 例外，查段 3 + PalDiagnostics.cs）。
3. **修复条目说清"之前会怎样"吗**——写不出触发语义的条目降级为〔内部〕条目，不进变更要点。

### 12.4 Phase 3——起草（§11.4 模板）

- `[Unreleased]` 原料 + 事实清单 → 变更要点（新增/修复/性能/依赖/文档/验证，每条带短标题）。
- 历史轮次叙事**原文不删**（冻结）。
- 变更要点措辞自查：消费者视角、无内部术语（ITM/轮次/探针/姊妹须标〔内部〕或外行化——公开诊断 ID PDDD0xx/PALxxx 例外）。

### 12.5 Phase 4——校验（机械 + 人工六问）

```bash
dotnet run scripts/changelog-check.cs    # FAIL=阻断（回 Phase 3）；WARN=人工裁决
```

人工六问（逐条答"是"才过）：①每条能回答"对我的影响"？②每个数字有实测/账本口径且标注来源？③每条有锚点（类型/成员/文件）？④每条 Fixed 说清"之前会怎样"？⑤分类层无内部叙事泄漏？⑥头部引用块（范围/兼容性/组织方式）齐备？

### 12.6 Phase 5——转正（与版本三件套同次提交，先于 tag）

`[Unreleased]` 改题 `[X.Y.Z] — 日期` + 顶部新增空 `[Unreleased]` + 头部"当前版本/发布状态"更新，**与 `Directory.Build.props`/README badge 同一次提交**（§11.4 规则 6）。转正后 `changelog-check.cs` 必须 0 FAIL。

### 12.7 Phase 6/7——发布与事后同步

- **P6**：按 §5.1 打 tag 推送 → release.yml 在 pack 前过 `changelog-check`（C1–C10），并以 `scripts/release-notes.cs` 从转正后的 CHANGELOG 版本段**派生** GitHub Release body（头条 + 升级须知 + 本版变更（短标题 + 首句摘要）+ 包清单，体量 ≤4000 字符，零二次编辑，2026-11-25 起）。
- **P7**：发布后再改 CHANGELOG（勘误/重构），GitHub Release 页 body **不会**自动更新——需手动同步页面并注明"事后勘误"（v2.1.0 实录：发布当晚重构 [2.1.0] 段，Release 页保留旧版 body，靠仓库 CHANGELOG 为正本）。

### 12.8 流程失效回溯（每次发版后自检）

在 §九教训表追加一行回答三问：①本版条目有无事后发现失实？②失实根因在哪个 Phase 的哪个豁免？③对应 Phase 规则或门禁如何收紧？（首轮基线：v2.1.0 重构轮——教训 2/4 即本流程的立项依据）

---

## 附录 A：相关文件清单

| 文件 | 用途 |
|------|------|
| `Directory.Build.props` | 版本号真源 + 包元数据 + SourceLink 配置 |
| `.github/workflows/release.yml` | 发布 workflow（v2.0.0 起在用） |
| `.github/workflows/ci.yml`（已创建） | CI 主流程 |
| `CHANGELOG.md` | 变更日志（GitHub Release body 来源） |
| `README.md` | 包页面展示用 README |
| `docs/branch-flow.md` | 分支与发布流程（精简版） |

## 附录 B：常用命令速查

```bash
# 查看当前版本
grep -E "VersionPrefix|VersionSuffix" Directory.Build.props

# 查看远程 tag
git tag --list "v*" --sort=-version:refname | head -5

# 查看 release workflow 历史（首次发布后）
gh run list --workflow=release.yml --limit 5

# 查看已发布包
gh api repos/yuebo119/PalDDD/releases --jq '.[].tag_name'

# 验证本地 pack 产物
unzip -p /tmp/release-preview/PalDDD.Core.*.nupkg '*.nuspec' | head -20

# 统计公开发布包数
find src -name "*.csproj" | xargs grep -l '<IsPackable>false' | wc -l   # 不发布数
find src -name "*.csproj" | wc -l                                        # 总数 - 不发布数 = 发布数
```
