# ADR 046：Messaging 2.0 与 NativeAOT 传输策略

> 状态：**已采纳（2026-12-18，按 6.x 路线方案完整实施批准）**
> 日期：2026-12-18
> 关联：[方案 §5.5](../design/palddd-6x-roadmap-2026-12-18.md)、任务 M0-04/M4、ADR-043、ADR-044
> M0 探针（2026-12-18）：[m0-probe-results](../design/m0-probe-results-2026-12-18.md) M0-10 在真实 `nats-server 2.11-alpine` 上以 `NATS.Client.Core` + `NATS.Client.JetStream 3.4.1`（不引 `NATS.Net` 元包/`NATS.Client.Serializers.Json`）通过 Core pub/sub 与 JetStream publish/fetch/ack 的 NativeAOT 实跑；元包因 `Serializers.Json` 产生 IL2104/IL3053 警告，已记录为适配器包选择约束。

## 消费状态

| 项 | 值 |
|------|-----|
| 落盘日期 | 2026-12-18 |
| 评审状态 | 已采纳：2026-12-18 用户批准按 6.x 路线方案完整实施；M0 探针结果已归档 |
| 兼容性 | 新消费 API 默认 at-least-once；旧低层 `SubscribeAsync` 行为保留并标注 transport primitive；路由/分区键默认值变更提供开关与 CHANGELOG 说明 |
| 触发原因 | 现有 broker 能力偏薄（默认 at-most-once、无 DLQ/延迟/重试/请求响应/路由租户）且 Kafka/RabbitMQ 适配器不能 NativeAOT |

## 背景

1. `PalDDD.Messaging` 只有 `NullMessageBroker` 与 `MessageBrokerBase`；Kafka/RabbitMQ 适配器各自实现，`IMessageBroker` 默认订阅语义为 at-most-once（不携带 `IMessageAck` 的重载）；`InboxBatchConsumer` 也明确声明默认 at-most-once。
2. `IMessageAck` 已提供单条/批量确认契约；Outbox 已有重试/退避/死信/重投/租约，但消费侧的失败重试、延迟重试、死信存储、请求响应、路由/分区/租户能力缺失。
3. `docs/aot-matrix.json`：`PalDDD.Messaging` 为 supported，`PalDDD.Messaging.Kafka` 与 `PalDDD.Messaging.RabbitMQ` 为 unsupported（上游客户端未声明 NativeAOT 兼容）；当前无可用 AOT 生产 broker 适配器。
4. 仓库 2026-12-18 分析确认：Kafka/AMQP 客户端上游不满足直接 NativeAOT 条件；不能通过修改 csproj 声明实现“客户端 AOT”。NATS JetStream 等候选的 AOT 兼容性与许可需 M0-10 探针验证。

## 方案

### 传输与能力分层

| 方案 | 做法 | 优点 | 缺点 | 结论 |
|---|---|---|---|---|
| A 保持现状 + 文档 | 继续用薄适配器，能力由应用自建 | 改动小 | 不满足生产化目标 | 否决 |
| **B 传输无关可靠层 + AOT 安全传输（推荐）** | 在 `PalDDD.Messaging` 实现信封/头、消费管线、重试/延迟/DLQ、请求响应、路由/租户；新增 AOT 安全传输适配器（候选 NATS JetStream / 备选 PalORM DB 后端 / 备选 JIT Gateway）；Kafka/RabbitMQ 保留为可选 JIT 适配器 | 能力一次实现多传输复用；AOT 主线可用；旧适配器不丢失 | 新增表与后台处理器、测试面大 | **采纳** |
| C 自研 Kafka/AMQP 协议客户端 | 仓库内重写线协议客户端 | 全部 AOT | 成本/风险/维护不可控，违背项目规模 | 否决 |
| D 强制 Kafka/RabbitMQ 翻 AOT 声明 | 改 csproj/加抑制 | 表面满足 | 上游不兼容，运行时必炸；违反诚实声明原则 | 否决 |

### AOT 传输候选（M0-10 探针裁决）

1. **首选候选：NATS JetStream 适配器（`PalDDD.Messaging.Nats`）**：单二进制 broker；subject 路由、queue group、durable consumer、手动 ack/redelivery、request-reply、headers 匹配需求。**需通过 `PublishAot=true` + 真实 NATS 容器实跑探针、许可与依赖钉扎后采纳**。
2. **备选 A：PalORM DB 消息后端（`PalDDD.Messaging.PalOrm`）**：复用 PalORM 三方言表队列/租约/延迟/DLQ，适合同库/中小吞吐全 AOT 链路；不作为高吞吐跨服务首选。
3. **备选 B：Broker Gateway（JIT sidecar）**：AOT 应用经 HTTP/2/gRPC（源生成 JSON）连接 JIT 网关，由网关持有 Kafka/RabbitMQ 上游客户端；提供客户端契约与参考网关。
4. **Kafka/RabbitMQ**：保留可选 JIT 适配器，升级到新信封/确认/路由/重试契约；不进入 `PalDDD.Aot` 元包；AOT 状态维持 unsupported 或按探针结果更新。

## 决策

**采纳方案 B；传输无关可靠层为必做项，AOT 传输候选按 M0-10 探针结果定稿。**

1. **消息信封/头**：显式携带 `MessageId`、`SchemaVersion`、`ContentType`、`CorrelationId`、`CausationId`、`TraceParent`/`TraceState`、`TenantId`、`PartitionKey`、`RoutingKey`、`Attempt`、`ReplyTo`；源生成编解码；未知头/缺头/非法版本显式处理；不引入 ambient 静态上下文。
2. **消费管线**：`MessageConsumptionPolicy`（最大尝试、退避、超时、DLQ 策略、Inbox 要求）与 `PalMessageConsumer<TMessage>`/hosted 集成；**新消费 API 默认 at-least-once**（成功手动 ack，失败按策略）；复用 `/`集成 `IInboxStore`/`InboxProcessor` 幂等；明确可重试 vs 终止异常；旧低层订阅保留并文档标注。
3. **持久化重试/延迟/DLQ**：新增 PalORM 表（如 `message_delivery_failures`）保存原信封/路由/attempt/`next_attempt_at`/状态/租约/错误/时间；后台租约处理器到期重发（raw/对象路径），耗尽入 Dead；支持 Ops/CLI 重投与保留清理；不影响 Outbox 既有语义。
4. **请求-响应**：`MessageRequestClient`/`IMessageRequester` 基于 reply-to/correlation、`TimeProvider` 超时、取消传播；broker 能力 `SupportsRequestResponse`，不支持时显式失败。
5. **路由/分区/多租户**：显式 `PartitionKey`/`RoutingKey`/`TenantId`；Kafka 支持显式分区键（默认随机 Ulid 行为变更带开关/迁移说明）；RabbitMQ 支持 topic/direct exchange + routing key（保持 fanout 默认兼容，模板用新拓扑）；租户头 + 路由前缀辅助 + 订阅过滤。
6. **AOT 传输选型**：M0-10 通过则落地 NATS JetStream 适配器；否则按备选 A（PalORM DB）或 B（Gateway）执行；根据结果更新 `docs/aot-matrix.json` 与文档。
7. **验收**：真实 broker 容器故障注入（失败→退避重试→DLQ→Ops 重投）、重复消息 + Inbox、批量 ack、请求响应超时/取消、分区/租户路由、断连重连；AOT 样本对选定传输 `PublishAot=true` + 实跑通过；不宣称未验证 AOT。

## 后果

### 正面
- 跨进程消息具备生产所需的确认/重试/死信/延迟/请求响应/路由/租户能力，且行为由传输无关层定义。
- 提供一条经过 CI 实证的 NativeAOT 消息路径，填补路线 A 的生产 broker 空白。
- Kafka/RabbitMQ 适配器不丢弃既有用户，但 AOT 声明保持诚实。

### 负面
- 新增表/处理器/包与测试矩阵，需要 DDL、迁移、保留清理与运维接入。
- 消费默认从 at-most-once 转向新 API 的 at-least-once 可能改变应用预期，需要迁移文档与开关。
- 传输候选的具体 broker 引入新的部署与运维依赖（若选 NATS）。

### 风险
- NATS 客户端 AOT 探针失败或许可不合规：按备选 PalORM DB 后端或 Gateway 执行，不阻塞交付框架层能力。
- 重试/延迟表无限增长或重复投递导致业务重复：必须配合 Inbox/幂等、保留清理与运维监控。
- Kafka/RabbitMQ 路由行为变更可能影响既有消费者：提供兼容开关、默认保持旧拓扑、CHANGELOG 明确说明。

## 替代方案（已评估并拒绝）

- **保持 at-most-once 默认**：不满足可靠消费目标，且现有问题已在历史审计中反复出现，拒绝作为默认；低层 API 可保留原语义。
- **把重试/DLQ 全部交给外部 broker 特性**：绑定特定 broker，无法传输无关与 AOT 复用，拒绝。
- **把 Outbox 当作消费者重试表直接复用**：语义与路由目标不同（Outbox 面向应用消息发布），会造成内部重试消息污染业务 Topic/指标；用独立失败投递表，拒绝 Outbox 复用方案。
- **在仓库内实现 Kafka/AMQP 协议客户端**：成本与风险不可接受，拒绝。
