# ADR 041：Saga 事件驱动执行的租约与 fencing

> 状态：**已采纳（2026-12-12）**，T1-02 按本文实施
> 日期：2026-12-12
> 关联：2026-12-12 全量重读审计 `docs/review/optimization-plan-2026-12-12.md` T1-01/T1-02（并发所有权 P1）、ADR-023（UoW 嵌套事务 fail-fast）、ADR-035（ExecutedStepKeys）

## 消费状态

| 项 | 值 |
|------|-----|
| 落盘日期 | 2026-12-12 |
| 评审状态 | 已采纳：方案 §2 D-1 定稿「新增 ExecuteLeasedAsync，原 ProcessEventAsync 保留并标『调用方保证串行』」；本文补齐获取/释放/失败模式/UoW 时序 |
| 兼容性 | 纯新增（能力接口 + API + 四栈实现），无破坏性变更；未实现新能力接口的自定义 store 回落旧路径并保持「调用方保证串行」语义 |
| 触发原因 | 审计发现事件驱动执行路径（`ProcessEventAsync` → `SaveChangesAsync`）**不获取租约**，仅靠 `Version` 乐观锁防写覆盖；两个实例并发消费同一 Saga 的两个事件时，双方都会执行步骤副作用，只有一个能保存，另一个的副作用泄漏（不可回滚的外部调用场景） |

## 背景

三个代码事实：

1. **租约只存在于超时扫描器**：`SagaTimeoutProcessor.CheckTimeoutsAsync` 经
   `ISagaStateStore.LeaseActiveSagasAsync` / `IDueTimeSagaStore.LeaseDueSagasAsync`
   获取 `(leased_by, leased_until)` 租约（`src/PalDDD.Transactions/Saga/SagaProcessor.cs:139-150`），
   非超时 Saga 在扫描结束时批量释放（`ISagaLeaseBatchStore` / `ISagaScanCursorStore`）。
2. **事件驱动路径无租约**：`Saga<TState>.ProcessEventAsync` 是纯内存编排
   （`src/PalDDD.Transactions/Saga/Saga.cs`），持久化由调用方（Inbox 消费处理器
   或业务代码）调 `SaveChangesAsync` 完成。该路径没有任何「执行所有权」声明。
3. **Version 只防写覆盖**：`SaveChangesAsync` 以 `version` 乐观锁写入，冲突返回 0 行
   （`ISagaStateStore.SaveChangesAsync` 文档）。冲突方的**已执行步骤副作用不会回滚**。

结论：`Version` 解决的是「两个写入谁赢」，不解决「两个执行者都跑过步骤」。
对含外部副作用的步骤（发起支付、调用第三方），这正是审计 P1「并发所有权」所指的缺陷。

## 决策

**新增按 Saga 定向租约能力接口 `ISagaSingleLeaseStore<TState>` 与
`Saga<TState>.ExecuteLeasedAsync`；事件驱动路径在支持该能力的存储上默认走租约执行。**

### 接口

```csharp
public interface ISagaSingleLeaseStore<TState> : ISagaStateStore<TState>
    where TState : SagaState
{
    // 尝试租约单个 Saga：行不存在或已被他人持有（leased_until > now）返回 null；
    // 成功返回带 owner/until 的状态副本（leased_by/leased_until 已写库）。
    ValueTask<TState?> TryLeaseAsync(
        Ulid sagaId, string owner, TimeSpan leaseDuration,
        DateTimeOffset now, CancellationToken ct);

    // 释放本 owner 持有的租约（leased_by = @owner 守卫；换代 version+1 由实现方决定——
    // 释放不写业务字段，采用「只清租约列」与 ISagaLeaseBatchStore 同口径）。
    ValueTask<bool> ReleaseLeaseAsync(
        string owner, Ulid sagaId, CancellationToken ct);
}
```

### ExecuteLeasedAsync 时序

1. `TryLeaseAsync`。返回 null → 抛 `SagaLeaseUnavailableException`（可重试语义：
   调用方按 Inbox 重投退避，**不执行任何步骤**）。
2. 执行 `ProcessEventAsync(state, evt, ct)`（内存编排，含步骤重试与补偿，语义不变）。
3. `SaveChangesAsync`：
   - 返回 1 → 写库生效。
   - 返回 0 → 租约已被换代或他人写入：丢弃内存结果，抛 `SagaFenceLostException`
     （不可重试语义：本实例的视图已过期，调用方应重新加载）。
4. `ReleaseLeaseAsync`（成功与步骤失败路径都释放；保存抛异常/外部取消路径**不释放**，
   租约按 `LeaseDuration` 自然过期，避免在未知状态上做第二个写动作）。
5. `ProcessEventAsync` 保留不变，文档标注「调用方保证串行」——自定义 store 未实现
   `ISagaSingleLeaseStore` 时 `ExecuteLeasedAsync` 抛 `NotSupportedException`，
   由调用方显式选择旧路径，不静默降级。

### 与 UoW 的时序

租约的获取与释放在调用方事务**之外**，作为行级的「执行所有权」声明；业务写入仍走
调用方自己的 `SaveChangesAsync` / UoW 边界。不在租约内开启跨步骤事务：步骤含外部调用，
长事务会持锁并放大死锁面（与 ADR-023 的 fail-fast 边界一致）。

## 失败模式

| 失败点 | 状态后果 | 处置 |
|--------|---------|------|
| 租约获取失败（他人持有） | 无任何执行 | 抛 `SagaLeaseUnavailableException`，调用方退避重投 |
| 执行中进程崩溃 | 步骤副作用可能已发生，状态未保存 | 租约过期后重执行；步骤必须幂等（`SagaStep` 既有整步重放契约） |
| 保存 0 行（版本/租约冲突） | 内存结果作废 | 抛 `SagaFenceLostException`，不重试，调用方重新加载 |
| 保存抛异常 | 写结果未知 | 不释放租约（等过期），不追加写动作；调用方按 Inbox 语义重投 |
| 外部取消（关停） | 同上 | 不释放租约；已执行步骤副作用由幂等契约吸收 |
| 补偿失败 | `CompensationFailed` 终态 | 既有语义不变（`SagaTimeoutProcessor` 与事件路径同口径） |

## 被否方案

| # | 方案 | 否决理由 |
|---|------|---------|
| a | 事件路径复用 `LeaseActiveSagasAsync` 全量批租约 | 批次窗口不保证包含目标 Saga（租不到）；批量租到手却只用一条会挤占扫描器配额 |
| b | 仅依赖 `Version` 乐观锁 | 防写覆盖不防重复执行；副作用泄漏不能被 0 行写入撤回 |
| c | 租约与业务保存在同一事务内 | 步骤含外部调用，长事务持锁并放大死锁面；与 ADR-023 的 fail-fast 边界冲突 |
| d | 在 `ProcessEventAsync` 内部隐式取租约 | 需要 store 依赖注入进编排器，破坏 `Saga` 的纯内存定位与既有调用方兼容性 |

## 证据锚点表

| 事实 | 位置 |
|------|------|
| 超时扫描器租约获取 | `src/PalDDD.Transactions/Saga/SagaProcessor.cs:139-150` |
| 租约批量释放 / 扫描轮转 | `src/PalDDD.Transactions/Saga/ISagaStateStore.cs:112-141` |
| `SaveChangesAsync` 0 行语义 | `src/PalDDD.Transactions/Saga/ISagaStateStore.cs:67-75` |
| Version 乐观锁 SQL | `src/PalDDD.Dapper/DapperSagaStateStore.cs`（`WHERE version=@v` 段） |
| 事件路径无租约 | `Saga<TState>.ProcessEventAsync` 无 store 参数（纯内存编排） |

## 开放决策点

1. **租约时长与长步骤**：`LeaseDuration` 由 `SagaProcessorOptions` 统一配置（默认 2 分钟）；
   单步骤执行超过租约时长会被他人抢占并重复执行（幂等契约吸收）。T1-02 不引入续租；
   若后续需要，加 `ISagaLeaseRenewalStore` 能力接口，不改本接口。
2. **ExecuteLeasedAsync 的返回形态**：T1-02 定为返回 `TState`（与 `ProcessEventAsync` 一致），
   两个失败异常类型见上表。
3. **迁移路径**：内置四栈（EF/Dapper/PalORM/InMemory）在 T1-02 同时实现能力接口；
   示例与文档同步给出 `ExecuteLeasedAsync` 用法，`ProcessEventAsync` 文档补「调用方保证串行」。
