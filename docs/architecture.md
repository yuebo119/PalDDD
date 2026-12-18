# 架构说明

Pal.DDD 采用小型、显式、AOT 友好的 Clean Architecture 分层架构。

> **6.0.0 单持久化栈（ADR-043）**：自 6.0.0 起仅保留 PalORM 持久化栈；旧 Dapper 4 包与 EF Core 5 包已删除，历史版本与迁移路径见 [docs/migration/6.0.0-single-stack-palorm.md](migration/6.0.0-single-stack-palorm.md) 与 tag `v5.0.0`。
>
> **AI 质量防线**（可选外部系统）：`.ai/` 目录内嵌统一质量体系 v2.3，详见 `.ai/README.md`。`.ai/` 是可选外部质量系统，全新 clone 可能不存在该目录——CI 在无 `.ai/` 时自动降级为 gate-lite。
>
> **29 个源项目**按依赖方向从 Core 到 Infrastructure/Adapters 逐层排列（`PalORM` 为唯一持久化栈；分层与命名见 `docs/conventions.md` §4.2）。项目是面向 DDD/CQRS/消息/事务的可组合基础设施库集合。

## 分层边界

```text
Domain
  PalDDD.Core                    — 实体/聚合根/领域事件/值对象/SmartEnum/规约/可观测性门面
  PalDDD.Core.SourceGen          — 源生成器（Identity/Enum/Message）
  PalDDD.Analyzers               — 战略 DDD 分析器（PDDD001-015）
  PalDDD.Analyzers.CodeFixes     — 分析器代码修复
  PalDDD.Shared                  — 跨适配器共享内部核心（FTS/JSON SQL 核心、健康检查去重等）

App-Abstractions
  PalDDD.Serialization           — 消息描述符、不可变消息目录、序列化接口（JSON 内嵌）
  PalDDD.Serialization.Evolution — 显式消息 schema version 升级执行链
  PalDDD.Messaging               — 消息/领域事件派发抽象、Broker 抽象
  PalDDD.Compression             — 压缩抽象（System 内置实现，AOT 安全）
  PalDDD.Compression.Native      — 原生压缩（LZ4/ZStandard，P/Invoke，conditional）
  PalDDD.Serialization.MemoryPack — MemoryPack 二进制适配（conditional）

App-Core
  PalDDD.CQRS                    — 请求/handler/Dispatcher/管道行为（验证/日志/超时）
  PalDDD.EventLog                — append-only 事件日志抽象与 InMemory
  PalDDD.Idempotency             — 命令/API 幂等抽象、处理器与 InMemory
  PalDDD.Projections             — 投影检查点/处理器/重建抽象与 InMemory
  PalDDD.Projections.EventLog    — 事件日志 → 投影回放源
  PalDDD.Transactions            — Outbox/Inbox/Saga 处理器、DomainEventOutboxBridge、InMemory 实现

Infrastructure / Adapters
  PalDDD.PalORM                  — 唯一持久化栈：六 Store + UnitOfWork + AmbientTransaction（源生成，真 AOT）
  PalDDD.PalORM.PostgreSql       — PostgreSQL 方言固化 + LISTEN/NOTIFY Outbox 通知器 + RETURNING/COPY
  PalDDD.PalORM.MySql            — MySQL 方言固化 + BulkCopy/多值 INSERT
  PalDDD.PalORM.Sqlite           — SQLite 方言固化 + FTS5/JSON1 门面 + DDL 生命周期
  PalDDD.Hosting.AspNetCore      — Minimal API 端点、SSE 流式读、断线续跑、异常中间件、健康检查
  PalDDD.DependencyInjection     — AOT-safe 显式 DI 注册入口
  PalDDD.Messaging.Kafka         — Kafka broker 适配（JIT，unsupported AOT）
  PalDDD.Messaging.RabbitMQ      — RabbitMQ broker 适配（JIT，unsupported AOT）
  PalDDD.Hosting.AspNetCore.OutboxHealth — 可选 Outbox 健康检查源码项目（IsPackable=false）

Metapackages / Assets
  PalDDD.Base                    — L1 基础元包（领域+序列化+压缩+源生成+分析器）
  PalDDD.Extension               — L2 全量元包（CQRS+EventLog+Idempotency+Projections+Messaging+Transactions+DI）
  PalDDD.Aot                     — 路线 A AOT 核心元包（成员与排除项以 docs/aot-matrix.json 为单一事实源）
  PalDDD.Prompts                 — AI 提示模板资产（IsPackable=false）
```

核心包只依赖稳定抽象。PalORM、ASP.NET Core、Kafka、RabbitMQ 均是外圈适配层，避免把基础设施约束扩散到领域和 CQRS 层。

```mermaid
flowchart BT
    subgraph InfraPalORM[Infra-PalORM（唯一持久化栈）]
        PalORM[PalDDD.PalORM]
        PalORMPg[PalDDD.PalORM.PostgreSql]
        PalORMMySql[PalDDD.PalORM.MySql]
        PalORMSqlite[PalDDD.PalORM.Sqlite]
    end

    subgraph Adapters[Outer Adapters]
        ProjectionEventLog[PalDDD.Projections.EventLog]
        Kafka[PalDDD.Messaging.Kafka]
        Rabbit[PalDDD.Messaging.RabbitMQ]
        Hosting[PalDDD.Hosting.AspNetCore]
    end

    subgraph AppCore[App-Core]
        CQRS[PalDDD.CQRS]
        EventLog[PalDDD.EventLog]
        Projections[PalDDD.Projections]
        Idempotency[PalDDD.Idempotency]
        Transactions[PalDDD.Transactions]
    end

    subgraph AppAbstractions[App-Abstractions]
        Serialization[PalDDD.Serialization]
        Messaging[PalDDD.Messaging]
        Compression[PalDDD.Compression]
        CompressionNative[PalDDD.Compression.Native]
    end

    subgraph Domain[Domain]
        Core[PalDDD.Core]
        SourceGen[PalDDD.Core.SourceGen]
        Analyzers[PalDDD.Analyzers]
    end

    InfraPalORM --> AppCore
    InfraPalORM --> AppAbstractions
    Adapters --> AppCore
    Adapters --> AppAbstractions
    AppCore --> AppAbstractions
    AppCore --> Domain
    AppAbstractions --> Domain
```

## 项目职责

| Project | 职责 |
| --- | --- |
| `PalDDD.Core` | 实体、聚合根、领域事件、值对象、智能枚举、规约、验证结果、可观测性门面（`PalActivitySource`/`PalMetrics`）。 |
| `PalDDD.Core.SourceGen` | 生成强类型 ID、智能枚举注册、消息目录辅助代码。 |
| `PalDDD.Analyzers` | bounded context、领域模型、process manager、projection handler 与消息契约编译期规则。 |
| `PalDDD.Analyzers.CodeFixes` | PDDD 规则代码修复（上下文前缀/版本后缀/投影前缀/EventName 对齐）。 |
| `PalDDD.Shared` | 跨适配器共享源码（SQLite FTS/JSON SQL 核心、健康检查名称去重、Outbox 健康探针）。 |
| `PalDDD.Serialization` | 消息描述符、不可变消息目录、序列化接口与 JSON 序列化器。 |
| `PalDDD.Serialization.Evolution` | 显式消息 schema version 升级执行链。 |
| `PalDDD.Serialization.MemoryPack` | MemoryPack 二进制序列化适配（conditional AOT）。 |
| `PalDDD.Messaging` | 消息/领域事件派发抽象与 broker 抽象。 |
| `PalDDD.Compression` | 压缩抽象与 System 内置压缩实现。 |
| `PalDDD.Compression.Native` | LZ4/ZStandard 原生压缩绑定（conditional AOT）。 |
| `PalDDD.CQRS` | 请求模型、handler、Dispatcher、验证/日志/超时管道行为。 |
| `PalDDD.EventLog` | append-only 事件日志、审计元数据、乐观并发、游标读取与导入导出。 |
| `PalDDD.Idempotency` | 命令/API 幂等处理、幂等存储抽象与 InMemory 实现。 |
| `PalDDD.Projections` | 投影处理器、检查点租约、重建器、InMemory 检查点存储。 |
| `PalDDD.Projections.EventLog` | 将 EventLog 流转换为投影回放源。 |
| `PalDDD.Transactions` | Outbox/Inbox/Saga 处理器、租约与补偿编排、领域事件桥、InMemory 存储。 |
| `PalDDD.PalORM` | PalORM 持久化栈核心：Outbox/Inbox/Saga/EventLog/Idempotency/Projection 六 Store + UnitOfWork + 环境事务 + 错误分类器。 |
| `PalDDD.PalORM.PostgreSql` | PalORM PostgreSQL 方言扩展、RETURNING/COPY、LISTEN/NOTIFY Outbox 唤醒。 |
| `PalDDD.PalORM.MySql` | PalORM MySQL 方言扩展、BulkCopy/多值 INSERT。 |
| `PalDDD.PalORM.Sqlite` | PalORM SQLite 方言扩展、FTS5/JSON1 门面与索引生命周期。 |
| `PalDDD.Hosting.AspNetCore` | Minimal API 端点、SSE 流式读、断线续跑、异常中间件、健康检查。 |
| `PalDDD.Hosting.AspNetCore.OutboxHealth` | 可选 Outbox 健康检查源码项目（`IsPackable=false`）。 |
| `PalDDD.DependencyInjection` | AOT-safe 显式 DI 注册入口（`AddPalDDD`、`AddPalCommandHandler<T,...>` 等）。 |
| `PalDDD.Messaging.Kafka` | Kafka broker 适配器。 |
| `PalDDD.Messaging.RabbitMQ` | RabbitMQ broker 适配器。 |
| `PalDDD.Base` | 基础元包。 |
| `PalDDD.Extension` | 扩展全量元包。 |
| `PalDDD.Aot` | 路线 A AOT 核心元包；依赖集与 `docs/aot-matrix.json` 的 `aggregate=true` 条目一致。 |
| `PalDDD.Prompts` | AI 提示模板资产包（`.pal/prompts/` 9 个 `.prompt.md` + 1 个 `README.md`，共 10 份；`IsPackable=false`）。 |

## 依赖方向

- Domain（`Core`/`SourceGen`/`Analyzers`）不依赖持久化、broker 或宿主实现；`Core` 提供 `IUnitOfWork` 等最小抽象。
- App-Abstractions 依赖 Domain；`Serialization` 提供消息契约与 `JsonSerializerContext` 显式元数据。
- App-Core 依赖抽象与 Domain；`EventLog` 只保存 bytes + metadata，不依赖持久化实现、broker 或具体 serializer；`Projections`/`Idempotency` 不依赖持久化实现或 broker；`Transactions` 依赖抽象与 messaging，不依赖 PalORM。
- `PalDDD.PalORM` 与三方言包位于外圈，实现六大 Store + UnitOfWork；`PalDDD.DependencyInjection`/`Hosting.AspNetCore` 负责装配与端点；Kafka/RabbitMQ 适配位于外圈且显式标注非 AOT 兼容状态。
- 6.0.0 起不再存在 EF Core/Dapper 适配项目；核心抽象保持不依赖任何持久化实现。

`test/PalDDD.DependencyInjection.Tests/ArchitectureBoundaryTests.cs` 中的边界测试防止核心包重新耦合到基础设施实现。

## CQRS 执行模型

`Dispatcher` 通过 `FrozenDictionary<Type, HandlerEntry>` 路由；handler 由 `AddPalCommandHandler<TCommand, TResponse, THandler>()` / `AddPalQueryHandler<TQuery, TResponse, THandler>()` 的闭合注册路径登记，零装配扫描、零反射。同步完成路径低分配；管道行为由显式注册提供（验证、日志、超时），AOT 场景使用闭合泛型注册。

`Dispatcher.ExecutePipelineAsync` 在分发入口创建 `PalActivitySource.StartCommandDispatch` span（标签 `pal.command`/`pal.handler` 为类型名，低基数；无监听器时短路零分配），异常时标记 Error 状态。

CQRS 层不提供 `[Transaction]` attribute 或隐式事务 pipeline。命令 handler 显式编排事务，或由应用层 `IUnitOfWork` 与 Outbox 承接一致性需求；CQRS 不依赖 repository 抽象，也不通过 attribute 反射隐藏事务策略。

## 后台处理器与 Broker 适配

`PalDDD.Transactions` 提供 Outbox/Inbox/Saga 处理器与配置选项；`PalDDD.Messaging` 定义 `IMessageBroker` 及确认/拒绝语义。内置 `NullMessageBroker` 用于测试与无 broker 场景；Kafka/RabbitMQ 适配器位于外圈并共享抽象契约。

Outbox 默认 `DeliveryMode=Auto`：租约领取后在完成序窗口内并发发布，批量确认成功；失败按退避与重试上限进入死信或释放。竞争正确性依赖租约 `(LockedBy, LockedUntil)` 与 token fencing：终态 SQL 以租约快照守卫，旧 worker 的迟到标记不覆盖新持有者。PG/MySQL 网络真库场景由 PalORM 三方言 Store 承担；InMemory 实现与生产实现共享同一组抽象契约。

## 领域事件和持久化

`Entity` 使用单链表保存领域事件，避免无事件场景分配；`DomainEventEnumerable` 以 ref struct 迭代器提供零分配遍历。

PalORM 栈没有 `SaveChanges` 拦截器，领域事件写入 Outbox 通过 `DomainEventOutboxBridge.PersistAsync(aggregates, outboxStore, ct)` 完成：它负责按 `MessageCatalog` 构造消息、序列化并清理事件；调用方必须让业务写入与桥接调用处于同一 `IUnitOfWork` 事务，否则仍会出现双写不一致。

Repository 层不提供通用 `IRepository<TAggregate,TKey>` 包装。应用直接使用 PalORM Session/Store 或面向业务语义的专用仓储/查询实现；框架保留跨 handler 与适配器共享的事务抽象 `IUnitOfWork`。

## 跨进程消息模型

消息契约由 `MessageCatalog` 的 `(wire name, SchemaVersion)` 描述；发布使用源生成 `JsonTypeInfo` 显式序列化（零反射），消息演化通过 `MessageEvolutionBuilder` 显式执行升级链。Kafka/RabbitMQ 发布携带 `x-schema-version`/`x-content-type` 头，消费端按版本头选择描述符并执行升级链。

事件 schema 演进不通过孤立 upcaster 占位接口表达；`PalDDD.Serialization.Evolution` 提供完整执行链：旧 wire descriptor → source-generated deserializer → explicit converter → current message descriptor，不要求 payload 实现 marker interface。

## 面向未来的 DDD 基础设施

Pal.DDD 已覆盖 DDD 基础设施最小闭环：领域模型、领域事件、CQRS dispatch、显式 DI、AOT-safe serialization、schema evolution、Outbox/Inbox/Saga、Projection、Command Idempotency、PalORM 持久化适配、broker 适配与 ASP.NET Core hosting。6.0.0 起持久化只保留 PalORM 单栈；后续 6.x 路线（Ops/管理面、Hosting 生产化、可观测性、Messaging 2.0 与 Projection 2.0）见 `docs/design/palddd-6x-roadmap-2026-12-18.md`。

## EventLog

`PalDDD.EventLog` 提供 append-only 事件日志核心抽象：

- `IEventLog.AppendAsync` 按流追加并使用 `ExpectedStreamVersion`（NoStream/Any/StreamExists/Exact）做乐观并发；
- `ReadStreamAsync` / `ReadAllAsync` 以游标语义返回 `RecordedEvent`，支持 `RehydrateFromBytes` 零拷贝读取路径；
- `EventStreamJsonLines` 提供 JSON Lines 流式导入导出（`RecordedEvent` 契约）。

生产持久化由 PalORM 栈提供：`PalOrmEventLog<TProvider>` 与 `PostgreSqlEventLog`/`MySqlEventLog`/`SqliteEventLog`（`PalDDD.PalORM` 及方言包）使用 `docs/sql/{dialect}/000_schema.sql`；全局位置提交水位表 `event_log_watermark` 的建表 DDL 见 `docs/sql/migration-2026-12-13-event-log-watermark.md`（新库需应用该迁移或统一 DDL），非关系型 InMemory 实现跳过水位并计入 `paldd.eventlog.watermark_skipped`。核心 `PalDDD.EventLog` 包不依赖 PalORM 或具体 serializer。

## Projections

`PalDDD.Projections` 用 checkpoint 表达 Read Model 重放边界：

- `ProjectionProcessor<T>` 以租约逐事件/批处理投影，at-least-once 契约（投影必须幂等）；支持 `IProjectionBatchHandler<T>` 整组处理；
- `ProjectionRebuilder<T>` 提供增量回放与全量重建，`IResumableProjectionCheckpointStore` 支持从游标续读；
- 检查点重置会递增持久代号 `Generation`，旧租约的迟到完成请求按代号拒绝。

生产检查点持久化由 `PalDDD.PalORM` 的 `PalOrmProjectionCheckpointStore` 及方言 Store 提供，表结构含 `projection_checkpoints`、`projection_checkpoint_epochs`、`projection_checkpoint_cursors`、`projection_checkpoint_incomplete_ranges`（迁移 DDL 见对应 `docs/sql/migration-2026-12-1*.md` 文档）。核心 `PalDDD.Projections` 包保持可独立使用的 InMemory 实现。

`PalDDD.Projections.EventLog` 提供 `EventLogReplaySource<TMessage>`，把 `IEventLog.ReadStreamAsync` 的 `RecordedEvent` 转换为 `ReplayEvent<TMessage>`：按消息契约精确匹配 EventName，并显式反序列化 payload。

## Idempotency

`PalDDD.Idempotency` 面向 API/command idempotency key，不替代 Inbox：

- `(OperationName, Key)` 复合唯一约束保证幂等键唯一；
- 状态机与 `Revision` 单调 CAS 令牌保护过期 lease 复用与完成状态写入；
- 处理器根据 `IdempotencyPolicy` 返回 Executed/Cached/Skipped 语义。

生产持久化由 `PalDDD.PalORM` 的 `PalOrmIdempotencyStore` 及三方言 Store 提供；核心 `PalDDD.Idempotency` 包保持 AOT-first 且不依赖持久化实现。

## Transactions

### Outbox

`IPalOutboxStore` 承载事务性发件箱契约：写入消息、原子租约、token fencing 标记、死信与重投。生产实现由 `PalDDD.PalORM` 的 `PalOrmOutboxStore` / `PostgreSqlOutboxStore` / `MySqlOutboxStore` / `SqliteOutboxStore` 提供；三方言分别使用 RETURNING / `FOR UPDATE SKIP LOCKED` / 版本探针等原子租约 SQL 形态，并通过 `docs/sql/{dialect}/000_schema.sql` 建表。核心 `PalDDD.Transactions` 只依赖 `IPalOutboxStore` 抽象与 InMemory 实现。

### Inbox

`IInboxStore` 承载消费侧幂等：`(ConsumerName, MessageId)` 唯一约束防止重复处理，四态生命周期与超时接管；`PalOrmInboxStore`/方言 Store 为生产实现，InMemory 实现保持同样契约。`IBatchInboxStore` 批量路径由实现方按自身能力提供，否则处理器回落逐条 `TryProcessAsync`。

### Saga

`Saga<TState>` 以显式状态/事件转换注册 + FrozenDictionary 查找驱动编排，支持补偿策略、超时检测、人工审批中断、FanOut 与 ChildSaga。`PalOrmSagaStateStore<TProvider, TState>` 与三方言 Store 持久化状态、版本与租约；`ISagaSingleLeaseStore` 与 `ISagaSaveAndReleaseLeaseStore` 提供定向租约与保存释放合并路径，`ExecuteLeasedAsync` 使用租约 + fencing 保证多实例执行安全。

`Saga<TState>.ProcessEventAsync`（及 `HandleEventAsync`）在真实状态转换点创建 `PalActivitySource.StartSagaTransition` span（`pal.saga`/`pal.saga.from`/`pal.saga.to` 标签均为类型名/状态名等低基数取值；无监听器时短路零分配），异常时标记 Error 状态。

## 为什么只保留 PalORM 持久化栈

EF Core 的 Native AOT 支持仍受动态模型与 provider 限制，Dapper 栈依赖调用点拦截器与上游反射路径的边界声明；两栈与本仓的 DDD Outbox/Inbox/Saga 语义需要长期重复维护与跨栈测试。PalORM 通过源生成 Row DTO/编译期 SQL 提供库级零反射路径，且三方言已具备 CI NativeAOT 实跑证据。因此 6.0.0 按 [ADR-043](decisions/043-persistence-single-stack.md) 删除 9 个非 PalORM 持久化包，把维护面收敛到单一 SQL/租约/fencing/Store 实现。

## 事务一致性流程

### Outbox 发布流程

1. 业务写入与 Outbox 行写入处于同一 `IUnitOfWork` 事务（显式事务或 PalORM 环境事务），提交后消息持久可见。
2. `OutboxProcessor` 领取待发消息：数据库以租约列 + 方言原子语句保证同一行不会被多个实例同时领取。
3. 发布到 broker（或 InMemory 直接处理），成功后带租约快照执行 `MarkProcessedAsync`；fencing 条件不满足时零命中且不回写内存对象。
4. 失败按退避策略释放或递增重试计数；达到上限进入 Dead，可经 `RequeueDeadAsync` 人工重排。

### Inbox 幂等消费

1. 收到消息后以 `(ConsumerName, MessageId)` 尝试 `TryStartProcessingAsync`，重复或已处理返回 `null`。
2. 处理成功后 `MarkProcessedAsync`；失败按策略标记 Failed 或释放重试。
3. 租约超时的 Processing 记录可被后续消费者接管，业务侧副作用必须保持幂等。

### Saga 补偿流程

1. 事件命中状态步骤后顺序执行，按执行序记录 `ExecutedStepKeys` 与步骤开始时间。
2. 步骤抛异常按 `MaxRetries` 重试；耗尽后按 `CompensationPolicy` 逆补偿已执行步骤并迁移终态（`Compensated`/`CompensationFailed`）。
3. 多实例执行使用 `ExecuteLeasedAsync`：单笔租约 + 版本 fencing 防止旧持有者覆盖新视图；租约回读校验所有权。

## 稳定性约束

- AOT 边界以 `docs/aot-matrix.json` 为单一事实源；`scripts/aot-matrix.cs` 校验项目分类、声明一致性与元包依赖集。
- 公共 API 由 `test/PalDDD.Integration.Tests/Snapshots/core-packages-public-api.txt` 快照与 G23 门禁守护；行为变更需同步 CHANGELOG 与测试。
- 门禁矩阵见 `scripts/README.md` 与 `dotnet run scripts/gate-audit.cs -- --inventory`；文档计数与生成区块分别由 `count-audit` 与 `doc-truth` 维护。
- 持久化只保留 PalORM 三方言；EF Core/Dapper 适配层删除后不得重新进入核心引用面（`ArchitectureBoundaryTests` 与 `scripts/aot-matrix.cs` 守护）。
- AOT 宣称必须基于 `PublishAot=true` 发布并实跑二进制；无监听器遥测路径短路零分配由分配预算与源码锁定测试共同守卫。
- CQRS 不引入隐式事务管道或反射扫描；Handler 通过显式闭合注册路径登记，超时行为只放弃等待不强制中断处理器。
