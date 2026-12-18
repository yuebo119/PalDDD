# Pal.DDD 6.x 产品化与 AOT 完善方案（2026-12-18）

> **状态**：已采纳并实施（2026-12-18 用户批准“按方案完整实施”；本文件为设计口径，交付证据见任务清单）。
> **进展**：M0 12/12、M1 13/13 已完成（2026-12-18，见探针结果与任务清单）；M2–M5/S1–S7 未开始。
> **基线**：`dev` @ `5772234`，版本 `5.0.0`；38 个源项目 / 36 个可打包 NuGet 包 / 16 个测试项目（M1 后当前：6.0.0 发行前准备，29 源项目 / 27 包 / 15 测试项目）。
> **配套任务清单**：[palddd-6x-roadmap-tasks-2026-12-18.md](palddd-6x-roadmap-tasks-2026-12-18.md)。
> **M0 探针结果**：[m0-probe-results-2026-12-18.md](m0-probe-results-2026-12-18.md)。
> **依据**：2026-12-18 全系统功能与 AOT 分析、单持久化栈退役讨论、仓库现有 ADR/门禁，以及 Microsoft .NET 11 官方文档（OpenAPI、Minimal API Validation、Native AOT）。
> **性质**：方案与决策记录；M0 起草的 ADR-043～049 已随 6.x 路线方案批准转为「已采纳」（2026-12-18）。

---

## 1. 结论摘要

**目标态**：把 Pal.DDD 收敛为 **PalORM 单持久化栈、NativeAOT 一等公民、具备生产级开发/运维配套** 的 DDD/CQRS/消息/投影基础设施库。

八项用户约定的工作全部纳入，并补充了上一版方案缺失的横切支撑面：

| # | 工作项 | 归属波次 | 结论 |
|---|---|---|---|
| 1 | 只保留 PalORM，去除 EF Core 栈与 Dapper 栈 | M1 / 6.0.0 | 做，但以 PalORM 三方言 AOT 探针转绿与 Dapper 方言能力逐项裁决为前置；不在 5.0.0 直接删 |
| 2 | 应用模板 / `dotnet new` / 脚手架 | M3 / 6.2.0 | 新增 `PalDDD.Templates`（webapi / worker / domain），全部默认 AOT-first，CI 实装实编实跑 |
| 3 | 运维/管理面缺失 | M3 / 6.2.0 | 新增 `PalDDD.Operations` + `Hosting.AspNetCore.Operations` + AOT CLI + 扩展健康检查；Saga 恢复改为持久化决策 |
| 4 | Hosting 集成偏原语 | M2 / 6.1.0 | OpenAPI 元数据（.NET 11 OpenApi 支持 AOT）、官方源生成验证接入、幂等端点过滤器、授权边界模板化 |
| 5 | Message broker 偏薄且非 AOT | M4 / 6.3.0 | 传输无关可靠消费层 + 新 AOT 传输路径（候选 NATS JetStream，M0 探针裁决）；Kafka/RabbitMQ 保留为可选 JIT 适配器 |
| 6 | Projection 只到检查点 | M5 / 6.4.0 | 读模型存储抽象 + 检查点/读模型同事务 + 双代在线重建与原子切换 + 运维 job |
| 7 | 可观测性不完整 | M1 基线 + M2 | 接线 2 个 Activity 工厂；新增 `PalDDD.Observability`（OTel 分支按 AOT 探针裁决）；健康/指标/SLO 成文 |
| 8 | 文档漂移 | M1 起贯穿 | 修当前矛盾 + `doc-truth` 单一真源生成/校验 + 历史文档分层 |

**关键判断**（事实与前提）：

- Dapper 4 包是当前 PG/MySQL 唯一经过 CI NativeAOT 实跑的持久化栈；`PalDDD.PalORM` 的 AOT 样本只覆盖 SQLite 的 Outbox/UoW/FTS5/JSON1。删除 Dapper 前必须补齐 PalORM 三方言六组件 AOT 探针。
- Kafka（`Confluent.Kafka`）与 RabbitMQ（`RabbitMQ.Client`）客户端上游当前未进入本仓 AOT 支持矩阵；“全面 AOT”只能通过框架分层 + 选定 AOT 安全传输实现，不能靠改 csproj 声明实现。
- ASP.NET Core 的 `Microsoft.AspNetCore.OpenApi` 在 .NET 11 官方声明兼容 Native AOT；`Microsoft.Extensions.Validation` 使用源生成校验元数据。二者仍需本项目自己的 `PublishAot` 探针确认。
- OpenTelemetry .NET SDK 的 AOT/裁剪兼容性必须实测，未过探针前不得宣称 AOT 支持。
- 当前 README/`docs/testing.md` 等与 `docs/aot-matrix.json`、`Directory.Build.props` 存在已知漂移；文档机制单一是 M1 的硬要求。

---

## 2. 上一版方案完整性自审与补强

上一版覆盖了 8 项主线、版本波次与关键前置，但对照“可直接组织生产交付”的标准，发现并补齐以下 10 类缺口：

| # | 原方案缺口 | 本版补强 |
|---|---|---|
| 1 | 方案依赖大量新增表（Saga 决策、消息重试/DLQ、投影代/读模型、运维审计），但**没有 Schema/迁移与 DDL 分发方案**；PalORM 自身无迁移引擎 | 新增横切工作流 S1：DDL 入包/迁移脚本版本表/引导 API/5.x→6.x 及 Dapper/EF 数据迁移指南 |
| 2 | 安全只写到 Ops 授权与验证，缺少**威胁模型、载荷上限、TLS/SASL、日志脱敏、依赖供应链** | 新增 S2 安全与隐私工作流及门禁验收项 |
| 3 | 没有系统化的**兼容、行为开关、弃用与回滚**策略 | 新增 S3：6.0 破坏窗口、Minor 加法规则、特性开关、Promote/行为回退边界、NuGet 弃用流程 |
| 4 | 新能力缺少**性能与容量预算**（健康检查扫描、Ops 分页、重建吞吐、消费重试） | 新增 S5：每个新热路径注册基准/EPSL，健康查询有界，给出容量基线 |
| 5 | 没有把测试基建（假存储、故障注入、AOT 探针、模板探针、CI 时长）作为独立工作流 | 新增 S4：扩展 `PalDDD.Testing`、故障注入开关、AOT 探针矩阵、CI 预算 |
| 6 | 未明确**数据生命周期**（新表保留清理、旧投影代、Saga 决策、DLQ 与幂等表） | 纳入 S1/S3 与各功能章节：保留策略、清理任务、归档/删除边界 |
| 7 | 缺少**发布/支持运营**：6.x 迁移指南、支持分支、Release Notes、包弃用、`AGENTS.md`/文档地图同步 | 新增 S6，并与 `docs/release.md`、`docs/versioning-strategy.md` 对齐 |
| 8 | 决策点散落正文，用户无法集中拍板 | 第 7 节集中列出决策门与待裁决点（含推荐与放弃理由） |
| 9 | 模板/新包会引入本地 feed、包计数、公共 API 快照、覆盖率基线等联动，原方案只提原则 | 各阶段任务清单显式包含联动项，避免“删完/加完后门禁红” |
| 10 | 原方案缺少**非目标、风险登记、粗估工作量、阶段 DoD** | 第 3/8/9/10 节补齐，任务清单附依赖与验收 |

**仍保持不变的边界**：不重写成应用框架，不内置 IdP/UI/通用仓储/分布式事务，不自研 Kafka/AMQP 协议栈，不把未验证的第三方依赖声称为 AOT。

---

## 3. 范围、非目标与约束

### 3.1 范围内

- 单持久化栈收敛（PalORM 三方言）与删除 Dapper/EF Core 9 个源项目。
- 面向使用者的生产化接口：模板、运维端点/CLI、Hosting 集成、AOT 消息、在线投影、可观测与文档真源。
- 新能力对应的 PalORM 表、DDL、迁移与保留策略。
- 与现有仓库纪律一致：每项契约变更走 ADR、公共 API 快照、门禁、覆盖率/基准基线、CHANGELOG 与同提交文档。

### 3.2 非目标（明确不做）

- 不提供 Web 管理后台、仪表盘 UI、SaaS 控制面。
- 不实现认证提供方/用户体系/多租户隔离中间件本身（只提供授权策略接入点与模板示例）。
- 不提供通用 `IRepository<T>` 或新 ORM 查询语言；读模型存储只做显式键的文档/键值抽象，复杂查询交还应用。
- 不实现分布式事务（2PC/TCC）；跨服务一致性继续依赖 Outbox/Inbox/Saga 与幂等。
- 不在仓库内从零实现 Kafka/AMQP 线协议客户端；AOT 目标通过选定 AOT 安全传输或进程外网关实现。
- 不承诺 EF Core/MongoDB/SQL Server/NoSQL 适配；PalORM 方言仅 SQLite/PostgreSQL/MySQL。
- 不强制引入 OpenTelemetry 才能使用框架；BCL `ActivitySource`/`Meter` 永远是第一层契约。

### 3.3 硬约束

- 单目标 `net11.0`（ADR-005）；NativeAOT/trimming 全局基线不变。
- 新公开 API 零反射、无动态代码生成（`PalDDD.Core` 的 `ISpecification.Compile()` 例外继续标注）。
- 所有新增/修改门禁遵守仓库七步规程（file-based C#、`--selftest` 正负例、隔离变异探针、`gate-audit` 登记、CI/钩子接线、同提交文档、真实仓库跑一次变异）。
- 任何“支持 AOT”声明必须先有 `PublishAot=true` + 目标 RID 实跑证据；未验证前状态只能是 `conditional` 或 `unsupported`。
- 版本策略遵循 [docs/versioning-strategy.md](../versioning-strategy.md) 与 [docs/release.md](../release.md)。

---

## 4. 总体路线与依赖

### 4.1 波次、版本与退出标准

| 波次 | 版本 | 主题 | 范围 | 退出标准（摘要） |
|---|---|---|---|---|
| **M0** | 无（预研） | 决策与关键探针 | ADR 草案 + 5 组探针（PalORM 方言 AOT、OpenAPI/Validation AOT、AOT broker、OTel AOT、Saga 重入） | 探针结论入库；ADR 草案就绪；`docs/design/` 方案与任务清单评审通过 |
| **M1** | **6.0.0** | 单栈收敛 + 可信地基 | 项 1、8 基线、7 的活动接线；PalORM 三方言 AOT CI | 9 包移除；29 源项目/27 包/15 测试项目；AOT/门禁/基准/文档全绿；迁移指南与弃用完成 |
| **M2** | **6.1.0** | Hosting 生产化 + 可观测 | 项 4、7 | OpenAPI/验证/幂等/授权模式与 `PalDDD.Observability` 完成，JIT+AOT 测试通过 |
| **M3** | **6.2.0** | 运维管理面 + 模板 | 项 3、2 | Ops 核心/端点/CLI/健康检查 + 三套模板实装实编实跑 |
| **M4** | **6.3.0** | Messaging 2.0 + AOT | 项 5 | 可靠消费链路 + AOT 传输实证 + Kafka/RabbitMQ JIT 契约同步 |
| **M5** | **6.4.0** | Projection 2.0 | 项 6 | 读模型抽象/事务提交/在线双代切换 + Ops/CLI/测试完成 |
| **收尾** | 6.4.x / 6.5.0 | 加固与文档收口 | 横切 S1–S6 验收 + 全链路压测/混沌/审计 | 全矩阵绿；无未登记行为变更；文档真源零漂移 |

### 4.2 依赖关系

```text
M0（ADR + 探针）
 ├─> M1 单栈收敛（6.0.0）
 │    ├─> M2 Hosting + Observability（6.1.0）
 │    │    ├─> M3 Ops + CLI + Templates（6.2.0）
 │    │    └─> M5 Projection 2.0（6.4.0，依赖 M2 的 Ops 宿主模式）
 │    └─> M4 Messaging 2.0（6.3.0；与 M2/M5 可并行，但 M4 的 Ops DLQ 端点依赖 M3）
 └─> S1–S6 横切工作流贯穿 M1–M5
```

- **关键路径**：M0 探针（尤其 PalORM 三方言 AOT 与 AOT broker 选型）→ M1 → M3 模板 / M5 投影。
- 不满足前置不发版：M1 不进 6.0.0 删除窗口，M4 不进入编码前先锁定传输选型。

### 4.3 相对工作量粗估（AI 辅助、单主线、仅供排期）

| 波次 | 规模 | 主要不确定性 |
|---|---|---|
| M0 | S（约 0.5–1 周当量） | 探针失败后的备选选择 |
| M1 | L（约 2–4 周当量） | 测试/基准/门禁迁移面大（9 包 × 全仓引用） |
| M2 | M（约 1.5–3 周当量） | Validation/OpenAPI 在手动绑定端点上的适配、OTel AOT |
| M3 | L（约 2–4 周当量） | Saga 持久化决策、Ops 安全边界、模板矩阵 |
| M4 | XL（约 4–7 周当量） | AOT 传输选型落地、消息语义/故障测试 |
| M5 | XL（约 4–6 周当量） | 在线切换并发正确性、读模型契约与迁移 |
| 收尾 | M（约 1–2 周当量） | 混沌/容量/审查发现 |

---

## 5. 逐项设计

### 5.1 单持久化栈收敛（M1 / 6.0.0，对应项 1）

**前置硬门槛**

1. **ADR-043 单栈收敛**：替代 [ADR-020](../decisions/020-persistence-stack-retirement-roadmap.md)（原 ADR 承诺 EF Core 长期共存、Dapper 退役延后，必须显式推翻）；包含包清单、时间表、方言特性去向、迁移指南、NuGet 弃用、回滚点。
2. **PalORM 三方言 AOT 探针**（`PalOrmAotProbe` 或扩展 `PalOrmSample`）：
   - SQLite + 真实 PostgreSQL + 真实 MySQL；
   - Outbox / Inbox / Saga / EventLog / Idempotency / ProjectionCheckpoint 六组件 + UnitOfWork；
   - CI `PublishAot=true` 发布并实跑二进制；未绿不删 Dapper。
3. **Dapper 独有方言特性裁决**（逐项三选一：迁 PalORM / 明确移除 / 后续可选）：
   - PG：JsonbExtensions、MultiHost、ReadWriteRouter、Sharding、SoftDelete、Auditor、ReportHelper、Pipeline、DataSourceRegistration；
   - MySQL：MultiHost、PerformanceOptimizer；
   - SQLite：PerformanceOptimizer（PRAGMA 分级优化；FTS5/JSON1 已有 PalORM 双栈）；
   - 注意 PG 通知器两栈重连行为差异（PalORM 上游 5 次上限 vs Dapper 无限重连），需在 ADR 中记录。

**删除范围**

| 区域 | 动作 |
|---|---|
| `src/` | 删 9 项目：`PalDDD.Dapper`、`.Dapper.Sqlite`、`.Dapper.PostgreSql`、`.Dapper.MySql`、`.Repository.EFCore`、`.Transactions.EFCore`、`.EventLog.EFCore`、`.Idempotency.EFCore`、`.Projections.EFCore` |
| 项目引用 | 清理 `PalDDD.Core`/`PalDDD.Transactions` 面向 Dapper/EF 的 `InternalsVisibleTo`；`PalDDD.Aot.csproj` 移除 `PalDDD.Dapper` 引用 |
| 元包 | `PalDDD.Extension` 实际未引用 Dapper/EF，无需改依赖；勘正其过时注释 |
| 保留 | `PalDDD.Shared`（PalORM SQLite FTS/JSON 共享源码、分析器稳定名、Hosting 共享探测）；`docs/sql` 作为 PalORM DDL 真源 |
| 依赖 | CPM 移除 `Dapper`/`Dapper.AOT`/EF Core 四项；保留 Npgsql/MySqlConnector/Microsoft.Data.Sqlite 供 PalORM 与测试 |
| 测试 | 删 `PalDDD.Repository.EFCore.Tests`；清理 EventLog.Tests 中 EF 用例；Integration.Tests 逐文件分拣；`CrossStack*MatrixTests` 改 InMemory + PalORM；`DialectProbeTests` 改 PalORM |
| 快照/基线 | 公共 API 快照移除 9 包；`coverage-baseline.json` 与 `docs/test-coverage-baseline.md` 重录；计数 38→29、36→27、16→15 |
| 基准/EPSL | 清理 Dapper/EF 基准车道，`bench-registry.json`/`perf-budgets.md`/`docs/performance.md` 重录 |
| 门禁/CI | 删 `scripts/dapper-param-guard.cs` 及 hook 触发；同步 `hook-pre-commit.cs`/`gate-audit.cs`/`count-audit.cs`/`license-policy.cs`/`template-compile-probe` 等；移除/替换 `dapper-aot-probe`、`dialect-probe`；同步 `.github/workflows/release.yml` 中 tag 发布前置的 CI job 硬编码清单（当前含 `dapper-aot-probe`） |
| 样本/文档/NuGet | 删 `samples/PalDDD.DapperAotProbe`；同步 README×2、features/architecture/aot/testing/usage/tutorial/release 等；旧 NuGet 包标 Deprecated、保留 tag/分支，不删除已发布版本 |

**验收**：PalORM 三方言 AOT 探针绿；全仓构建/测试/覆盖率/门禁/基准/AOT job 绿；文档与 `aot-matrix.json` 一致；迁移指南与弃用说明发布。

---

### 5.2 应用模板 / `dotnet new` / 脚手架（M3 / 6.2.0，对应项 2）

**交付物**：`PalDDD.Templates`（NuGet 模板包）。

| 模板 | 形态 | 默认内容 |
|---|---|---|
| `palddd-webapi` | AOT-first Minimal API 服务 | `AddPalDDD()` + 闭合 handler、`MapCommand`/`MapQuery`、OpenAPI、请求/领域验证、幂等端点、Ops 端点、健康检查、`PalLogging`/Observability、PalORM 数据库、源生成 `JsonSerializerContext` |
| `palddd-worker` | 后台处理器服务 | Outbox/Saga/Projection 处理器、PalORM、健康检查、日志/观测 |
| `palddd-domain` | 类库 | Core + SourceGen + Analyzers，强类型 ID/领域事件/`[GenerateMessage]` 示例 |

**参数**：`--db sqlite|postgresql|mysql`；`--include-observability true|false`；M4 后增加 `--broker none|nats`；M5 后增加 `--include-projection true|false`。

**硬规则**

- 模板默认 `PublishAot=true`（webapi/worker），禁止反射 JSON、禁止 `AddPalCoreStack()`、只用闭合注册与 `JsonTypeInfo`。
- 写端点示例链 `RequireAuthorization(policy)`；Ops 策略必需；`/health` 暴露策略注明。
- 模板生成 `global.json`/`Directory.Build.props` 最小集合、`PublishAot` 说明、AOT 发布命令、数据库 DDL 初始化指引（依赖 S1）。
- 模板内容全部经过编译探针；新增模板打包与实装探针纳入 CI（本地 NuGet feed：先 pack 当前库到临时 feed，再 `dotnet new install`）。
- 模板矩阵：3 模板 × 3 方言 `dotnet build`；至少 webapi+SQLite 完成 PublishAot + 实跑 `/health/live`（可控 CI 时长，其余放 nightly 或扩展）。

**文档**：新增 `docs/templates.md`（用法/参数/发布/限制），更新 README/USAGE/tutorial 的“从零开始”。

---

### 5.3 运维/管理面（M3 / 6.2.0 + M5 扩展，对应项 3）

**包布局（控制包数）**

- `PalDDD.Operations`：核心服务与模型（不依赖 ASP.NET Core）。
- `PalDDD.Hosting.AspNetCore.Operations`：HTTP 端点与扩展健康检查（依赖 `Operations` + `Hosting.AspNetCore`）。
- `tools/PalDDD.Cli`：NativeAOT 薄客户端（只走 Ops HTTP API，不直连数据库，避免绕过授权/审计）。
- 不把 Ops 硬塞进 `PalDDD.Hosting.AspNetCore`，避免所有 Web 宿主被强制引入 Projections/EventLog 等面。

**功能范围**

| 领域 | 读/写能力 |
|---|---|
| Outbox | 摘要（Pending/Dead 数、最老年龄）、Dead 分页列表、单条/批量重投（复用 `RequeueDeadAsync`，批次上限、幂等语义、返回逐项结果） |
| Inbox（顺带） | Failed/僵尸 Processing 计数与列表（可选） |
| Saga | 按状态列 `AwaitingHumanDecision`/`CompensationFailed`/Active；详情；提交人工决策并恢复；可选显式补偿（高风险需 reason/actor） |
| Projection | 基础状态/Replay（M3）；代/进度/滞后/在线重建 job/Promote/Cancel/Retire（M5） |
| 健康 | 扩展健康检查（见下节） |

**Saga 恢复持久化（关键设计）**

- 现状：`DefaultSagaManager` 中断条目为进程内字典，`ISagaManager.ResumeAsync` 声明状态不自动持久化；HTTP/CLI 直接调它无法支撑多实例和重启。
- 方案：
  1. 新增 `ISagaDecisionStore`（内存 + PalORM 实现），表 `saga_decisions`：`saga_id`、`decision_id`、`decision_type`、payload（bytes/content-type/schema version）、`status`（Pending/Leased/Applied/Failed）、`attempts`、租约字段、`actor`/`reason`、时间戳；唯一约束防重复决策。
  2. 显式闭合注册 `AddPalSagaDecision<TState,TDecision>(...)`（源生成 `JsonTypeInfo` + 闭合 DI 工厂），AOT 安全，禁止反射发现。
  3. `SagaDecisionProcessor` 后台租约消费：加载状态、解析编排器、以决策为事件重入、PalORM 事务内保存状态并标记 Applied；租约/fencing 与现有 Saga 租约契约对齐。
  4. M0 先验证“新进程构造 `Saga<TState>` 后以决策重入”的语义；若依赖实例闭包状态，须改为事件重放/显式约束并在 ADR 记录。
  5. 旧 `ISagaManager` 保留兼容，标注进程内语义；模板与 Ops 一律用持久化决策。

**端点契约**

- `MapPalOperations("/pal/ops", options => options.RequireAuthorization("PalOpsPolicy"))`，**fail-closed**：无授权策略/未显式允许仅 Development 匿名时启动失败。
- 路由（示例，路径最终以 ADR 为准）：
  - `GET /pal/ops/outbox/summary`、`GET /pal/ops/outbox/dead?limit=&cursor=`、`POST /pal/ops/outbox/dead/{messageId}/requeue`、`POST /pal/ops/outbox/dead/requeue`
  - `GET /pal/ops/sagas?status=...`、`GET /pal/ops/sagas/{id}`、`POST /pal/ops/sagas/{id}/decisions`
  - `GET /pal/ops/projections`、`POST /pal/ops/projections/{name}/replay|rebuild`、`GET /pal/ops/jobs/{id}`、`POST /pal/ops/jobs/{id}/cancel|promote|retire`
- 全部源生成 JSON（`JsonTypeInfo`）、ProblemDetails、400/401/403/404/409/422/503 语义；actor/reason/correlation 进日志/Activity（不记录敏感载荷）；keyset 分页与批次上限；操作不得绕过 Store 的租约 fencing。
- CLI 命令与端点一一对应，`PALDDD_OPS_URL` + token（环境变量/安全存储）配置，`--json` 输出；退出码区分成功/无操作/冲突/认证失败/网络失败。发布为自包含 AOT 二进制（`dotnet tool` 形态另行验证，不作为首版前置）。

**扩展健康检查**

- 现有 `AddPalHealthChecks`（broker/outbox）保留；扩展检查放 `Hosting.AspNetCore.Operations`。
- 覆盖：Outbox Dead/最老 Pending、Inbox Failed/僵尸 Processing、Saga AwaitingHumanDecision/CompensationFailed、Projection 检查点滞后、Broker `IMessageBrokerHealth`。
- 区分 liveness（不查依赖）与 readiness（DB + 关键依赖）；提供 `MapPalHealthEndpoints("/health/live", "/health/ready")`。
- 所有探测：有界 `LIMIT`/计数、走索引、超时与短缓存、失败时 `Degraded`/`Unhealthy` 不抛未处理异常；未注册存储保持现有语义；禁止全表扫描。
- 阈值来自 Options（ValidateOnStart），默认值须保守并附文档。

---

### 5.4 Hosting 生产化（M2 / 6.1.0，对应项 4）

**OpenAPI**

- 事实：.NET 11 `Microsoft.AspNetCore.OpenApi` 官方支持 trimming/Native AOT，默认 OpenAPI 3.2。
- `MapCommand`/`MapQuery`/`MapStreamQuery`/断线续跑端点补充显式元数据：操作名/tags/summary、请求/响应 schema（用已有 `JsonTypeInfo` 生成 `Accepts`/`Produces`）、状态码（200/400/401/403/404/409/500/504）、SSE `text/event-stream`、Run 响应头。
- 在 `PalDDD.Hosting.AspNetCore` 提供不依赖 `Microsoft.OpenApi` 类型的小型元数据 helper；应用按官方 `AddOpenApi()`/`MapOpenApi()` 接入；模板默认启用。
- 验证：JIT 与 AOT 样本读取 OpenAPI JSON 断言路径/schema/状态码/SSE content-type。

**自动请求验证（AOT-safe）**

- HTTP 形状验证：接入 .NET 11 `Microsoft.Extensions.Validation`（源生成、DataAnnotations、支持 record/class）；`MapCommand`/`MapQuery` 手动反序列化绕过 Minimal API 自动参数绑定，因此需在反序列化后、分发前执行一次校验并映射 400 ProblemDetails。
- 官方 API 若无法覆盖手动绑定模型：在 Hosting 内实现 AOT-safe 适配器，禁止退回反射 `Validator.TryValidateObject`；M0 探针确认方案。
- 领域验证：保留 CQRS `ValidationBehavior` 自动管道；新增 `AddPalValidator<TRequest, TValidator>()` 显式注册助手（无扫描）；模板默认注册；两条验证分工写入文档。

**幂等端点集成**

- `.WithPalIdempotency(...)`（及/或 `MapCommand` 选项）：
  - 输入 `Idempotency-Key` 头（可配置 selector）、端点元数据派生 `OperationName`；
  - 调用现有 `IdempotencyProcessor`：首次执行并缓存成功响应（`JsonTypeInfo`），重放返回缓存并加 `Idempotent-Replayed: true`；
  - 并发同 key：返回冲突（409/425 按现有 State 语义锁定测试）；失败不缓存；缺 key 默认 400（可配置跳过）；
  - SSE/断线续跑端点不可启用（配置时 fail-fast）；
  - 依赖缺失（无 store/processor）时启动或映射 fail-fast。

**认证授权边界**

- 不实现认证提供方；所有 Map* 仍返回 `IEndpointConventionBuilder`。
- 增加可选授权策略参数/选项（挂 `.RequireAuthorization(policy)`）；Ops 端点强制策略；模板默认给写端点与 Ops 链策略。
- `/health` 暴露面延续现有说明；模板提供“内网/授权”两种写法。

**错误契约与安全**

- 统一 ProblemDetails 映射（400/404/415/422/504），错误详情不泄漏内部类型；`ExceptionMiddleware` 与端点绑定异常对齐。
- 请求体大小上限、内容类型校验、取消语义测试；文档写明限流/HTTPS/HSTS 属宿主责任。

---

### 5.5 Messaging 2.0 与 AOT（M4 / 6.3.0，对应项 5）

**事实约束**

- Kafka/RabbitMQ 客户端上游未进入本仓 AOT 矩阵；`PalDDD.Messaging` 只有 `NullMessageBroker`；现有默认 at-most-once；无消费侧重试/DLQ/延迟/请求响应/路由/租户。
- 结论：不能宣布“Kafka/RabbitMQ 客户端 AOT”。必须拆成 **传输无关可靠层** 与 **AOT 安全传输** 两层。

**A. 传输无关可靠层（AOT 安全，放 `PalDDD.Messaging`，PalORM 提供持久化）**

1. **消息信封与头**：`MessageId`、`SchemaVersion`、`ContentType`、`CorrelationId`、`CausationId`、`TraceParent/TraceState`、`TenantId`、`PartitionKey`、`RoutingKey`、`Attempt`、`ReplyTo`；显式构造，无 ambient 静态状态；源生成编解码。
2. **消费管线**：`MessageConsumptionPolicy`（最大尝试、退避、超时、DLQ 策略、Inbox 要求）、`PalMessageConsumer<TMessage>`/hosted 消费者：
   - 新消费者 API 默认 **at-least-once**（成功手动 ack，失败按策略重试/DLQ）；旧低层 `SubscribeAsync` 语义保留并文档标注 transport primitive。
   - 与 `IInboxStore`/`InboxProcessor` 集成（同 MessageId 幂等）；批量消费与批量 ack 复用既有契约。
   - 异常分类：可重试 vs 终止（毒消息）由策略/异常过滤显式决定。
3. **持久化重试与 DLQ**：新 PalORM 表（如 `message_delivery_failures`）：原信封/路由/attempt/next_attempt_at/状态/租约/最后错误/首次与最后失败时间/死信时间；后台处理器租约到期重发；失败耗尽入 Dead；支持 Ops/CLI 重投（关联项 3）。
4. **请求-响应**：`MessageRequestClient`/`IMessageRequester`：reply-to + correlation、`TimeProvider` 超时、取消传播；broker 能力 `SupportsRequestResponse`，不支持显式失败。
5. **路由与多租户**：`PartitionKey`/`RoutingKey`/`TenantId` 显式；Kafka 支持显式分区键（默认随机 Ulid 的行为变更登记 CHANGELOG，选项过渡）；RabbitMQ 支持 topic/direct exchange + routing key（默认 fanout 兼容旧拓扑，模板用新拓扑）；租户头 + subject/exchange 前缀辅助 + 订阅过滤；不引入全局静态上下文。
6. **反压/健壮性**：prefetch、批量大小、并发上限、连接/channel 健康状态、重连与订阅生命周期测试。

**B. AOT 传输策略（M0 决策门）**

1. **首选候选**：`PalDDD.Messaging.Nats`（JetStream）——单二进制 broker，支持 subject 路由、queue group、durable consumer、手动 ack/redelivery、request-reply、headers；**M0 必须用真实 NATS 容器完成 `PublishAot=true` + 实跑探针**，并过 `license-policy` 与版本钉扎。
2. **备选 A**：`PalDDD.Messaging.PalOrm` 数据库消息后端——复用 PalORM 三方言队列/租约/延迟/DLQ，适合同库/中小吞吐全 AOT 链路；不作为高吞吐跨服务首选。
3. **备选 B**：Broker Gateway（JIT sidecar）——面向必须用 Kafka/RabbitMQ 的 AOT 应用：AOT 客户端经 HTTP/2/gRPC（源生成 JSON）连网关，网关持有上游客户端；仓库提供契约与参考实现。
4. **Kafka/RabbitMQ 适配器**：保留为可选 JIT 包，升级到新信封/确认/路由/重试契约，不出现在 `PalDDD.Aot` 元包；矩阵状态维持 unsupported 或按探针结果更新；不强行修改 `IsAotCompatible`。

**验收**：真实 broker 容器上的故障注入（handler 失败→退避重试→DLQ→Ops 重投）、重复投递 + Inbox、批量 ack、请求响应超时/取消、分区/租户路由、断连重连；AOT 样本实跑选定 AOT 传输；文档/矩阵与实现一致。

---

### 5.6 Projection 2.0（M5 / 6.4.0，对应项 6）

**A. 读模型存储抽象**

- 在 `PalDDD.Projections` 新增显式键文档/键值抽象：`IProjectionReadModelStore<TKey, TModel>`（`GetAsync`/`UpsertAsync`/`DeleteAsync`/`ApplyBatchAsync`），仅用 `JsonTypeInfo<TModel>` 源生成序列化；复杂查询由应用自己的读库/仓储承担（非目标：替代 ORM）。
- 读模型文档带 `schema_version`，支持演进（SourceGen JSON + 显式转换，复用序列化演化纪律）。
- **原子提交（可选能力接口）**：`IProjectionAtomicCommitStore` 把检查点状态迁移与读模型批量写入置于同一 PalORM 事务；未实现该能力的自定义 store 保持旧行为（at-least-once，handler 必须幂等）。
- PalORM 新表（DDL 入 `docs/sql/*/000_schema.sql` + 迁移脚本）：
  - `projection_read_models`：`(projection_name, generation, key)` + payload/content_type/schema_version/updated_at/version；
  - `projection_generations`：`projection_name`、`generation`、`source_name`、`status`（Building/Ready/Active/RetiredPending/Retired/Failed/Cancelled）、时间戳、租约、actor/error；
  - `projection_generation_checkpoints`（按 generation 隔离的检查点/游标）。
- 新表路径独立于旧 `projection_checkpoints`，旧 `ProjectionProcessor`/`ProjectionRebuilder` 可继续工作；旧 `RebuildAsync` 标记为离线/有破坏性，文档引导在线方案。
- 数据生命周期：旧代保留期后 Retire；读模型行按 `(projection, generation)` 清理；决策/DLQ/重试表有保留策略与运维清理，不无限增长。

**B. 在线双代重建与原子切换**

- 接口：`IProjectionGenerationStore`、`ProjectionGeneration`、`IOnlineProjectionRebuilder`、`ProjectionRebuildJob`。
- 流程：
  1. `StartOnlineRebuild` 创建 G+1（Building），后台租约从源起点回放到新代读模型与检查点；G 继续服务读写。
  2. 源需要水位能力 `IProjectionSourceWatermark`（EventLog 源可提供；无水位源要求停写/静默窗口，否则 fail-fast）。
  3. `Promote`：取投影级切换锁/租约 → 暂停 G 写入（有界等待在飞批）→ 校验源水位未变且 G+1 已追平 → PalORM 事务内切换 active generation、标记 G RetiredPending → 释放；之后新写入只进 G+1，旧代迟到写入被 generation/fence 拒绝。
  4. 读侧：`IProjectionGenerationResolver` 解析 active generation（短 TTL 缓存/版本轮询）；Promote 后 ≤ 缓存 TTL 切到新代；多实例一致。
  5. 回滚策略：Promote 后默认不回滚（旧代缺切换后写入）；需要回滚时显式触发新一次重建/追平，ADR 写明。
  6. 观测：构建进度、回放条数、追平滞后、切换耗时/失败；低基数标签（projection/status，不含 key/ID）。
- Ops/CLI：projection 列表/状态、generations、start rebuild、job 查询/取消、promote/retire。
- 验收：持续写入下重建+切换不丢事件、最终状态正确、旧代写入被拒；崩溃/重启/租约过期恢复；三方言真库；读模型与检查点原子提交故障注入；AOT 样本覆盖。

---

### 5.7 可观测性完善（M1 基线 + M2 / 6.1.0，对应项 7）

1. **M1：接线 2 个未接线 Activity 工厂**
   - `StartCommandDispatch` → `PalDDD.CQRS/Dispatcher.cs` 分发路径；标签用类型名（稳定、低基数），不含请求 ID/业务键。
   - `StartSagaTransition` → `PalDDD.Transactions/Saga/Saga.cs` 真实状态转换点；标签为 saga 类型 + from/to 状态名。
   - 新增 `ActivityListener` 单测与 AOT 样本实际触发；同步文档中“14 工厂 2 未接线”的计数。
2. **M2：`PalDDD.Observability` 包**
   - `AddPalObservability(...)`：`AddSource(PalActivitySource.Name)`、`AddMeter(PalMetrics.MeterName)`、OTLP exporter（标准 `OTEL_EXPORTER_OTLP_ENDPOINT`）、可选 ASP.NET Core/HTTP 指标、服务名/版本资源属性（对齐 `PalActivitySource.Version`）、日志与 `IPalLogger<T>`/`AddPalLogging` 协同。
   - **AOT 决策门**：对 OpenTelemetry SDK/Hosting/OTLP 包做 `PublishAot` 探针；未通过则拆 `PalDDD.Observability`（BCL 基线，AOT 安全）+ `PalDDD.Observability.OpenTelemetry`（JIT/conditional），并在矩阵与文档诚实标注；不把未验证 OTel 包塞进 `PalDDD.Aot`。
   - 健康/SLO：文档化关键指标（Outbox Dead/PersistFailed、Inbox Failed、Saga 待办/补偿失败、Projection 滞后、Broker 健康）与告警建议；不硬编码阈值承诺。
   - 日志规范：结构化字段、PII/载荷脱敏、事件 ID 与指标命名一致性；Activity 标签低基数约束纳入评审清单。
3. 新增指标/Activity（Ops、消息重试/DLQ、投影重建/切代）纳入 `PalMetrics`/`PalActivitySource` 并更新计数文档与 `count-audit` 推导/校验。

---

### 5.8 文档漂移治理（M1 起贯穿，对应项 8）

**立即修正（M1）**

- README AOT 表（Transactions/Hosting/Compression.Native/PalORM 方言）与 `docs/aot-matrix.json` 对齐；README 版本徽章与 `Directory.Build.props` 对齐（或改动态 NuGet 徽章）。
- `docs/testing.md` §八过时的 Transactions 反射/IsAotCompatible 表述；`docs/features.md` 基线/计数；`docs/architecture.md`、`docs/palorm-adapter.md`、`docs/usage.md`、`docs/tutorial.md`、`docs/release.md`、`docs/deployment-performance.md` 的 Dapper/EF 现行表述改 PalORM 单栈或标注历史。
- `docs/review/*` 历史评审保留原文并声明历史；`docs/decisions/*` 仅追加/更新状态（ADR-020 标记 superseded）。

**机制化防漂移**

- 单一真源：`docs/aot-matrix.json` → `scripts/aot-matrix.cs` 或新增 `doc-truth` 脚本（拟）生成/校验 README×2、`docs/aot.md`、`docs/persistence-aot-status.md` 的矩阵表（marker 区块，`--write`/`--check`）。
- 计数真源：扩展 `count-audit` 推导覆盖：源项目/可打包包/测试项目/诊断/指标/Activity/测试数声明；文档中的裸数字尽量由生成或校验，不手写。
- 发布清单真源：从 csproj/目录推导 `docs/release.md` 包表与包数断言；版本号从 `Directory.Build.props` 推导。
- 历史分层：`docs/review/` 只读历史；`docs/design/` 方案/任务按版本演进；现行 `docs/*.md` 随代码同提交更新。
- 新门禁接入：按七步规程添加 selftest/变异探针/`gate-audit` 登记/CI 接线；同步 `AGENTS.md`（≤150 行）与 `scripts/README.md`、`.ai/README.md` 的相关指针（如脚本面变化）。
- 每个版本的 DoD 包含：CHANGELOG + 迁移指南 + 公共 API 快照 + AOT 矩阵 + 模板/示例同步。

---

## 6. 横切支撑工作流

### S1 Schema、DDL 分发与迁移

- **问题**：新功能会新增 `saga_decisions`、`message_delivery_failures`、`projection_read_models`、`projection_generations`、`projection_generation_checkpoints` 等表；当前 DDL 仅存 `docs/sql/`，无迁移引擎。
- **方案**：
  1. 明确 `docs/sql/{sqlite,postgresql,mysql}/000_schema.sql` 为全量真源；每次加表同提交更新并补 `docs/sql/migration-YYYY-MM-DD-*.md`（expand/contract 步骤）。
  2. 评估/落地轻量 **PalORM 引导与迁移 API**：内嵌 DDL 资源或脚本目录、`paldd_schema_migrations` 版本表、`MigrateAsync` 按版本幂等执行；SQLite/PG/MySQL 三方言各有对应 SQL；AOT 安全、无反射、无 EF。
  3. Dapper/EF 用户迁移到 PalORM：提供表数据兼容性说明（SQLite 时间编码差异、枚举 int 存储、Saga 快照 JSON 字段）与导出/导入/双写过渡指引；不承诺自动迁移器首版。
  4. 回滚/降级：expand 阶段先加列/表，contract 延迟到下一 major；迁移脚本带前置检查与失败中止。
- **验收**：新库一键建表；旧库升级可重入；三方言真库测试；DDL 与代码/文档一致；AOT 实跑迁移。

### S2 安全与隐私

- Ops 端点默认 fail-closed（策略必需）；授权/匿名配置有集成测试；所有文档明确认证/授权由宿主提供。
- 消息传输：TLS/SASL/凭据配置只从配置/环境读取，不进入日志、异常文本、CLI 输出；连接串脱敏；不得在 `docs/` 写私网地址/真实凭据。
- 输入边界：HTTP 请求体大小、消息 payload 大小/批量上限、解压上限、健康/Ops 查询上限与超时；操作审计字段（actor/reason/correlation）不落敏感载荷。
- 依赖与供应链：新包过 `license-policy`、`vuln-scan`、版本钉扎；评估 NuGet 包签名/SBOM 为可选后续（不阻塞 6.x）。
- 验收：安全测试（未授权、超限、脱敏、注入）；审计检查；`secret-scan`/`semgrep`/`vuln-scan` 全绿。

### S3 兼容、行为开关与回滚

- 6.0.0 集中承载破坏面（单栈移除）；6.x minor 只做加法；行为变更走开关+迁移说明（at-least-once 新消费者默认、Kafka 分区键、Rabbit 拓扑、投影切代、验证默认、幂等默认）。
- 公共 API 快照、CHANGELOG、`docs/versioning-strategy.md` 对齐；旧 `ISagaManager`、旧 `ProjectionRebuilder.RebuildAsync`、旧低层 broker 订阅均保留并标注语义。
- 数据库 schema 用 expand/contract；新旧代投影数据并存；旧 NuGet 包保留并标 Deprecated，保留支持分支/tag。
- 验收：每个开关有默认值/行为测试/回滚方式；无“开关只在定义处、读取处零命中”。

### S4 质量、测试与验证基建

- 扩展 `PalDDD.Testing`：Ops、持久化决策、消息重试/DLQ、投影 generation/read-model、故障注入（时钟/租约/存储失败/确认失败）夹具。
- 测试矩阵：单元（TUnit）+ 三方言真库（Testcontainers PG/MySQL/SQLite）+ 真实 broker 容器 + 模板实例化 + AOT PublishAot 实跑；本地无 Docker 的回退口径维持现有约定。
- AOT 探针矩阵：核心/三方言持久化/消息 AOT 传输/模板/OTel 分支/Ops/投影；每个新增 `supported` 必须附探针。
- 新门禁按七步规程；覆盖率基线、基准 registry/预算、AOT 矩阵、文档真源、迁移脚本检查同步；控制 CI 时长（新增长任务放 nightly/路径门控，不拖垮关键路径）。
- 验收：每个任务有可复现验证命令；不允许以删测试/弱断言/压制警告换绿。

### S5 性能、容量与 SLO 预算

- 新热路径注册基准/EPSL：消息消费/重试/DLQ、投影在线重建/切代、Ops 列表/摘要、健康检查探测、幂等端点过滤器、OpenAPI 生成不测运行时。
- 明确上界：健康/摘要查询 `LIMIT`/缓存/超时；批量重投/清理批次上限；消息并发/预取配置有界；投影批宽与租约/超时关系保持现有校验。
- 记录容量/资源基线（CPU/内存/分配），特别关注 NativeAOT 体积与启动、投影重建对数据库压力、DLQ/重试表增长。
- 验收：基准与分配预算进 CI/夜间；无未经测量的“更快/更省”声明。

### S6 发布、支持与文档运营

- 6.0.0 迁移指南（Dapper/EF → PalORM）、每个版本的 CHANGELOG/Release Notes（沿用仓库三段式单源派生体系与纯文字风格）、NuGet 弃用、支持分支/tag。
- `docs/release.md` 包表/计数由真源生成或校验；`README`/`AGENTS.md`/`scripts/README.md`/`.ai/README.md` 随新脚本、新包、新文档同步。
- 变更记录与证据归档（设计文档、任务清单、审计报告）保持可追溯；任务清单只追加状态记录不改写历史。
- 验收：发布预检（pack 全包、模板探针、AOT、文档真源）通过；外部消费者按迁移指南可复现。

---

## 7. 决策门与待裁决点

| 编号 | 决策点 | 推荐 | 备选/放弃理由 |
|---|---|---|---|
| D1 | AOT broker 传输 | M0 验证 **NATS JetStream** 为首选；失败则启用 PalORM DB 后端或 JIT Gateway | 不在仓库自研 Kafka/AMQP 客户端：成本/风险过高且难维护 |
| D2 | Kafka/RabbitMQ 定位 | 保留可选 JIT 适配器，升级新契约但不承诺 AOT；如需 AOT 用 Gateway | 直接改 `IsAotCompatible=true` 不可行（上游客户端不满足） |
| D3 | OTel SDK AOT | 先探针；通过则单包支持，否则拆核心包 + 可选 OTel 包并标 JIT | 不把未验证依赖放入 `PalDDD.Aot` |
| D4 | Saga 持久化决策 | 新增 `saga_decisions` + 显式闭合决策注册；旧 `ISagaManager` 保留进程内语义 | 不把 HTTP/CLI 恢复建立在进程内字典上；不引入反射扫描 |
| D5 | 投影读模型范围 | 只做显式键文档/键值泛型存储 + 原子提交能力接口；复杂查询交应用 | 不做通用 ORM/查询 DSL，避免重构 ORM |
| D6 | 在线切代回滚 | Promote 后默认不回滚；需要时再重建并追平后切回 | 回滚需追平旧代，隐形双写/双代长期并存复杂度过高 |
| D7 | Dapper 方言能力 | 逐项裁决；高价值且成本可控的迁 PalORM，其余明确移除并写迁移指引 | 不在删除 PR 顺手静默丢功能；不为极少使用场景扩张 PalORM |
| D8 | 模板/CLI 分发 | 模板做 NuGet template 包；CLI 做自包含 AOT 二进制薄客户端，不直连数据库 | `dotnet tool` + AOT 兼容性待验证，不作为首版前置 |
| D9 | Schema 迁移实现 | 先提供 wrapper/脚本契约与 `docs/sql` 真源；若实施轻量迁移 API，须三方言真库测试与回退 | 不引入 EF 迁移引擎；不假装无需 DDL 升级 |
| D10 | 新包数量控制 | 尽量并入现有包（Projection 读模型放 Projections+PalORM；OpenAPI 元数据助手放 Hosting）；新增仅 Operations/Hosting.Operations/Observability/模板/消息传输 | 避免再次回到 36+ 包碎片化；ADR 中定包名与边界 |

**裁决方式**：D1/D3 由 M0 探针证据支撑后拍板；其余在对应 M 波次前以 ADR 定稿（建议编号 ADR-043 起顺延，正式文件落 `docs/decisions/`）。

---

## 8. 验收标准

### 8.1 阶段 DoD（每波共同要求）

- ADR/接口文档定稿；公共 API 快照更新；CHANGELOG 与迁移说明同提交。
- 单元 + 三方言真库/真实 broker 集成（适用时）+ 故障/并发测试；新增门禁按七步规程并有正负自测与变异证据。
- 涉及 AOT 的项目：`PublishAot=true` + 目标 RID 实跑；矩阵状态与 `PalDDD.Aot` 聚合关系正确。
- 文档与计数由真源校验；`doc-consistency`/`encoding-gate`/`gate-audit`/覆盖率/基准门禁全绿。
- 安全：无未授权暴露、无敏感日志、依赖漏洞/许可扫描通过。
- 性能：新增热路径进基准/预算；健康/Ops 查询有界。

### 8.2 最终（6.4.x/6.5.0）验收

- 单栈：仅 PalORM 持久化；38→29 源项目、36→27 包、16→15 测试项目（新增包后总数在 ADR 中列明且受控）。
- 模板：`dotnet new` 实装、三方言编译、AOT 实跑通过。
- Ops：Outbox 死信/重投、Saga 持久化决策、Projection 在线重建/切代均有 HTTP + CLI + 健康检查 + 授权测试。
- Hosting：OpenAPI、验证、幂等、授权模式在 JIT/AOT 下通过。
- Messaging：可靠消费全链路 + AOT 传输实证；Kafka/RabbitMQ 状态与文档诚实。
- Projection：读模型事务提交 + 在线双代重建 + 切代无丢失/旧代 fenced。
- 可观测：2 个 Activity 工厂已接线；新指标/健康/SLO 文档可用；OTel 分支 AOT 状态有证据。
- 文档：AOT 矩阵/版本/计数/包表零漂移；历史与现行分层清楚。
- 无未登记行为破坏；所有开关/回滚路径有测试与说明。

---

## 9. 风险登记与缓解

| 风险 | 触发条件 | 影响 | 缓解 |
|---|---|---|---|
| PalORM PG/MySQL AOT 探针失败 | Npgsql/MySqlConnector 链接或运行时问题 | 无法安全删除 Dapper；AOT PG/MySQL 无路径 | 保留 Dapper，先修探针/报上游；必要时把 PG/MySQL AOT 降级声明并在 ADR 记录 |
| AOT broker 候选失败 | NATS 客户端裁剪/运行时问题或许可证不合规 | “全面 AOT 消息”延期 | 启用 PalORM DB 后端或 Gateway 备选；先锁定决策再编码 |
| 在线投影切代正确性 | 多实例并发、崩溃、源无水位 | 丢事件/双写/读旧代 | 切换锁 + generation fence + 有界等待；M0/M5 真库并发与故障注入测试；无水位 fail-fast |
| Saga 决策重入语义不成立 | 步骤闭包含进程内状态 | 持久化恢复不可行 | M0 探针先证实；不行则显式限定决策类型/要求状态事件化，ADR 记录 |
| OTel 包不兼容 AOT | 官方 SDK 反射/裁剪警告 | AOT 可观测宣称不实 | 探针裁决；拆包/标 conditional；核心只用 BCL `ActivitySource`/`Meter` |
| Ops 面扩大攻击面 | 运维端点暴露/匿名 | 数据泄露/误操作 | fail-closed 授权、批次上限、审计、ProblemDetails 不泄露细节、模板默认授权 |
| 文档再次漂移 | 手写计数/矩阵/版本 | 选型误判/门禁红 | `doc-truth` 生成/校验进 CI；同提交三方一致 |
| 包/抽象膨胀 | 新包与新 API 过多 | 维护成本回升 | ADR 控制包数；优先并入现有包；无执行链抽象禁止新增 |
| CI 成本上升 | 新 AOT/真库/模板任务叠加 | 关键路径变慢 | 路径门控/夜间全量；复用构建产物；监控 job 时长 |
| 6.0 迁移破坏面 | 9 包删除 + 文档/快照/基准联动 | 门禁大面积红/时间失控 | M0 先列全影响面；分 commit 但同一发布窗口；按 S1/S3 迁移指南与开关 |

---

## 10. 自动化执行与发版门

### 10.1 任务自动推进协议

- **状态账本**：任务清单是执行级索引；自动推进前将 96 项任务转为机器可读状态（计划新增 JSON 状态账本：`id`、`phase`、`dependsOn`、`status`、`evidence`、`owner`、`startedAt`/`finishedAt`），Markdown 清单由账本渲染/校验，避免人工勾选与真实状态脱节（见 S7-01）。
- **单任务循环**：`选下一项（依赖满足且未完成）→ 读方案/ADR/基线 → 确认工作树干净与范围 → 隔离分支或 worktree 实施 → 红→绿/回归测试 → 运行受影响门禁与证据采集 → 更新任务状态与文档 → 本地提交 → 若波次门满足进入发布准备，否则继续下一项`。
- **失败即停**：测试/门禁/探针失败、发现与方案冲突、需要未登记决策时停止并报告，不自动“绕过/弱化测试/压制警告”。
- **并行策略**：共享文件写入保持单写者；独立工作（如 M0 探针、M2/M4 部分）可用 Orca worker 在独立 worktree 执行，主代理做集成与门禁复核（若启用需先加载仓库编排约定）。
- **跨会话续接**：长周期任务每项/每批结束后更新状态账本并生成交接摘要（已完成/未完成/验证证据/下一条），避免依赖单次会话上下文。
- **停止条件**：波次退出标准未满足；触发决策门（D1–D10 未定稿）；工作树有不相关改动；权限/凭据缺失；外部环境（CI/NuGet）不可用。

### 10.2 自动化能力边界

- **可以自动完成**：按依赖选择下一任务、编写代码/测试/文档、运行构建/测试/门禁/AOT/基准、收集证据、更新任务状态、生成提交、准备每个波次的版本/CHANGELOG/Release Notes/打包与发布预检。
- **需要用户授权**：本地提交（本次对话未视为已授权）；推送 `dev`；合并 `dev→main` 并推送；打 `v*` tag；触发/批准 NuGet 发布。授权按范围逐一核对，不能从“请制定方案”或“能自动吗”推导出推送/发布授权。
- **需要人工或外部配置**：GitHub 仓库规则（`protect-main-push`/`protect-release-tags` 仅维护者 `yuebo119`）与 `production` environment 的 required reviewers；NuGet Trusted Publishing 的 `NUGET_USER` secret 与 OIDC 策略；任何密钥/凭据均不进入对话、日志、配置文件或记忆。
- **运行时限制**：当前是交互式代理，不是常驻守护进程；会话之外不会自动继续执行。无人值守需外部调度/Orca worker 持续驱动，且关键决策门与发布审批仍须保留人类节点。模型可能犯错，故以门禁、红→绿测试、独立复核与波次发布门为兜底。

### 10.3 自动发版门（按波次，不按单任务）

1. 发布节奏：M0 不发版；M1→6.0.0；M2→6.1.0；M3→6.2.0；M4→6.3.0；M5→6.4.0；收尾按需 patch/minor。**禁止每完成一个任务就发版**：版本须遵循 [docs/versioning-strategy.md](../versioning-strategy.md) 的 SemVer 判定，且波次 DoD 未满不得发。
2. 发布自动准备（可自动执行）：升 `Directory.Build.props` 版本、CHANGELOG `[目标版本]` 转正与日期对齐、`release-notes --check`、`changelog-check`（C1–C10，含段日期 == tag 提交日）、全量 CI 7 job、AOT 发布实跑、`pack` 包数与内容校验、迁移/文档/任务清单证据归档。
3. 发布执行链（事实依据 [release.yml](../../.github/workflows/release.yml) 与 [docs/release.md](../release.md)）：
   - `v*` tag 推送触发 `release.yml`；`workflow_dispatch` 可手动指定版本（`skip-nuget` 可选）；
   - 校验 `Directory.Build.props` 版本与 tag 一致；
   - tag 路径逐个校验该 commit 的 `ci.yml` job（当前硬编码列表含 `dapper-aot-probe`，M1-06 必须同步）结论为 `success`；
   - 全量构建/测试/AOT/`changelog-check`/`pack`；NuGet Trusted Publishing OIDC 登录后推送（`skip-nuget` 除外）；按 CHANGELOG 当前版本段生成 GitHub Release body/包表；
   - `environment: production` 配置 required reviewers 后在推送 NuGet 前等待人工批准；仓库 ruleset 限制 main push 与 tag。
4. 建议发布审批门：**合并 `dev→main` / 打 tag / 批准 `production` 发布** 至少保留一个显式人工确认点；若用户书面授权“每波次 DoD 全绿后自动执行到 tag/发布”，可由我按授权调用 git/gh 执行并在 `production` 审批处等待授权人批准，绝不绕过规则或代点审批。
5. 失败处理：发布任一步失败即停，不重打已发布 tag、不推送同版本半成品；NuGet 已发布版本不可删除，只能按 `docs/release.md` 记录故障与后续版本修复。

### 10.4 启动自动推进所需确认

- 执行模式：本会话顺序推进，或启用 Orca workers 并行（独立 worktree）。
- 决策策略：D1–D10 是否按方案推荐项执行、探针失败走备选；或每个决策门停下等确认。
- 授权范围：本地 commit / 推送 `dev` / 合并 `main`+打 tag / NuGet 发布，分别授权到哪一级、是否每波次人工确认。
- 首次启动建议：先执行 M0（ADR 草案 + 五组探针），再按 M1 前置条件决定是否进入 6.0.0 删除窗口。

## 11. 参考依据

- 仓库矩阵与决策：[docs/aot-matrix.json](../aot-matrix.json)、[docs/aot.md](../aot.md)、[docs/persistence-aot-status.md](../persistence-aot-status.md)、[ADR-020](../decisions/020-persistence-stack-retirement-roadmap.md)、[docs/versioning-strategy.md](../versioning-strategy.md)、[docs/release.md](../release.md)。
- 现有优化方案：[docs/review/optimization-plan-2026-12-12.md](../review/optimization-plan-2026-12-12.md)（历史基线，不代表本方案结论）。
- Microsoft 官方文档（.NET 11）：
  - ASP.NET Core OpenAPI 生成与 Native AOT：`https://learn.microsoft.com/aspnet/core/fundamentals/openapi/aspnetcore-openapi?view=aspnetcore-11.0`
  - ASP.NET Core Validation（`Microsoft.Extensions.Validation` + 源生成）：`https://learn.microsoft.com/aspnet/core/fundamentals/validation?view=aspnetcore-11.0`
  - Native AOT deployment：`https://learn.microsoft.com/dotnet/core/deploying/native-aot/`
- 能力事实以探针结果为准：NATS/RabbitMQ/Kafka 客户端、OpenTelemetry SDK 的 AOT 兼容性在 M0 前均属**待验证**，不写入确定性承诺。
