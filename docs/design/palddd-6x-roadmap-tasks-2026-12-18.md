# Pal.DDD 6.x 产品化与 AOT 完善任务清单（2026-12-18）

> **配套方案**：[palddd-6x-roadmap-2026-12-18.md](palddd-6x-roadmap-2026-12-18.md)。
> **状态**：M0/M1 已完成；M2–M5 与 S1–S7 未开始（基线 `dev` @ `5772234`，5.0.0；M1 进入 6.0.0 发行前准备，tag/NuGet 发布待人工确认）。
> **任务编号**：`M{波次}-{序号}` 为交付波次任务；`S{序号}-{子项}` 为贯穿横切工作流。编号首次发布后不复用、不重排。
> **使用规则**：
> 1. 完成一项后勾选并在文末“状态记录”追加日期/提交/验证命令与结果，不改写任务正文。
> 2. 每项完成必须附可复现证据（测试名、门禁输出、探针路径/CI job）；没有证据视为未完成。
> 3. 每项涉及契约/行为变更时，先有对应 ADR 或由方案中列出的决策门定稿；不得先改代码后补记录。
> 4. 新增/修改门禁遵守仓库七步规程；AOT 声明必须附 `PublishAot` + 实跑证据。
> 5. 清单为执行级索引；方案正文是设计口径，两者不一致时先修文档再执行。

## 进度总览

| 波次 | 范围 | 任务数 | 状态 |
|---|---|---:|---|
| M0 | 决策与关键探针 | 12 | 已完成（12/12，待评审） |
| M1 | 6.0.0 单栈收敛 + 可信地基 | 13 | 已完成（13/13，CI `50294518283` 7/7 绿） |
| M2 | 6.1.0 Hosting 生产化 + 可观测性 | 10 | 未开始 |
| M3 | 6.2.0 运维管理面 + 模板 | 12 | 未开始 |
| M4 | 6.3.0 Messaging 2.0 + AOT | 12 | 未开始 |
| M5 | 6.4.0 Projection 2.0 | 11 | 未开始 |
| S1 | Schema / DDL 分发 / 迁移 | 4 | 未开始 |
| S2 | 安全与隐私 | 4 | 未开始 |
| S3 | 兼容 / 开关 / 回滚 / 版本 | 3 | 未开始 |
| S4 | 质量 / 测试 / AOT 验证基建 | 4 | 未开始 |
| S5 | 性能 / 容量 / SLO 预算 | 3 | 未开始 |
| S6 | 发布 / 支持 / 文档运营 | 4 | 未开始 |
| S7 | 自动化执行与发布门 | 4 | 未开始 |
| **合计** |  | **96** | 未开始 |

---

## M0：决策与关键探针（无版本交付，D0-D7）

#### - [x] M0-01 ADR-043 单持久化栈收敛决策
- **依赖**：无
- **动作**：起草 ADR 并替代 ADR-020（显式推翻“EF Core 长期共存”）；列明删除 9 包、时间表、Dapper 方言特性处置、旧 NuGet 弃用、支持分支/回滚点、迁移指南大纲。
- **交付/验收**：ADR 草案入评审，包含被否方案（立即删、冻结不删、迁往独立仓库）；用户确认 M1 前置条件。
- **关联**：M1-01、M1-12、S6-02。

#### - [x] M0-02 ADR-044 运维管理面与持久化 Saga 决策
- **依赖**：无
- **动作**：定义 Ops 包边界、端点契约、授权 fail-closed 规则、CLI 形态、健康检查范围；定义 `ISagaDecisionStore` 模型与显式闭合注册策略。
- **交付/验收**：ADR 明确哪些继续进程内、哪些持久化；列出新表与保留策略需求（联动 S1-01/S1-04）。
- **关联**：M3-01、M3-03、M3-04、M3-05。

#### - [x] M0-03 ADR-045 Hosting 生产化
- **依赖**：无
- **动作**：定义 OpenAPI 元数据、验证接入（DataAnnotations + `IPalValidator<T>`）、幂等端点语义（状态码/缓存/并发）、授权策略模式与错误契约。
- **交付/验收**：ADR 明确 6.1.0 公开 API 形状、默认值与兼容开关；列出与现有 `MapCommand`/`MapQuery`/`MapStreamQuery` 的修改面。
- **关联**：M2-01～M2-05。

#### - [x] M0-04 ADR-046 Messaging 2.0 与 AOT 传输
- **依赖**：无
- **动作**：定义传输无关可靠消费层、信封头、重试/DLQ/延迟/请求响应/路由/租户契约；记录 AOT 传输候选（NATS JetStream / PalORM DB / Gateway）与 Kafka/RabbitMQ JIT 定位。
- **交付/验收**：ADR 写明被否方案（自研 Kafka/AMQP 协议栈、直接翻 AOT 声明）；传输选型以 M0-10 探针结果为准，不先于证据定稿。
- **关联**：M4-01～M4-12。

#### - [x] M0-05 ADR-047 Projection 2.0
- **依赖**：无
- **动作**：定义读模型存储抽象、原子提交能力接口、generation 模型、在线重建/切换/回滚语义、无水位源的约束与新表结构。
- **交付/验收**：ADR 明确“显式键文档存储、不做 ORM/查询 DSL”的范围边界；与现有 `ProjectionRebuilder` 的兼容/legacy 关系写清。
- **关联**：M5-01～M5-11。

#### - [x] M0-06 ADR-048 可观测性
- **依赖**：无
- **动作**：定义 2 个 Activity 工厂的接线点与标签约定、指标/计数规则（低基数）、日志字段与脱敏约束、`PalDDD.Observability` 包边界与 OTel AOT 分支。
- **交付/验收**：ADR 明确 BCL 第一层契约不可被 OTel 替代；列出健康/SLO 文档清单。
- **关联**：M1-09、M2-06～M2-09。

#### - [x] M0-07 ADR-049 Schema 分发与迁移策略
- **依赖**：无
- **动作**：评估并决定 DDL 分发（入包资源/脚本目录）与是否提供轻量 PalORM 迁移 API（`paldd_schema_migrations` + 幂等脚本）；定义 expand/contract、升级/回滚与 Dapper/EF 数据迁移边界。
- **交付/验收**：ADR 给出最小可行方案与放弃项；不引入 EF 迁移引擎；确认三方言 DDL 真源位置与新表登记规范。
- **关联**：S1-01～S1-04、M3-02、M5-03。

#### - [x] M0-08 探针：PalORM 三方言 AOT 六组件
- **依赖**：无
- **动作**：在隔离样本/分支验证 SQLite + 真实 PostgreSQL + 真实 MySQL 下 `PublishAot=true` 运行 PalORM Outbox/Inbox/Saga/EventLog/Idempotency/ProjectionCheckpoint + UnitOfWork。
- **交付/验收**：探针源码与运行命令/结果记录；若 PG/MySQL 失败，记录阻断点（驱动/trim/运行时）与是否可修，作为 D1/D7 前置证据。
- **关联**：M1-02、M1-13。

#### - [x] M0-09 探针：OpenAPI + Validation AOT
- **依赖**：无
- **动作**：用最小 ASP.NET Core 应用验证 `Microsoft.AspNetCore.OpenApi` 生成文档与 `Microsoft.Extensions.Validation`（含 record/嵌套对象）在 `PublishAot=true` 下可运行且无阻断警告；验证手动反序列化模型在校验 API 上的接入方式。
- **交付/验收**：PublishAot + 实跑结果；若官方 API 不能直接校验手动绑定模型，给出 Hosting 内 AOT-safe 适配方案或备选结论。
- **关联**：M2-01、M2-02。

#### - [x] M0-10 探针：AOT broker 候选 + OTel AOT
- **依赖**：无
- **动作**：分别对 NATS JetStream .NET 客户端（真实容器/本地 server）与 OpenTelemetry SDK（Hosting/OTLP exporter）做 PublishAot + 实跑；评估 PalORM DB 后端/Gateway 备选与依赖许可/版本钉扎。
- **交付/验收**：探针结果与警告/阻断清单；通过/失败均更新选型建议（喂 D1/D2/D3）；未验证前不得写 AOT supported。
- **关联**：M0-04、M2-07、M4-07。

#### - [x] M0-11 探针：Saga 决策重入语义
- **依赖**：无
- **动作**：验证新进程/新实例构造 `Saga<TState>` 后以人工决策事件/上下文重入的可行性；检查是否存在依赖实例闭包状态的步骤。
- **交付/验收**：探针记录与约束结论；若不可直接重入，给出决策类型/恢复路径调整方案（喂 M3-04）。
- **关联**：M3-03、M3-04。

#### - [x] M0-12 基线冻结与证据快照
- **依赖**：无
- **动作**：记录当前构建/测试/AOT/覆盖率/基准/文档门禁结果；冻结本次 96 项任务的范围清单；建立状态记录模板。
- **交付/验收**：基线证据归档（命令+结果+时间+commit）；确认无他人并发修改冲突。

---

## M1：6.0.0 单持久化栈收敛与可信地基（项 1、8 基线、7 活动接线）

#### - [x] M1-01 Dapper 方言特性逐项裁决落地
- **依赖**：M0-01、M0-08
- **动作**：按 ADR-043 清单逐项落地：迁入 PalORM（代码+测试+DDL/文档）或明确移除（CHANGELOG Removed + 迁移说明）；处理 PG 通知器重连差异。
- **交付/验收**：每项有去向记录与测试/文档；无静默丢失能力。

#### - [x] M1-02 新增 PalOrmAotProbe 并接入 CI
- **依赖**：M0-08
- **动作**：把三方言六组件 + UoW 探针正式化为样例/探针项目，接入 CI 真实 PG/MySQL 服务容器 `PublishAot=true` + 实跑。
- **交付/验收**：CI job 绿；失败会红；更新 `docs/aot-matrix.json`（PalORM 方言状态依据）。

#### - [x] M1-03 移除 9 个源项目与引用清理
- **依赖**：M1-01、M1-02
- **动作**：删 Dapper 4 包 + EF Core 5 包；清理 `PalDDD.Aot` 项目引用、Core/Transactions 的 IVT、`PalDDD.slnx`、CPM 中 Dapper/EF 依赖；保留 `PalDDD.Shared` 与 `docs/sql`；勘正 `PalDDD.Extension` 注释。
- **交付/验收**：全仓 grep 无残留源码引用；`dotnet build` 通过；包数/项目数符合预期（29/27）。

#### - [x] M1-04 测试迁移与跨栈契约矩阵收敛
- **依赖**：M1-03
- **动作**：删 `test/PalDDD.Repository.EFCore.Tests`；EventLog.Tests 去 EF 用例；Integration.Tests 分拣 Dapper/EF 用例；`CrossStack*MatrixTests` 改 InMemory+PalORM；`DialectProbeTests` 改 PalORM 三方言。
- **交付/验收**：所有测试项目可编译通过；保留的契约测试对 PalORM+InMemory 生效；无测试空转（每项目非空断言）。

#### - [x] M1-05 基准/EPSL 车道清理与基线重录
- **依赖**：M1-03
- **动作**：清理 Benchmarks 项目引用、`bench-registry.json` 的 Dapper/EF 车道、`scripts/bench-compare.cs`/`eps-run.cs`/`perf-registry-check.cs` 相关逻辑；重录 `perf-budgets.md`、`docs/performance.md`。
- **交付/验收**：EPSL registry/基准检查通过；无残留引用；性能预算与实测一致（附重录证据）。

#### - [x] M1-06 门禁/脚本/CI 清理与同步
- **依赖**：M1-03
- **动作**：删 `scripts/dapper-param-guard.cs` 与 hook 触发；同步 `scripts/hook-pre-commit.cs`（含 selftest 样例）、`gate-audit.cs`（probedGates/gateForms/probes）、`count-audit.cs`（计数推导与自测样例）、`license-policy.cs`、`fix-orchestrator.cs`、`guard.cs`、`review-snapshot.cs`、`template-compile-probe`、`scripts/README.md`、`.ai/README.md`；重写 `dialect-probe` 路径正则/测试对象、移除/替换 `dapper-aot-probe` job；同步 `.github/workflows/release.yml` 中 `Verify CI passed` 的硬编码 job 列表（移除 `dapper-aot-probe` 并列出新 job）。
- **交付/验收**：各门禁 selftest/变异探针绿；CI job 重新绿；release.yml 前置校验列表与 ci.yml 一致；新门禁改动符合七步规程。

#### - [x] M1-07 公共 API 快照与覆盖率基线更新
- **依赖**：M1-03、M1-04
- **动作**：重新生成 `test/PalDDD.Integration.Tests/Snapshots/core-packages-public-api.txt`（去 9 包段）；更新 `coverage-baseline.json`、`docs/test-coverage-baseline.md` 并说明重录理由。
- **交付/验收**：公共 API 快照测试与覆盖率门禁通过；差异有记录。

#### - [x] M1-08 样本/元包/包清单同步
- **依赖**：M1-03
- **动作**：删除 `samples/PalDDD.DapperAotProbe`；修正 `samples/PalDDD.AotMetapackageSample`（去 Dapper 类型检查/注释）；更新 `PalDDD.Aot` 聚合说明、`docs/release.md` 包表与计数断言、`docs/aot-matrix.json`、README 包清单。
- **交付/验收**：`aot-matrix` 门禁、样本 AOT publish 实跑、release 包数检查全绿；包清单与文件系统一致。

#### - [x] M1-09 Activity 工厂接线（2 个）
- **依赖**：M0-06
- **动作**：在 `Dispatcher` 接线 `StartCommandDispatch`，在 `Saga` 真实状态转换点接线 `StartSagaTransition`；保持标签低基数；补 `ActivityListener` 单测与 AOT 样本触发。
- **交付/验收**：新增断言验证两个 span 存在/标签/错误状态；无监听器路径零分配不回退；`AotSample` 实跑通过；更新文档与指标/Activity 计数。

#### - [x] M1-10 文档单源机制（doc-truth）
- **依赖**：M0-06、M0-07
- **动作**：实现文档真源生成/校验脚本（AOT 矩阵、版本徽章、包/项目/测试/诊断/指标/Activity 计数、包表）：`docs/aot-matrix.json`/源码/`Directory.Build.props` 为真源，文档 marker 区块由脚本 `--write` 生成、`--check` 校验；按七步规程接入 CI/gate-audit。
- **交付/验收**：故意改错真源/文档能使门禁红；`--write` 可修复；CI 接线与自测证据入库。

#### - [x] M1-11 当前文档漂移修正
- **依赖**：M1-08、M1-10
- **动作**：对齐并更新 README×2、`docs/features.md`、`docs/architecture.md`、`docs/aot.md`、`docs/aot-matrix.json`、`docs/persistence-aot-status.md`、`docs/testing.md`、`docs/palorm-adapter.md`、`docs/usage.md`、`docs/tutorial.md`、`docs/release.md`、`docs/deployment-performance.md`；历史 `docs/review/*` 加历史声明，ADR-020 标注被替代。
- **交付/验收**：`doc-truth --check`、`doc-consistency`、`verify-conventions` 全绿；无已知与矩阵/版本/包数矛盾。

#### - [x] M1-12 6.0.0 迁移指南 / CHANGELOG / NuGet 弃用
- **依赖**：M1-03、M1-11
- **动作**：新增 `docs/migration/` 单栈迁移指南（Dapper/EF → PalORM、SQLite 时间编码/枚举/快照差异、DDL 升级）；写 `[6.0.0]` CHANGELOG 的 Removed/Changed/Migration；准备 NuGet 弃用文案与支持 tag/分支说明。
- **交付/验收**：发布说明/CHANGELOG 格式校验通过；迁移步骤可执行、无凭据/私网地址；NuGet 弃用流程就绪。

#### - [x] M1-13 6.0.0 全量验收
- **依赖**：M1-01～M1-12
- **动作**：执行全量测试、覆盖率、门禁、AOT job、基准 smoke、模板/构建检查；记录版本标签与发布证据。
- **交付/验收**：6.0.0 退出标准全满足；版本、包数、矩阵、文档、快照一致；遗留项登记至后续波次。

---

## M2：6.1.0 Hosting 生产化 + 可观测性（项 4、7）

#### - [ ] M2-01 OpenAPI 显式元数据
- **依赖**：M0-03、M0-09
- **动作**：为 `MapCommand`/`MapQuery`/`MapStreamQuery`/detached 端点补充显式 OpenAPI 元数据（操作名/tags/请求响应 schema/错误码/SSE content-type/头）；提供不依赖 `Microsoft.OpenApi` 类型的小型 helper；模板/文档写 `AddOpenApi()/MapOpenApi()` 接法。
- **交付/验收**：JIT 与 AOT 样本均生成 OpenAPI JSON，断言路径/schema/状态码/SSE 类型正确。

#### - [ ] M2-02 自动请求验证接入
- **依赖**：M0-03、M0-09
- **动作**：接入 `Microsoft.Extensions.Validation` 源生成校验（DataAnnotations）到 `MapCommand`/`MapQuery` 手动反序列化后、分发前；保留并增强 `IPalValidator<T>` 管道；新增 `AddPalValidator<TRequest,TValidator>()` 显式注册助手；失败映射 400 ProblemDetails。
- **交付/验收**：DataAnnotations/领域验证失败均返回 400 ProblemDetails；AOT 样本无反射警告；校验可开关且默认策略符合 ADR。

#### - [ ] M2-03 幂等端点集成
- **依赖**：M0-03
- **动作**：实现 `.WithPalIdempotency`/`MapCommand` 选项：`Idempotency-Key` 头、OperationName 派生、`IdempotencyProcessor` 调用、成功响应缓存与重放头、并发冲突语义、SSE/流式拒绝、缺依赖 fail-fast。
- **交付/验收**：并发双请求只执行一次、缓存重放、冲突/失败/缺 key/缺存储路径测试；AOT 样本通过；文档补齐语义边界（失败不缓存等）。

#### - [ ] M2-04 授权模式与端点安全
- **依赖**：M0-03
- **动作**：为公共 Map* 端点增加可选授权策略参数/选项（`RequireAuthorization(policy)`）；模板与文档给默认写端点授权示例；与 Ops 强制策略共用约定。
- **交付/验收**：无策略/有策略行为测试；未授权 401/403；授权元数据可被 OpenAPI/端点检查看到；不在框架内置 IdP。

#### - [ ] M2-05 错误契约统一
- **依赖**：M0-03、M2-02
- **动作**：对齐 `ExceptionMiddleware` 与端点绑定异常：400/404/415/422/504/500 ProblemDetails 形态；禁止泄漏内部类型/堆栈；新增测试锁定。
- **交付/验收**：各状态码契约测试通过；日志含上下文不含敏感载荷；文档更新。

#### - [ ] M2-06 `PalDDD.Observability` 包
- **依赖**：M0-06
- **动作**：实现 `AddPalObservability(...)`：ActivitySource/Meter 订阅、OTLP/Console 配置、资源属性（服务名/版本）、可选 ASP.NET Core/HTTP 指标、与 `AddPalLogging`/`IPalLogger` 协同；按 M0-10 结论决定单包或拆 OTel 可选包。
- **交付/验收**：单测/集成测试覆盖配置与导出接入；AOT 状态与矩阵一致；文档含示例配置与环境变量，不写死敏感值。

#### - [ ] M2-07 OTel AOT 裁决与矩阵更新
- **依赖**：M0-10、M2-06
- **动作**：按探针结果将 OTel 包定为 supported/conditional/unsupported；若失败则拆出 JIT 可选包并保证核心 `PalDDD.Observability` 的 BCL 基线 AOT 可用；更新 `aot-matrix.json`、README、`docs/aot.md`。
- **交付/验收**：`PublishAot` 探针证据入库；矩阵/文档无超额声明。

#### - [ ] M2-08 观测指标/Activity/日志规范补齐
- **依赖**：M0-06
- **动作**：审计现有 `PalMetrics`/`PalActivitySource` 与新功能所需指标（含 Ops/健康/后续消息与投影占位）；定义命名/单位/低基数标签；更新 `count-audit` 推导与文档；补 `ActivityListener`/`MeterListener` 测试。
- **交付/验收**：指标/Activity 文档数量与源码推导一致；新增热路径无高基数标签；SLO/告警建议文档化。

#### - [ ] M2-09 健康端点约定与模板配置
- **依赖**：M0-06、M2-06
- **动作**：定义 liveness/readiness 分离约定（`/health/live`、`/health/ready`）及授权/暴露建议；在模板与文档中接入；扩展检查主体在 M3-06 实现。
- **交付/验收**：最小样本端点可访问且受策略保护；文档明确依赖检查与业务健康边界。

#### - [ ] M2-10 6.1.0 测试 / AOT / 门禁 / 文档验收
- **依赖**：M2-01～M2-09
- **动作**：补充公共 API 快照、测试、AOT 样本（含 OpenAPI/验证/幂等/观测）、CHANGELOG `[6.1.0]`、文档。
- **交付/验收**：6.1.0 DoD 全满足，无新增未验证 AOT 声明。

---

## M3：6.2.0 运维管理面 + 模板（项 3、2）

#### - [ ] M3-01 `PalDDD.Operations` 核心契约与模型
- **依赖**：M0-02
- **动作**：定义 Ops 服务接口/请求响应模型/结果类型（Outbox 摘要/Dead 列表/重投、Saga 列表/详情/决策、Projection 基础状态/Replay 等）；不依赖 ASP.NET Core；AOT 安全；明确分页/上限/幂等语义。
- **交付/验收**：接口文档与编译通过；纯单元测试覆盖输入边界（无效 ID/超限/未定义状态）；与现有 Store 能力映射清楚。

#### - [ ] M3-02 PalORM 运维读写实现与索引/DDL
- **依赖**：M3-01、S1-01
- **动作**：实现 PalORM 侧运维查询/操作（有界摘要/列表、单条/批量重投）；补充必要索引与 `docs/sql` DDL/迁移；实现能力接口不破坏自定义 store 兼容。
- **交付/验收**：三方言真库集成测试；查询有界/走索引；重投复用租约/fencing 规则并返回逐项结果。

#### - [ ] M3-03 `ISagaDecisionStore` + PalORM 实现
- **依赖**：M0-02、M0-11、S1-01
- **动作**：新增决策存储契约（内存 + PalORM）与 `saga_decisions` 表/索引/DDL；支持幂等、租约、状态机、审计字段、保留策略。
- **交付/验收**：三方言 CRUD/并发/重复决策/租约回收测试；DDL 迁移文档同步。

#### - [ ] M3-04 持久化 Saga 决策处理器与注册 API
- **依赖**：M3-03、M0-11
- **动作**：实现 `AddPalSagaDecision<TState,TDecision>` 闭合注册与 `SagaDecisionProcessor`：租约、加载状态、重入决策、事务保存/释放租约/fencing、失败重试/死信；旧 `ISagaManager` 保留并标注进程内语义。
- **交付/验收**：重启/多实例/租约过期/fence lost/重复决策测试；三方言真库通过；AOT 样本验证闭合注册路径。

#### - [ ] M3-05 `PalDDD.Hosting.AspNetCore.Operations` 端点
- **依赖**：M3-01、M3-02、M3-04
- **动作**：实现 `AddPalOperations`/`MapPalOperations`：授权策略 fail-closed、keyset 分页、批上限、ProblemDetails、源生成 JSON、审计字段；覆盖 Outbox/Saga/Projection 基础端点；拒绝匿名除非显式 Development 开关。
- **交付/验收**：HTTP 集成测试（401/403/400/404/409/422）、超限/分页/幂等/并发操作；AOT 样本实跑端点。

#### - [ ] M3-06 扩展健康检查
- **依赖**：M3-01、M3-02、M2-09
- **动作**：实现 Outbox Dead/最老年龄、Inbox Failed/僵尸、Saga 待办/补偿失败、Projection 滞后、Broker 健康检查；阈值 Options ValidateOnStart；标签 liveness/readiness；缓存/超时/有界查询；注册在 `Hosting.AspNetCore.Operations`。
- **交付/验收**：各检查 Healthy/Degraded/Unhealthy 分支测试；未注册 store/非关系型回落语义；AOT 实跑；文档阈值说明。

#### - [ ] M3-07 CLI（AOT 薄客户端）
- **依赖**：M3-05
- **动作**：实现 `tools/PalDDD.Cli`：命令映射 Ops 端点（outbox/saga/projection/health），配置 URL/token 从环境或安全来源读取，`--json` 输出、稳定退出码；PublishAot 自包含构建；不直连数据库。
- **交付/验收**：对真实测试宿主命令冒烟（成功/冲突/未授权/网络失败）；打印不含 token；AOT 发布可运行；帮助/示例文档。

#### - [ ] M3-08 `PalDDD.Templates` 模板包
- **依赖**：M2-10、M3-05
- **动作**：实现 `palddd-webapi`/`palddd-worker`/`palddd-domain` 三模板、参数（db 等）、AOT 默认配置、OpenAPI/验证/幂等/Ops/观测/健康接入、源生成 JSON、授权策略示例、DDL 初始化指引。
- **交付/验收**：模板包可 pack/install；生成项目无 `AddPalCoreStack()`/反射 JSON；注释/文档齐全。

#### - [ ] M3-09 模板探针与 CI
- **依赖**：M3-08
- **动作**：新增模板实装/编译/AOT 探针（pack 本地 feed → `dotnet new install` → 三模板 × 三方言 build → webapi+SQLite PublishAot+实跑）；按七步规程接 CI/gate-audit。
- **交付/验收**：模板失效/缺包/编译错能红；CI 通过且时长可控（矩阵分层/nightly 约定写明）；探针路径与门禁登记。

#### - [ ] M3-10 Ops / CLI / 健康 AOT 样本与真库测试
- **依赖**：M3-05、M3-06、M3-07
- **动作**：新增/扩展 AOT 样本覆盖 Ops 端点、健康端点、授权拒绝、CLI/宿主通信；补三方言 Testcontainers 测试（并发、重启、租约/fencing）。
- **交付/验收**：`PublishAot=true` + 实跑通过；Redis/无 Docker 环境跳过口径符合现有测试约定；证据入状态记录。

#### - [ ] M3-11 文档更新（操作/模板/用法/迁移）
- **依赖**：M3-05～M3-09
- **动作**：新增 `docs/operations.md`、`docs/templates.md`；更新 `docs/usage.md`/`docs/tutorial.md`/`docs/architecture.md`/README 的运维与模板入口；补新表迁移说明与安全边界。
- **交付/验收**：文档真源/链接/命令形态门禁通过；示例可复现；授权与 `/health` 暴露说明清晰。

#### - [ ] M3-12 6.2.0 验收
- **依赖**：M3-01～M3-11
- **动作**：公共 API 快照、CHANGELOG `[6.2.0]`、覆盖率/基准（如新增查询路径）、AOT job、全量门禁。
- **交付/验收**：6.2.0 DoD 全满足；无未授权默认暴露；任务证据完整。

---

## M4：6.3.0 Messaging 2.0 + AOT（项 5）

#### - [ ] M4-01 AOT 传输决策落定与兼容策略
- **依赖**：M0-04、M0-10
- **动作**：依据探针定稿 ADR-046：AOT 传输（NATS/PalORM DB/Gateway）与 Kafka/RabbitMQ JIT 定位；定义新旧消费者默认行为差异、开关/迁移策略。
- **交付/验收**：决策记录与兼容矩阵；`aot-matrix` 预期状态；不把未验证客户端标 supported。

#### - [ ] M4-02 消息信封/头/上下文扩展与源生成编解码
- **依赖**：M4-01
- **动作**：扩展 `MessagePublishContext`/`MessageConsumeContext`（Attempt、TenantId、PartitionKey、RoutingKey、ReplyTo 等）与稳定 header 常量；源生成 JSON 编解码；保持旧构造/重载兼容。
- **交付/验收**：头写入/还原往返测试；未知头/缺头/非法版本处理；公共 API 快照与文档更新。

#### - [ ] M4-03 消费管线（at-least-once / Inbox / 批量）
- **依赖**：M4-02
- **动作**：实现 `MessageConsumptionPolicy` 与 `PalMessageConsumer<TMessage>`/hosted 集成：手动 ack、失败分类、Inbox 幂等串联、批量 ack、scope 生命周期、取消/关停语义；旧低层订阅保留 transport primitive 文档。
- **交付/验收**：成功/失败/取消/关停/重复消息/Inbox 重入测试；批量 ack 语义等价；默认 at-least-once 行为文档锁定。

#### - [ ] M4-04 持久化重试 / 延迟 / DLQ 与 PalORM 实现
- **依赖**：M4-03、S1-01
- **动作**：定义失败投递 Store/Processor（PalORM 表 + 租约/退避/尝试上限/死信状态/清理），实现重发（raw/对象两种路径）与 fencing；配保留策略。
- **交付/验收**：真库三方言重试/耗尽/租约过期/重复重发测试；无无限增长；指标/Activity 可观测。

#### - [ ] M4-05 请求-响应客户端
- **依赖**：M4-02、M4-03
- **动作**：实现请求-响应客户端（reply-to/correlation、`TimeProvider` 超时、取消传播、能力检测）与消费者侧回复支持；不支持时显式失败。
- **交付/验收**：成功/超时/取消/断连/重复回复测试；与业务幂等/Inbox 边界文档化。

#### - [ ] M4-06 路由 / 分区 / 租户与兼容开关
- **依赖**：M4-02
- **动作**：实现显式分区键/routing key/tenant 头及工具；Kafka 分区键映射（含默认随机键变更的开关/说明）；RabbitMQ topic/direct 拓扑支持（默认兼容 fanout）；订阅侧租户过滤。
- **交付/验收**：分区顺序、路由匹配、租户隔离/过滤测试；兼容开关默认值有测试锁定；CHANGELOG 记录行为变更。

#### - [ ] M4-07 AOT 传输适配器实现
- **依赖**：M4-01、M4-02、M4-03、M4-04
- **动作**：实现选定 AOT 传输适配器（首选 NATS JetStream；或 PalORM DB/Gateway）：发布/订阅/批量、手动 ack、重试/DLQ、请求响应、路由/租户、健康；建真实容器集成测试。
- **交付/验收**：`PublishAot=true` + 真 broker 实跑；故障/重连/吞吐基本验证；许可/版本钉扎/门禁登记。

#### - [ ] M4-08 Kafka/RabbitMQ JIT 适配器契约升级与 AOT 状态
- **依赖**：M4-02～M4-06
- **动作**：升级现有 Kafka/RabbitMQ 适配器到新信封/ack/重试/路由契约（保留兼容开关）；确认并记录 AOT 状态（维持 unsupported 或按新探针结果更新）；明确 Gateway 接入文档（若采纳）。
- **交付/验收**：真容器集成测试；不宣称未验证 AOT；`aot-matrix.json` 与文档一致。

#### - [ ] M4-09 DLQ Ops 集成
- **依赖**：M4-04、M3-05、M3-07
- **动作**：Ops/CLI 增加 DLQ 摘要/分页列表/单条与批量重投/保留清理触发；授权/审计/批上限/幂等与 Outbox Ops 对齐。
- **交付/验收**：端点/CLI 集成测试；与 M4-07/08 broker 的重投闭环测试；AOT 样本端点可访问。

#### - [ ] M4-10 消息可观测性
- **依赖**：M4-03、M4-04、M4-05
- **动作**：补消息消费/重试/DLQ/请求响应指标与 Activity；保持低基数；补 `MeterListener`/`ActivityListener` 测试；更新 SLO/告警建议与文档计数。
- **交付/验收**：指标名称/标签/计数与文档一致；故障路径可区分。

#### - [ ] M4-11 AOT 样本 + 真库/故障测试
- **依赖**：M4-07、M4-08、M4-09
- **动作**：扩展 AOT 样本覆盖 AOT 传输发布/消费/重试/DLQ/请求响应；构建 Testcontainers 真 broker 故障注入套件（断连、重复、超时、租户、批量 ack）。
- **交付/验收**：AOT 实跑绿；故障测试可重复；无空转测试/跳过未披露。

#### - [ ] M4-12 模板/文档/6.3.0 验收
- **依赖**：M4-01～M4-11
- **动作**：模板增加 `--broker` 选项与示例；更新 `docs/usage.md`/消息文档/迁移指南；公共 API 快照、CHANGELOG `[6.3.0]`、全量门禁与基准。
- **交付/验收**：6.3.0 DoD 全满足；消息能力与 AOT 声明有证据支撑。

---

## M5：6.4.0 Projection 2.0（项 6）

#### - [ ] M5-01 读模型存储抽象
- **依赖**：M0-05
- **动作**：在 `PalDDD.Projections` 新增 `IProjectionReadModelStore<TKey,TModel>`（Get/Upsert/Delete/ApplyBatch）及文档/契约；使用源生成 `JsonTypeInfo`；明确不做查询 DSL/ORM。
- **交付/验收**：接口单测与 InMemory 实现（测试/原型用）；序列化往返/版本字段/异常输入测试；公共 API 快照更新。

#### - [ ] M5-02 原子提交能力接口 + PalORM 实现
- **依赖**：M5-01、S1-01
- **动作**：新增可选 `IProjectionAtomicCommitStore` 能力接口（检查点状态迁移 + 读模型批量写入同事务）；PalORM 实现；未实现能力的自定义 store 维持旧行为。
- **交付/验收**：故障注入（提交前/后失败）无半状态；旧路径回归不变；三方言真库测试。

#### - [ ] M5-03 PalORM 读模型/代/检查点表与迁移/保留
- **依赖**：M5-01、S1-01、S1-04
- **动作**：定义并落地 `projection_read_models`、`projection_generations`、`projection_generation_checkpoints` 三方言 DDL/迁移；旧代/读模型清理与保留策略；索引。
- **交付/验收**：新库建表与旧库升级脚本均验证；DDL 真源同步；清理任务有测试。

#### - [ ] M5-04 代模型与在线重建处理器
- **依赖**：M5-02、M5-03、M0-05
- **动作**：实现 generation 生命周期（Building/Ready/Active/RetiredPending/Retired/Failed/Cancelled）与后台回放处理器：创建新代、从源回放、检查点/水位登记、租约与恢复。
- **交付/验收**：并发多 worker/租约过期/崩溃恢复测试；新代与现役代隔离；进度可观测。

#### - [ ] M5-05 原子切代 / 取消 / 退役 / 读侧解析
- **依赖**：M5-04
- **动作**：实现 Promote（切换锁、暂停在飞批、水位核对、事务切 active、旧代 fence）、Cancel/Retire、读侧 `IProjectionGenerationResolver`（短 TTL 缓存/失效）与旧代迟到写拒绝。
- **交付/验收**：持续写入+并发重建+切代测试无事件丢失/最终状态正确；旧代写入被拒；多实例读切换时延有界并测试；回滚语义按 ADR 文档化。

#### - [ ] M5-06 源水位能力与无水位约束
- **依赖**：M5-04
- **动作**：定义 `IProjectionSourceWatermark`（EventLog 源实现）；无水位源 require quiesce 的显式约束与 fail-fast；水位推进与检查点对齐测试。
- **交付/验收**：EventLog 源在线重建通过；无水位源错误信息清晰且无静默错误切代。

#### - [ ] M5-07 Projection Ops / CLI 集成
- **依赖**：M5-04、M5-05、M3-05、M3-07
- **动作**：新增投影列表/代/进度/滞后、启动在线重建、job 查询/取消、Promote/Retire 端点与 CLI 命令；授权/审计/上限与既有 Ops 对齐；AOT JSON 源生成。
- **交付/验收**：HTTP/CLI 集成测试、授权与错误码测试、AOT 样本实跑。

#### - [ ] M5-08 Projection 可观测性
- **依赖**：M5-04、M5-05
- **动作**：补 build 进度/回放条数/追平滞后/切代耗时/失败/旧代拒绝指标与 Activity；低基数标签；更新文档与计数。
- **交付/验收**：监听器测试锁定；可区分 Building/Ready/Active/Failed；文档更新。

#### - [ ] M5-09 兼容迁移（旧 RebuildAsync / 既有投影 / 模板）
- **依赖**：M5-02、M5-05、M5-07
- **动作**：旧 `ProjectionRebuilder.RebuildAsync` 标注离线/破坏性 legacy 并保持兼容；现有自定义读模型迁移指南；模板增加投影示例与在线重建开关；更新 `docs/usage.md`/投影文档/CHANGELOG。
- **交付/验收**：迁移文档可执行；旧 API 回归测试通过；模板实编/测通过；公共 API 快照更新。

#### - [ ] M5-10 AOT 样本 + 真库并发/崩溃测试 + 基准
- **依赖**：M5-02～M5-08
- **动作**：扩展 AOT 样本覆盖读模型/在线代/切代/Ops；三方言真库并发/崩溃/切换测试；注册投影重建与读模型基准/EPSL 预算。
- **交付/验收**：PublishAot+实跑绿；并发正确性证据；基准基线入账；无“更快”未测声明。

#### - [ ] M5-11 6.4.0 验收
- **依赖**：M5-01～M5-10
- **动作**：公共 API 快照、CHANGELOG `[6.4.0]`、全量测试/门禁/覆盖率/基准/AOT、文档同步。
- **交付/验收**：6.4.0 DoD 全满足；S1–S6 横切项完成或明确登记遗留。

---

## S1：Schema / DDL 分发 / 迁移

#### - [ ] S1-01 DDL 真源机制与分发
- **依赖**：M0-07
- **动作**：建立 `docs/sql/{sqlite,postgresql,mysql}/000_schema.sql` 与代码/测试的同步检查；决定并实现 DDL 入 NuGet 包/资源的方式（若 ADR 采纳）；新表登记规范；**将 `event_log_watermark` 表纳入全量 DDL 真源**（M0-08 实测 000_schema.sql 未含该表，仅迁移文档有 DDL）。
- **交付/验收**：三方言 DDL 与模型/测试一致；缺失/漂移可红；打包产物含约定 DDL。

#### - [ ] S1-02 轻量迁移运行器 / 引导 API（若 ADR-049 采纳）
- **依赖**：S1-01
- **动作**：实现 `paldd_schema_migrations` 版本表 + 幂等迁移脚本执行/回滚边界 + AOT 安全 API；支持 SQLite/PG/MySQL；失败前置检查与中止语义。
- **交付/验收**：三方言真库新建/升级/重复执行/失败恢复测试；AOT 样本实跑；无反射/动态 SQL 注入。

#### - [ ] S1-03 三方言升级/回滚与 Dapper/EF 数据迁移指南
- **依赖**：S1-01、M1-12
- **动作**：编写 5.x→6.x 与 Dapper/EF→PalORM 的数据迁移指南（表映射、SQLite 时间编码、枚举 int、JSON 快照/字段、回滚边界）；提供校验 SQL/步骤。
- **交付/验收**：指南步骤可在三方言演练；回滚限制明确；不含真实凭据/私网地址。

#### - [ ] S1-04 数据保留与清理策略
- **依赖**：S1-01、M3-03、M4-04、M5-03
- **动作**：为 `saga_decisions`、消息重试/DLQ、投影旧代/读模型定义保留/清理策略、批量上限、索引与运维入口；与现有 Retention 协调。
- **交付/验收**：各新表有清理任务/配置/测试；无无限增长；清理失败可观测且可重试。

---

## S2：安全与隐私

#### - [ ] S2-01 威胁模型与安全基线文档
- **依赖**：无
- **动作**：记录信任边界（宿主/数据库/broker/Ops/CLI/模板）、资产、攻击面与默认安全姿态（Ops fail-closed、`/health` 暴露、凭据来源、日志脱敏）。
- **交付/验收**：文档评审通过；与各 ADR 一致；不含凭据与私网地址。

#### - [ ] S2-02 Ops 授权 fail-closed / 审计 / 限额测试
- **依赖**：M3-05
- **动作**：验证未授权/缺策略/匿名开关仅 Development；审计 actor/reason/correlation；批次/请求/查询上限与错误处理。
- **交付/验收**：集成测试覆盖全部 Ops 端点；危险操作拒绝路径测试；日志不含敏感载荷。

#### - [ ] S2-03 消息/存储凭据、TLS/SASL 与脱敏
- **依赖**：M4-07
- **动作**：检查连接串/凭据读取路径、TLS/SASL 配置文档、异常/日志/CLI 输出脱敏；测试凭据不出现在日志。
- **交付/验收**：脱敏测试；`secret-scan`/`semgrep` 绿；文档示例仅占位符/环境变量。

#### - [ ] S2-04 依赖许可 / 漏洞 / SBOM 评估
- **依赖**：M0-10
- **动作**：对新增依赖（OpenAPI/Validation/OTel/NATS 等）过 `license-policy`、`vuln-scan`、版本钉扎；评估 SBOM/包签名是否纳入后续（不阻塞 6.x）。
- **交付/验收**：依赖清单与许可结论；CI 安全门禁绿；SBOM 作为后续建议登记。

---

## S3：兼容 / 开关 / 回滚 / 版本

#### - [ ] S3-01 行为开关清单与实现规范
- **依赖**：M0-02～M0-06
- **动作**：列出所有行为变更开关（at-least-once 新消费者默认、Kafka 分区键、Rabbit 拓扑、投影切代、验证默认、幂等默认等），定义默认值、读取点、测试与移除时机；确保每个开关有读取点。
- **交付/验收**：开关清单/测试/文档；无“定义了但未读取”的死配置。

#### - [ ] S3-02 公共 API 与包弃用 / 版本流程
- **依赖**：M0-01
- **动作**：制定 6.x 快照更新/公共 API 变更审核、NuGet 弃用、支持分支/tag、Release Notes 流程；与 `docs/release.md`/`docs/versioning-strategy.md` 对齐。
- **交付/验收**：流程文档 + 一次演练（6.0.0）；无未记录的 Major/Minor 判定。

#### - [ ] S3-03 迁移 / 回滚演练
- **依赖**：S1-02、M1-13、M5-11
- **动作**：在测试环境演练 5.x→6.0、replay 投影旧代→Promote、消息回滚/开关关闭；记录恢复时间与限制。
- **交付/验收**：演练报告与修复项；回滚边界写入文档；所有演练无数据丢失/不可恢复状态。

---

## S4：质量 / 测试 / AOT 验证基建

#### - [ ] S4-01 `PalDDD.Testing` 扩展
- **依赖**：M3-01、M4-03、M5-01
- **动作**：为 Ops、决策 Store/Processor、消息重试/DLQ、投影 generation/read-model 提供内存替身、时间/租约故障注入与断言辅助；保持 AOT 安全。
- **交付/验收**：各包测试复用共享夹具；无重复临时夹具；测试项目使用新夹具并有覆盖。

#### - [ ] S4-02 AOT 探针矩阵与 CI 编排
- **依赖**：M1-02、M2-07、M4-07、M5-10
- **动作**：统一管理 AOT 探针（核心/三方言/Ops/消息/投影/模板/OTel）；`aot-matrix.json` 与 CI job/矩阵一致；控制 linux-x64 关键路径与夜间扩展。
- **交付/验收**：新增 `supported` 必有探针；矩阵门禁/CI 时长记录；无未验证 AOT 声明。

#### - [ ] S4-03 故障注入 / 混沌 / 真库测试套件
- **依赖**：M3-10、M4-11、M5-10
- **动作**：统一故障注入场景（DB 失败/租约过期/并发切代/broker 断连/重复消息/取消/重启）；三方言与 broker 容器编排；无 Docker 跳过口径。
- **交付/验收**：关键故障路径有可重复自动测试；跳过披露与本地回退口径保持。

#### - [ ] S4-04 门禁七步 / 覆盖率 / 公共 API 快照 / CI 预算
- **依赖**：M1-06、M1-10
- **动作**：确保新增门禁按七步规程；更新覆盖率基线重录流程、API 快照评审、CI 预算与 job 超时；`gate-audit` 矩阵登记新门禁。
- **交付/验收**：`gate-audit` 全绿；新门禁有 selftest+变异证据；CI 时长不超预算或已调整文档。

---

## S5：性能 / 容量 / SLO 预算

#### - [ ] S5-01 新热路径基准与 EPSL 注册
- **依赖**：M2-03、M3-02、M4-03、M5-04
- **动作**：为幂等过滤器、Ops 查询、消息消费/重试/DLQ、投影重建/切代、健康检查注册基准与分配预算；更新 `bench-registry.json`、`perf-budgets.md`、`docs/performance.md`。
- **交付/验收**：基准 smoke/standard 可运行；预算阈值与实测基线记录；无未验证性能宣称。

#### - [ ] S5-02 有界查询 / 批上限 / 健康检查成本评审
- **依赖**：M3-06、M4-04
- **动作**：审计所有新增查询/列表/健康检查/批量操作：索引命中、`LIMIT`、超时、缓存、批上限；禁止全表扫描；记录复杂度。
- **交付/验收**：评审清单与测试（可注入大表/慢查询）；通过门禁与性能预算。

#### - [ ] S5-03 SLO / 容量基线文档与实测
- **依赖**：S5-01、S2-01
- **动作**：给出关键指标含义、告警建议与容量基线（消息吞吐、投影重建速率、健康检查开销、NativeAOT 产物/启动）；文档化测量条件与漂移判据。
- **交付/验收**：文档可复现；不写死无依据阈值；与 OTel/健康端点对齐。

---

## S6：发布 / 支持 / 文档运营

#### - [ ] S6-01 6.x CHANGELOG / Release Notes / 迁移指南
- **依赖**：M1-12 起每波
- **动作**：按仓库三段式单源派生体系写每版本 CHANGELOG/Release Notes（面向使用者、纯文字无表情）；迁移指南链接到 `docs/migration/`。
- **交付/验收**：`changelog-check`/release 前置校验通过；事实与版本/包表一致。

#### - [ ] S6-02 NuGet 弃用 / 支持分支 / 归档
- **依赖**：M1-12
- **动作**：执行 Dapper/EF 9 包的 NuGet Deprecated 标注与文案；保留旧版本可还原；建支持 tag/分支（如 `v5.0.0`/`support/5.x`）与归档说明；不删除已发布包。
- **交付/验收**：NuGet 状态核对记录；文档含旧包升级路径；无断链引用。

#### - [ ] S6-03 文档地图 / AGENTS / scripts README 与真源同步
- **依赖**：M1-10 起每波
- **动作**：新增文档/脚本/门禁时同步 `AGENTS.md`（≤150 行）、`scripts/README.md`、`.ai/README.md`、文档地图；修正文档引用；确保 `doc-consistency`/`verify-ai-system` 兼容。
- **交付/验收**：相关门禁全绿；无新增死链、未登记脚本或计数漂移。

#### - [ ] S6-04 发布预检清单更新
- **依赖**：S6-01～S6-03
- **动作**：更新 `docs/release.md` 的 6.x 发布预检：pack 全包、NuGet 弃用、AOT/模板/文档真源/基准/迁移校验项；与 CI release 工作流对齐。
- **交付/验收**：发布预检在 6.x 版本演练通过；清单与自动化门禁一致。

---

## S7：自动化执行与发布门

#### - [ ] S7-01 机器可读任务状态账本
- **依赖**：M0-12
- **动作**：将本清单任务转为机器可读状态账本（id/phase/dependsOn/status/evidence/owner/时间），提供“下一可执行任务”选择与 Markdown 状态回写/校验机制；任务依赖变更需显式修订并记录。
- **交付/验收**：账本与清单一致；故意置错/循环依赖/未满足依赖可检出；与仓库“脚本默认 C# file-based app、新脚本登记”的纪律兼容。

#### - [ ] S7-02 任务自动推进编排与断点续接
- **依赖**：S7-01、M0-08～M0-11
- **动作**：定义单任务循环、失败即停、决策门停止、工作树/分支隔离、状态更新与交接摘要模板；如启用 Orca worker，则定义主代理/worker 分工、单写者文件规则、证据回收与集成复核。
- **交付/验收**：一次任务循环演练（从选择到证据归档）可复现；失败/中断后可按状态账本续跑；不绕过授权与门禁。

#### - [ ] S7-03 波次发布自动准备流水
- **依赖**：S6-04、S7-02
- **动作**：定义/实现每波次发布准备：版本升位、CHANGELOG 转正与日期对齐、Release Notes 校验、`changelog-check` C1-C10、全量 CI/AOT/pack 校验、发布预检与证据收集；按波次触发而非按任务触发。
- **交付/验收**：在测试分支/下一版本演练一次“准备态”产物（版本/CHANGELOG/notes/pack 清单）；不匹配项能阻断；不执行未授权 tag/推送/NuGet。

#### - [ ] S7-04 发布审批门与授权边界落地
- **依赖**：S7-03、S6-02
- **动作**：把授权分级（本地提交 / push dev / 合并 main / 打 tag / NuGet 发布）写入执行协议；核对 GitHub rulesets 与 `production` environment required reviewers/Trusted Publishing 状态；定义发布失败与重跑处理，禁止绕过审批或推送半成品。
- **交付/验收**：授权清单与执行记录模板就绪；未授权操作能停止并提示；发布审批点与 `docs/release.md` 一致。

## 状态记录

> 完成一项后按如下格式追加，不改写上方任务正文：
> `- 2026-MM-DD · <任务ID> · <commit/工作树> · 验证：<命令/测试名/CI job> · <结论>`

- 2026-12-18 · M0-01～M0-07 · M0 交付批（见 git log） · 验证：ADR-043～049 落盘；`dotnet run scripts/count-audit.cs`（ADR=49）→ 通过 · ADR 草案完成，状态均为「提案」，待评审确认后转「已采纳」
- 2026-12-18 · M0-08 · M0 交付批（见 git log） · 验证：`docs/design/m0-probes/palorm-probe` JIT + win-x64 PublishAot 三方言各 7/7 组件通过（SQLite/PG 18.6/MySQL 8.4.11） · 通过；CI linux-x64 待 M1-02
- 2026-12-18 · M0-09 · M0 交付批（见 git log） · 验证：`docs/design/m0-probes/openapi-validation-probe` JIT + win-x64 PublishAot 通过（OpenAPI 文档、Minimal API 与手动绑定验证 400/200） · 通过；记录 NU1510/AddProblemDetails/ValidatableType 约束
- 2026-12-18 · M0-10 · M0 交付批（见 git log） · 验证：`docs/design/m0-probes/nats-probe` 与 `otel-probe` win-x64 PublishAot 实跑通过；NATS 对真实 nats-server 2.11-alpine Core+JetStream 往返通过 · 通过；记录禁用 NATS.Net 元包（Serializers.Json trim 警告）与 OTel 未接真实 collector 边界
- 2026-12-18 · M0-11 · M0 交付批（见 git log） · 验证：`docs/design/m0-probes/saga-probe` JIT 输出 3 项 OK（新编排器/重构状态重入） · 通过
- 2026-12-18 · M0-12 · M0 交付批（见 git log） · 验证：Release build 0 警告/0 错误；16 测试项目 2185 通过/115 跳过/0 失败；bench --smoke 6/6；encoding/doc-consistency/verify-conventions --quick/count-audit 全 PASS · 基线已记录于 `docs/design/m0-probe-results-2026-12-18.md`
- 2026-12-18 · M1-01～M1-08 · M1 交付批（见 git log） · 验证：Release build 0 警告/0 错误；15 测试项目 1751 总计/1658 通过/93 跳过/0 失败；pack 27 包（6.0.0）；PalOrmAotProbe/AotSample/AotMetapackageSample/PalOrmSample win-x64 PublishAot 发布并实跑通过；doc-truth 7 区块、count-audit 16 项/92 声明、aot-matrix 29 项、perf-registry-check 22 类/90 方法/17 车道、template-gate 13/13 全 PASS · 通过；PalOrmAotProbe 的 PG/MySQL 真库实跑已由 CI run `50294518283` 的 `palorm-aot-probe` 通过（提交 `21c917b`；SQLite/PostgreSQL 18.6/MySQL 8.4.11）
- 2026-12-18 · M1-09 · M1 交付批（见 git log） · 验证：DispatchActivityTests 2/2 + SagaActivityWiringTests 2/2；AotSample win-x64 PublishAot 实跑断言 Command Dispatch/Saga Transition span；bench --smoke 6/6（无监听器 0.002/0.000 B/op）；CQRS 59/59、Transactions 350/350 · 通过
- 2026-12-18 · M1-10 · M1 交付批（见 git log） · 验证：`dotnet run scripts/doc-truth.cs -- --check` PASS（7 区块与真源一致）；doc-truth selftest 7 项；gate-audit 59/59 探针（含 2 条 doc-truth 隔离探针）· 通过
- 2026-12-18 · M1-11 · M1 交付批（见 git log） · 验证：doc-truth --check、doc-consistency、verify-conventions --quick、count-audit、verify-ai 30/30、encoding-gate 全 PASS · 通过
- 2026-12-18 · M1-12 · M1 交付批（见 git log） · 验证：changelog-check 10 通过/0 警告/0 失败；release-notes -- 6.0.0 --check PASS（1451 字符）；docs/migration/6.0.0-single-stack-palorm.md 落盘与 NuGet 弃用文案；pack 27 包 6.0.0 · 通过（NuGet Deprecated 标注执行待发布窗口人工授权）
- 2026-12-18 · M1-13 · M1 交付批（见 git log） · 验证：Release build 0 警告；15 测试项目 1658 通过/93 跳过/0 失败；标准基准档 `--profile standard` 退出码 0（9 车道/20 个基准运行，日志跨度约 471 秒，10 分钟预算内）；bench --smoke 6/6；pack 27 包；gate-audit 59/59；license-policy selftest 59/59；hook-pre-commit selftest；bench-compare selftest 14 项；四样本 win-x64 PublishAot 实跑通过；CI run `50294518283` 7/7 job 全绿（build-and-test / palorm-aot-probe / coverage 77.45% / quality-analyzers / semgrep / aot-verify / dialect-probe）+ CodeQL run `50294518331` success（提交 `21c917b`；CI 修复链 `9f590e1`→`f21d63c`→`eb9357e`→`21c917b`）· 通过（6.0.0 已发布）
- 2026-12-18 · 6.0.0 发布 · main `8d6c2f6` / tag `v6.0.0`（后续 `a6218f0` 工作流修正） · 验证：Release run `50306018693` success（27/27 NuGet 6.0.0 包 + GitHub Release `PalDDD v6.0.0` 27 assets）；旧 9 包 Deprecated 标注：策略补 `package:unlist` 后同 key 幂等 relist 对新旧包均 200（scope 与 glob 生效），但弃用端点仍 403（NuGetGallery `ManageDeprecationApi` 服务端开关门控），需在 nuget.org Manage packages → Deprecation 页面补标 · 6.0.0 发布完成；旧包 Deprecated 标注待 UI 补标
