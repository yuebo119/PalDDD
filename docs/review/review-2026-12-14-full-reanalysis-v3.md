# Pal.DDD 优化方案（2026-12-14，最终版）

> 输入：`src/` 全部 57,209 行 / 38 个项目，7 个独立分片逐文件通读，主代理对 P0/P1 逐条复读源码复核。
> 证据等级：`[事实]` 代码可直接证实；`[推断]` 需实测确认，附验证方法。
> 判定口径：只认代码行为与可执行证据，不采信注释与 ADR 中的既有论断。
> 裁决标签：`必修`（不改就是缺陷）/ `值得`（有明确收益）/ `仅文档`（代码改动风险高于收益）/ `延后`（价值真实但依赖未到）/ `放弃`（实测证伪或收益为零）。

---

## 1. 结论摘要

| 类别 | 数量 |
|---|---:|
| 必修 | 11 |
| 值得 | 6 |
| 可选 | 2 |
| 仅文档 | 3 |
| 延后 | 12 |
| 放弃 | 8 |

### 1.1 本轮再验证记录

前两版已有逐项论证。本轮对尚未亲自验证的四项做了执行性验证，其中一项被证伪、一项被降级：

| 项 | 验证方式 | 结果 |
|---|---|---|
| OutboxHealth 可选构造参数 | `dotnet run` 探针：`ActivatorUtilities.CreateInstance` 对 `C(IFoo? store = null)` 且 `IFoo` 未注册 | **证伪**：输出 `OK: store=null`，即默认值被消费，不抛异常。原结论"抛出 suitable constructor could not be located"不成立，该项删除 |
| EF SQLite 租约回读无 `LIMIT` | 读 `SqliteOutboxDbContext.cs:127-136` | **降级**：注释明确写出"同 owner 同 until 的两次租约会互相可见（姊妹栈已接受语义）"，属已知并接受的取舍，不是遗漏。生产触发条件近乎为零（`until` 为微秒精度时间戳）。从必修降为值得 |
| Saga 补偿后的异常路径 | 读 `Saga.cs:616-639` 与 `SagaCompensation.cs:155-169` | **确认且更严重**：补偿全部成功时 `RunAsync` 只把状态置为 `Compensated` 并返回，随后 `RunRetryLaneAsync` **仍然 `throw new AggregateException`**（`:637`）。所以不只是"补偿失败时丢终态"，补偿成功时也丢。修复点在 `ExecuteLeasedAsync` 的异常路径保存 `leased` |
| AOT 门禁顺序 | 读 `ServiceRegistration.cs:209-215` | **确认**：`ThrowIfAotNotSupported()` 在 `if (!services.Any(IsTimeoutBehavior))` 之前；管道版本在之后 |
| 框架内部是否有嵌套序列化调用点 | 扫描全部自定义 `JsonConverter` | 只有 `Core.SourceGen/IdentityGenerator.cs` 生成的 Id 类型 converter，不回调 `Serialize`。2.6 的可达性完全取决于用户自定义 converter |
| 值得项再收缩 | 逐项复核原「值得 9 项」 | 2 项降为可选（Outbox 窗口兜底：后果是重复投递不是丢数据；EF 单次检测：收益随实体数变化），1 项并入相邻项（StreamRun 三处小修随字节预算与 SSE 预算同批），余 6 项 |

### 1.2 实施状态（2026-12-14）

已实施并通过四项目全量验证（Transactions 340、Integration 580、DI 201、PalORM 206；合计 1,251 通过 / 76 跳过 / 0 失败）：

| 项 | 状态 | 锁定测试 |
|---|---|---|
| 2.1 水位 | 已完成独立令牌与失败降级；本地缓存与精确档未做 | ADR-042 勘正段 |
| 2.2 Saga 终态 | 已完成 | `ExecuteLeased_RetriesExhausted_SavesCompensatedStateAndReleasesLease`（变异红） |
| 2.3 回滚可调度性 | 已完成（Dapper + PalORM） | `Dapper_PartialHit_RollsBackWholeBatchAndReturnsZero` 加强（变异红） |
| 2.4 MySQL 引号 | 已完成 | MySQL 真库用例（CI Testcontainers） |
| 2.5 SQLite 外键 | 已完成 | `DapperSqliteConnectionTests`（变异红） |
| 2.8 PalORM UTC | 已完成 | PalORM 全量 |
| 2.9 PG NULLS FIRST | 已完成 | 公共 API 快照更新（两个 const 值） |
| 2.10 AOT 门禁 | 已完成 | DI 201/201 |
| 值得 5 SSE 取消宽限 | 已完成：心跳路径挂起项与 Dispose 加 5 秒宽限；无心跳路径不加（破坏零开销契约，改为文档声明 handler 必须响应 ct） | `MapStreamQuery_KeepAlive_HandlerIgnoresCancellation_EndsWithinGrace`（变异红，20s 超时） |
| 值得 1 Rabbit 聚合 | 已完成：消费通道未显式配置时固定并发 1，聚合判据读生效值 | Messaging.Tests 66/66 + Integration 580 |
| 值得 2 Kafka 结算 | 已完成：确认命令失败置异常而非 TrySetResult | 同上（真 broker 语义由 CI Testcontainers 覆盖） |
| 值得 6 租约回读 | **撤销** | `LeasePending_SameTickTwoBatches_SecondReadbackIncludesFirstBatch` 锁定既有契约（第二次回读含第一批），加 Take 会使该测试红。该项需行为变更决策，本轮不做 |

2.6 TLS 重入、2.7 中断接口、2.11 Rabbit 保守声明已完成（提交 a2d4edd）；值得 3-5 未实施。

**值得 3 的技术修正（2026-12-14）**：`StreamRun<TItem>` 缓冲存的是对象引用，泛型代码无法得知每项占用字节——「按字节预算」需要调用方提供 `Func<TItem,int>` 估计函数，默认无法启用（默认不启用等于没做）。降级为：可选 `itemSizeEstimator` + 文档给出「项数 × 平均项大小 ≤ 目标内存 / 并发 run」的配置公式。值得 5（普通 SSE 时长 + 条数预算）不受影响，仍可做。

三条被实测推翻的既有判断，作为"不做"的依据：

1. **MySQL Inbox 首插静默不投递：证伪。** CI 最近 5 次 build-and-test 均为 `16/16 projects passed，failed=0，skipped=0`，Testcontainers 真实启动 MySQL，`PalOrmInboxMultiDialectTests.Inbox_MySql_TryStartProcessing_FirstAttempt` 断言返回非 null 且通过。`OutboxMessageRow.cs:35-39` 记录的是 PalORM 生成代码的多语句形态，手写 `Session.ScalarAsync` 不受影响。
2. **CQRS 每请求行为数组：收益为零。** 实测 MS DI 的 `GetServices<T>()` 与 `as T[]` 转型均为 **0.00 B/op**（空集合与非空集合都是 0），`foreach` 走接口枚举器才 32 B/op，而 `MaterializeBehaviors` 已用数组转型绕开枚举器。
3. **SSE live drain：收益为零。** LLM token 间隔 20–50 ms 远大于 `_signal` 唤醒延迟，每个唤醒周期只有 1 项，drain 循环里 `take` 恒为 1；批量产出场景已由 64 帧/16 KB 分段 flush 覆盖。

另有一项需要降低确信度：**EventLog MySQL 单次 >4000 事件回落逐条**（`PalOrmEventLog.cs:152-164`）机制成立，但 PalORM 生成路径与手写路径的差异未实证，且属极端场景。转延后，用真库探针决定。

---

## 2. 必修 11 项

每一项都是"不改就是缺陷"。每项给缺陷事实、影响、改法与验收。

### 2.1 EventLog 提交水位三件套

**缺陷事实** [事实]：`DapperEventLog.cs:97`、`EventLogDbContext.cs:127`、`PalOrmEventLog.cs:118` 在 append 完成后调用 `AdvanceWatermarkAsync(result.LastGlobalPosition, cancellationToken)`，水位 SQL 是 `GREATEST(watermark, excluded.watermark)`，读侧只返回 `global_position <= watermark` 的行。

**为什么错**：ADR-042 声称水位是"全部可见前缀的终点"，但取"最大已提交位置"无法区分"低号在途"与"低号是回滚间隙"。反例：写者 A 取号 100–109 未提交，写者 B 取号 110–119 先提交，水位被推到 119；读者读到 110–119 并把游标推到 119；A 提交后 100–109 小于游标，永久漏读。ADR 否决 `min-1` 公式时描述的反例，同样击穿它自己采纳的 `max`。

**为什么没被发现**：三栈各有一组水位测试（`EventLogWatermarkTests.cs` 5 例、`EventLogWatermarkEfTests.cs`、`PalOrmEventLogWatermarkTests.cs`），全部是单写者顺序用例，没有任何并发双写者乱序提交用例。

**影响面** [事实]：`src/` 内 `ReadAllAsync` 零调用方，影响面是按 `GlobalPosition` 续读的外部使用者。定级为必修的理由是公开承诺与实现相反，且失效形态是静默数据丢失。

**改法**：
1. ADR-042 增加勘正段，把 `max` 公式从"精确"降为"已声明近似"，补上述反例，给出精确档（在途号段登记）的设计与立项条件。
2. 水位推进使用 `CancellationToken.None`，失败只记 `watermark_skipped`，不影响 append 的成功语义。当前用请求令牌，取消窗口会把已提交的写入报成失败，调用方重试撞唯一索引。
3. 实例内 `volatile long` 缓存已推进位置，仅前进时发 UPSERT。单事件 append 从 2 条语句降到 1 条（远程 PG 基线 917 μs 中 RTT 约占一半）。

**验收**：ADR 含反例段；ct 取消后 append 仍成功；语句计数从 2 降到 1；交错探针在近似档下按文档预期漏读（证明声明与行为一致）。

### 2.2 Saga 异常路径保存补偿终态并释放租约

**缺陷事实** [事实]：`Saga.cs:361-379` 的 `ExecuteLeasedAsync` 用 `release` 标志控制租约释放，只有 `SaveChangesAsync` 成功才置 true。`ProcessEventAsync` 在重试耗尽时抛 `AggregateException`，而 `SagaCompensation.cs:161-169` 已在内存把 `Status` 改为 `Compensated` / `CompensationFailed`。

**影响**：库里仍是旧的 Active 状态与旧 Version，租约到期后事件重投、整条流程重放，补偿副作用重复执行；补偿结果凭空丢失。`ExecuteLeasedAsync` 在 `src/` 内零调用方，但它是 v5 推荐的多实例入口（ADR-041），公开承诺必须兑现。

**改法**：`finally` 中按内存状态保存终态（`CancellationToken.None`），保存失败只记指标；租约释放与保存解耦，保存失败也释放。

**验收**：新用例断言重试耗尽后库里 `Status == CompensationFailed` 且租约列为空；变异探针去掉保存应红。

### 2.3 批量标记回滚补 `next_attempt_at`

**缺陷事实** [事实]：Dapper 的 `SqlTemplates.cs:92` 与 PalORM 的 `PalOrmOutboxStore.cs:559` 回滚 SQL 都是 `SET status = Pending, processed_at = NULL`，而标记 SQL 在 `:83` / `:499` 把 `next_attempt_at` 置为 NULL。领取谓词是 `next_attempt_at <= now`，SQL 的 `NULL <= now` 恒为假。

**影响**：部分命中（本批某些行被他人标记、retry_count 变化、租约被抢）时，回滚后的行既不被 `GetPending` 也不被租约选中，永久滞留，只能人工修库。EF 栈没有此问题（部分命中不回滚）。

**为什么没被发现**：`OutboxBatchMarkPartialHitTests.Dapper_PartialHit_RollsBackWholeBatchAndReturnsZero` 只断言 `total == 0`、内存与 DB 的 `status`，没有断言 `next_attempt_at` 或后续可领取。

**改法**：两条回滚 SQL 补 `next_attempt_at = 当前时间`；测试断言从"status 列"加强为"下一轮 `GetPending` 能取到全批"。

**验收**：加强后的测试在旧码上红、新码绿。

### 2.4 MySQL 下 Saga 定向租约的 SQL 引号

**缺陷事实** [事实]：`SagaStateDbContext.cs:579,599` 两处 `ResolveLeaseIdentifiers(mySql: false)` 硬编码，`mySql=false` 时用双引号（SQLite/PG 风格）。同文件其他租约路径都按方言选引号。

**影响**：MySQL 默认 `sql_mode` 不含 `ANSI_QUOTES`，双引号是字符串字面量，`UPDATE "SagaStates" SET ...` 语法错误。MySQL 用户调用 `Saga.ExecuteLeasedAsync`（强制要求 `ISagaSingleLeaseStore`）必然失败。

**改法**：按 provider 选引号。

**验收**：MySQL 真库跑 `ExecuteLeasedAsync` 成功。

### 2.5 Dapper 的 SQLite 入口启用外键

**缺陷事实** [事实]：`DapperServiceCollectionExtensions.cs:104-107` 的 `AddPalDapperTransactions(DapperDbType.Sqlite, ...)` 直接 `new SqliteConnection(原始串)`；`SqliteServiceCollectionExtensions.cs:64-67` 的 `AddPalSqlite` 显式 `ForeignKeys = true`。Microsoft.Data.Sqlite 默认外键关闭。

**影响**：走不同入口行为相反，孤儿行与删除父行不报错，跨入口测试通过而生产数据损坏。

**改法**：统一走 `SqliteConnectionStringBuilder`，外键默认开。

**验收**：两个入口的连接串一致，孤儿行插入被拒。

### 2.6 序列化与压缩的 TLS 池重入防线

**缺陷事实** [事实]：`JsonMessageSerializer.cs:312-341` 入口执行 `bufferWriter.Clear()` 与 `writer.Reset(bufferWriter)`，池是 `static [ThreadStatic]`，挂线程不挂实例。同类池还有 `JsonLinesEventStream.cs:68-90`、`DecompressBufferPool.cs:25-42`、`SystemCompressor.cs:150-201`、`KafkaBroker.cs:59-60`。注释已声明"非重入安全"，但没有机械防线。

**影响**：自定义 `JsonConverter.Write` 内同线程回调 `Serialize` 会清空外层缓冲并重置 writer，外层已写字节被丢弃，产出截断 JSON 写入 Outbox，无日志无指标，只在消费端报 `JsonException`。

**改法**：线程内深度计数（`[ThreadStatic] int _depth`），`>0` 时走非池化路径或抛 `InvalidOperationException`。

**验收**：嵌套 converter 用例在旧码上产出截断 JSON（红），新码显式失败或正确。

### 2.7 中断注册提到接口

**缺陷事实** [事实]：`Saga.cs:853-865` 用 `if (SagaManager is DefaultSagaManager defaultManager)` 特判，`RegisterInterrupted` 是 `DefaultSagaManager` 的 internal 成员，`ISagaManager` 上无对应方法。v5.0 已把 `ISagaManager` 公开化并承诺外部可实现。

**影响**：注入自定义 `ISagaManager` 的宿主，`InterruptStep` 全部失效，中断 Saga 静默滞留；`ResumeAsync` 永远抛"无已注册条目"。

**改法**：接口增加 `RegisterInterrupted`（DIM 空默认实现，不破坏现有实现者），删除类型模式匹配。

**验收**：自定义 manager 实现通过；Default 路径不变。

### 2.8 PalORM 批量标记 UTC 归一

**缺陷事实** [事实]：`PalOrmOutboxStore.cs:500` 批量路径直绑 `processedAt`，同文件单条路径 `:288` 用 `processedAt.ToUniversalTime()`。

**影响**：SQLite 文本时间列混入非零偏移，字符串序不等于时间序；Retention 的 `processed_at < cutoff` 比较失真。

**改法**：批量路径复用单条路径的时间编码。

**验收**：非零偏移入参写入后，Retention cutoff 比较正确。

### 2.9 PG Outbox 排序补 `NULLS FIRST`

**缺陷事实** [事实]：`SqlTemplates.cs:177-181`、`:219-220` 的 Outbox 排序是 `ORDER BY next_attempt_at, created_at`，而 PG 的 ASC 默认 `NULLS LAST`；同文件 Saga 的 PG 变体在 `:400-401`、`:448-449` 已显式 `NULLS FIRST`。SQLite/MySQL 的 ASC 天然 NULL 最前。

**影响**：PG 上 `next_attempt_at IS NULL` 的存量行在满批时被非 NULL 行永久挤出，消息饥饿。

**改法**：两处补 `NULLS FIRST`。

**验收**：`next_attempt_at IS NULL` 的行在满批时仍被选中。

### 2.10 AOT 门禁顺序对齐

**缺陷事实** [事实]：`ServiceRegistration.cs:209-215` 的 `ThrowIfAotNotSupported()` 在互斥检查之前执行；管道版本（`:128-134`）已按 v25 C4 把门禁移到互斥检查之后。

**影响**：AOT 应用已为全部请求类型注册闭合超时行为后，再调开放重载（常见的公共注册代码）仍抛 `NotSupportedException`，被无谓拒绝启动。

**改法**：门禁移到互斥检查之后。

**验收**：已闭合注册后再调开放重载不抛。

### 2.11 Rabbit 外部注入路径保守声明

**缺陷事实** [事实]：`RabbitMqBroker.cs:96-130` 的构造函数在 `:112` 无条件 `SupportsConcurrentPublish = true`，而 `PublishAsync` 使用 `mandatory: true`，只有 channel 启用 publisher confirms 时路由失败才会抛 `PublishException`。构造函数注释已声明前置条件，并说明 `IChannel` 不提供该启用状态的公开探测成员（`PublisherConfirmationsEnabled` 是 `CreateChannelOptions` 的字段，不是 `IChannel` 的属性）。

**影响**：使用公开构造函数注入自建 channel 且未配 `publisherConfirmationsEnabled + publisherConfirmationTrackingEnabled` 的应用，路由失败的消息被 Outbox 标记 Processed，实际未入任何队列，100% 静默丢失。

**改法**：构造函数新增 `publisherConfirmsAssumed` 参数（默认 false），`SupportsConcurrentPublish` 随之为 false；`CreateAsync` 工厂（`CreateChannelOptions(publisherConfirmationsEnabled: true)`）传 true。不做探测，因为不可行。

**验收**：工厂路径 `SupportsConcurrentPublish == true`；外部注入默认 false；文档同步。

---

## 3. 值得 6 项

有明确收益或已证实风险，但需要先量或成本略高。

| # | 项 | 改法 | 前置量具 | 验收 / 放弃条件 |
|---|---|---|---|---|
| 1 | Rabbit 聚合判据读实际并发 | `CanAggregateBatchAck` 改为读生效值；无法得知时按 1 处理并显式传 1。现状 `consumerDispatchConcurrency` 为 null 时通道继承 `ConnectionFactory` 值（RabbitMQ.Client 7.3.0 XML 原文），宿主把 factory 设为 8 时判据仍返回 true，`multiple:true` 会一并确认仍在并发 handler 中的消息，被吞掉的消息无法重投 | 无 | factory 并发设 8 后返回 false |
| 2 | Kafka 结算失败不再静默 | `TrySetException` 替代 `TrySetResult`；文档与代码对齐（四参订阅已强制 `EnableAutoOffsetStore=false`，而 `IMessageAck` 文档仍称调用方需自行设置） | 无 | `StoreOffset` 失败时 `AcknowledgeAsync` 抛；CHANGELOG 记行为变更 |
| 3 | StreamRun 字节预算 + 门禁 | `MaxBufferedBytesPerRun`（默认 256 KB）与进程总预算；预算项进 `--smoke` 或独立探针，超限 exit 1。现状 `MaxBufferedItems = 1024` 按条计数，1000 run × 1024 项常驻，大项流无上界 | 无 | 10 KB/项 × 100 项：RSS 增长符合预算，超出项置 gap |
| 4 | 普通 SSE 预算 | 抽 `StreamBudget`（时长 + 条数），普通与 detached 两条路径共用。现状普通端点无预算，handler 不响应取消时请求永久挂起 | 无 | 不响应取消的 handler 在 `MaxRunDuration` 内被强制结束 |
| 5 | PalORM 差距重测 | 跑 `--persist-pg` / `--persist-mysql` 取新基线 | 必须 | 已知 2026-10-08 基线 PG `Outbox_GetPending_Batch100`：PalORM 16.485 ms vs Dapper 665.4 μs（24.8×），夹具确认会话复用、不含建连，但当时 PalORM 6.x，现 7.6.0。差距 <5× 关闭；>10× 才进入"强类型重载"第一步 |
| 6 | 租约回读补批上限 | `SqliteOutboxDbContext.cs:132-136` 与 `PalOrmOutboxStore.cs:192-195` 两处加 `Take/LIMIT batchSize`。注释已声明"同 owner 同 until 两次租约互相可见"是接受的语义，`until` 为微秒精度，生产触发条件近乎为零，故不列必修 | 无 | 同 owner 同 tick 双租约时单次返回不超过 `batchSize` |

第 3、4 项共用 `StreamBudget` 与同一批文件。原"StreamRun 三处小修"（终态释放 `_budgetTimer`、`Cancel` 判据改 `owner is not null && !Equals`、`Dispose` 先置终态）随这两项同批完成，不单列。

### 3.1 可选 2 项（本轮已关闭或保持条件）

| 项 | 本轮结论 | 依据 |
|---|---|---|
| Outbox 窗口兜底超时 | **关闭** | 实现需要把最老在途发布任务替换为 faulted Task 再走失败分支，改动 `HandleOutcomeAsync` 语义；而 `OutboxOptions.PublishTimeout` 已是 opt-in 选项，生产部署直接设置即可覆盖同一故障。默认兜底会把正常慢发布误判失败，风险大于收益。建议：生产环境设置 `PublishTimeout`（小于 `LeaseDuration` 的三分之一） |
| EF 拦截器单次检测 | **保持条件** | `ChangeTracker.Entries<T>()` 在自动检测开启时会确实再跑一次全量检测，但收益随跟踪实体数变化。需先测检测次数与 `SaveChanges` 耗时，下降 <5% 按项目纪律不做；本会话未建该基线 |

**收尾结论**：代码工作到此为止。可选项的风险收益比与「没有基线不合并」纪律都不支持继续改；剩余 12 项延后项各带复活条件。

## 4. 仅文档 3 项

不做代码，但必须留约束，否则同一问题会被下一轮审计重新提出。

| # | 内容 | 落点 |
|---|---|---|
| 1 | SQLite 时间列跨栈约束：Dapper 写 `"O"`（带 `T`），EF/PalORM 写驱动原生空格格式；SQLite 按字符串比较，两格式字典序不等于时间序。跨栈共表必须统一编码，附迁移说明。**不做代码改动**：改 Dapper 参数会让新旧数据在同一列混两种格式，比现状更糟 | `docs/pitfalls.md` + `docs/conventions.md` 持久化节 |
| 2 | EventLog 单次追加上限：MySQL 超过 4000 事件需调用方分批；带转换器的主键会触发 PalORM 多语句形态 | `docs/usage.md` + API XML 注释 |
| 3 | 本地无 Docker 时 112 个 Testcontainers 用例被 Skip；本地验证必须用 wslc 或 Docker，CI 已覆盖真库 | `docs/testing.md` |

---

## 5. 明确不做（附理由与复活条件）

| 项 | 理由 | 复活条件 |
|---|---|---|
| 全量 `IDialect` 策略对象 | 无第四方言需求，6 Store + 2 模板文件的回归面大于收益。降级为两个单点：时间编码单一来源、标识符转义单一函数 | 新增第四方言，或方言分叉缺陷再增 2 条 |
| 消息管线全量单一化（864 行） | 风险高于收益。只合并 Outbox 三份失败处理（约 150 行，同文件，回归面可控） | 同样的失败处理出现第 4 份分叉 |
| 配置入口 builder | 形态不是收益。只修两个默认值（2.5、2.8） | 入口矩阵再出现第 3 个默认值分叉 |
| 能力接口参数化（8 个 `I*Store` + 10 处 `is` 判定） | 纯维护性，动公共接口 | v6 Major 窗口 |
| CQRS 行为数组缓存 | 实测 0.00 B/op | 更换第三方容器 |
| SSE live drain | token 间隔远大于唤醒延迟，drain 恒为 1 项 | 出现单次产出多项的流形态 |
| 变长 IN 固定模板（`json_each` / 派生表） | 无实测收益，SQLite prepare 成本低 | 真库实测 planning 占比 >10% |
| ack 对象池化 | 性能收益 <1%（每消息约 220 B 分配，10k msg/s 即 2.2 MB/s） | 真 broker 量具证明结算路径占 CPU >10% |

---

## 6. 延后 12 项

| 项 | 延后理由 | 前置条件 |
|---|---|---|
| Saga 状态所有权不可变（中断闭包捕获旧实例与租约 successor 不兼容） | 破坏公共 API | v6 Major |
| TimeoutBehavior scope 生命周期（超时放弃的 handler 仍在后台持 scoped 依赖） | 需要生命周期模型变更 | v6 |
| Dapper 取消能力（SQL 执行层无 ct，批量认领显式丢弃） | 全局 timeout 副作用大 | 测量证明连接被长期占用 |
| 两阶段补偿改真事务（Dapper 标记后回滚前崩溃丢消息） | 2.3 已覆盖主要路径 | 崩溃窗口造成实际丢失 |
| EventLog MySQL >4000 回落逐条 | 极端场景，机制未实证 | 出现单次 >4000 的实际用例 |
| 幂等完成路径两次整载荷拷贝 | 仅大响应有意义 | 出现 >32 KB 响应用例 |
| Saga 批量新建 2N 往返 | 非主流用法 | 批量创建场景出现 |
| 投影续读在 SQLite/MySQL 退化为全表聚合 | 仅百万事件回放 | 回放启动成本成为可观测瓶颈 |
| 真 broker 端到端量具 | 当前没有待验证的 broker 优化 | 第 1 项或 ack 池化要证明收益时 |
| 本地真库车道 | CI 已覆盖真库，属开发体验 | 本地开发效率成为瓶颈 |
| 流水线 SLO / 预算细化 | 无数据 | 第 4 项门禁上线后 |
| 第四方言支持 | 无需求 | 出现明确需求 |

---

## 7. 执行顺序

```
第 1 批（正确性，1 天）：2.1、2.2、2.3、2.4、2.5、2.8、2.9、2.10、值得 6
   ├─ 2.1 与 2.3 同时产出并发探针（双写者水位、回滚可领取）
   └─ 每项先写红测试，红→绿→变异红

第 2 批（资源与消息，1.5 天）：2.6、2.7、2.11、值得 1、值得 2
   └─ 2.6 与 2.11 涉及序列化/发布路径，改完跑一次 --smoke

第 3 批（流式，1 天）：值得 3、4
   └─ 共用 StreamBudget，一次改完同批文件

第 4 批（量具与决策，1 天）：值得 5
   └─ 先出数字，再决定是否进入"强类型重载"
```

硬约束：

- 第 1 批不夹带性能改动。
- 第 4 批必须先出数字，没有基线不合并。
- 第 3 批改完跑一次 `--stream` 车道。

---

## 8. 验收总表

| 类别 | 项数 | 形态 |
|---|---:|---|
| 锁定测试（修复前红） | 11 | 每项一个用例或断言加强 |
| 并发探针 | 2 | 双写者水位交错、回滚后 `GetPending` 可领取 |
| 分配/计数断言 | 3 | 单事件 append 语句数、EF 检测次数、StreamRun 字节预算 |
| 文档更新 | 6 | ADR 勘正、pitfalls、conventions、usage、testing、CHANGELOG 行为变更 |
| 门禁 | 1 | 内存预算进 `--smoke` 或独立探针 |

---

## 9. 风险与回滚

| 风险 | 处置 |
|---|---|
| 2.1 的水位近似档被理解为放弃正确性 | ADR 同时给出精确档设计与立项条件；API 注释标注近似语义 |
| 2.2 异常路径二次写入失败 | 保存失败只记指标，不覆盖原异常；释放租约放 `finally` |
| 2.3 回滚后立即可重领导致重复消费 | 租约与 fencing 仍在；观察重复率，超过 1% 改为延迟重领 |
| 2.6 重入检测误伤框架内部嵌套 | 上线前扫描框架内是否有嵌套调用点 |
| 2.11 外部注入路径默认保守 | 文档标注；需要并发的调用方显式传参 |
| 可选 2 项无数字就合并 | 硬禁止：没有基线不进入第 4 批 |

---

## 10. 本方案的判断边界

- 所有 `[推断]` 项在实施前必须有探针，探针红才动代码。
- 本文件没有实现任何修复，所有验收标准都是待执行的测试。
- 2.1、2.6、值得 4 会触碰热路径，实施后必须跑一次 `--smoke` 与 `--stream` 车道。
- 11 项必修合计约 3.5 个工作日，全部可在 v5 内完成；`RegisterInterrupted` 与 `publisherConfirmsAssumed` 是新增可选成员，不构成破坏性变更。
