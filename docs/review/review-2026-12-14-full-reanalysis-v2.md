# 方案价值论证与最终优化方案（2026-12-14 v2）

> **后续**：本文件保留逐项论证。收敛后的执行版见 `review-2026-12-14-full-reanalysis-v3.md`（清理 6 项、修正 2 处形态）。

> 输入：`review-2026-12-14-full-reanalysis.md`（v1）的 1 条 P0、28 条 P1、45 条 P2、24 项方案条目。
> 本文件的职责：对 v1 每一项做四问裁决（缺陷是否真实、触发是否可达、修复是否值得、有没有更便宜的等价手段），砍掉不值得的，改写有偏差的，输出一份可直接执行的最终方案。
> 裁决标签：`必修`（正确性，不做就是缺陷）/ `值得`（有量或明确收益）/ `改法`（方向对但形态要变）/ `延后`（价值真实但依赖条件未到）/ `放弃`（v1 过度设计或已被实测证伪）。

---

## 0. 结论摘要

v1 共 74 条缺陷与 24 项方案条目。四问之后：

| 裁决 | 数量 | 说明 |
|---|---:|---|
| 必修 | 19 | 全部是正确性或资源完整性，没有一条是"锦上添花" |
| 值得 | 7 | 有量具或可推导的明确收益，且成本低于 3 个文件 |
| 改法 | 9 | 方向对，但 v1 给的形态成本过高或会引入新风险 |
| 延后 | 12 | 价值真实，但依赖 Major 窗口、量具或外部条件 |
| 放弃 | 8 | v1 的过度设计，其中 2 项已被本轮实测证伪 |

三处 v1 判断被推翻：

1. **P1-25（MySQL Inbox 首插静默不投递）证伪**。CI 最近 5 次运行的 build-and-test 都显示 `16/16 test projects passed（failed=0，skipped=0）`，MySQL/PG 用例经 Testcontainers 真实执行。`PalOrmInboxMultiDialectTests.Inbox_MySql_TryStartProcessing_FirstAttempt` 断言返回非 null，实测通过。Outbox 注释记录的是 PalORM 生成代码的多语句形态，手写 `ScalarAsync` 不受影响。
2. **L2-10（CQRS 每请求行为数组）放弃**。本轮实测：MS DI 的 `GetServices<T>()` 与 `as T[]` 转型都是 **0 B/op**（空集合 0，非空集合 0），`foreach` 走接口枚举器才 32 B/op，而 `MaterializeBehaviors` 已经用数组转型绕开了枚举器。收益为零。
3. **L2-7（SSE live drain）放弃**。live 场景每个唤醒周期只有 1 项：LLM token 间隔 20–50 ms，远大于 `_signal` 的唤醒延迟（微秒级），drain 循环里 `take` 恒为 1。批量产出场景已由 `batch.Count > 1` 的 64 帧/16 KB 分段 flush 覆盖。合并不会减少任何 flush 次数，只会增加代码复杂度。

另有两处需要立即降低确信度：

- **P1-26（EventLog >4000 事件回落）**：机制成立但影响面是极端场景，且 PalORM 生成路径与手写路径的差异未实证。降为 `[推断]`，用真库探针决定，不作为必修。
- **PalORM 24.8× 差距**：那是 2026-10-08 的基线，当时 PalORM 6.x，现在是 7.6.0。基准夹具确认会话是 `GlobalSetup` 建好、`IterationSetup` 复用（`DapperRemoteOutboxBenchmarks.cs:519-571`），差距不含建连。但版本跨度大，**必须先重测再立项**。

---

## 1. 论证方法与本轮新增实测

每条按四问逐项过：

| 问题 | 判定依据 |
|---|---|
| 缺陷是否真实 | 只认代码事实与可执行证据，不认注释与 subagent 的推断 |
| 触发是否可达 | 触发需要的配置组合、并发时序、数据形态，以及有没有测试覆盖 |
| 修复是否值得 | 成本（文件数、公共 API 影响、回归面）对比收益（正确性、分配、往返、故障率） |
| 更便宜的等价手段 | 文档声明、探针、默认值调整、单点修复，优先于结构性重构 |

本轮新增的执行性验证（不是推演）：

| 验证 | 方法 | 结果 |
|---|---|---|
| MS DI 解析分配 | `dotnet run` 临时探针，10000 次循环取 `GetAllocatedBytesForCurrentThread` | `GetServices` 0.00 B/op，`as T[]` 0.00 B/op，`foreach` 32.00 B/op |
| PalORM 远程基准夹具 | 读 `DapperRemoteOutboxBenchmarks.cs:490-571` | 会话在 GlobalSetup 创建、IterationSetup 复用，差距不含建连 |
| Rabbit 通道并发语义 | 读 `~/.nuget/packages/rabbitmq.client/7.3.0/lib/net8.0/RabbitMQ.Client.xml` | 原文确认 `consumerDispatchConcurrency: null` 继承 factory 值 |
| CI 真库覆盖 | `gh run list` + `gh run view --log` 过滤 | `16/16 passed，failed=0，skipped=0`，Testcontainers 真跑 |
| 部分命中测试范围 | 读 `OutboxBatchMarkPartialHitTests.cs` 断言 | 只断言 `total==0`、内存与 DB 的 `status`，未断言 `next_attempt_at` 与后续可领取 |
| 水位测试范围 | 读三栈水位测试用例名 | 5 个用例全部是单写者顺序场景 |

---

## 2. 逐项裁决：P0 与 P1

### 2.1 P0

| 编号 | 缺陷真实性 | 触发可达性 | 成本 | 裁决 | 论证 |
|---|---|---|---|---|---|
| P0-1 EventLog 水位语义错误 | 真实（三栈同源，反例成立） | 需要多写者并发 + 按 `GlobalPosition` 续读的消费者。`src/` 内无 `ReadAllAsync` 调用方，影响面是外部使用者 | 文档降级 1 小时；精确档（在途号段登记）2–3 天 + 一张表 + 四栈写路径 | **改法** | v1 把它定为"必须精确修复"过重。正确的最小动作：①把 ADR-042 的 `max` 公式从"精确"降级为"已声明近似"，补反例；②读侧文档写明"多写者在途时可能漏读低号"，要求按流版本读或接受延迟；③精确档只在有外部消费者提出需求时立项。理由：一个没有任何内部调用方、外部使用者未知的 API，先花 3 天做 in-flight 登记表不符合收益排序 |

### 2.2 P1

| 编号 | 缺陷 | 可达性 | 成本 | 裁决 | 论证与改法 |
|---|---|---|---|---|---|
| P1-1 | Append 后水位推进用请求 ct，取消把成功报失败 | 任何带超时的写入 | 3 行 | **必修** | 改为 `CancellationToken.None` + 独立 try/catch 记 `watermark_skipped`，与"表缺失"降级同路 |
| P1-2 | Outbox 窗口默认无发布超时 | broker 挂起 | 10 行 | **改法** | 不建议默认开 `PublishTimeout`（慢 broker 的正常发布会被误判失败）。改为"窗口已满且全部未完成时，对最老的发布任务加 `WaitAsync(LeaseDuration/3)`"，只兜底停摆，不改变单条语义 |
| P1-3 | Saga 重试耗尽不保存补偿终态、不释放租约 | 任何步骤失败 | 30 行 | **必修** | 异常路径按内存状态保存终态（`CancellationToken.None`），保存失败也释放租约；补"重试耗尽后终态落库"锁定测试 |
| P1-4 | 中断注册靠 `is DefaultSagaManager` 特判 | 自定义 manager | 20 行 | **必修** | 接口加 `RegisterInterrupted`（DIM 默认空实现，不破坏现有实现者），删除类型模式匹配 |
| P1-5 | 中断闭包捕获旧实例 | 中断 + 租约换代 | 100+ 行，涉及状态所有权 | **延后** | 与 L1-6 同源，属 v6 Major。v5 内先加"Version 落后即拒绝执行"的运行期断言，把静默副作用变成显式失败 |
| P1-6 | Rabbit `multiple:true` 判据与通道并发脱钩 | 宿主在 ConnectionFactory 设并发 >1 | 5 行 | **必修** | 判据改为读实际生效值；无法得知时按 1 处理并在创建通道时显式传 1。条件窄但后果是静默吞消息，成本极低 |
| P1-7 | Rabbit `SupportsConcurrentPublish=true` 无条件 | 自建 channel 未配 confirms | 10 行 + 文档 | **必修** | 构造函数探测确认能力（`CreateChannelOptions.publisherConfirmationsEnabled`），无法确认时降为 false；文档把 confirms 列为硬前提 |
| P1-8 | Kafka 强制关自动位点，文档相反；结算失败报成功 | 所有 Kafka 订阅 | 5 行 + 文档 | **必修** | 文档与代码二选一对齐（保留代码行为，改文档）；结算失败 `TrySetException` 而不是 `TrySetResult` |
| P1-9 | TimeoutBehavior 放弃的 handler 与 scope 生命周期错配 | 注册了超时行为 | 40 行 | **延后** | ADR-038 阶段 2 已登记。正确改法是"scope 交给后台收尾任务，等 handler 真正结束再释放"，涉及生命周期模型，需与 v6 一起做。v5 内先加"超时后后台任务存活数"指标与上限，让问题可见 |
| P1-10 | Dapper SQL 执行层无取消 | 慢 SQL + 请求取消 | 全局 timeout 或逐 Store | **延后** | Dapper.AOT 直接重载无 ct 是既定约束。`SqlMapper.Settings.CommandTimeout` 是全局副作用，按 Store 设置又需要改 6 个文件。建议先加连接级超时（`DbConnection.DefaultTimeout` 由连接串控制），文档声明"取消不中断已执行 SQL"。除非有测量证明连接被长期占用，不做 |
| P1-11 | SQLite 时间编码三栈分叉 | 跨栈共表 | 代码 1 行 + 迁移 | **改法** | 代码统一会改变已存数据的字典序，需要迁移。改为：①新项目统一走原生 `DateTimeOffset` 参数（Dapper 侧去掉字符串化）；②文档给出"跨栈共表必须统一编码"的硬约束与迁移脚本；③不做自动迁移 |
| P1-12 | Dapper SQLite 入口不启用外键 | 走 `AddPalDapperTransactions(Sqlite)` | 2 行 | **必修** | 统一走 `SqliteConnectionStringBuilder`，外键默认开 |
| P1-13 | 拦截器漏挂 fail-fast 不可达 | 直接用 DbContext | 30 行 | **必修** | 把校验下沉到 `PalDbContext.SaveChanges` 入口（首次保存断言），覆盖直接使用 DbContext 的路径 |
| P1-14 | SSE live 每项 flush | 高吞吐流 | 20 行 | **放弃** | 见 §0 第 3 条：token 间隔远大于唤醒延迟，drain 恒为 1 项；批量场景已被 64 帧分段 flush 覆盖 |
| P1-15 | 两个同刻定时器，终态不释放 | 每个 run | 5 行 | **值得** | 终态时 Dispose `_budgetTimer`，只保留一条到期路径 |
| P1-16 | 公共 Cancel 默认恒失效 | 调用即失效 | 1 行 | **值得** | 判据改为 `owner is not null && !Equals(...)`，与 `TryGetOwned` 同构 |
| P1-17 | `SemaphoreSlim(0,1)` 无法广播 | 双附着 | 20 行 | **值得** | 改为"每次 Append 换新 TCS 代号"，等待者读当前代号；或每附着独立通道。影响是旧连接 `detached` 帧延迟，不是数据错误 |
| P1-18 | Dispose 不置终态即释放 CTS | 停机 | 2 行 | **值得** | `Dispose` 先置终态再释放 |
| P1-19 | 普通 SSE 无预算终态 | handler 不响应取消 | 40 行 | **值得** | 抽 `StreamBudget`（时长 + 条数），两条路径共用 |
| P1-20 | 环形缓冲无字节预算 | 大项流 | 20 行 | **必修** | 1,024 项 × 1,000 run 是无上界内存承诺。加 `MaxBufferedBytesPerRun`（默认 256 KB）与进程总预算，超限淘汰最旧并置 gap |
| P1-21 | TLS 池不可重入，嵌套序列化截断 JSON | 自定义 converter 内嵌套 Serialize | 15 行 × 5 处 | **必修** | 线程内深度计数，`>0` 时走非池化路径或抛 `InvalidOperationException`。静默数据损坏，成本极低 |
| P1-22 | `AddPalJsonSerialization` 构造随容器状态漂移 | 容器内有 `JsonSerializerOptions` | 10 行 | **必修** | 显式工厂，启动期校验 resolver 存在 |
| P1-23 | MySQL 定向租约硬编码双引号 | MySQL + `ExecuteLeasedAsync` | 2 行 | **必修** | 按 provider 选引号 |
| P1-24 | 批量标记回滚不恢复 `next_attempt_at`（两栈） | 部分命中 | 4 行 + 测试 | **必修** | 回滚 SQL 补 `next_attempt_at = now`（Dapper 与 PalORM 各一处）；把 `OutboxBatchMarkPartialHitTests` 的断言从"status 列"加强为"下一轮 `GetPending` 能取到"。这是本轮性价比最高的修复之一：4 行代码消除一条静默丢失路径 |
| P1-25 | MySQL Inbox 首插静默不投递 | — | — | **放弃** | 已被 CI 实测证伪（§0 第 1 条） |
| P1-26 | EventLog MySQL >4000 回落 | 单次 >4000 事件 | 10 行 + 探针 | **改法** | 改为按 4000 分块继续批量，不回落逐条；加 MySQL 真库探针（4001 事件）。不为它单独设计，与 P2-22 一起延后 |
| P1-27 | PalORM 批量标记未归一 UTC | SQLite 文本时间 | 1 行 | **必修** | 复用单条路径的 `ToUniversalTime()` |
| P1-28 | PalORM 事件读默认副本，开关无 DI 接线 | 配了 `ReadConnectionString` | 10 行 | **必修** | 两个开关接到 DI；副本读默认关闭，开启时文档声明复制滞后 |

---

## 3. 逐项裁决：方案条目（L1 / L2 / L3）

### 3.1 L1 架构级

| 编号 | v1 方案 | 成本 | 裁决 | 论证与替代 |
|---|---|---|---|---|
| L1-1 | 确认状态机单一化 | 5 文件，约 300 行 | **改法** | 性能收益实测在 <1% 量级（每消息约 220 B 分配，10k msg/s 即 2.2 MB/s，gen0 每秒 1–9 次）。真正价值是消除"双结算/判据分散"家族。改为：先做 `AckState` 单一 CAS 状态机（3 文件），不碰池化；池化延后 |
| L1-2 | 能力集参数化，消除 `is I*Store` | 4 处理器 + 接口面 | **延后** | 纯维护性，无性能收益，且会动公共接口。等 v6 Major 窗口 |
| L1-3 | `IDialect` 策略对象（全量） | 6 Store + 2 模板文件，回归面大 | **放弃** | 全量重构的收益是"新增方言 1 处"，但本项目只有三方言且短期内不加第四种。降级为两个单点：时间编码单一来源（随 P1-11/P1-27）、标识符转义单一函数（随 P1-23） |
| L1-4 | 水位协议重设计（两档） | 精确档 2–3 天 | **改法** | 见 P0-1：只做文档降级 + 取消令牌修复 + 本地缓存，精确档延后 |
| L1-5 | 消息管线单一化（全量） | 864 行重构 | **放弃** | 风险最高的项。降级为只合并 Outbox 三份失败处理（约 150 行，同文件内，回归面可控） |
| L1-6 | 租约与状态所有权 | Major 窗口 | **延后** | 与 P1-5 合并进 v6 |
| L1-7 | 配置入口统一 builder | 3 栈各 1 文件 | **放弃** | builder 是形态，不是收益。降级为两个默认值修复（P1-12、P2-24）加一份"入口矩阵"文档 |

### 3.2 L2 路径级

| 编号 | v1 方案 | 成本 | 裁决 | 论证 |
|---|---|---|---|---|
| L2-1 | Outbox 默认超时 | 10 行 | **改法** | 见 P1-2：窗口兜底，不设默认单条超时 |
| L2-2 | 每消息分配归零（ack 池化） | 中 | **延后** | 性能收益 <1%，正确性收益已由 L1-1 覆盖。先做状态机，池化等真 broker 量具出数 |
| L2-3 | PalORM 差距收敛（五步） | 5 步，多文件 | **改法** | 第一步只能是重测：`dotnet run bench ... --persist-pg` 与 `--persist-mysql`，取 Dapper/PalORM 同夹具新基线。差距若 <5× 直接关闭；若仍 >10×，再按"强类型重载（6 个 Store）→ 固定分块 → 往返收敛"顺序做，且每步独立验证 |
| L2-4 | EventLog 水位本地缓存 | 10 行 | **值得** | 单事件 append 从 2 往返降到 1，远程 PG 基线 917 μs 中 RTT 约半。实例内 `volatile long _advanced`，仅前进时 UPSERT。与 P1-1 同一次改动完成 |
| L2-5 | 变长 IN 固定模板 | 6 处 + 3 方言 | **放弃** | 无实测收益。SQLite prepare 成本低，`json_each` 的计划形态未验证；MySQL 派生表与多行 VALUES 的差异也未验证。按"<5% 默认不做"纪律，没有数字不立项 |
| L2-6 | EF 每次 SaveChanges 单次检测 | 5 行 | **值得** | EF 的 `ChangeTracker.Entries<T>()` 在 `AutoDetectChangesEnabled=true` 时会再跑一次全量检测，而 `SaveChanges` 内部已检测过。拦截器内临时关闭自动检测，`finally` 恢复。收益随跟踪实体数增长，批量 outbox 场景明显 |
| L2-7 | SSE live drain | 20 行 | **放弃** | 见 §0 第 3 条 |
| L2-8 | StreamRun 字节预算 | 20 行 | **必修** | 见 P1-20 |
| L2-9 | TLS 池重入防线 | 15 行 × 5 | **必修** | 见 P1-21 |
| L2-10 | CQRS 行为数组缓存 | 10 行 | **放弃** | 实测 0 B/op，见 §0 第 2 条 |
| L2-11 | 幂等完成路径零拷贝 | 30 行 + 公共 API 取舍 | **延后** | 只在 100 KB 级响应有意义，且需要改所有权语义。先加一个"响应 >32 KB 时记一次 warning"的观测，确认场景存在再做 |
| L2-12 | Saga 批量新建 2N→N | 60 行 | **延后** | 批量创建 Saga 不是主流用法（Saga 通常逐事件推进）。等真库批量场景出现 |
| L2-13 | 消除多语句依赖 | 10 行 + 探针 | **改法** | P1-25 已证伪，只剩 P1-26 的极端场景。并入 P1-26 一起做 |

### 3.3 L3 验证级

| 编号 | v1 方案 | 成本 | 裁决 | 论证 |
|---|---|---|---|---|
| L3-1 | 真 broker 端到端量具 | 2–3 天，需要独占容器 | **延后** | 价值高，但当前没有任何 broker 侧优化在候选里（L1-1 只做状态机、L2-2 延后）。没有待验证的优化就不需要量具。触发条件：L1-1 完成后要证明结算路径收益，或要做 outbox 端到端吞吐对比 |
| L3-2 | 内存/资源预算门禁 | 1 天 | **值得** | 与 P1-20 配套：预算项进 `--smoke` 或独立探针，超限 exit 1。没有门禁的预算等于没有预算 |
| L3-3 | 跨栈一致性测试 | 2 天 | **值得** | 挑 5 条已被证实的语义：SQLite 时间编码、EventLog 原子性、Inbox 批量失败、Saga 补偿终态、水位可见性。每条一个断言，注册进现有测试项目 |
| L3-4 | 并发正确性探针 | 1 天 | **必修** | 三个锁：双写者水位交错、部分命中后回滚可领取、Rabbit 聚合并发。这三个探针同时也是 P0-1、P1-24、P1-6 的锁定测试 |

---

## 4. 最终方案

只含裁决为 `必修`、`值得`、`改法` 的项。按依赖与风险排序，每项给验收标准与放弃条件。

### 阶段 A 正确性止血（14 项，预计 2–3 天）

| 序号 | 改动 | 文件 | 验收 |
|---|---|---|---|
| A1 | 水位三件套：ADR-042 降级为近似档（补反例）、append 后水位用 `None` 令牌、实例内水位本地缓存 | `docs/decisions/042-*`、`DapperEventLog`、`EventLogDbContext`、`PalOrmEventLog` | ①文档新增反例段；②取消令牌用例：ct 取消后 append 仍返回成功；③语句计数：单事件 append 从 2 条降到 1 条（首次推进后）；④交错探针在近似档下按文档预期漏读（证明声明与行为一致） |
| A2 | Saga 异常路径保存终态并释放租约 | `Saga.cs`、`SagaCompensation.cs` | 新用例：步骤重试耗尽后，库里 `Status == CompensationFailed`，租约列为空；变异探针：去掉保存应红 |
| A3 | Outbox 批量标记回滚补 `next_attempt_at`（Dapper + PalORM） | `SqlTemplates.cs`、`PalOrmOutboxStore.cs` | 加强 `OutboxBatchMarkPartialHitTests`：回滚后 `GetPending` 能取到全批；旧码该断言必红 |
| A4 | MySQL 定向租约引号按 provider | `SagaStateDbContext.cs` | MySQL 真库跑 `ExecuteLeasedAsync` 成功 |
| A5 | SQLite 入口启用外键 | `DapperServiceCollectionExtensions.cs` | 两个入口的连接串 `Foreign Keys=True` 一致 |
| A6 | 拦截器漏挂 fail-fast 下沉到保存入口 | `Repository.EFCore/*` | 直接用 DbContext 保存未挂拦截器时抛异常，而非静默 |
| A7 | TLS 池重入防线（序列化 2 处、压缩 3 处） | `JsonMessageSerializer`、`JsonLinesEventStream`、`DecompressBufferPool`、`SystemCompressor`、`KafkaBroker` | 嵌套 converter 用例：旧码产出截断 JSON（红），新码抛 `InvalidOperationException` 或走非池化 |
| A8 | 中断注册提到接口 | `ISagaManager.cs`、`Saga.cs`、`DefaultSagaManager.cs` | 自定义 manager 实现通过测试 |
| A9 | SQLite 时间编码：Dapper 改原生参数 + 文档声明 | `DapperAotInitializer.cs`、文档 | 三栈同表写入后，`ORDER BY recorded_at` 与真实时序一致（新数据） |
| A10 | PalORM 批量标记 UTC 归一 | `PalOrmOutboxStore.cs` | 非零偏移入参写入后，Retention cutoff 比较正确 |
| A11 | PG Outbox 排序补 `NULLS FIRST` | `SqlTemplates.cs` | `next_attempt_at IS NULL` 的行在满批时仍被选中 |
| A12 | AOT 门禁顺序对齐 | `ServiceRegistration.cs` | AOT 下重复注册不再抛 |
| A13 | 租约回读补 `LIMIT`（EF SQLite、PalORM MySQL） | 两文件 | 同 owner 同 tick 双租约时单次返回不超过 `batchSize` |
| A14 | OutboxHealth 可选参数改显式工厂 | `OutboxHealth/*` | 未注册 store 时健康端点返回 Degraded 而非抛错 |

### 阶段 B 消息可靠性（6 项，预计 2 天）

| 序号 | 改动 | 验收 |
|---|---|---|
| B1 | Outbox 窗口兜底超时 | 注入永不完成的 broker：tick 在 `LeaseDuration/3` 内返回，消息进入退避 |
| B2 | Rabbit 聚合判据读实际并发 | 把 factory 并发设为 8 后，`CanAggregateBatchAck` 返回 false |
| B3 | Rabbit confirms 能力探测 | 未配 confirms 的 channel 上 `SupportsConcurrentPublish == false` |
| B4 | Kafka 文档对齐 + 结算失败抛异常 | `AcknowledgeAsync` 在 `StoreOffset` 失败时抛，而不是返回成功 |
| B5 | 两阶段补偿改事务（或回滚顺序调整） | 崩溃注入后消息不丢（`status` 与 `next_attempt_at` 一致） |
| B6 | EventLog MySQL 按 4000 分块 + 真库探针 | 4001 事件追加成功，语句数符合分块预期 |

### 阶段 C 流式资源治理（5 项，预计 1.5 天）

| 序号 | 改动 | 验收 |
|---|---|---|
| C1 | StreamRun 字节预算 | 10 KB/项 × 100 项：RSS 增长符合 `MaxBufferedBytesPerRun`，超出项置 gap |
| C2 | 普通 SSE 预算 | 不响应取消的 handler 在 `MaxRunDuration` 内被强制结束 |
| C3 | 定时器随终态释放 | 终态后 `TimerQueue` 计数回落到基线 |
| C4 | 广播改 TCS 代号 | 双附着用例：旧连接在 100 ms 内收到 `detached` |
| C5 | Cancel 判据与 Dispose 顺序（两处一行修复） | 默认配置下 `Cancel(runId)` 返回 true；停机无 ODE 日志 |

### 阶段 D 性能（4 项，全部先量后改）

| 序号 | 改动 | 前置量具 | 验收 / 放弃条件 |
|---|---|---|---|
| D1 | EF 拦截器单次检测 | 现有 EF AddSingle 基线 + 检测次数日志 | SaveChanges 检测次数从 2 降到 1；耗时下降 >5% 则保留，否则回滚 |
| D2 | PalORM 差距重测 | `--persist-pg` / `--persist-mysql` 新基线 | 差距 <5× 关闭；>10× 才进入"强类型重载"第一步 |
| D3 | 水位本地缓存（已并入 A1） | 语句计数 | 见 A1 |
| D4 | 内存预算门禁 | C1 的探针 | 超限 exit 1；接入 `--smoke` |

### 阶段 E 验证建设（4 项，与 A 并行）

| 序号 | 改动 | 验收 |
|---|---|---|
| E1 | 跨栈一致性测试 5 条 | 每条在旧码上至少一条红 |
| E2 | 并发正确性探针 3 个（水位交错、回滚可领取、Rabbit 聚合） | 探针在 A1/A3/B2 修复前红，修复后绿 |
| E3 | 本地真库车道（wslc） | 本地 `dotnet test` 在无 Docker 时的 112 个 Skip 有显式清单与 wslc 替代路径 |
| E4 | 真 broker 量具 | 延后，触发条件见 L3-1 |

---

## 5. 明确不做（附理由与复活条件）

| 项 | 理由 | 复活条件 |
|---|---|---|
| L2-10 CQRS 行为缓存 | 实测 0 B/op | 更换第三方容器且其 `GetServices` 分配 |
| L2-7 SSE live drain | token 间隔远大于唤醒延迟，drain 恒为 1 | 出现单次产出多项的流形态（如日志批量行） |
| L2-5 变长 IN 固定模板 | 无实测收益，SQLite prepare 成本低 | 真库实测批量语句 planning 占比 >10% |
| L1-3 全量 `IDialect` | 无第四方言需求，回归面大 | 新增第四方言，或方言分支导致的缺陷再增 2 条 |
| L1-5 全量管线重构 | 864 行重构风险高于收益 | Outbox 三份失败处理在 B5 后仍出现第 4 次分叉 |
| L1-7 配置 builder | 形态不是收益 | 入口矩阵再出现第 3 个默认值分叉 |
| L1-2 能力集参数化 | 纯维护性，动公共接口 | v6 Major 窗口 |
| L2-2 ack 池化 | 性能收益 <1% | 真 broker 量具证明结算路径占 CPU >10% |
| L2-11 幂等零拷贝 | 仅大响应有意义 | 出现 >32 KB 响应的真实用例 |
| P1-10 Dapper 取消 | 全局 timeout 副作用大 | 测量证明连接被长期占用 |
| P1-9 TimeoutBehavior | 需生命周期模型变更 | v6 |
| P1-5 / L1-6 | 破坏性状态所有权变更 | v6 |
| P2-19 / L2-12 Saga 批量 | 非主流用法 | 批量创建场景出现 |
| P2-30 投影续读 | 仅百万事件回放 | 回放启动成本成为可观测瓶颈 |

---

## 6. 实施顺序与依赖

```
A1 ─┬─> E2（水位探针）
A3 ─┴─> E2（回滚探针）
A2 ──> 独立
A4..A14 并行
        │
B1..B6 ─┼─> E1（一致性测试复用 B 的语义）
C1 ────> D4（预算门禁）
        │
D1 ────> 保留/回滚判定
D2 ────> 是否进入 PalORM 优化
E3 ────> 本地验证能力
```

硬约束：

- A1 与 A3 必须先于 E2，否则探针没有绿目标。
- B5 与 A3 同源（写状态机缺口），同一人同一批做，避免二次触碰。
- D1 与 D2 必须各有前置量具，没有基线数字不合并。

---

## 7. 与 v1 的差异对照（防静默缩水）

| v1 条目 | v2 裁决 | 变化 |
|---|---|---|
| P0-1 | 改法（文档 + 缓存 + 令牌，精确档延后） | 范围缩小 |
| P1-1 ~ P1-4、P1-6 ~ P1-8、P1-12、P1-13、P1-20 ~ P1-24、P1-27、P1-28 | 必修 | 保持 |
| P1-5、P1-9、P1-10 | 延后 | 新增延后理由 |
| P1-11 | 改法（代码 + 文档，不做迁移） | 范围缩小 |
| P1-14 | 放弃 | 新增实测依据 |
| P1-15 ~ P1-19 | 值得 | 保持 |
| P1-25 | 放弃 | 被 CI 实测证伪 |
| P1-26 | 改法（分块，不做多语句重构） | 范围缩小 |
| L1-1 | 改法（只做状态机） | 范围缩小 |
| L1-2、L1-6 | 延后 | — |
| L1-3、L1-5、L1-7 | 放弃 | 降级为单点修复 |
| L1-4 | 改法 | 同 P0-1 |
| L2-1 | 改法（窗口兜底） | 形态变化 |
| L2-2 | 延后 | — |
| L2-3 | 改法（先重测） | 前置条件化 |
| L2-4 | 值得 | 并入 A1 |
| L2-5、L2-7、L2-10 | 放弃 | 实测/量纲依据 |
| L2-6 | 值得 | — |
| L2-8、L2-9 | 必修 | 并入 C1、A7 |
| L2-11、L2-12、L2-13 | 延后/改法 | — |
| L3-1 | 延后 | 触发条件化 |
| L3-2、L3-3 | 值得 | — |
| L3-4 | 必修 | — |

所有 v1 条目都有去向，没有静默丢弃。

---

## 8. 风险与回滚

| 风险 | 触发 | 处置 |
|---|---|---|
| A1 文档降级被理解为"放弃正确性" | 外部消费者按 `GlobalPosition` 续读 | 文档同时给出"精确档设计"与立项条件；API 注释标注近似语义 |
| A2 异常路径保存引入二次写入失败 | DB 不可用 | 保存失败只记指标，不覆盖原异常；释放租约放 `finally` |
| A3 回滚补 `next_attempt_at` 后立即可重领 | 部分命中率高的场景 | 租约与 fencing 仍在，重复投递在 at-least-once 契约内；观察重复率 |
| A7 重入检测误伤 | 框架内部合法嵌套 | 先扫描内部是否有嵌套调用点（`JsonMessageSerializer` 自用），确认后上线 |
| B1 窗口兜底超时误判慢发布 | 高延迟 broker | 阈值取 `LeaseDuration/3`，且只在窗口满时生效 |
| C1 字节预算淘汰过多 | 大项流 | 默认 256 KB，按项平均大小可调；淘汰置 gap 让客户端可感知 |
| D2 PalORM 重测结果依赖环境 | wslc 网络抖动 | 同轮交替 A/B，只引比值区间不引点值 |

---

## 9. 本文件的判断边界

- 所有 `[推断]` 项在实施前必须有探针，探针红才动代码。
- 本文件没有实现任何修复，所有验收标准都是待执行的测试。
- C1 与 A1 的改动会触碰热路径，实施后必须跑一次 `--smoke` 与 `--stream` 车道。
- 与 v1 并存：v1 是发现记录，本文件是执行方案，两者编号一一对应。
