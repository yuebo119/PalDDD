# Pal.DDD 最终优化方案（2026-12-14 v3，收敛执行版）

> 三层文档：`review-2026-12-14-full-reanalysis.md` 记录发现，`...-v2.md` 记录逐项论证，本文件是可执行的收敛结果。
> 本文件只回答三个问题：做什么、为什么做、怎么验收。论证细节引用 v2 的编号。

---

## 0. 相对 v2 的清理

v2 给出必修 19、值得 7、改法 9、延后 12、放弃 8。再一轮收敛后，**清理 6 项**：

| 项 | v2 裁决 | v3 裁决 | 理由 |
|---|---|---|---|
| A9 SQLite 时间编码 | 改法（Dapper 改原生参数） | **仅文档** | 改代码会让新旧数据在同一列混两种格式，比现状更糟。统一需要迁移，不属于本轮。降级为文档约束 + 迁移说明 |
| B3 Rabbit confirms | 必修（构造函数探测） | **改法（3 行）** | 探测不可行：`PublisherConfirmationsEnabled` 是 `CreateChannelOptions` 的字段，`IChannel` 不暴露。改为外部注入路径 `SupportsConcurrentPublish=false`，工厂路径保持 true |
| B5 两阶段补偿改事务 | 必修 | **延后** | A3 已让回滚行可领取，剩余崩溃窗口需要真事务，成本中、概率低，且会改 store 契约 |
| B6 EventLog >4000 回落 | 改法 | **延后** | 极端场景（单次 4001 事件），PalORM 生成路径与手写路径的差异未实证。改为文档声明上限 |
| E3 本地真库车道 | 值得 | **仅文档** | CI 已覆盖真库（`16/16 passed，skipped=0`）。本地无 Docker 是开发体验问题，不是产品缺陷 |
| E1 跨栈一致性 5 条 | 值得 | **3 条** | 时间编码、回滚可领取、Saga 终态三条覆盖了已证实的分叉，其余并入并发探针 |

另有两项形态修正：

- A2 的影响面是外部使用者而非内部功能：`ExecuteLeasedAsync` 在 `src/` 内零调用方（只有定义与文档引用），但它是 v5 推荐的多实例入口，公开承诺必须兑现。
- A13 的能力声明改为"外部注入保守、工厂路径保持"，不再尝试探测。

**v3 最终：必修 13、值得 8、仅文档 3、延后 12、放弃 8。**

---

## 1. 必修 13 项

每一项都是"不改就是缺陷"，没有一条属于体验改善。按依赖排序。

| # | 项 | 位置 | 改法 | 成本 | 验收 |
|---|---|---|---|---|---|
| 1 | EventLog 水位三件套 | ADR-042、`DapperEventLog.cs:97`、`EventLogDbContext.cs:127`、`PalOrmEventLog.cs:118` | ①ADR 增加勘正段：`max` 公式从"精确"降为"已声明近似"，补在途低号反例；②水位推进改用 `CancellationToken.None`，失败只记 `watermark_skipped`；③实例内 `volatile long` 缓存已推进位置，仅前进时 UPSERT | 0.5 天 | ADR 含反例段；ct 取消后 append 仍成功；单事件 append 语句数从 2 降到 1（首次推进后）；交错探针在近似档下按文档预期漏读 |
| 2 | Saga 异常路径保存终态并释放租约 | `Saga.cs:361-379`、`SagaCompensation.cs:161-169` | `finally` 中按内存状态保存终态（`None` 令牌），保存失败只记指标；租约释放与保存解耦 | 0.5 天 | 新用例：重试耗尽后库里 `Status == CompensationFailed`，租约列为空；变异探针去掉保存应红 |
| 3 | 批量标记回滚补 `next_attempt_at` | `SqlTemplates.cs:92`（Dapper）、`PalOrmOutboxStore.cs:559`（PalORM） | 两条回滚 SQL 补 `next_attempt_at = 当前时间`；`OutboxBatchMarkPartialHitTests` 断言从"status 列"加强为"下一轮 `GetPending` 能取到全批" | 2 小时 | 加强后的测试在旧码上红、新码绿 |
| 4 | MySQL 定向租约引号 | `SagaStateDbContext.cs:579,599` | `ResolveLeaseIdentifiers` 按 provider 选引号，不再硬编码 `false` | 1 小时 | MySQL 真库跑 `ExecuteLeasedAsync` 成功 |
| 5 | SQLite 入口启用外键 | `DapperServiceCollectionExtensions.cs:104-107` | 统一走 `SqliteConnectionStringBuilder`，`ForeignKeys = true` | 1 小时 | 两个入口的连接串一致，孤儿行插入被拒 |
| 6 | TLS 池重入防线 | `JsonMessageSerializer.cs`、`JsonLinesEventStream.cs`、`DecompressBufferPool.cs`、`SystemCompressor.cs`、`KafkaBroker.cs:59` | 线程内深度计数，`>0` 时走非池化或抛 `InvalidOperationException` | 0.5 天 | 嵌套 converter 用例：旧码产出截断 JSON（红），新码显式失败或正确 |
| 7 | 中断注册提到接口 | `ISagaManager.cs`、`Saga.cs:853-865`、`DefaultSagaManager.cs` | 接口增加 `RegisterInterrupted`（DIM 空默认实现），删除 `is DefaultSagaManager` | 0.5 天 | 自定义 manager 实现通过；现有 Default 路径不变 |
| 8 | PalORM 批量标记 UTC 归一 | `PalOrmOutboxStore.cs:500` | 复用单条路径的 `ToUniversalTime()` | 1 小时 | 非零偏移入参写入后，Retention cutoff 比较正确 |
| 9 | PG Outbox 排序补 `NULLS FIRST` | `SqlTemplates.cs:177-181,219-220` | 两处 `ORDER BY next_attempt_at NULLS FIRST` | 1 小时 | `next_attempt_at IS NULL` 的行在满批时仍被选中 |
| 10 | AOT 门禁顺序对齐 | `ServiceRegistration.cs:209-215` | `ThrowIfAotNotSupported` 移到互斥检查之后 | 1 小时 | 已闭合注册后再调开放重载不抛 |
| 11 | 租约回读补 `LIMIT` | `SqliteOutboxDbContext.cs:132-136`、`PalOrmOutboxStore.cs:192-195` | 两处加批上限 | 1 小时 | 同 owner 同 tick 双租约时单次返回不超过 `batchSize` |
| 12 | OutboxHealth 可选参数改显式工厂 | `PalOutboxHealthCheck.cs:14-21`、`OutboxHealthServiceCollectionExtensions.cs:25` | 用显式工厂解析 `IPalOutboxStore`，缺失时构造 Degraded 实例 | 1 小时 | 未注册 store 时健康端点返回 Degraded |
| 13 | Rabbit 外部注入路径保守声明 | `RabbitMqBroker.cs:96-130` | 构造函数新增 `publisherConfirmsAssumed` 参数（默认 false）；`SupportsConcurrentPublish` 随之为 false；`CreateAsync` 工厂传 true | 2 小时 | 工厂路径 `SupportsConcurrentPublish == true`；外部注入默认 false；文档同步 |

合计约 3.5 个工作日，全部可在 v5 内完成，不涉及公共 API 破坏性变更（第 7、13 项是新增可选成员）。

---

## 2. 值得 8 项

有明确收益或已证实风险，但需要先量或成本略高。

| # | 项 | 改法 | 前置量具 | 验收 / 放弃条件 |
|---|---|---|---|---|
| 1 | Outbox 窗口兜底超时 | 窗口已满且最老发布任务超过 `LeaseDuration/2` 时 `WaitAsync`，触发后走失败分支 | 无 | 注入永不完成的 broker：tick 在阈值内返回。若重复投递率上升 >1%，回退为 opt-in |
| 2 | Rabbit 聚合判据读实际并发 | `CanAggregateBatchAck` 改为读生效值；无法得知时按 1 处理并显式传 1 | 无 | factory 并发设 8 后返回 false |
| 3 | Kafka 结算失败不再静默 | `TrySetException` 替代 `TrySetResult`；文档与代码对齐（自动位点已强制关闭） | 无 | `StoreOffset` 失败时 `AcknowledgeAsync` 抛；文档行为变更一条 |
| 4 | StreamRun 字节预算 + 门禁 | `MaxBufferedBytesPerRun`（默认 256 KB）与进程总预算；预算项进 `--smoke` 或独立探针，超限 exit 1 | 无 | 10 KB/项 × 100 项：RSS 增长符合预算，超出项置 gap |
| 5 | 普通 SSE 预算 | 抽 `StreamBudget`（时长 + 条数），普通与 detached 两条路径共用 | 无 | 不响应取消的 handler 在 `MaxRunDuration` 内被强制结束 |
| 6 | StreamRun 三处小修 | 终态释放 `_budgetTimer`；`Cancel` 判据改 `owner is not null && !Equals`；`Dispose` 先置终态 | 无 | 终态后定时器计数回落；默认配置 `Cancel` 返回 true；停机无 ODE 日志 |
| 7 | EF 拦截器单次检测 | 拦截器内临时 `AutoDetectChangesEnabled=false`，`finally` 恢复 | 现有 EF AddSingle 基线 + 检测次数日志 | 检测次数从 2 降到 1；耗时下降 >5% 保留，否则回滚 |
| 8 | PalORM 差距重测 | 跑 `--persist-pg` / `--persist-mysql` 取新基线 | 必须 | 差距 <5× 关闭；>10× 才进入"强类型重载"第一步 |

第 4 与第 5 项共用同一个 `StreamBudget` 抽象；第 6 项随第 4、5 项一起改同一批文件，不单独排期。

---

## 3. 仅文档 3 项

不做代码，但必须留约束，否则同一问题会被下一轮审计重新提出。

| # | 内容 | 落点 |
|---|---|---|
| 1 | SQLite 时间列跨栈约束：Dapper 写 `"O"`，EF/PalORM 写空格格式；跨栈共表必须统一编码，附迁移脚本说明 | `docs/pitfalls.md` + `docs/conventions.md` 持久化节 |
| 2 | EventLog 单次追加上限：MySQL 超过 4000 事件需调用方分批；驱动多语句形态的限制 | `docs/usage.md` + API XML 注释 |
| 3 | 本地无 Docker 时 112 个 Testcontainers 用例被 Skip；本地验证必须用 wslc 或 Docker，CI 已覆盖真库 | `docs/testing.md` |

---

## 4. 明确不做（附复活条件）

| 项 | 理由 | 复活条件 |
|---|---|---|
| 全量 `IDialect` 策略对象 | 无第四方言需求，回归面大于收益 | 新增第四方言，或方言分叉缺陷再增 2 条 |
| 消息管线全量单一化（864 行） | 风险高于收益；只合并 Outbox 三份失败处理（约 150 行，同文件） | 同样的失败处理出现第 4 份分叉 |
| 配置入口 builder | 形态不是收益；只修两个默认值（第 5、8 项） | 入口矩阵再出现第 3 个默认值分叉 |
| 能力接口参数化（8 个 `I*Store`） | 纯维护性，动公共接口 | v6 Major 窗口 |
| CQRS 行为数组缓存 | 实测 0 B/op（`GetServices` 与 `as T[]` 均零分配） | 更换第三方容器 |
| SSE live drain | token 间隔 20–50 ms 远大于唤醒延迟，每个唤醒周期只有 1 项 | 出现单次产出多项的流形态 |
| 变长 IN 固定模板（`json_each` / 派生表） | 无实测收益，SQLite prepare 成本低 | 真库实测 planning 占比 >10% |
| ack 对象池化 | 性能收益 <1% | 真 broker 量具证明结算路径占 CPU >10% |
| MySQL Inbox 首插改造 | 已被 CI 真库实测证伪 | 无 |

---

## 5. 延后 12 项

| 项 | 延后理由 | 前置条件 |
|---|---|---|
| Saga 状态所有权不可变（P1-5 / L1-6） | 破坏公共 API | v6 Major |
| TimeoutBehavior scope 生命周期（P1-9） | 需要生命周期模型变更 | v6 |
| Dapper 取消能力（P1-10） | 全局 timeout 副作用大 | 测量证明连接被长期占用 |
| 两阶段补偿改真事务（B5） | A3 已覆盖主要路径 | 崩溃窗口造成实际丢失 |
| EventLog MySQL >4000（B6） | 极端场景，机制未实证 | 出现单次 >4000 的实际用例 |
| 幂等完成路径零拷贝（L2-11） | 仅大响应有意义 | 出现 >32 KB 响应用例 |
| Saga 批量新建 2N→N（L2-12 / P2-19） | 非主流用法 | 批量创建场景出现 |
| 投影续读聚合（P2-30） | 仅百万事件回放 | 回放启动成本成为可观测瓶颈 |
| 真 broker 端到端量具（L3-1） | 当前无待验证的 broker 优化 | 第 1 项或 ack 池化要证明收益时 |
| 本地真库车道（E3） | CI 已覆盖，属开发体验 | 本地开发效率成为瓶颈 |
| 流水线 SLO / 预算细化 | 无数据 | 第 4 项门禁上线后 |
| 第四方言支持 | 无需求 | 出现明确需求 |

---

## 6. 执行顺序

```
第 1 批（正确性，1 天）：1、2、3、4、5、8、9、10、11、12
   ├─ 1 与 3 同时产出并发探针（双写者水位、回滚可领取）
   └─ 每项先写红测试，红→绿→变异红

第 2 批（资源与消息，1.5 天）：6、7、13、B1、B2、B3
   └─ 6 与 13 涉及序列化/发布路径，改完跑一次 --smoke

第 3 批（流式，1 天）：C4、C5、C6
   └─ 共用 StreamBudget，一次改完同批文件

第 4 批（量具与决策，1 天）：D1、D2
   └─ 先出数字，再决定是否进入"强类型重载"
```

硬约束：

- 第 1 批不夹带性能改动。
- 第 4 批的两项必须先出数字，没有基线不合并。
- 第 3 批改完跑一次 `--stream` 车道。

---

## 7. 验收总表

| 类别 | 项数 | 验收形态 |
|---|---:|---|
| 锁定测试（修复前红） | 13 | 每项一个用例或断言加强 |
| 并发探针 | 2 | 双写者水位交错、回滚后 `GetPending` 可领取 |
| 分配/计数断言 | 3 | 单事件 append 语句数、EF 检测次数、StreamRun 字节预算 |
| 文档更新 | 6 | ADR 勘正、pitfalls、conventions、usage、testing、CHANGELOG 行为变更 |
| 门禁 | 1 | 内存预算进 `--smoke` 或独立探针 |

---

## 8. 风险与回滚

| 风险 | 处置 |
|---|---|
| 第 1 项的水位近似档被理解为放弃正确性 | ADR 同时给出精确档设计与立项条件；API 注释标注近似语义 |
| 第 2 项异常路径二次写入失败 | 保存失败只记指标，不覆盖原异常；释放租约放 `finally` |
| 第 3 项回滚后立即可重领导致重复消费 | 租约与 fencing 仍在；观察重复率，超过 1% 改为延迟重领 |
| 第 6 项重入检测误伤框架内部嵌套 | 上线前扫描框架内是否有嵌套调用点 |
| 第 13 项外部注入路径默认保守 | 文档标注；需要并发的调用方显式传参 |
| D1/D2 无数字就合并 | 硬禁止：没有基线不进入第 4 批 |

---

## 9. 与 v2 的对照（防静默缩水）

| v2 条目 | v3 去向 |
|---|---|
| A1–A8、A10–A14 共 13 项必修 | 保留为必修 1–13（A9 转文档、A6 并入第 13 项的保守声明、A13 形态修正） |
| B1、B2、B4 | 保留为值得 1–3 |
| B3 | 改为第 13 项（形态修正） |
| B5、B6 | 转延后 |
| C1–C5 | 合并为值得 4–6（共用 StreamBudget） |
| D1、D2 | 保留为值得 7–8 |
| D4 | 并入值得 4（门禁） |
| E1 | 减为 3 条，并入锁定测试与并发探针 |
| E2 | 保留为并发探针 2 个（第三个已由第 2 项测试覆盖） |
| E3 | 转文档 |
| E4 | 转延后 |

v2 的 74 条缺陷与 24 项方案全部有去向。
