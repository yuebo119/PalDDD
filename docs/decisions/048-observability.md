# ADR 048：可观测性补齐（Activity 接线、Observability 包与 OTel 边界）

> 状态：**已采纳（2026-12-18，按 6.x 路线方案完整实施批准）**
> 日期：2026-12-18
> 关联：[方案 §5.7](../design/palddd-6x-roadmap-2026-12-18.md)、任务 M0-06/M1/M2、`src/PalDDD.Core/PalDiagnostics.cs`
> M0 探针（2026-12-18）：[m0-probe-results](../design/m0-probe-results-2026-12-18.md) M0-10 以 OpenTelemetry 1.22.0（Extensions.Hosting + OTLP Exporter）完成 win-x64 NativeAOT 发布 0 警告与 Provider/Activity/Meter 初始化实跑；真实 OTLP collector 导出链路待 M2-07 补充验证。

## 消费状态

| 项 | 值 |
|------|-----|
| 落盘日期 | 2026-12-18 |
| 评审状态 | 已采纳：2026-12-18 用户批准按 6.x 路线方案完整实施；M0 探针结果已归档 |
| 兼容性 | 接线两个未接线 Activity 工厂为行为增量（新增 span）；新增包与指标/活动计数同步文档 |
| 触发原因 | 当前无 OTel exporter/ServiceDefaults 包；14 个 Activity 工厂中 2 个未接线；指标/日志/SLO 需应用自行组织 |

## 背景

1. `PalDDD.Core/PalDiagnostics.cs` 声明 `PalActivitySource`（`Name = "PalDDD"`）与 `PalMetrics`；其中 `StartCommandDispatch` 与 `StartSagaTransition` 的 XML 注释明确写着“当前无内部发射点（`Dispatcher.SendAsync` 未接线 / `SagaProcessor` 未接线），保留供外部集成”。其余 12 个工厂有生产调用点。
2. 遥测采用 BCL `ActivitySource`/`Meter` 契约，不绑定 OpenTelemetry exporter；应用需自行 `AddSource(PalActivitySource.Name)`/`AddMeter`。
3. 现有高基数治理（ITM-229）已移除 message id、key、stream name 等高基数标签；新接线必须保持低基数与零分配/无监听器短路语义。
4. Microsoft 官方文档指出 Native AOT 对 observability/telemetry 为“部分支持”；OpenTelemetry .NET SDK 与 OTLP exporter 的 AOT/裁剪兼容性需实测，不能凭声明假定支持。

## 方案

### Activity 接线

| 方案 | 做法 | 结论 |
|---|---|---|
| A 保留未接线只改文档 | 删除“已接线”误导，明确 2 个预留 | 否决（目标要求补齐，且命令/Saga 是核心链路） |
| **B 接线并锁定测试（推荐）** | `StartCommandDispatch` 在 CQRS Dispatcher 入口/路径创建；`StartSagaTransition` 在 Saga 真实状态转换点创建；标签仅用类型/状态名等低基数；新增 `ActivityListener` 测试与 AOT 样本触发 | **采纳** |
| C 删除两个工厂 | 减少 API | 否决：破坏公共 API 且失去命令/Saga span |

### Observability 包与 OTel

| 方案 | 做法 | 优点 | 缺点 | 结论 |
|---|---|---|---|---|
| A 不提供包，仅文档 | 用户自行接 OTel | 无新增依赖 | 每应用重复配置，SLO/健康约定分散 | 否决 |
| **B BCL 核心 + 可选 OTel 包（推荐）** | `PalDDD.Observability` 提供 `AddPalObservability`（ActivitySource/Meter 订阅、资源属性、日志协同、健康/SLO 约定）；OTLP/OTel 作为可选实现，按 M0-10 AOT 探针决定单包或拆分 | 核心不绑定 OTel；AOT 基线可控；可验证 | 需要探针裁决与文档双分支 | **采纳** |
| C 强制依赖 OTel SDK 并宣称 AOT | 直接引用 OTel 包并纳入 AOT 元包 | 配置统一 | 未验证前违反 AOT 诚实原则 | 否决 |

## 决策

**采纳 Activity 接线方案 B 与 Observability 方案 B。**

1. **接线两个工厂**：
   - `StartCommandDispatch` 在 `PalDDD.CQRS/Dispatcher.cs` 命令/查询分发路径创建（覆盖 handler 执行；`pal.command`/`pal.handler` 使用类型名等稳定标签，不含请求 ID/业务键）；
   - `StartSagaTransition` 在 `PalDDD.Transactions/Saga/Saga.cs` 真实状态转换点创建（`pal.saga`/`pal.saga.from`/`pal.saga.to` 使用有限状态名；避免每事件重复 span）；
   - 保持 `Source.HasListeners()` 短路与无监听器零分配语义；补 `ActivityListener` 测试及 AOT 样本实际触发。
2. **`PalDDD.Observability` 包**：
   - 提供 `AddPalObservability(...)`：注册 `AddSource(PalActivitySource.Name)` 与 `AddMeter(PalMetrics.MeterName)`，配置资源属性（服务名/版本，版本对齐 `PalActivitySource.Version`），可选 ASP.NET Core/HTTP 指标，日志与 `IPalLogger<T>`/`AddPalLogging` 协同；
   - OTLP exporter 使用标准 `OTEL_EXPORTER_OTLP_ENDPOINT` 等环境变量配置；不在代码/日志写死凭据；
   - M0-10 对 OpenTelemetry SDK/Hosting/OTLP 做 `PublishAot=true` 探针：通过则将 OTel 纳入 supported 并更新矩阵；不通过则拆 `PalDDD.Observability`（BCL 基线，AOT 安全）+ `PalDDD.Observability.OpenTelemetry`（JIT/conditional），文档明确分支，核心 `ActivitySource`/`Meter` 不被 OTel 替代。
3. **指标/日志/SLO**：新增功能（Ops/消息/投影/幂等）指标的命名、单位、低基数标签与文档计数同步 `count-audit` 推导；日志约定结构化字段与 PII/载荷脱敏；SLO/告警建议以关键指标语义文档化（不硬编码无依据阈值）。
4. **验证**：`ActivityListener`/`MeterListener` 测试锁定新 span/指标存在与标签；AOT 样本触发命令/Saga 活动；若 OTel 探针失败则矩阵标注 conditional/unsupported，禁止超额声明。

## 后果

### 正面
- 命令分发与 Saga 状态转换进入统一 `PalActivitySource` 追踪，跨 CQRS/Saga/Outbox/Projection 链路可关联。
- 应用通过一个包即可得到标准 OpenTelemetry/BCL 观测配置，减少重复样板。
- 保持 BCL 契约优先，不把框架与某 exporter 强绑定。

### 负面
- 新增 span 在极高吞吐下可能带来可观测性成本（有监听器时）；需无监听器短路、采样与基准约束。
- 新增包、依赖与文档面；OTel 包若为非 AOT 需维护双分支文档。

### 风险
- 标签取值（如命令名/状态名）若来自用户自由输入可能高基数：文档与实现限制为类型/有限状态名并加测试。
- OTel 包 AOT 探针失败或运行时问题：按决策拆包并标记 conditional，禁止默认进 AOT 元包。
- 健康/SLO 定义与运维实际脱离：由 ADR-044 健康检查与 S5 容量文档共同约束。

## 替代方案（已评估并拒绝）

- **只改文档删除“已接线”承诺而不接线**：不满足目标，拒绝。
- **强制 OTel 作为唯一遥测层**：增加依赖与 AOT 风险，且 BCL 契约已足够，拒绝。
- **在框架内实现自定义 exporter/collector**：超出库边界，拒绝。
- **继续保留两个未接线工厂作为预留**：与“补齐可观测性”的目标冲突，拒绝。
