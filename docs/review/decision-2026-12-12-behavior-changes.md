# 决策：2026-12-12 优化轮的行为变更（T1-21）

> 状态：**已采纳（2026-12-12）**
> 日期：2026-12-12
> 关联：`docs/review/optimization-plan-2026-12-12.md` T1-21、`docs/versioning-strategy.md`（T1-20）

## 消费状态

| 项 | 值 |
|------|-----|
| 落盘日期 | 2026-12-12 |
| 评审状态 | 已采纳：本轮 5 项行为变更的统一决策与迁移入口；每项均已有锁定测试（证据锚点表） |
| 兼容性 | 逐项见下（均为行为变更，无签名删除；均保持至少一种兼容形态或提供开关） |
| 触发原因 | 2026-12-12 全量审计的修复改变了调用方可见行为，需要 V11 结构的决策文档集中回应（方案 M-9） |

## 背景

本轮审计（`docs/review/optimization-plan-2026-12-12.md`）的修复中有 5 项改变既有可观察行为。
它们不是签名破坏（公共 API 快照只增不删），但「升级后行为不同」，按
`docs/versioning-strategy.md` §1 需逐项登记影响与迁移步骤。

## 决策

### B1 Kafka 交付语义：at-most-once → 确认驱动的 at-least-once

- **变更**：`RejectAsync(requeue: true)` 此前在默认配置（自动存储 offset）只 Seek 不回退位点，
  崩溃窗口丢消息；librdkafka 禁止 auto store 下 `StoreOffset`（真库实证），故订阅时强制关闭
  自动 offset 存储，位点由确认水印显式推进。
- **影响**：handler 抛异常或未结算的消息不再被自动跳过，重启后重投；重复投递成为常态。
- **迁移**：消息处理必须幂等（按 messageId/Inbox 去重）；依赖 at-most-once 的消费方需显式
  `AcknowledgeAsync`/`RejectAsync(requeue:false)` 表达丢弃。
- **锁定**：`KafkaAutoStoreRequeueTests`、`KafkaBatchAckTests`（真库）。

### B2 UoW 提交失败不再自动回滚

- **变更**：`ExecuteInTransactionAsync` 提交失败时不再回滚，统一抛 `CommitOutcomeUnknownException`
  （外部取消原样传播）。
- **影响**：捕获 `AggregateException` 判断提交失败路径的调用方会收到新异常类型。
- **迁移**：捕获 `CommitOutcomeUnknownException`，以幂等键读回实际结果再决定补偿/重试；
  不要假定已回滚。
- **锁定**：`UnitOfWorkExtensionsTests`。

### B3 Saga 补偿后迁移终态

- **变更**：补偿全成功 → `Compensated`；有失败 → `CompensationFailed` + `CurrentState` 同步。
- **影响**：依赖「补偿后 `Status` 仍为 Active」的调用方；超时扫描不再重复命中同一 Saga。
- **迁移**：按新终态分支处理；人工决策/恢复入口对终态返回不可恢复。
- **锁定**：`SagaCompensationTerminalTests`。

### B4 Outbox 批量标记部分命中整批回滚

- **变更**：`MarkProcessedBatchAsync`（Dapper/PalORM）部分命中时把已命中行回滚为 Pending 并
  返回 0（语义：整批未成功）；处理器按真实命中数记账。
- **影响**：按非零返回值判断「部分成功」的调用方；`processed` 指标不再虚高。
- **迁移**：按返回值二值判断（0 = 整批未成功 / 批大小 = 全成功）；不要依赖中间值。
- **锁定**：`OutboxBatchMarkPartialHitTests`、`OutboxBatchMarkProcessorTests`。

### B5 EF 上下文禁止搭配跨栈立即写 Outbox store

- **变更**：EF `DbContext` + `IImmediateWriteOutboxStore`（Dapper/PalORM）组合在 `SavingChanges`
  抛 `InvalidOperationException`。
- **影响**：手动装配拦截器（显式 store 构造）的跨栈组合；DI 路径此前已有装配校验。
- **迁移**：业务上下文本身实现 `IPalOutboxStore`（跟踪添加与业务写同一事务），或改用非立即写 store。
- **锁定**：`OutboxCrossStackImmediateCombinationTests`。

## 证据锚点表

| 项 | 代码 | 锁定测试 |
|----|------|---------|
| B1 | `src/PalDDD.Messaging.Kafka/KafkaBroker.cs:444`（effectiveConsumerConfig） | `test/PalDDD.Messaging.Integration.Tests/KafkaAutoStoreRequeueTests.cs` |
| B2 | `src/PalDDD.Core/IUnitOfWork.cs:138`（CommitOrThrowOutcomeUnknownAsync） | `test/PalDDD.Core.Tests/UnitOfWorkExtensionsTests.cs` |
| B3 | `src/PalDDD.Transactions/Saga/SagaCompensation.cs:169`（RunAsync 终态迁移） | `test/PalDDD.Transactions.Tests/SagaCompensationTerminalTests.cs` |
| B4 | `src/PalDDD.Dapper/DapperOutboxStore.cs:531`（整批回滚） | `test/PalDDD.Integration.Tests/OutboxBatchMarkPartialHitTests.cs` |
| B5 | `src/PalDDD.Repository.EFCore/OutboxDomainEventInterceptor.cs:123`（EnsureImmediateStoreSharesContext） | `test/PalDDD.Repository.EFCore.Tests/OutboxCrossStackImmediateCombinationTests.cs` |

## 开放决策点

1. **下一个 Major 的默认形态**：B1 的手动存储是否成为唯一形态、B4 的整批回滚是否统一到
   EF/InMemory 栈（当前两栈未回滚，处理器按真实 affected 记账已兼容）——按方案 D-3/D-6 在
   Major 评审时裁决。
2. **行为变更的自动校验**：见 `docs/versioning-strategy.md` 开放决策点 2（未立项）。
