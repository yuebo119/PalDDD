# M0 探针与基线结果记录（2026-12-18）

> 配套方案：[palddd-6x-roadmap-2026-12-18.md](palddd-6x-roadmap-2026-12-18.md)
> 任务清单：[palddd-6x-roadmap-tasks-2026-12-18.md](palddd-6x-roadmap-tasks-2026-12-18.md)
> 基线：`dev` @ `5772234`（5.0.0）；环境：Windows 10 x64，.NET SDK 11.0.101，.NET 11.0.1，`wslc` 3.0.5.0。
> 探针源码：`docs/design/m0-probes/`（可按下方命令复跑；临时构建产物不入库）。
> 性质：M0 预研记录，不代表 6.0.0 已实施或 AOT 矩阵已升级。

---

## 1. M0-12 基线快照

| 检查 | 命令 | 结果 |
|---|---|---|
| 构建 | `dotnet build PalDDD.slnx -c Release --nologo -v minimal` | 成功；0 警告 / 0 错误；耗时 17.27 s |
| 测试（16 项目） | 逐项目 `dotnet test <csproj> --no-build -c Release --verbosity minimal` | **2185 通过 / 115 跳过 / 0 失败**；跳过分布：PalORM 54、Integration 22、Messaging.Integration 39（均为本机无 Docker/Testcontainers 与真 broker 环境跳过） |
| 性能烟测 | `dotnet run --project bench/PalDDD.Benchmarks/PalDDD.Benchmarks.csproj -c Release --no-build -- --smoke` | 6/6 分配预算通过 |
| 编码门禁 | `dotnet run scripts/encoding-gate.cs` | E1–E5 全 PASS |
| 文档一致性 | `dotnet run scripts/doc-consistency.cs` | D7/D13 PASS |
| 规范快检 | `dotnet run scripts/verify-conventions.cs -- --quick` | V8/V9/V10/V11/V12/V31 全 PASS |
| 计数审计 | `dotnet run scripts/count-audit.cs` | 16 项推导 / 85 处声明全一致（新增 ADR-043～049 后 ADR 数 = 49） |

说明：全量覆盖率、完整基准车道（standard/full）与既有 AOT 样本复跑未在本轮重跑；沿用 2026-12-14 T0-00 基线记录，M1/M6 收口轮按门禁重新采集。

---

## 2. M0-08 PalORM 三方言六组件 NativeAOT 探针

**目的**：验证删除 Dapper 栈前，PalORM 在 SQLite / 真实 PostgreSQL / 真实 MySQL 下能 NativeAOT 发布并实跑六组件 + UnitOfWork。

**源码**：`docs/design/m0-probes/palorm-probe/`（引用 `PalDDD.PalORM.Sqlite/PostgreSql/MySql`，`TreatWarningsAsErrors=true`、`JsonSerializerIsReflectionEnabledByDefault=false`，Saga 快照使用源生成 `JsonSerializerContext`）。

**覆盖操作（每方言）**：Outbox Add/Lease/MarkProcessed；Inbox 首次/重复去重/完成；Saga SaveChanges/GetById（源生成 JSON）；EventLog Append/ReadStream；Idempotency TryStart/MarkCompleted/Get；ProjectionCheckpoint TryStart/MarkCompleted/Get；UnitOfWork 提交与回滚。

**环境**：`wslc` 容器 `pg186`（postgres:18.6，127.0.0.1:5432）与 `mysql84`（mysql:8.4.11，127.0.0.1:3306），每次使用全新 `palddd_probe` 库；DDL 读取 `docs/sql/{dialect}/000_schema.sql` 并追加水位表 `event_log_watermark` 建表（见下方发现）。

**结果**：

| 模式 | SQLite | PostgreSQL 18.6 | MySQL 8.4.11 |
|---|---|---|---|
| JIT（`dotnet run`） | 7/7 通过 | 7/7 通过 | 7/7 通过 |
| NativeAOT win-x64（`dotnet publish -r win-x64 -p:PublishAot=true` + 实跑） | 7/7 通过 | 7/7 通过 | 7/7 通过 |

- NativeAOT 二进制约 17 MB；`PublishAot` 无阻断错误。
- 复跑命令（在仓库根执行；PG/MySQL 需设置指向全新测试库的 `PALDDD_TEST_PG` / `PALDDD_TEST_MYSQL`，凭据不得写入仓库）：
  - `dotnet run --project docs/design/m0-probes/palorm-probe/palorm-probe.csproj -c Release -- sqlite .`
  - `dotnet run --project docs/design/m0-probes/palorm-probe/palorm-probe.csproj -c Release -- postgres .`
  - `dotnet run --project docs/design/m0-probes/palorm-probe/palorm-probe.csproj -c Release -- mysql .`
  - `dotnet publish docs/design/m0-probes/palorm-probe/palorm-probe.csproj -c Release -r win-x64 -p:PublishAot=true`
  - 然后执行 `bin/Release/net11.0/win-x64/publish/palorm-probe.exe <sqlite|postgres|mysql> .`

**发现**：

1. `docs/sql/{sqlite,postgresql,mysql}/000_schema.sql` **未包含 `event_log_watermark` 表**，该表只在 `docs/sql/migration-2026-12-13-event-log-watermark.md` 中；新库按 000_schema 建表会跳过水位推进（行为可运行但失去水位保护）。S1-01 需将水位表纳入全量 DDL 或明确由迁移器统一处理。
2. 探针仅在 win-x64 实测；linux-x64 CI 正式守卫按 M1-02 落 `PalOrmAotProbe` job。
3. 结论支持 ADR-043 的前置条件在本地成立；**不自动改变 `docs/aot-matrix.json` 中 PalORM 方言的 `conditional` 状态**（CI 证据落地后再更新）。

---

## 3. M0-09 OpenAPI + Validation NativeAOT 探针

**源码**：`docs/design/m0-probes/openapi-validation-probe/`（`Microsoft.NET.Sdk.Web`，`PublishAot=true`，`JsonSerializerIsReflectionEnabledByDefault=false`，`Microsoft.AspNetCore.OpenApi 11.0.1`）。

**结果（JIT 与 win-x64 NativeAOT 均通过）**：

- `AddOpenApi()` + `MapOpenApi()` 生成 `/openapi/v1.json`，包含 `/orders` 路径与 `OrderRequest` schema；
- Minimal API `MapPost("/orders", (OrderRequest req) => ...)` 自动 DataAnnotations 校验：非法请求 400、合法请求 200；
- 手动反序列化路径（对应 `MapCommand` 形态）：`[ValidatableType]` + 解析 `IOptions<ValidationOptions>` 的 `TryGetValidatableTypeInfo` + `new ValidateContext` + `IValidatableTypeInfo.Validate` 可校验，非法 400 / 合法 200；
- 复跑命令：`dotnet run --project docs/design/m0-probes/openapi-validation-probe/openapi-validation-probe.csproj -c Release` 与 `dotnet publish ... -r win-x64 -p:PublishAot=true` 后执行发布二进制。

**发现与对 ADR-045 的约束**：

1. .NET 11 中 `Microsoft.Extensions.Validation` 由共享框架自动提供；显式加 `PackageReference` 会触发 `NU1510` 还原错误，Hosting/M2 不应再引用该包。
2. 只有设置 `PublishAot=true` 才启用 RequestDelegate 源生成拦截器并消除 `MapPost(string, Delegate)` 的 IL2026/IL3050 告警；仅 `IsAotCompatible=true` 会报错（模板与 CI 必须发布 AOT）。
3. 验证失败要返回 400 ProblemDetails 必须先注册 `AddProblemDetails()`；未注册时实测返回 500 空响应。
4. 手写反序列化使用源生成 `JsonSerializerContext` 时，选项必须与 HTTP 线格式对齐（camelCase + 大小写不敏感）；否则合法请求会被反序列化成默认值并误报验证错误。
5. `AddValidation()` 的源生成器只发现端点参数类型或显式 `[ValidatableType]` 类型；`MapCommand` 当前把请求类型藏在 `RequestDelegate` 内部，M2 集成必须要求/生成 `[ValidatableType]` 或提供源生成桥接，不能假设自动发现。

---

## 4. M0-10 AOT broker 候选（NATS JetStream）与 OpenTelemetry 探针

### 4.1 NATS JetStream

**源码**：`docs/design/m0-probes/nats-probe/`（`NATS.Client.Core 3.4.1` + `NATS.Client.JetStream 3.4.1`，`TreatWarningsAsErrors=true`，`PublishAot=true`）。

**环境**：`wslc` 启动 `docker.1ms.run/library/nats:2.11-alpine`（`-js`）监听 127.0.0.1:4222。

**结果**：

- JIT 与 win-x64 NativeAOT 均通过：Core NATS pub/sub；JetStream 创建流、发布、创建 durable consumer、fetch + ack；
- `dotnet publish -r win-x64 -p:PublishAot=true` 0 警告 0 错误（`TreatWarningsAsErrors=true`）；
- 许可证：Apache-2.0。

**关键发现（包选择约束）**：

- 直接引用 `NATS.Net` 元包或 `NATS.Client.Simplified` 会带入 `NATS.Client.Serializers.Json`，该程序集在 NativeAOT 发布时报 `IL2104` / `IL3053`（trim/AOT 警告，`TreatWarningsAsErrors=true` 下直接失败）；
- 改用 `NATS.Client.Core` + `NATS.Client.JetStream` 直连 `NatsConnection` / `NatsJSContext`、不引用 JSON 序列化器包时 AOT 干净；未来适配器须使用 PalDDD 自己的源生成 JSON 编解码（不得引入 `NATS.Client.Serializers.Json`）；
- 结论：NATS JetStream 满足 M0-10 首选候选门槛；M4-01 可据此定稿 ADR-046（同时保留 PalORM DB / Gateway 备选记录）。

### 4.2 OpenTelemetry

**源码**：`docs/design/m0-probes/otel-probe/`（`OpenTelemetry` / `OpenTelemetry.Extensions.Hosting` / `OpenTelemetry.Exporter.OpenTelemetryProtocol` 均为 1.22.0；`PublishAot=true`）。

**结果**：

- win-x64 NativeAOT `PublishAot=true` 发布 0 警告 0 错误；
- 二进制实跑：DI 构建 `TracerProvider`/`MeterProvider`，创建 `ActivitySource("PalDDD")` 的 Activity 与 `Meter("PalDDD")` 计数器，Dispose 退出码 0（输出 `hosted=1`、`OTel AOT probe PASSED`）。
- 未验证项：无真实 OTLP collector，导出网络成功性、真实批量导出/重试路径与日志 exporter 未实测；M2-07 需在补 collector 的集成探针后定稿 `supported` 结论。当前证据支持“OTel 1.22.0 基础链路在 AOT 发布下无阻断”。

---

## 5. M0-11 Saga 决策重入语义探针

**源码**：`docs/design/m0-probes/saga-probe/`（引用 `PalDDD.Transactions`）。

**结果（JIT）**：

1. 新编排器执行 `Kickoff` 触发 `InterruptStep` → 状态 `AwaitingHumanDecision`、`InterruptReason=probe-threshold`；
2. 用**全新 `ProbeSaga` 实例**对同一状态执行 `ProcessEventAsync(state, Approve(true))` → `Completed` / `CurrentState=Approved`（不依赖旧编排器闭包）；
3. 用**重新构造的状态对象**（仅复制 SagaId/CurrentState/Status/InterruptReason 等持久化字段）同样重入成功。

**结论**：简单的显式 `When<decision>` 注册路径可从新进程/新编排器重入，支持 ADR-044 的持久化 `SagaDecisionProcessor` 设计；M3-04 需进一步覆盖真实存储租约、版本/fencing、多阶段中断与闭包状态约束。

---

## 6. 对后续波次的影响汇总

| 任务 | 证据/影响 |
|---|---|
| M1-01 / M1-02 / M1-13 | ADR-043 前置在本地成立；仍需 CI linux-x64 探针与方言特性处置；000_schema 水位表缺口纳入 S1-01 |
| M2-01 / M2-02 | OpenAPI AOT 通过；Validation 使用共享框架、无需显式包；必须启用 AOT 生成器、`AddProblemDetails()` 与 `[ValidatableType]`/源生成桥接；JSON 选项须对齐 HTTP 默认 |
| M2-06 / M2-07 | OTel 1.22.0 基础 AOT 链路通过；待补真实 collector 导出验证 |
| M4-01 / M4-07 | NATS JetStream 作为 AOT 传输候选通过；适配器只引 `Core`+`JetStream`，使用源生成序列化，禁用 `NATS.Net` 元包/`Serializers.Json` |
| M3-03 / M3-04 | 决策重入探针通过；M3 继续验证租约/事务/fencing 与多阶段中断 |
