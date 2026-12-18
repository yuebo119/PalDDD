# ADR 043：持久化单栈收敛到 PalORM

> 状态：**提案（2026-12-18，M0 决策草案，待评审）**
> 日期：2026-12-18
> 关联：[方案 §5.1](../design/palddd-6x-roadmap-2026-12-18.md)、[任务 M0-01/M1](../design/palddd-6x-roadmap-tasks-2026-12-18.md)、ADR-020（被本文替代）、ADR-049
> M0 探针（2026-12-18）：[m0-probe-results](../design/m0-probe-results-2026-12-18.md) M0-08 在 win-x64 上用 SQLite/真实 PostgreSQL 18.6/真实 MySQL 8.4.11 完成七组件 NativeAOT 实跑通过；linux-x64 CI 守卫待 M1-02 落地。
> 替代：ADR-020《三栈并行策略与 Dapper 栈退役路线》（含“EF Core 长期共存”承诺）

## 消费状态

| 项 | 值 |
|------|-----|
| 落盘日期 | 2026-12-18 |
| 评审状态 | 提案：待 M0-08 探针与用户确认后转「已采纳」 |
| 兼容性 | 6.0.0 删除 Dapper 4 包 + EF Core 5 包属于 SemVer Major；已有包版本保留并标记 Deprecated |
| 触发原因 | 项目战略确定为仅保留 PalORM 栈；三栈并行的维护与文档成本高于收益 |

## 背景

1. 当前 `src/` 有 38 个项目、36 个可打包 NuGet 包；其中 Dapper 4 包（`PalDDD.Dapper`/`.Sqlite`/`.PostgreSql`/`.MySql`）与 EF Core 5 包（`PalDDD.Repository.EFCore`/`.Transactions.EFCore`/`.EventLog.EFCore`/`.Idempotency.EFCore`/`.Projections.EFCore`）维护同一组 Outbox/Inbox/Saga/EventLog/Projection/Idempotency 抽象。
2. `docs/aot-matrix.json` 显示 EF Core 5 包为 `unsupported`；Dapper 栈为调用点级 AOT；PalORM 为源生成 AOT 主线。
3. 2026-12-18 分析核实：`samples/PalDDD.DapperAotProbe` 是当前唯一在真实 PostgreSQL 18.6 / MySQL 8.4.11 上做 `PublishAot=true` 六组件实跑的持久化栈；`samples/PalDDD.PalOrmSample` 仅覆盖 SQLite 的 Outbox/UnitOfWork/FTS5/JSON1。PalORM 的 PG/MySQL AOT 链路尚未进入 CI 实证。
4. `src/PalDDD.PalORM.PostgreSql/PalDDD.PalORM.PostgreSql.csproj` 注释已声明方言特有能力（JsonbExtensions/Auditor/SoftDelete/Sharding/ReadWriteRouter 等）将逐步从 Dapper 方言包迁移（后续 PR），目前尚未完成；PG LISTEN/NOTIFY 已有 PalORM 实现，但重连上限与 Dapper 版存在行为差异。
5. ADR-020 曾裁决 Dapper 退役延后转为“三栈平等”，并把 EF Core 列为“长期共存项，不是退役候选”；本决策需要在 ADR 层显式推翻这两条。

## 方案

| 方案 | 做法 | 优点 | 缺点 | 结论 |
|---|---|---|---|---|
| A 立即删除 | 6.0.0 直接删 9 包与相关测试/文档 | 最快减少维护面 | 删除前 PalORM PG/MySQL AOT 无 CI 实证；Dapper 方言能力静默丢失；违反 SemVer 弃用流程 | 否决 |
| B 冻结不删 | 保留 9 包但停止更新 | 保留兼容 | 仍须承担构建、测试、覆盖率、门禁、基准、依赖漏洞扫描与文档承诺；形成死支持面 | 否决 |
| **C 分阶段退役（推荐）** | 5.x 冻结并标 Deprecated；M0-08 补 PalORM 三方言六组件 AOT 探针；逐项裁决 Dapper 独有方言能力；6.0.0 删除 9 包并发布迁移指南；旧 NuGet 保留并标 Deprecated | 保住 AOT 承诺与迁移路径；删除面一次性清偿 | 需要投入 PalORM 三方言 AOT 探针与迁移文档；6.0.0 是破坏性版本 | **采纳** |
| D 拆到独立仓库 | 把 Dapper/EF 栈移到另一仓库维护 | 主仓聚焦 | 无外部维护者，版本/兼容/CI 仍需成本，NuGet 命名与依赖协调复杂 | 否决（如有外部维护者可重评） |

### Dapper 独有方言能力处置表（M1-01 逐项落地）

| 能力 | 候选去向 |
|---|---|
| PG 通知器（`PalOrmPostgreSqlOutboxNotifier`） | 已迁入 PalORM；记录 5 次重连上限 vs Dapper 无限重连差异 |
| SQLite FTS5/JSON1 | 已双栈（PalORM 已有）；保留 PalORM 实现 |
| SQLite PRAGMA 分级优化 | 迁 PalORM 或明确移除（M1-01 定） |
| PG JSONB / MultiHost / ReadWriteRouter / Sharding / SoftDelete / Auditor / ReportHelper / Pipeline / DataSourceRegistration | 逐项三选一：迁 PalORM / 明确移除（CHANGELOG Removed + 迁移说明）/ 后续可选 |
| MySQL MultiHost / PerformanceOptimizer | 同上 |

## 决策

**采纳方案 C：PalORM 为唯一持久化栈；Dapper/EF Core 9 包在满足前置条件后于 6.0.0 删除，不采用“立即删除”或“冻结不删”。**

1. **删除前硬门槛**：`PalOrmAotProbe`（或扩展 PalORM 样本）在 CI 中对 SQLite + 真实 PostgreSQL + 真实 MySQL 完成 Outbox/Inbox/Saga/EventLog/Idempotency/ProjectionCheckpoint 六组件 + UnitOfWork 的 `PublishAot=true` 发布并实跑通过；未转绿不删 Dapper。
2. **能力不静默消失**：Dapper 独有方言能力按上表逐项裁决并落地（迁移代码 + 测试或显式移除文档）；`PalDDD.Shared`（PalORM SQLite FTS/JSON 共享源码、分析器/Hosting 共享代码）与 `docs/sql`（PalORM DDL 真源）保留。
3. **EF Core 迁移**：不再提供 EF Core 适配；迁移指引覆盖 `OutboxDomainEventInterceptor` → `DomainEventOutboxBridge.PersistAsync`、`IUnitOfWork`、`docs/sql` 手工 DDL，并明确不再提供 EF Migration/LINQ/ChangeTracker/Interceptor 集成。
4. **发布与归档**：旧 NuGet 包不删除，标 Deprecated；保留 `v5.0.0` tag 或 `support/5.x` 分支；源码保留在 Git 历史/归档 tag 中；不重写历史 `docs/review/*`。
5. **数量同步**：删除后源项目 38→29、可打包包 36→27、测试项目 16→15；同提交更新 `README*`、`docs/release.md`、`docs/aot-matrix.json`、`docs/features.md`、`docs/architecture.md`、公共 API 快照与覆盖率基线。
6. **包数控制**：后续新增能力优先并入现有包（Projection 读模型进 `PalDDD.Projections` + `PalDDD.PalORM`；OpenAPI 元数据助手进 `PalDDD.Hosting.AspNetCore`），新增包须在 ADR 中说明不可合并理由。

## 后果

### 正面
- 持久化维护面收敛为一套 SQL/租约/fencing/测试矩阵；AOT 主栈与测试资源集中。
- 文档、模板、Ops、Projection 新能力只需面向 PalORM 设计与验证。
- 消除三栈并行导致的语义克隆同步成本与发布包数量。

### 负面
- EF 生态用户失去 Migration/LINQ/Interceptor/ChangeTracker 集成；Dapper 手写 SQL 与方言用户需迁移到 PalORM 或固定在 5.x。
- 6.0.0 是破坏性发布，必须伴随迁移指南、弃用提示与充足测试。
- 删除前需补齐 PalORM 三方言 AOT 证据与方言特性处置，短期工作量增加。

### 风险
- PalORM PG/MySQL 在 NativeAOT 下若出现驱动/SQL 生成阻断，M0-08 必须先暴露；必要时延迟 6.0.0 删除并在先期评测基础上修复。
- Dapper 独有方言能力被误删或静默降级：以 M1-01 逐项表 + CHANGELOG + 迁移指南为准。
- 旧消费者升级路径不清：NuGet 保留 + Deprecated 文案 + 迁移文档 + 支持分支兜底。

## 替代方案（已评估并拒绝）

- **立即删除**：无 PalORM 三方言 AOT 实证、无方言能力处置、无迁移窗口，直接破坏 AOT 承诺，拒绝。
- **冻结不删**：继续支付全部 CI/测试/门禁/依赖安全成本且对外暗示仍受支持，最差中间态，拒绝。
- **长期维护三栈**：与“只保留 PalORM”的战略决定冲突，重复维护成本已由历史审计与测试矩阵体现，拒绝。
- **把 Dapper/EF 移至独立仓库**：当前无外部维护者与独立发布/兼容机制，收益不抵成本，默认拒绝；若未来出现外部维护者可另立 ADR 重评。
