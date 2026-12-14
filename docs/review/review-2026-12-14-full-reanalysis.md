# Pal.DDD 全量重读：缺陷清单与极致性能方案（2026-12-14）

> 输入：`src/` 全部 57,209 行 / 38 个项目，`bench/`、`test/`、构建配置与既有台账。
> 方法：7 个独立分片逐文件通读（不允许抽样），主代理对 P0/P1 逐条复读源码复核。
> 证据等级：`[事实]` 代码可直接证实；`[推断]` 需实测确认，附验证方法。
> 与历史结论的关系：**不采信**任何注释、ADR、台账中的既有论断，只以代码行为为事实源。
> 既有台账仅用于标注「已裁决」以免重复提案（见 §7）。

---

## 1. 总体判断

三条结论，按重要性排序。

### 1.1 单点微优化已饱和，剩余收益全在结构路径上

既有性能台账（`.ai/perf-ledger.md`）累计 55 项候选，绝大多数已落地，剩余项多是 ns 级或几十字节级。`perf-budgets.md` 的分配预算已压到 `Validation.Success ≤ 1 B/op`、流式帧 `0 B/项` 这一档。

本轮重新扫描的 57K 行代码中，**没有再找到值得单独立项的微优化**。剩下的空间集中在四处结构性缺口：

| 缺口 | 量级证据 |
|---|---|
| 每消息固定对象化（ack、TCS、TPO、CWT 条目、Linked CTS） | 单条 Kafka 路径每消息约 1 TCS + 1 TopicPartitionOffset；Rabbit 每消息约 200–300 B；批量路径每消息 1 个 CWT 条目 [事实] |
| 数据访问往返次数（真正随 RTT 放大的只有这一项） | 远程 DB RTT 为 0.6–3.6 ms/次；EventLog 每次 append 无条件多一次水位 UPSERT [事实] |
| 栈间性能落差（PalORM 对 Dapper） | PG `Outbox_GetPending_Batch100`：PalORM 16.485 ms vs Dapper 665.4 μs，约 24.8× [事实，既有基线] |
| 无真 broker 端到端量具 | 36 类基准覆盖 framework/app/infra/persist/remote/delivery/stream，但 broker 发布吞吐与全链路 QPS 只有 InMemory 替身 [事实] |

### 1.2 真正的风险不在速度，在语义分叉

同一语义在三栈（Dapper / PalORM / EF Core）、四方言（SQLite / PG / MySQL）、两条路径（单条 / 批量）上各自实现，已产生可观测的行为不一致。本轮确认的分叉包括：

- SQLite 时间列编码：Dapper 写 `"O"`（带 `T`），EF/PalORM 写驱动原生空格格式。SQLite 按字符串比较，两格式的字典序不等于时间序。
- EventLog 批量追加原子性：EF 内部事务自动回滚；Dapper 无外部事务时留下半批。
- Inbox 批量标记失败：Outbox 整批回滚返回 0，Inbox 返回部分 affected。
- Saga 补偿终态：超时车道同时写 `Status` 与 `CurrentState`，重试耗尽车道只写 `Status`。
- MySQL 租约：三栈都有 ADR-025 的版本探测，但形态不同。Dapper/EF 是单语句（JOIN 派生表加 `SKIP LOCKED`，或 `RETURNING`）；PalORM 是 UPDATE 加按 `(locked_by, locked_until)` 回读两步，同一 owner 同一 tick 会混入上一批。回退路径（<8.0.18/MariaDB）三栈都是无锁 last-writer-wins。
- Outbox 批量标记失败后的回滚：PalORM 的回滚语句不恢复 `next_attempt_at`（标记时置 NULL），SQL 的 `NULL <= now` 恒假，行被永久钉死；其余栈回填完整。
- MySQL 的单语句假设：Inbox 首插与 EventLog 大块回落都用多语句 `INSERT ...; SELECT LAST_INSERT_ID()`，MySqlConnector 3.0 下首结果集为 null，新消息静默不投递。Outbox 侧已用字符串键绕开，另两处没跟。（**勘正 2026-12-14**：Inbox 首插已被 CI 真库实测证伪，见 P1-25 勘正段；仅 EventLog 大块回落仍待探针。）
- Outbox 租约排序：PG 的 Outbox 三条 SQL 缺 `NULLS FIRST`，同文件 Saga SQL 有；SQLite/MySQL 天然 NULL 最前。

这些不是"慢"，是"同一份业务代码换个 store 行为就变"。

### 1.3 验证体系缺两块拼图

| 缺口 | 后果 |
|---|---|
| 无真 broker 端到端吞吐/延迟量具 | Kafka/Rabbit 的消费线程模型、批量确认、关停时序只有集成测试覆盖正确性，没有吞吐与延迟数据。方案里任何 broker 侧优化都无法给出可比较的前后数字 |
| 无内存/资源预算门禁 | `StreamRunRegistry` 的环形缓冲按条数（1024 项 × 1000 run）而非字节限流；`StreamFrameSerializer` 的 ThreadStatic 缓冲上限 256 KB/线程；InMemory 幂等 store 无容量上限。这些在长跑 agent 会话里是可观测的内存风险，但没有门禁 |

---

## 2. 覆盖与方法

| 分片 | 范围 | 行数 |
|---|---|---|
| S1 | `src/PalDDD.Transactions`（47 文件） | 8,816 |
| S2 | `src/PalDDD.Dapper` + `.MySql` + `.Sqlite`（30 文件） | 8,788 |
| S3 | `src/PalDDD.PalORM*` + `src/PalDDD.Dapper.PostgreSql`（39 文件） | 9,077 |
| S4 | `src/PalDDD.Hosting.AspNetCore` + `Core` + `Core.SourceGen`（35 文件） | 8,035 |
| S5 | `src/PalDDD.Transactions.EFCore` + `EventLog.EFCore` + `Projections*` + `Repository.EFCore`（35 文件） | 8,199 |
| S6 | `src/PalDDD.Messaging.Kafka` + `.RabbitMQ` + `Messaging` + `EventLog` + `CQRS`（31 文件） | 6,552 |
| S7 | `src/PalDDD.Shared` + `DependencyInjection` + `Serialization*` + `Compression*` + `Analyzers*` + `Idempotency*` + `OutboxHealth`（57 文件） | 7,742 |

主代理另行复核：ADR-042 与三栈水位实现、`Saga.ExecuteLeasedAsync`、`OutboxBatchProcessor` 窗口路径、`JsonMessageSerializer.SerializePooled`、`ISpecification` 的 IL3050 抑制、`RabbitMqBroker.CanAggregateBatchAck`、`DapperAotInitializer`、项目依赖图、`TransactionOptions` 全部默认值、CI 接线。

---

## 3. 缺陷清单

### 3.1 P0

#### P0-1 EventLog 提交水位的正确性论证不成立，读侧可永久漏读

**位置**：`docs/decisions/042-eventlog-position-commit-order.md`（语义定义）；`src/PalDDD.Dapper/DapperEventLog.cs:97,1168-1225`；`src/PalDDD.EventLog.EFCore/EventLogDbContext.cs:103,127,646-684`；`src/PalDDD.PalORM/Stores/PalOrmEventLog.cs:118,747,896-939`；读侧 `DapperEventLog.cs:912-920`、`EventLogDbContext.cs:202-203`、`PalOrmEventLog.cs:751`。

**代码事实**：

```csharp
// 写侧（Dapper）
var result = await AppendCoreAsync(streamName, expectedVersion, events).ConfigureAwait(false);
await AdvanceWatermarkAsync(result.LastGlobalPosition, cancellationToken).ConfigureAwait(false);

// 水位 SQL
// ON CONFLICT (id) DO UPDATE SET watermark = GREATEST(event_log_watermark.watermark, excluded.watermark)

// 读侧
WHERE global_position >= @from AND global_position <= @to   // @to = watermark
```

**问题**：ADR-042 声称水位 = "全部可见前缀的终点"，论证是"任何小于等于 watermark 的位置要么已提交，要么是永远不会被填充的间隙"。该论证隐含前提是"取号与提交全局同序"，而 ADR 自己已否决串行化（被否方案 b）。

反例：

1. 写者 A 取号 100–109，事务未提交；
2. 写者 B 取号 110–119，先提交，水位被推到 119；
3. 读者读到 110–119，续读游标推进到 119；
4. A 提交 100–109；100–109 ≤ 119 但 < 游标，`ReadAllAsync` 永不返回。

ADR 在否决 `min-1` 公式时描述的正是这一场景（"位置 7 的写者先提交会把水位推到 6，而 5 仍在途"），勘正后的 `max` 公式犯了同一个错误，只是把边界从"最小号减一"换成"最大号"。

EF 栈的窗口更大：`ReserveGlobalPositionsAsync` 在事务外先提交 allocator（每次预取 1000 个位置），事件行第二次 `SaveChanges` 才提交。两个并发追加方之间天然存在一次往返级的在途窗口。

**影响**：多写者场景下 `ReadAllAsync` 的消费者永久漏读已提交事件。静默，无异常，无指标。仓库内 `src/` 无 `ReadAllAsync` 调用方（ADR-042 开放决策点 4 已确认），所以影响面是外部使用者与未来按 `GlobalPosition` 续读的投影实现。定级 P0 的理由：语义承诺与实现相反，且失效形态是数据丢失。

**修复方向**（详见 §5.2 L1-4）：

- 精确模式：引入在途号段登记。allocator 分配号段时（EF 栈）或 append 事务提交前（Dapper/PalORM 需显式改为序列分配）写入 `event_log_pending(start_position, end_position, owner)`；水位 = `min(pending.start_position) - 1`（无 pending 时取 `max(committed)`）。读侧规则不变。
- 近似模式（默认）：水位语义降级为"最大已提交位置"，文档与 ADR 显式声明"存在在途低号时可能漏读"，并提供 `EventLogReadConsistency.DelayWindow` 作为过渡。
- 不可选：任何只依赖"最大已提交位置"的公式都无法修复，包括候选 g。

**为什么三个栈都没发现**：三个栈各有一组水位测试（`test/PalDDD.Integration.Tests/EventLogWatermarkTests.cs` 5 例、`EventLogWatermarkEfTests.cs`、`test/PalDDD.PalORM.Tests/PalOrmEventLogWatermarkTests.cs`），全部是单写者顺序用例：Append 后读、水位不回退、水位行缺失、只读水位内、首次建行。没有任何并发双写者乱序提交用例。ADR-042 的"交错枚举"只是一个模型推演，没有落到真实实现上跑。

PalORM 侧还有一处额外放大：`PalOrmEventLog` 的事件读默认走副本（`readFromReplica: !_readFromPrimary`，单参构造传 false，`PalOrmEventLog.cs:66,718,782`）。副本按提交序复制、`global_position` 按 INSERT 序分配，二者可倒挂，后果与水位同族，且 `readFromPrimary` 没有 DI 接线，调用方无法关闭。

**验证**：三写者交错枚举复现（可脚本化，ADR-042 已有该枚举工具）；真库双写者探针：A 插入不提交、B 插入并提交、读者消费、A 提交后再读，断言 100–109 仍可见。

---

### 3.2 P1

#### P1-1 追加已提交，水位推进失败把成功报成失败

**位置**：`src/PalDDD.Dapper/DapperEventLog.cs:93-98`；`src/PalDDD.EventLog.EFCore/EventLogDbContext.cs:127`。

**代码事实**：`AppendCoreAsync` 完成（无外部事务时已 autocommit）后，`AdvanceWatermarkAsync(..., cancellationToken)` 使用请求取消令牌；水位语句的取消或连接异常原样上抛。

**影响**：调用方收到异常，重试同批事件撞 `(StreamName, StreamVersion)` 或 `EventId` 唯一索引，冲突分类原样上抛，该流可能再无成功追加。EF 栈同理，且水位 UPSERT 与事件 INSERT 是两次独立提交。

**修复**：水位推进使用 `CancellationToken.None` + 独立 try/catch，失败只记 `watermark_skipped` 指标（与"表缺失"降级同路），不影响 append 的成功语义。

#### P1-2 Outbox 流水线窗口默认无发布超时，broker 单条挂起让整个 tick 永久停摆

**位置**：`src/PalDDD.Transactions/Outbox/OutboxBatchProcessor.cs:567-580,610-611,632-633`；`src/PalDDD.Transactions/TransactionOptions.cs:48,57,170`。

**代码事实**：

```csharp
while (window.Count >= policy.PublishWindow)
    await ProcessNextCompletionAsync().ConfigureAwait(false);   // completions.Reader.ReadAsync(ct)
...
if (options.PublishTimeout is { } publishTimeout && !publishTask.IsCompleted)
    publishTask = publishTask.WaitAsync(publishTimeout, ct);
```

`DeliveryMode=Auto` 默认把窗口提升到 ≥16；`PublishTimeout` 默认 `null`，即不设超时。

**影响**：broker 单条确认永久挂起时，该发布任务永不完结，不进 completions；窗口写满后 tick 在 `ReadAsync(ct)` 上无限等待（ct 仅关停时取消）。窗口内其余消息既不标记也不释放，租约到期后被其他实例重租并重复发布。默认 100 条批、2 分钟租约，停摆期间每 2 分钟重复投递整批。

**修复**：Auto 模式默认 `PublishTimeout = min(LeaseDuration / 3, 30s)`，并保留显式 null 关闭；同时给窗口路径加"满窗且无完成"时的诊断日志与指标。

#### P1-3 Saga 步骤重试耗尽后补偿终态只存在内存，且租约不释放

**位置**：`src/PalDDD.Transactions/Saga/Saga.cs:361-379`；`src/PalDDD.Transactions/Saga/SagaCompensation.cs:161-169`。

**代码事实**：

```csharp
var release = false;
try
{
    var result = await ProcessEventAsync(leased, @event, ct).ConfigureAwait(false);
    var saved = await store.SaveChangesAsync(result, ct).ConfigureAwait(false);
    release = true;
    ...
}
finally
{
    if (release) { await leaseStore.ReleaseLeaseAsync(owner, state.SagaId, CancellationToken.None); }
}
```

`ProcessEventAsync` 在重试耗尽时抛 `AggregateException`，而 `SagaCompensation` 已在内存把 `Status` 改为 `Compensated` / `CompensationFailed`。异常路径既不走 `SaveChangesAsync`，也不释放租约。

**影响**：任何步骤重试耗尽即命中。库里仍是旧的 Active 状态与旧 Version，2 分钟租约到期后事件重投、整条流程重放，补偿执行的副作用可能重复。补偿结果凭空丢失。

**修复**：异常路径在 `finally` 中按内存状态判定：若状态已进入终态且 Version 可匹配，用 `CancellationToken.None` 保存一次；租约释放与保存解耦（保存失败也释放），并用 fencing 守卫防止覆盖。

#### P1-4 中断注册靠具体类型特判，公开的 ISagaManager 无法实现该能力

**位置**：`src/PalDDD.Transactions/Saga/Saga.cs:853-865`；`ISagaManager.cs:64-87`；`DefaultSagaManager.cs:256-260`。

**代码事实**：

```csharp
if (SagaManager is DefaultSagaManager defaultManager)
{
    defaultManager.RegisterInterrupted(current.SagaId, async (decision, dispatchCt) => ...);
}
```

`RegisterInterrupted` 是 `DefaultSagaManager` 的 internal 成员，`ISagaManager` 上无对应方法。v5.0 已把 `ISagaManager` 公开化并承诺外部可实现。

**影响**：注入自定义 `ISagaManager` 的宿主，`InterruptStep` 全部失效，中断 Saga 静默滞留；`ResumeAsync` 永远抛"无已注册条目"。

**修复**：把中断注册提到接口（或独立的 `ISagaInterruptionRegistry` 能力接口），`Saga` 按接口调用，删除类型模式匹配。

#### P1-5 中断条目闭包捕获旧实例，与租约 successor 模型不兼容

**位置**：`src/PalDDD.Transactions/Saga/Saga.cs:861-864`；`InMemorySagaStateStore.cs:197-202`；`DefaultSagaManager.cs:118`。

**代码事实**：中断注册闭包捕获 `current`（中断时的实例）；store 每次租约用 `CloneForLease` 产生 Version+1 的 successor 替换字典条目。

**影响**：决策恢复在旧实例上执行全部步骤副作用，随后 `SaveChangesAsync(旧实例)` 因 Version 落后返回 0，副作用发生、状态不落库。`InvalidateInterrupted` / 失效集 / 终态双保险都在为这个错配打补丁。

**修复**：中断条目只持有 `sagaId`，恢复时按 id 重新读取当前实例并重新租约；条目内不持有可变状态。

#### P1-6 Rabbit 批量 `multiple:true` 的授权判据与通道实际并发度脱钩

**位置**：`src/PalDDD.Messaging.RabbitMQ/RabbitMqBroker.cs:554-566,969-970,1160-1196`。

**代码事实**：

```csharp
var consumerOptions = _consumerDispatchConcurrency is { } concurrency
    ? new CreateChannelOptions(..., consumerDispatchConcurrency: concurrency) : null;
...
internal static bool CanAggregateBatchAck(bool ownsConsumerChannel, ushort? consumerDispatchConcurrency)
    => ownsConsumerChannel && consumerDispatchConcurrency is not > 1;
```

`consumerDispatchConcurrency: null` 表示通道继承 `ConnectionFactory.ConsumerDispatchConcurrency`（RabbitMQ.Client 7.3.0 包内 XML 原文："passing consumerDispatchConcurrency: null is what opts it into the factory value"）。

**影响**：宿主在 ConnectionFactory 上把并发调成 8（常见吞吐调优）后，实际 dispatch 并发为 8，判据仍返回 true。`BasicAck(tag, multiple: true)` 会一并确认服务端 ≤ tag 的全部未确认投递，包括仍在其它并发 handler 中执行、尚未得出成功/拒绝结论的消息。被吞掉的消息无法重投。

**修复**：判据读取实际生效值，或强制显式设置通道并发（null 时按 1 处理并在创建通道时显式传 1），并在聚合前校验批首是最低未确认 tag。

#### P1-7 Rabbit `SupportsConcurrentPublish=true` 无条件，未配 confirms 时 mandatory 静默丢消息

**位置**：`src/PalDDD.Messaging.RabbitMQ/RabbitMqBroker.cs:84-94,112-114,261-268`。

**代码事实**：构造函数无条件 `SupportsConcurrentPublish = true`；发布走 `BasicPublishAsync(..., mandatory: true, ...)`；注释自认未启用 publisher confirms 时路由失败不抛异常。

**影响**：使用公开构造函数注入自建 channel 且未配 `publisherConfirmationsEnabled + publisherConfirmationTrackingEnabled` 的应用，路由失败的消息被 Outbox 标记 Processed，实际未入任何队列。100% 静默丢失未路由消息。

**修复**：构造函数探测 channel 的确认能力（或要求显式传能力声明）；无法确认时 `SupportsConcurrentPublish = false` 且发布后校验；文档把 confirms 列为硬前提。

#### P1-8 Kafka 四参订阅强制关闭自动位点存储，与公共契约文档相反；结算失败仍报成功

**位置**：`src/PalDDD.Messaging.Kafka/KafkaBroker.cs:436-447,751-779,1189-1218`；`src/PalDDD.Messaging/MessageAck.cs:29-44`；`MessageBroker.cs:28-31`。

**代码事实**：四参重载恒执行 `effectiveConsumerConfig.EnableAutoOffsetStore = false`；`DrainAckCommands` 的 catch 只记 Warning，`finally` 一律 `command.Completion?.TrySetResult()`；`AcknowledgeAsync` 只 await 该 TCS。

**影响**：所有 Kafka 订阅者都被改为手动位点（旧重载也适配到四参），而 `IMessageAck` 文档仍称"调用方须自行设 `EnableAutoOffsetStore=false`，否则 Acknowledge 为 no-op"。`StoreOffset` 因分区撤销或 channel 关闭失败时，`AcknowledgeAsync` 正常返回，调用方误判已推进。

**修复**：文档与代码二选一对齐；结算失败把异常写入 TCS（`TrySetException`）而不是 `TrySetResult`，或增加 `AckResult` 返回值。

#### P1-9 TimeoutBehavior 放弃的 handler 与 Dispatcher 的作用域生命周期错配

**位置**：`src/PalDDD.CQRS/TimeoutBehavior.cs:70-106`；`Dispatcher.cs:321-324`。

**代码事实**：`using var scope = _scopeFactory.CreateScope();` 在 Dispatcher 内；`TimeoutBehavior` 超时后 `await running.WaitAsync(_timeout, ct)` 抛 `TimeoutException`，管道返回，scope 被释放；handler 仍在后台持有 scoped 仓储/DbContext 运行。

**影响**：504 响应后后台仍写库；触碰已释放依赖产生 `ObjectDisposedException` 噪声与半完成写入。代码注释自认是 ADR-038 阶段 2 未修项。

**修复**：超时路径不能立即释放 scope。引入"后台完成登记"，scope 归还在 handler 真正结束之后；或超时后用 `CancellationTokenSource.Cancel` 让 handler 协作退出并在有限时间内等待。

#### P1-10 Dapper 栈 SQL 执行层整体无取消能力，批量认领显式丢弃令牌

**位置**：`src/PalDDD.Dapper/DapperInboxStore.cs:300,360,510`；五个 Store 的 Dapper 调用点；口径来源 `DapperAotInitializer.cs:15-22`。

**代码事实**：`ClaimManyReturningAsync` / `ClaimManyMySqlAsync` 首行 `_ = ct;`；其余 Store 仅 `EnsureOpenAsync(ct)`，SQL 执行一律直接重载无 ct。

**影响**：连接打开后取消不再有任何作用，400 行块或慢 SQL 无法中断；请求超时后后台仍占用连接与事务。与 P1-1 形成矛盾对照：唯一把 ct 用于 SQL 的 `AppendAsync` 反而制造了假失败。

**修复**：Dapper.AOT 的直接重载不支持 ct 是既定约束。改为在 `DbCommand` 层设置 `CommandTimeout`（由 `LeaseDuration` / `ProcessingTimeout` 推导），并把 `AcquireConnection` 的等待纳入 ct；`_ = ct` 处补显式声明与超时兜底。

#### P1-11 SQLite 时间列编码三栈分叉

**位置**：`src/PalDDD.Dapper/DapperAotInitializer.cs:59-81`；`SqliteTypeHandlers.cs:78-79,92-113`；对照 EF/PalORM 原生空格格式（`DapperServiceCollectionExtensions.cs:64-74` 自述）。

**代码事实**：Dapper 写 `value.ToUniversalTime().ToString("O", InvariantCulture)`（带 `T`）；EF/PalORM 落库为 Microsoft.Data.Sqlite 原生空格分隔格式。SQLite 按字符串比较，`T`=0x54 与空格=0x20。

**影响**：跨栈共用同一物理表时租约/资格谓词恒真或恒假。三栈各自单独使用时不暴露。

**修复**：抽出 `SqliteTimeCodec` 单一实现（见 L1-3），四栈统一；或把 Dapper 改为原生 `DateTimeOffset` 参数（由驱动决定格式），并用真库断言锁定格式。

#### P1-12 Dapper 的 SQLite 入口不启用外键，与同仓推荐入口行为相反

**位置**：`src/PalDDD.Dapper/DapperServiceCollectionExtensions.cs:104-107`；`SqliteServiceCollectionExtensions.cs:64-67`。

**代码事实**：`AddPalDapperTransactions(DapperDbType.Sqlite, ...)` 注册 `new SqliteConnection(原始串)`；`AddPalSqlite` 显式 `ForeignKeys = true`。Microsoft.Data.Sqlite 默认外键关闭。

**影响**：走文档推荐入口时全部 FK 约束不生效，孤儿行与删除父行不报错，跨入口测试通过而生产数据损坏。

**修复**：`DapperConfiguration.Create` 对 SQLite 统一走 `SqliteConnectionStringBuilder`，外键默认开启；PRAGMA 统一由单一入口设置。

#### P1-13 拦截器漏挂的 fail-fast 只在解析 IUnitOfWork 时触发

**位置**：`src/PalDDD.Repository.EFCore/ServiceCollectionExtensions.cs:72-77,120-159`。

**代码事实**：三条件校验（上下文实现 `IPalOutboxStore`、同实例、拦截器已挂）只在 `TryAddScoped<IUnitOfWork>` 工厂里执行。

**影响**：直接注入 DbContext 并 `SaveChanges` 是最常见用法，该路径不经过校验，`SavingChanges` 不执行，领域事件既不写 outbox 也不清理，实体持续携带旧事件。静默丢事件。

**修复**：把校验挪到 `DbContext` 的保存路径（拦截器内首次保存时断言），或提供 `AddPalRepositoryEfCore` 时强制 `UsePalOutboxInterceptor` 并让 `PalDbContext` 基类在 `SaveChanges` 入口校验。

#### P1-14 断线续跑的 live 路径每项一次 flush，不 drain 已到达项

**位置**：`src/PalDDD.Hosting.AspNetCore/AspNetCore/StreamRunRegistry.cs:703-816`。

**代码事实**：pump 每产出一项 `Append`（一次 lock）→ `_signal.Release` → 附着侧 `WaitAsync` 唤醒 → 再 lock 取 1 项 → 序列化 → `WriteDataFrame` → `FlushAsync`。分段 flush 条件 `batch.Count > 1` 在 live 场景恒不成立。

**影响**：token 级流每项一次 Kestrel 管道提交。1000 并发 run × 50 项/秒 = 5 万次 flush/秒。与既有台账"flush 批量化"不同：这里合并的是"同一唤醒周期内已到达的项"，不引入额外延迟。

**修复**：单次 `WaitAsync` 唤醒后按 `lock` 区间批量取走所有已到达项（`take = min(end - start, count)`），逐项写帧后统一 flush 一次；保留 `keepAliveInterval` 语义。

#### P1-15 每 run 两个同刻定时器，终态后不释放

**位置**：`src/PalDDD.Hosting.AspNetCore/AspNetCore/StreamRunRegistry.cs:227,233-237,460-503`。

**代码事实**：`_cts.CancelAfter(MaxRunDuration)` 与 `_budgetTimer`（同一时长）同时 armed；`FinishAsync` 置终态但不 Dispose `_budgetTimer`，唯一 Dispose 点在 `Dispose()`，而终态 run 要等 `RetentionAfterCompletion`（默认 10 分钟）+ sweep 才移除。

**影响**：1000 运行中 run = 2000 个 armed timer；终态 run 在保留期内继续各持 1 个，峰值约 3000 个 TimerQueue 节点。两条到期路径在 `_finished` 门上竞争，指标口径互相覆盖。

**修复**：只保留一条到期路径（budget timer 负责强制终态，取消由它触发），终态时立即 Dispose timer。

#### P1-16 公共 Cancel API 在默认配置下恒失效

**位置**：`src/PalDDD.Hosting.AspNetCore/AspNetCore/StreamRunRegistry.cs:1187-1197`，对照 `:1152-1165`。

**代码事实**：

```csharp
if (owner is null || !string.Equals(run.Owner, owner, StringComparison.Ordinal)) return false;
```

默认未配置 `RunOwnerSelector` 时 `Owner` 恒为 null，`Cancel(runId)`（默认 owner=null）第一个条件即返回 false。`TryGetOwned` 的判定是 `null == null` 成立。全仓无 `Cancel` 调用方。

**影响**：按公共 API 调用取消永远拿不到取消；死 API 加错误语义。

**修复**：判据改为 `owner is not null && !Equals(...)`（与 `TryGetOwned` 同构），或直接删除该公共 API（Major）。

#### P1-17 `SemaphoreSlim(0,1)` 无法广播，双附着时旧连接可永久挂起

**位置**：`src/PalDDD.Hosting.AspNetCore/AspNetCore/StreamRunRegistry.cs:186,454-458,567-578,749-768`。

**代码事实**：`SignalWaitersLocked()` 只在 `CurrentCount == 0` 时 `Release()`；容量 1。默认 `RejectNewAttach=false` 允许接管，接管瞬间可存在两个 `WaitAsync` 等待者。

**影响**：客户端双标签页或重连与旧连接同帧竞争时，旧连接可能拿不到信号；`keepAliveInterval` 为 null 时 `WaitAsync(ct)` 无超时，旧连接的 `detached` 帧无限延迟。

**修复**：广播改用 `TaskCompletionSource` 换代号（每次 Append 换一个新 TCS，等待者各自读取当前代号），或改用 `AsyncAutoResetEvent` + 每附着独立通道。

#### P1-18 Dispose 不置终态即释放 CTS，停机时附着收尾抛 ODE

**位置**：`src/PalDDD.Hosting.AspNetCore/AspNetCore/StreamRunRegistry.cs:876-921,626-669`。

**代码事实**：`Dispose` 不修改 `_state`（保持 Running），却 `_cts.Dispose()`；`ReleaseAttachmentAsync` 在 `_attachCount == 0 && _state == Running` 时 `CreateLinkedTokenSource(_cts.Token)`，读已释放 CTS 的 Token。

**影响**：优雅停机、Kestrel 回收连接、滚动更新时，每个在连 SSE 连接一条 Error 日志并走一次无意义异常路径。

**修复**：`Dispose` 先置终态再释放；或 `ReleaseAttachmentAsync` 捕获 `ObjectDisposedException` 走终态分支。

#### P1-19 普通 SSE 端点无预算终态，handler 不响应取消则请求永久挂起

**位置**：`src/PalDDD.Hosting.AspNetCore/AspNetCore/EndpointExtensions.cs:443-503`（心跳路径 `:471-480`）。

**代码事实**：`RequestAborted` 取消后走 `delay.IsCanceled` 分支，`await moveNext` 无超时与二次取消，注释假定枚举器会响应 ct。

**影响**：单次不响应取消的 handler（长阻塞同步调用、无视令牌的第三方流）永久占住一个 Kestrel 连接与请求生命周期。detached 路径已有 `_budgetTimer` 闭合同类问题，普通路径没有。

**修复**：抽一个 `StreamBudget`（时长 + 条数）同时用于两条路径；超时后强制结束请求（写 `event: error` 帧并 abort）。

#### P1-20 环形缓冲只有条数上限，没有字节预算

**位置**：`src/PalDDD.Hosting.AspNetCore/AspNetCore/StreamRunRegistry.cs:36-55`。

**代码事实**：`MaxBufferedItems = 1024`（按项计数）、`MaxConcurrentRuns = 1000`。缓冲存 `TItem`，无字节上限。

**影响**：1000 run × 1024 项的常驻上界是 1,024,000 项。项平均 1 KB 即 1 GB；项为大 JSON 片段（10 KB）即 10 GB。`MaxItems = 100_000` 只限总量，不限常驻。

**修复**：`DetachedStreamOptions` 增加 `MaxBufferedBytesPerRun`（默认如 256 KB）与进程级总预算；`Append` 时按累计字节淘汰最旧项并置 gap。

#### P1-21 序列化器与压缩器的 ThreadStatic 池不可重入，嵌套调用静默截断

**位置**：`src/PalDDD.Serialization/JsonMessageSerializer.cs:42-53,307-341`；`JsonLinesEventStream.cs:68-90`；`src/PalDDD.Compression/DecompressBufferPool.cs:25-42`；`SystemCompressor.cs:150-201`；同类 `KafkaBroker.cs:59-60`、`EndpointExtensions.cs:862-865`。

**代码事实**：入口 `bufferWriter.Clear()` + `writer.Reset(bufferWriter)`；池是 static `[ThreadStatic]`，挂线程不挂实例。自定义 `JsonConverter.Write` 内同线程回调 `Serialize` 会清空外层缓冲并重置 writer，外层已写字节被丢弃，无异常。

**影响**：任一消息 converter 内嵌套序列化即产出截断/损坏 JSON 写入 Outbox，无日志无指标，只在消费端报 `JsonException`。

**修复**：加线程内重入计数（`[ThreadStatic] int _depth`），深度 > 0 时走非池化路径或抛 `InvalidOperationException`。成本一次 int 自增，机械防线替代注释。

#### P1-22 `AddPalJsonSerialization` 的构造选择随容器状态漂移

**位置**：`src/PalDDD.Serialization/ServiceCollectionExtensions.cs:38-44`；`JsonMessageSerializer.cs:61-84,129-140`。

**代码事实**：`AddSingleton<IMessageSerializer, JsonMessageSerializer>()`，实现类有单参 catalog 与双参 options 两个公共构造；容器内存在 `JsonSerializerOptions` 时静默选中 options 构造。

**影响**：是否走 `options.GetTypeInfo<T>()` 由注册时点容器状态决定，注册顺序改变行为；AOT 下若该 options 无 source-gen resolver，每次序列化抛异常，而 catalog 路径本可工作。

**修复**：去掉双构造歧义，改为显式工厂注册并记录一次选择原因；或强制要求传入 options 时含 resolver，启动期校验。

#### P1-23 MySQL 下 Saga 定向租约的 SQL 硬编码双引号，功能完全不可用

**位置**：`src/PalDDD.Transactions.EFCore/SagaStateDbContext.cs:579,599`，标识符解析 `:436-457`。

**代码事实**：

```csharp
var ids = ResolveLeaseIdentifiers(mySql: false);   // 两处均传 false
// mySql=false 时 quote = QuoteSqliteIdentifier（双引号）
```

`TryLeaseAsync` 与 `ReleaseLeaseAsync` 是 ADR-041 单 Saga 租约的两个入口。同文件其他租约路径（`LeaseViaMySqlAsync` 等）都按方言选引号。

**影响**：MySQL 默认 `sql_mode` 不含 `ANSI_QUOTES`，双引号是字符串字面量，表名位置直接语法错误。MySQL 用户调用 `Saga.ExecuteLeasedAsync`（它强制要求 `ISagaSingleLeaseStore`）必然失败。

**修复**：按 `Database.ProviderName` 选择引号；或把引号交给 `IDialect`（L1-3）。

#### P1-24 PalORM 批量标记的回滚语句不恢复 `next_attempt_at`，行被永久钉死

**位置**：`src/PalDDD.PalORM/Stores/PalOrmOutboxStore.cs:499-500,539-543,559-571`；领取谓词 `:78,145`。

**代码事实**：

```sql
-- 标记
SET status = ..., processed_at = ..., next_attempt_at = NULL WHERE ...
-- 回滚
SET status = @pending, processed_at = NULL WHERE ...
-- 领取
WHERE status = @pending AND next_attempt_at <= @now
```

`next_attempt_at` 在标记时被置 NULL，回滚不回填。SQL 的 `NULL <= now` 恒为假。

**影响**：只要批量标记出现部分命中（`total != messages.Count`，例如行被他方标记或 retry_count 已变），回滚后的行既不被 `GetPending` 也不被租约选中，永久滞留，只能人工修库。T1-10 的"整批回滚"只回了状态，漏了可调度时间。

**修复**：回滚语句补 `next_attempt_at = @now`（或标记时保留原值到临时列）；补一条"部分命中后下一轮仍能取到"的锁定测试。

#### P1-25 MySQL 的 Inbox 首插走多语句，首结果集为 null 时新消息静默不投递

> **勘正（2026-12-14，v2 轮）**：本条**已证伪**。CI 最近 5 次 build-and-test 均为 `16/16 passed，failed=0，skipped=0`，Testcontainers 真实启动 MySQL，`PalOrmInboxMultiDialectTests.Inbox_MySql_TryStartProcessing_FirstAttempt` 断言返回非 null 且通过。`OutboxMessageRow.cs:35-39` 记录的是 PalORM **生成代码**的多语句形态，手写 `Session.ScalarAsync` 不受影响。裁决见 `review-2026-12-14-full-reanalysis-v2.md` §0。

**位置**：`src/PalDDD.PalORM/Stores/PalOrmInboxStore.cs:115-117,163-166`；旁证 `src/PalDDD.PalORM/Models/OutboxMessageRow.cs:37-39`（本仓今日 CI 实证 MySqlConnector 3.0 对该形态首结果集返回 null）。

**代码事实**：

```csharp
$"INSERT INTO inbox_messages ...; SELECT LAST_INSERT_ID();"
```

`ScalarAsync` 返回 null 时落入回查分支；刚插入的行满足 `started + processingTimeout > now`，于是返回 null。

**影响**：MySQL 上首次到达的消息被判为"他人正在处理"，静默不投递，要等租约超时（默认 5 分钟）才被接管。批量消费下放大为每条新消息延迟 5 分钟。

**修复**：改为单语句 `INSERT ... RETURNING`（MySQL 无此语法，用 `LAST_INSERT_ID()` 需分两条命令）；或按 Outbox 的做法用字符串键绕开转换器触发的多语句路径。验证：MySQL 容器跑 `PalOrmInboxMultiDialectTests` 首插用例并打印返回值。

#### P1-26 EventLog 的 MySQL 大块追加回落到同一多语句路径，单次 >4000 事件不可用

**位置**：`src/PalDDD.PalORM/Stores/PalOrmEventLog.cs:152-164,627`；`Models/EventLogRow.cs:26-27`（`[Converter(UlidStringConverter)]`）。

**代码事实**：分支只判 `events.Count <= 4000` 走批量；超过 4000 回落逐条 `InsertAsync`，而带转换器的主键使 PalORM 生成 `INSERT; SELECT LAST_INSERT_ID()`。

**影响**：MySQL 上单次追加超过 4000 条必然走到失败路径。加上 P1-25 同根因，这是"多语句依赖"家族的第二个实例。

**修复**：与 P1-25 同源，统一消除多语句路径；批量侧按 4000 分块而不是回落逐条。

#### P1-27 PalORM 批量标记未归一 UTC，SQLite 文本时间序错位

**位置**：`src/PalDDD.PalORM/Stores/PalOrmOutboxStore.cs:500`，对照单条路径 `:288`。

**代码事实**：单条 `processedAt.ToUniversalTime()`；批量直绑 `processedAt`。

**影响**：SQLite 文本时间列混入非零偏移，字符串比较不等于时间比较；Retention 的 `processed_at < cutoff` 与任何按时间的查询随之失真。单条与批量语义分叉。

**修复**：批量路径复用单条的时间编码（L1-3 的 `IDialect.EncodeTime`）。

#### P1-28 PalORM 事件读默认走副本，复制序与位置序可倒挂

**位置**：`src/PalDDD.PalORM/Stores/PalOrmEventLog.cs:66,718,782`；DI `PostgreSqlPalOrmExtensions.cs:148`（MySQL/SQLite 同型）。

**代码事实**：`readFromReplica: !_readFromPrimary`，单参构造传 `readFromPrimary: false`；三个方言具体类只有 `(session, clock)` 构造，`readFromPrimary` 与 `UseBinaryEventId` 均无 DI 接线。

**影响**：配置 `ReadConnectionString` 后事件读默认走副本。复制按提交序、位置按 INSERT 序，二者倒挂时检查点越过尚未复制的行，与 P0-1 同族。同时 T1-18/M4 的"读主库"与二进制 EventId 开关对 DI 用户不可达。

**修复**：把两个开关接到 DI（Options 或参数）；副本读默认关闭，显式开启时文档声明复制滞后风险。

---

### 3.3 P2（择要，完整清单见分片报告）

| 编号 | 位置 | 问题 | 影响 |
|---|---|---|---|
| P2-1 | `Hosting/StreamRunRegistry.cs:600-606` | 续跑按 Id 从新到旧匹配，不校验唯一性 | 自定义 id 重复时静默跳段且 `gap=false` |
| P2-2 | `StreamRunRegistry.cs:1010,1078-1114` | 注册热路径 `TrimRetainedTerminalRuns` 做 O(2N) 扫描，逐 run 取 3 次锁 | 满载 2000 项时每次注册最多 6000 次锁 |
| P2-3 | `StreamRunRegistry.cs:862-865` | ThreadStatic `ArrayBufferWriter` 上限 256 KB/线程 | 200 线程最坏常驻 51 MB 且不归还 ArrayPool |
| P2-4 | `DetachedStreamEndpoints.cs:209-224` | 启动端点 409 分支不可达（新 run 附着计数恒 0） | 死代码，文档语义不符 |
| P2-5 | `DetachedStreamEndpoints.cs:237` | `X-Run-Id` 未列入 CORS 暴露头 | 跨域客户端拿不到 runId，无法续跑 |
| P2-6 | `Core.SourceGen/IdentityGenerator.cs:635,702-706` | 生成的 Id 值属性为 `init`，可绕过 `From` 校验 | 类型不变量不成立 |
| P2-7 | `Core/ISpecification.cs:119-183` | `And/Or/Not` 每次调用重建表达式树 | EF 查询构造热路径重复分配 |
| P2-8 | `Core/ISpecification.cs:252-279` | `IsSatisfiedBy` 用 `UnconditionalSuppressMessage` 压 IL3050 | AOT 下走表达式解释器（慢 1-2 个数量级）或抛异常；与项目"AOT 诚实声明"红线精神冲突，建议在文档与 csproj 显式标注该 API 的 AOT 限制 |
| P2-9 | `Transactions/Inbox/InboxProcessor.cs:35-37,207-216` | 每实例日志标志在 Scoped 生命周期下每批归零 | 批量消费下每批一条 Information，最高 20 条/秒 |
| P2-10 | `Transactions/Saga/SagaProcessor.cs:171-205` | 超时扫描在 `AcquireInvalidationFenceAsync` 上无超时等待 | 慢决策阻塞整批，租约可被重抢 |
| P2-11 | `Transactions/Saga/SagaCompensation.cs:161-169` vs `SagaProcessor.cs:296-299` | 两条车道写不同形态的补偿终态 | 按 Status 与按 CurrentState 查询得到不同集合 |
| P2-12 | `Transactions/Saga/Saga.cs:439-443` | `ChildSaga` 分支残留 `IL2026/IL3050` pragma 与"uses reflection"注释 | 与 T3-01 已改的零反射实现矛盾，误导后续审计 |
| P2-13 | `Messaging/InboxBatchConsumer.cs:84-97` | 批内一条缺 MessageId 连坐整批 | 单条毒消息丢整批（默认 64） |
| P2-14 | `Messaging/DeferredAckRegistry.cs:20-39` | 每消息一次 CWT 插入 + 两次查询 | 10k msg/s 即每秒 1 万次插入、2 万次查询 |
| P2-15 | `Messaging/MessageBatchPump.cs:203-241` | 关停窗口的中间批既不结算也不记录 | 静默重复或丢弃，量级同批宽 |
| P2-16 | `CQRS/Dispatcher.cs:203,338` | 每请求重新物化行为数组 | 无行为时也走一次 `GetServices` 解析 |
| P2-17 | `Dapper/SqlTemplates.cs:177-181,219-220` | Outbox 的 PG 租约与待处理排序缺 `NULLS FIRST` | PG 上 `next_attempt_at IS NULL` 的存量行被永久挤出 |
| P2-18 | `Dapper/DapperOutboxStore.cs:556-589` | 批量标记用两阶段补偿替代事务 | 标记后回滚前崩溃，消息永久丢失 |
| P2-19 | `Dapper/DapperSagaStateStore.cs:528-539` | `SaveManyAsync` 对新建行退化为每行 2 次往返 | 批量创建 N 个 Saga 为 2N 次往返 |
| P2-20 | `Dapper/DapperSagaStateStore.cs:84-92,711-726` | 扫描路径 `SELECT *` 并逐行反序列化 `saga_data` | 1000 活跃 Saga 每轮全量反序列化 |
| P2-21 | `Dapper/DapperSqlErrorClassifier.cs:83-91` | 唯一冲突按 provider 消息文案判断 | 文案变化即失效，幂等退化为错误 |
| P2-22 | `Dapper/DapperOutboxStore.cs:507-532` 等 6 处 | 变长 IN 逐批宽生成新 SQL | 服务端计划无法复用；SQLite 可用 `json_each` 固定模板 |
| P2-23 | `Dapper/DapperInboxStore.cs:463-513` | 批量标记部分失败无回滚 | 与同仓 Outbox 原子语义相反 |
| P2-24 | `Dapper.MySql/MySqlServiceCollectionExtensions.cs:102-151` | 强制 `ConnectionReset=false` 并整段覆盖 `sql_mode` | 应用侧 SET 跨 scope 泄漏；`ONLY_FULL_GROUP_BY` 等约束消失 |
| P2-25 | `Dapper/DapperOutboxStore.cs:641-649` 等 6 处 | 时间参数策略复制 6 份 | 分叉维护面（对应 P1-11） |
| P2-26 | `EFCore/EventLogDbContext.cs:646-684` | 水位 UPSERT 与事件提交分离，且每次 append 无条件执行 | 每 append 多 1 次往返，且引入 P1-1 |
| P2-27 | `Repository.EFCore/OutboxDomainEventInterceptor.cs:527-535` | 每次 SaveChanges 两次全量 `DetectChanges` | 变更检测开销约翻倍 |
| P2-28 | — | 已升级为 P1-23（MySQL 定向租约硬编码双引号，功能不可用） | 见 P1-23 |
| P2-29 | `Transactions.EFCore/SqliteOutboxDbContext.cs:132-136`；`PalORM/Stores/PalOrmOutboxStore.cs:192-195` | 租约回读无 `Take(batchSize)`（EF SQLite 与 PalORM MySQL 两处，同 owner 同 until 会混入上一批） | 单次处理量可达 2×batch，租约时长与处理量失配 |
| P2-30 | `Projections.EFCore/ProjectionCheckpointDbContext.cs:395-421` | SQLite/MySQL 续读位置退化为全表客户端聚合 | 百万事件回放启动成本随历史线性增长 |
| P2-31 | `Serialization.MemoryPack/ServiceCollectionExtensions.cs:35-45` | catalog 与 codecs 两个回调无一致性校验 | 发布热路径首次调用才失败 |
| P2-32 | `Idempotency/InMemoryIdempotencyStore.cs:13,30-37` | 无容量上限、无扫描清理，key 长度不限 | 长期运行 OOM；与 EF 栈 128/255 契约分叉 |
| P2-33 | `DependencyInjection/ServiceRegistration.cs:209-215` | AOT 门禁顺序与管道版相反 | AOT 应用被无谓拒绝启动 |
| P2-34 | `Hosting.AspNetCore.OutboxHealth/PalOutboxHealthCheck.cs:14-21` | 可选构造参数在未注册 store 时不可达 | 健康端点抛错而非 Degraded |
| P2-35 | `Dapper/DapperAotInitializer.cs:52-56` | 列名映射依赖全局 `DefaultTypeMap` 开关，AOT 生成 RowFactory 是否尊重未实证 | 若不一致，Saga 读取与 PG 批量原子追加返回默认值且不报错 |
| P2-36 | `Dapper/PalDDD.Dapper.csproj:15-18` | 注释仍写"铺垫就绪/用户裁决铺垫不动"，与代码已全量启用 `[module: DapperAot]` 矛盾 | 三方一致红线漂移 |
| P2-37 | `PalORM/Stores/*.cs` 6 个 Store | 全栈只用 `FormattableString`，未用 PalORM 提供的 1–4 参强类型重载（OPT-9）与参数池 | 每次调用付格式扫描 + `object?[]` 分配；PG 侧多一次装箱。这是 PalORM 栈与 Dapper 栈 24.8× 差距的直接可优化项之一 |
| P2-38 | `PalOrmEventLog.cs:685,699,748,503-527`；`PalOrmOutboxStore.cs:498-516` | `LIMIT` 与批量行数拼进 SQL 文本，形状缓存键随之变化；PalORM 形状缓存满员拒写，PG `MaxAutoPrepare=20` | 热路径反复逐出已预备模板，退化为每次 parse。建议固定分块 + `LIMIT` 参数化 |
| P2-39 | `PalOrmIdempotencyStore.cs:123-153` | 过期回收 4 次往返（INSERT + 分类读 + UPDATE + 回读 revision） | PG/SQLite 可改 `UPDATE ... RETURNING revision` 一条 |
| P2-40 | `PalOrmEventLog.cs:166-178` | MySQL 单事件追加 3 次往返，分支无下限，k=1 比逐行路径多一次位置回查 | 单条追加多 1 往返 |
| P2-41 | `MySqlPalOrmExtensions.cs:119-121`；PG `:120-122`；SQLite `:141-143` | DI 每 scope 用 `CreateAsync(...).GetAwaiter().GetResult()` 同步阻塞建连（`useSessionPool=true` 分支同样 sync-over-async，且传 `default` 令牌） | 池耗尽时阻塞线程池线程至池超时（默认 15 s）；忽略请求取消 |
| P2-42 | `Dapper.PostgreSql/PostgreSqlServiceCollectionExtensions.cs:80-83`；`PostgreSqlReadWriteRouter.cs:279-282` | `AddPalNpgsqlDataSource` 注册期即 `Build()`，随后路由再注册同类型，后者胜出 | 先建的连接池无解析者、无释放者，连接池泄漏 |
| P2-43 | `PalOrmPostgreSqlOutboxNotifier.cs:105-114,148-149` 对照 Dapper `PostgreSqlOutboxNotifier.cs:210-305` | 两栈 PG 通知器重连语义分叉：PalORM 依赖上游 5 次上限，耗尽只记 Error；Dapper 为无限退避 | 长断线后 PalORM 栈 NOTIFY 通路永久死亡，只剩轮询 |
| P2-44 | `PalOrmSagaStateStore.cs:349-359` | `ReleaseLeasesAsync` 无分块 | 超 SQLite 参数上限时整批失败 |
| P2-45 | `PalOrmRetentionStore.cs:28,64` | 缓存连接引用，会话重连后事务挂接跨连接 | 重连后清理事务落在旧连接 |

### 3.4 P3（择要）

- 每消息固定分配：Kafka `TaskCompletionSource`、`TopicPartitionOffset`、`kind.ToString()`、空闲轮循环每轮新建 `Dictionary`（`KafkaBroker.cs:702-703,946-951,1200-1201,1271`）；Rabbit 每投递 `RabbitMqMessageAck` + Linked CTS（`:665-666,693-698`）。
- `OutboxBatchProcessor` 发布失败处理三份逐字重复（`:341-411`、`:484-561`、`:712-739`），已出现 OCE 过滤差异。
- `InboxProcessor` 每消息 3 次时钟读取、2 次 Interlocked（`:86,126,192`）；`CanPublishRaw` 每消息两次 `OrdinalIgnoreCase` 比较（`:787-790`）。
- `FanOutStep` 每次执行固定 5 次分配（`:176,193-202,259-261`）。
- `OutboxBatchProcessor` 分区参数用 `IEnumerable<T>` 导致 List 枚举器装箱（`:178-179,423-424`）。
- `EventLog.Dapper` 读路径 `metadata == null` 时每行 `[]` 新数组（`:1079`）。
- `SqliteServiceCollectionExtensions` 文件模式每 scope 重复执行 WAL 确认与 5 条 PRAGMA（`:107-122`）。
- `IdentityGenerator`/`EnumGenerator`/`MessageRegistryGenerator` 三份约 300 行同构 payload 代码。
- `SmartEnum.All` 首调双分配（`SmartEnum.cs:109`）。
- `PalDiagnostics.StartEventLogReadStream/ReadAll` 无 `HasListeners()` 短路（`:136-147`）。
- PalORM 小项：`ReleaseLeasesAsync` 无分块（`PalOrmSagaStateStore.cs:349-359`）；`PostgreSqlJsonb.OutboxTypeColumn` 返回 `payload ->> 'Type'`，与同文件"type 在独立列"的假设矛盾（`:222` vs `:206-214`）；CSV 公式前缀把负数写成文本（`PostgreSqlReportHelper.cs:362-377`）；多主机连接串解析对裸 host 加非数字端口仍拼出畸形条目（`PostgreSqlMultiHost.cs:583-590`）；`AddMessagesAsync` 无 null 元素守卫（`PalOrmOutboxStore.cs:249-255`）；FTS DDL 用 `connection.BeginTransactionAsync` 绕过会话事务状态（`SqliteFtsSessionExtensions.cs:154-161`）；`AddPalNpgsqlDataSourceWithReadWriteSplit` 名实不符，只做故障发现（`PostgreSqlMultiHost.cs:314-323`）。

---

## 4. 根因家族

按根因归类，每族列出全部实例。方案按家族处理，不逐点修补。

| 家族 | 根因 | 全部实例 | 根治方向 |
|---|---|---|---|
| **F1 可见性协议错误** | 用"最大已提交位置"近似"连续已提交前缀" | P0-1；P1-1；P1-28；P2-26 | 在途号段登记 + 水位语义重定义（L1-4） |
| **F2 能力接口爆炸 + 运行时类型判定** | 8 个 `I*Store` 能力接口 + 10 处 `is` 分支 | `SagaProcessor.cs:116,139,212,431,460,498,548`；`OutboxBatchProcessor.cs:193-197,433-437,812`；`InboxProcessor.cs:235`；`RetentionProcessor.cs:42` | 能力集参数化，单一管线（L1-5） |
| **F3 批量/单条双实现漂移** | 同一语义两套代码 | Outbox 三份失败处理；Inbox 认领/标记回落；Saga 补偿终态两形态；EventLog 原子性分叉；P1-24（回滚漏列）；P1-27（UTC 归一） | 单一管线 + 能力参数（L1-5） |
| **F4 方言策略散落** | 无 dialect 对象 | Dapper 8 类触点；PalORM 8 个 Store 各自 if/else；SQL 模板三处来源；时间编码 6 份；EF 租约 SQL 6 处；provider 能力矩阵 13 行有 10 行不一致 | `IDialect` 策略对象（L1-3） |
| **F5 状态所有权错配** | 实例引用跨租约/跨 scope 流动 | P1-3；P1-5；P1-9；P2-29 | 租约令牌随状态返回，闭包只持 id（L1-6） |
| **F6 确认路径对象化** | 每消息新建 ack/TCS/CTS/CWT | P2-14；P2-15；P3 全部每消息分配项 | 确认状态机单一化 + 结构复用（L2-2） |
| **F7 配置入口不对称** | 同类配置多个入口、默认值分散 | P1-12；P1-28（两开关无 DI 接线）；P2-24；P2-33；P2-41；`DapperServiceCollectionExtensions` 与 `SqliteServiceCollectionExtensions` 两套默认 | 统一 builder + 默认值单一来源（L1-7） |
| **F8 以注释代替防线** | 限制写进注释而非机械检查 | P1-21（TLS 重入）；P2-35（列名映射）；P2-36（csproj 注释）；P2-12（pragma 残留）；大量 `vNN 勘正` 注释 | 重入检测、启动期断言、注释与代码同源检查（L2-9、L3-4） |
| **F9 多语句依赖** | 在只保证单结果集的连接器上使用 `INSERT ...; SELECT LAST_INSERT_ID()` | P1-25；P1-26；Outbox 侧已用字符串键绕开（`OutboxMessageRow.cs:37`） | 单语句化或统一走转换器绕行方案（L2-13） |

---

## 5. 极致性能方案

### 5.1 设计原则

1. **只在往返次数、并发结构、每消息对象化三处取收益**，不再做 ns 级微调（已被台账吃干）。
2. **每个改动必须同时消除一个缺陷家族**，不允许只提速不收敛结构。
3. **收益必须能被量具证明**。没有量具的路径先补量具（L3-1），再谈优化。

### 5.2 L1 架构级（结构改造，消除家族）

#### L1-1 确认状态机单一化

- 现状：Kafka 五门控、Rabbit `ShouldFallbackSettle`、批量泵 `IsDeferred`/`IsSettled`、`DeferredAckRegistry` CWT，共四处兜底判据。
- 目标：`MessageAck` 基类持有 `int _state`（`None/Deferred/Settled/Rejected`），单点 CAS 推进；`AckDeferral` 改为 ack 上的字段，删除 CWT；两栈 broker 只调用 `Ack` 的单一 API。
- 收益：每消息省 1 个 CWT 条目与 2 次查询（P2-14）、Kafka TCS 与 TPO 可合并进 ack（P3）；消除 P1-6、P1-8 一类"判据与状态脱钩"缺陷。
- 成本：改 `Messaging/MessageAck.cs`、两 broker、`MessageBatchPump`，约 5 个文件。
- 风险：结算时序变化。要求保留现有集成测试并新增"双结算/迟到结算"变异用例。
- 验证：分配断言（每消息 ≤ 1 个 ack 对象）；真 broker 集成 34/34；变异探针（把 CAS 改为无条件置位应红）。

#### L1-2 能力集参数化，消除 `is I*Store` 分支

- 现状：8 个能力接口，10 处运行时类型判定，每条语义在单条/批量两条路径各自维护。
- 目标：处理器构造期探测一次能力，产出 `StoreCapabilities` 记录（`SupportsBatchClaim`、`SupportsBatchMark`、`SupportsLeaseCursor` 等），管线内只读该记录；批量与单条共用同一状态机，差异仅由能力位驱动。
- 收益：F2/F3 家族的实例一次性收敛；新增能力不再复制一条路径。
- 成本：`Transactions` 四个处理器 + `I*Store` 接口面；公共 API 有增删（需 Minor/Major 评估）。
- 风险：公共 API 变更。可用 DIM 保留旧接口，内部改走能力集。
- 验证：现有 Transactions 测试 38 文件全绿；新增"能力为 false 时走单条路径"的参数化用例。

#### L1-3 `IDialect` 策略对象

- 现状：Dapper 栈方言分支散落 8 类触点、SQL 模板三处来源、时间编码 6 份；EF 租约 SQL 6 处；三栈 SQLite 时间格式不同。
- 目标：每栈一个 `IDialect`（或共享 `SqlDialect`）：提供 SQL 模板、标识符转义、时间参数编码、批量形状（多行 VALUES / `json_each` / `unnest` / 派生表）、独有子句（`RETURNING`、`SKIP LOCKED`、`ON CONFLICT`）。Store 内删除所有 `if (_dbType == ...)`。
- 收益：新增方言 1 处；P1-11、P2-25、P2-22 结构性消除。
- 成本：Dapper 约 6 个 Store + `SqlTemplates`/`EventLogSql` 合并；PalORM/EF 同步。
- 风险：模板合并可能改变 SQL 文本，需逐语句真库回归（三方言）。
- 验证：三方言真库集成全绿；SQL 文本快照对比（允许等价差异，逐条签字）。

#### L1-4 事件日志可见性协议重设计

- 现状：P0-1。
- 目标（两档）：
  - **精确档**（opt-in，`EventLogConsistency.Strict`）：allocator 分配号段时在同一事务登记 `event_log_pending`；append 提交后删除并推进水位；水位 = `min(pending.start) - 1`，无 pending 时取 `max(committed)`。Dapper/PalORM 需从自增列改为序列分配（多一次往返，仅 Strict 模式）。
  - **近似档**（默认，保持现状语义）：文档明确"多写者在途时可能漏读低号事件"，提供 `DelayWindow` 过渡参数。
- 收益：消除 P0-1 的静默丢失；代价是默认语义从"精确"降级为"声明过的近似"（诚实）。
- 成本：四栈写路径 + 一张表 + 读侧一个谓词；DDL 需调用方执行。
- 风险：Strict 模式多一次往返。仅开关打开时承担。
- 验证：三写者交错枚举 0 漏读；真库双写者探针；回滚间隙用例。

#### L1-5 消息管线单一化（Transactions）

- 现状：Outbox 串行/流水线/批冲刷三份失败处理；Inbox 单条/批量两套；Saga 单条/批量两套。
- 目标：`OutboxDelivery` 单一实现（窗口与串行只是 `window=1` 的退化），失败处理、退避、死信、标记只在一条路径；`InboxClaim` 与 `SagaLease` 同构。
- 收益：F3 家族消除；P1-2 只需改一处；P2-18/P2-23 的原子性分叉一次对齐。
- 成本：`OutboxBatchProcessor` 864 行重构，风险最高的一项。
- 风险：行为回归。必须先用特性开关灰度。
- 验证：现有 38 文件 Transactions 测试 + `--delivery` 车道（10ms RTT 真库）前后对比。

#### L1-6 租约与状态所有权

- 现状：P1-3、P1-5、P1-9；`CloneForLease` 浅拷贝共享容器。
- 目标：状态对象不可变，租约令牌（Version/Fence）随每次写入返回；中断条目与超时扫描只持 `sagaId`，操作时重新读取；handler 的 scope 生命周期与执行绑定。
- 收益：F5 家族消除；补偿终态不丢失。
- 成本：`Saga<TState>` 与 `SagaState` 改造面大，需 Major 版本窗口。
- 风险：公共 API 破坏性变更。建议与 v6 合并。
- 验证：Saga 全量测试 + 新增"重试耗尽后终态落库"与"中断恢复跨租约"两组用例。

#### L1-7 配置入口统一

- 现状：P1-12、P2-24、P2-33；SQLite 两个入口默认不同，MySQL 单主机有优化/多主机没有。
- 目标：每栈一个 `PalStoreBuilder`（连接串、方言能力、PRAGMA、会话优化、外键、时间编码）产出 `DbConnection` 工厂；所有入口走同一 builder，默认值单一来源。
- 收益：F7 家族消除；"换入口行为变"消失。
- 成本：Dapper/EF/PalORM 各 1 个扩展文件重写。
- 验证：入口矩阵测试（3 栈 × 3 方言 × 2 入口）断言连接串与外键状态一致。

### 5.3 L2 路径级（有量具支撑的热点）

| 编号 | 目标 | 机制 | 现状证据 | 验证 | 放弃条件 |
|---|---|---|---|---|---|
| L2-1 | Outbox 默认不因单条挂起停摆 | Auto 模式默认 `PublishTimeout = min(Lease/3, 30s)` | P1-2 | 注入永不完成的 broker，断言 tick 在超时内返回并进入退避 | 若超时导致重复投递率 > 1%，回退为 opt-in |
| L2-2 | 每消息确认分配归零 | L1-1 + ack 池化（结构体或 `ArrayPool`） | P3 每消息 TCS/TPO/CTS | 分配断言 ≤ 1 对象/消息；真 broker 吞吐对比 | 若池化引入竞态（变异测试漏检），保留对象化 |
| L2-3 | PalORM 栈与 Dapper 栈差距收敛 | 五步：①6 个 Store 换 PalORM 的 1–4 参强类型重载（OPT-9，零 `object?[]`、PG 零装箱、参数池）；②批量与 `LIMIT` 固定分块并参数化，让形状缓存命中；③MySQL 单事件追加 3 往返降到 1；④幂等过期回收 4 往返降到 1（`RETURNING`）；⑤会话池（既有实测负收益，维持默认 false） | 既有基线 16.485 ms vs 665.4 μs | 真库同夹具前后对比；目标降到 3× 内 | 若差距主因在 PalORM 库内部且无公开配置项，登记为第三方约束并停止 |
| L2-4 | EventLog append 不因水位多一次往返 | 实例内 `volatile long _advancedWatermark`，仅前进时发 UPSERT；批内取一次 now | P2-26、P1-1 | 单事件 append 往返数从 2 降到 1（源码级语句计数）+ 真库前后 | 若多实例要求"每次必推进"，改为可配置 |
| L2-5 | 变长 IN 固定模板 | SQLite `json_each(@ids)`；MySQL 派生表；PG 已用 `= ANY`/`unnest` | P2-22 | 三方言语句数不变、计划复用（`pg_stat_statements` / `performance_schema` 计数） | 若 SQLite `json_each` 在 400 行时慢于多行 VALUES，保留现状 |
| L2-6 | EF 每次 SaveChanges 只检测一次 | 拦截器内 `AutoDetectChangesEnabled=false` 包裹，`DetectChanges` 显式一次 | P2-27 | BDN 对比 SaveChanges 耗时与分配；EF 日志断言检测次数 | 若关闭自动检测导致漏检（测试红），保留双检 |
| L2-7 | SSE live 路径 drain 已到达项 | 单次唤醒后批量取走并统一 flush | P1-14 | 1000 run × 50 项/秒 的 flush 次数（计数指标）从 5 万降到接近 wake 次数 | 若延迟 P99 上升 > 5%，保留逐项 flush |
| L2-8 | StreamRun 内存有字节预算 | `MaxBufferedBytesPerRun` + 进程总预算 | P1-20 | 大项流（10 KB/项）压测，RSS 上界符合预算 | 若字节统计开销进入热路径（> 3%），改抽样估算 |
| L2-9 | TLS 池重入有机械防线 | 线程内深度计数，> 0 走非池化或抛错 | P1-21 | 嵌套序列化变异用例（旧码产出截断 JSON 应红） | 无（正确性） |
| L2-10 | CQRS 每请求不重组行为数组 | 冻结期把行为数组缓存进 `HandlerEntry` | P2-16 | 无行为/3 行为两档分配对比 | 若行为支持运行时热插拔，保留解析 |
| L2-11 | 幂等完成路径零拷贝 | `IdempotencyRecord` 接管数组所有权（内部构造），EF 值转换不 `ToArray` | 2 次整载荷拷贝 | 100 KB 响应分配的 LoH 计数 | 若所有权语义影响公共 API，加 internal 构造 |
| L2-12 | Saga 批量新建不退化 2N | `SaveManyAsync` 按 `Version == 0` 分流为批量 INSERT | P2-19 | 批量创建 100 个 Saga 的语句数从 200 降到 2 | 若 INSERT 冲突分类需要逐行结果，分批返回 |
| L2-13 | 消除多语句依赖 | Inbox 首插与 EventLog 大块回落改为单语句或走字符串键绕行（与 Outbox 现有方案对齐）；补 MySQL 真库首插断言 | P1-25、P1-26 | MySQL 容器跑 `PalOrmInboxMultiDialectTests`，断言首插返回非 null 且消息被投递 | 无（正确性） |

### 5.4 L3 验证级

| 编号 | 目标 | 机制 | 门禁形态 |
|---|---|---|---|
| L3-1 | 真 broker 端到端量具 | 新增 `--broker` 车道：wslc Kafka/Rabbit + 真库，量 `Publish N / Consume N / Outbox→Broker→Inbox` 吞吐与 p50/p99 延迟；InMemory 替身保留作趋势对照 | 手动 + 夜间；结果写 `performance.md` |
| L3-2 | 内存/资源预算门禁 | StreamRun 字节预算、TLS 池上限、InMemory store 容量纳入 `--smoke` 或独立探针；超限 exit 1 | 每提交（轻量项）+ 夜间（重项） |
| L3-3 | 跨栈一致性测试 | 同一语义在三栈跑同一断言：SQLite 时间格式、EventLog 原子性、Inbox 批量失败语义、Saga 补偿终态、水位可见性 | 每提交 |
| L3-4 | 并发正确性探针 | 水位双写者、Rabbit 聚合确认、Saga 中断跨租约、流双附着 | 每提交（关键路径）+ 变异探针 |

---

## 6. 实施路线

| 阶段 | 内容 | 依赖 | 验收 |
|---|---|---|---|
| A 止血 | P0-1 近似档声明与精确档设计、P1-1、P1-2、P1-3、P1-4、P1-11、P1-12、P1-13、P1-21、P1-23、P1-24、P1-25、P1-26、P1-27、P1-28、P2-29 | 无 | 每条有锁定测试（修复前红、修复后绿）；`gate-audit` 全绿 |
| B 结构 | L1-1、L1-3、L1-7、L2-4、L2-9 | A | 家族 F4/F6/F7 实例归零；三方言真库回归 |
| C 管线 | L1-2、L1-5、L1-6、L2-1、L2-12 | B | F2/F3/F5 实例归零；`--delivery` 车道前后对比 |
| D 路径 | L2-2、L2-3、L2-5、L2-6、L2-7、L2-8、L2-10、L2-11 | B/C | 每项有量具前后数字；无数字的项不合并 |
| E 验证 | L3-1 至 L3-4 | A 起并行 | 真 broker 车道出数；一致性测试进 CI |

顺序原则：A 阶段只做正确性，不夹带性能；B 阶段先立结构再迁实现；C 阶段风险最高，必须灰度开关；D 阶段没有量具不立项。

---

## 7. 与既有台账的对照与呈报

以下项与 `.ai/perf-ledger.md` 或既有 ADR 存在直接冲突，按项目规则呈报裁决，不擅自推翻。

| 项 | 既有结论 | 本轮证据 | 建议 |
|---|---|---|---|
| EventLog 水位语义 | ADR-042 判定 `max` 公式"精确，无漏读" | ADR 自身否决 `min-1` 的反例同样击穿 `max`；两分片独立复现 | **修订 ADR-042**，把 `max` 降级为近似档，精确档按 L1-4 重新设计 |
| 流式读 flush 批量化 | 台账表 2 已裁决不做（SSE 实时语义承重墙） | P1-14 合并不是降频，是合并"同一唤醒周期内已到达项"，不引入额外延迟 | 请求重新裁决：区分"跨周期聚合"（仍不做）与"周期内 drain"（建议做） |
| runtime-async + ConfigureAwait | 台账 #55 已实测结案，保留全层 CA | 未发现新证据 | 维持 |
| Dapper 三驱动 PrivateAssets | 已正确 | 复核确认 | 维持 |
| `OutboxOptions.MaxRetryDelay` 零消费者 | 已知（R16 勘正） | 复核确认，属公共 API 保留 | 维持，但方案里不把它当配置项用 |
| DI 注册 O(N²) | 台账表 2 裁决不做（一次性启动成本） | 复核确认量级为毫秒级 | 维持，L2-10 只处理每请求的行为数组 |
| 流式读端点固定段再压 | 台账表 2 裁决不做 | 无新证据 | 维持 |

---

## 8. 风险与回滚

| 风险 | 触发 | 处置 |
|---|---|---|
| L1-5 管线重构引入行为回归 | Outbox 三份实现合并 | 特性开关 + `--delivery` 车道前后对比 + 现有 38 文件测试；失败回滚到旧路径 |
| L1-4 精确档多一次往返 | Strict 模式打开 | 开关默认关；性能数字只在打开时承担 |
| L1-1 确认状态机竞态 | CAS 推进错误 | 变异探针（无条件置位应红）；真 broker 双结算用例 |
| L1-3 模板合并改变 SQL | 方言回归 | 逐语句真库回归 + SQL 文本快照人工签字 |
| L1-6 破坏公共 API | 状态对象不可变化 | 与 v6 Major 合并；v5 内只做内部 fencing |

---

## 9. 未覆盖与后续

- `src/PalDDD.PalORM*` 与 `src/PalDDD.Dapper.PostgreSql` 的分片发现已并入（见 §10 整合说明）。
- 未经真库/真 broker 运行验证的缺陷（P0-1 的多写者时序、P1-25 的 MySQL 首插、P1-26 的 >4000 事件）标 `[推断]`，实施前先跑对应探针。
- `samples/`、`scripts/` 未做全量通读（本轮聚焦 `src/`）。
- `test/` 只做规模与覆盖形态统计（62,161 行 / 13 项目），未逐断言审计。
- 未经实测的量化项均标 `[推断]`，实施前先补量具。

---

## 10. PalORM 栈与 PG 分片的整合说明

`src/PalDDD.PalORM*` 与 `src/PalDDD.Dapper.PostgreSql`（39 文件 9,077 行）的分片发现已并入正文：

- 水位与提交后异常：并入 P0-1、P1-1（第三个独立分片同源确认），新增 P1-28（副本读）。
- 批量标记回滚漏列与 UTC 归一：新增 P1-24、P1-27。
- 多语句依赖：新增 P1-25、P1-26 与家族 F9、方案 L2-13。
- 性能入口：新增 P2-37 至 P2-45，并重写方案 L2-3（强类型重载、固定分块、往返收敛）。
- 待验证项：MySQL 容器首插断言（P1-25）、`PgNotificationListener` 的 AOT 安全性（建议纳入 `aot-verify` 车道）。

原分片报告另外给出 provider 能力矩阵（13 项），其中 10 项在四方言间不一致，该矩阵应作为 L1-3 的输入规格，不再单列文档。

