# ADR 044：运维管理面与持久化 Saga 决策

> 状态：**已采纳（2026-12-18，按 6.x 路线方案完整实施批准）**
> 日期：2026-12-18
> 关联：[方案 §5.3](../design/palddd-6x-roadmap-2026-12-18.md)、任务 M0-02/M3、ADR-043、ADR-049

## 消费状态

| 项 | 值 |
|------|-----|
| 落盘日期 | 2026-12-18 |
| 评审状态 | 已采纳：2026-12-18 用户批准按 6.x 路线方案完整实施；M0 探针结果已归档 |
| 兼容性 | 新增包与表；旧 `ISagaManager` 保持兼容（进程内语义保留） |
| 触发原因 | 死信重投、Saga 中断/恢复、投影重建目前只有 Store API 或进程内实现，缺少生产可用的授权端点、CLI 与健康检查 |

## 背景

1. 当前 Outbox 已有 `IPalOutboxStore.RequeueDeadAsync`，但没有内置 HTTP 端点/CLI，也没有摘要/死信分页查询的统一运维面。
2. `DefaultSagaManager` 的中断条目存放在进程内字典 `_interrupted`；`ISagaManager.ResumeAsync` 的 XML 注释声明“中断条目为进程内字典，多实例部署下决策须路由到中断发生的实例，状态不会自动持久化”。因此直接把它包装成 HTTP 运维端点无法支撑重启与多实例。
3. `EventLog` 的 `GetByStatusAsync(SagaStatus.AwaitingHumanDecision)` 等读侧已存在，可作为运维列表的数据来源。
4. 健康检查目前只有 `message_broker` 与 `outbox` 两个粗探针（`PalDDD.Hosting.AspNetCore/HealthCheckExtensions.cs`），缺少死信/失败/待办/投影滞后等运维指标。
5. 仓库已有 `PalDDD.Hosting.AspNetCore.OutboxHealth` 停发包（`IsPackable=false`），应避免再把运维面强塞进基础 Hosting 包。

## 方案

| 方案 | 做法 | 优点 | 缺点 | 结论 |
|---|---|---|---|---|
| A 直接在 Hosting 加端点 | 在 `PalDDD.Hosting.AspNetCore` 内实现全部 Ops 端点 | 包少 | Hosting 被迫依赖 Projections/EventLog 等面；可选运维面无法裁剪 | 否决 |
| **B 三层：Operations / Hosting.Operations / CLI（推荐）** | `PalDDD.Operations`（核心服务与模型）+ `PalDDD.Hosting.AspNetCore.Operations`（端点与扩展健康检查）+ AOT 薄客户端 CLI（走 HTTP API，不直连数据库） | 依赖边界清晰、可裁剪、授权集中、CLI 复用同一契约 | 新增 2 个库包 + 1 个工具项目 | **采纳** |
| C 仅做 CLI 直连数据库 | 不做 HTTP 端点，CLI 直接连接 Store | 实现较少 | 绕过授权与审计、多实例并发/租约 fencing 风险高、无法经网关暴露 | 否决 |

### Saga 恢复方案

| 方案 | 做法 | 结论 |
|---|---|---|
| A 继续进程内 `DefaultSagaManager` | 运维端点只调 `ResumeAsync` | 否决：重启/多实例不可用，状态不自动持久化 |
| **B 持久化决策 Store + 显式闭合注册（推荐）** | 新增 `ISagaDecisionStore`（内存 + PalORM `saga_decisions` 表）；通过 `AddPalSagaDecision<TState,TDecision>` 注册闭合委托与源生成 `JsonTypeInfo`；`SagaDecisionProcessor` 后台租约消费、重入、事务保存并释放租约；旧 `ISagaManager` 保留进程内语义 | **采纳** |
| C 反射扫描决策类型 | 自动发现 `InterruptStep.DecisionType` | 否决：违反零反射红线、AOT 不可控 |

## 决策

**采纳方案 B（三层 Ops 面）与持久化 Saga 决策 Store。**

1. **核心包**：新增 `PalDDD.Operations`，提供 Outbox 摘要/Dead 分页/单条与批量重投、Inbox 失败/僵尸统计（可选）、Saga 按状态列出/详情/决策提交、Projection 基础状态与 M5 后的代/重建 job 能力；全部模型/结果显式、AOT 安全、分页与批次有上限。
2. **宿主包**：新增 `PalDDD.Hosting.AspNetCore.Operations`，提供 `AddPalOperations`/`MapPalOperations`，**授权 fail-closed**：默认要求授权策略，未配置策略且未显式 Development 匿名时启动失败；ProblemDetails 与源生成 JSON；返回逐项结果；不绕过 Store 的租约 fencing。
3. **CLI**：新增 AOT 自包含控制台薄客户端（`tools/PalDDD.Cli` 或等效路径），只调用 Ops HTTP API、不直连数据库；配置从环境/安全存储读取，`--json` 与稳定退出码；`dotnet tool` 形态待验证，不作为首版前置。
4. **Saga 持久化决策**：新增 `saga_decisions` 表（PalORM 三方言 DDL）与 `ISagaDecisionStore`；决策类型通过显式闭合注册（源生成 `JsonTypeInfo`），无反射扫描；后台 `SagaDecisionProcessor` 以租约/fencing 消费并持久化状态；旧 `ISagaManager.ResumeAsync` 保留兼容并标注进程内。
5. **扩展健康检查**：在 `Hosting.AspNetCore.Operations` 注册 Outbox Dead/最老 Pending、Inbox Failed/僵尸、Saga AwaitingHumanDecision/CompensationFailed、Projection 滞后、Broker 健康；区分 liveness/readiness 标签，阈值 Options ValidateOnStart，有界查询/超时/缓存，禁止全表扫描；基础 `AddPalHealthChecks` 保留。
6. **审计与安全**：actor/reason/correlation 进日志与 Activity（不记录敏感载荷）；批量操作有上限；授权由宿主认证中间件按策略执行；不内置 IdP。
7. **M0 验证前置**：M0-11 先验证“新进程构造 `Saga<TState>` 后以决策重入”的可行性；若依赖实例闭包状态，则以 ADR 修订约束（要求决策类型显式注册且可从状态重入）。

## 后果

### 正面
- 运维操作通过 HTTP/CLI 统一入口，带授权、审计、幂等与分页边界，可接入生产网络隔离与网关。
- Saga 人工决策可跨重启与多实例使用，不再受进程内字典限制。
- 健康检查覆盖关键后台处理器积压与失败，为告警/就绪探测提供依据。

### 负面
- 新增 2 个库包、若干表与迁移脚本，需同步包数/文档/门禁与测试矩阵。
- 决策处理链路更复杂（租约、fencing、事务保存、失败重试/死信），需要专门故障测试。
- `PalDDD.Operations` 与现有 Store 接口存在适配层，需要为自定义 store 保持能力回退语义。

### 风险
- 运维端点成为攻击面：必须以 fail-closed 授权、批上限、审计、非敏感错误信息与测试约束。
- 健康检查查询影响数据库：必须分页/索引/超时/缓存并做容量验证（S5）。
- 决策重入语义若与现有 `InterruptStep` 不匹配：M0-11 先验证并限定决策类型，不通过的方案需回到 ADR 调整。

## 替代方案（已评估并拒绝）

- **仅在文档中提供 SQL 运维脚本**：无授权/审计/并发保护，易误操作，拒绝。
- **把 Ops 直接合并进 `PalDDD.Hosting.AspNetCore`**：增加基础 Hosting 的依赖与 API 面，无法按需裁剪，拒绝。
- **CLI 直连数据库**：绕过多实例租约与授权审计，拒绝。
- **依赖反射发现 Saga 决策类型**：违反零反射与 AOT 红线，拒绝。
