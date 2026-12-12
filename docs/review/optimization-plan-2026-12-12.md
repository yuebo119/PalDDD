# Pal.DDD 完整优化方案与任务清单（2026-12-12 v4）

> 依据：2026-12-12 全量重读审计（37 个包 / 268 源文件 / 54,760 行，10 个只读分片全文通读）。
> 口径：只依据当前代码与上游官方文档，不引用历史评审、ADR 与记忆结论。
> 证据等级：[事实] 代码或官方文档可证；[推断] 需运行验证。
> v4 变更：第二轮论证新增 14 处修正。T1-09 位置提交序改为设计决策（三候选）；T1-14 定为启动期校验；补 3 条未映射 P1（Stream 所有者隔离、Entity 代理判定、分析器修复）；补版本策略、测试基建、可观测指标任务；性能四项预注册放弃条件；人日口径明确含锁定测试。

## 0. 结论与覆盖度

| 事项 | 结论 |
|---|---|
| 正确性 | 1 条 P0（Kafka 默认配置下丢消息）、38 条 P1（并发所有权、事务、时间语义、宿主隔离） |
| 性能 | 收益集中在四个数据形态决策，每项预注册放弃条件 |
| AOT | 核心运行时栈可实现 Native AOT；EF Core 五包与 Kafka/RabbitMQ 适配包不支持；MemoryPack 与 Compression.Native 需改造或实测 |
| 产品路线 | 双轨并行（已定）：路线 B 全功能主发布，路线 A 核心 AOT 包集并行验证 |
| 规模 | 64 项任务，约 157 人日；人日含锁定测试；3 人并行约 13 周 |
| 覆盖度 | 审计约 171 条。P0 1 条与 P1 38 条全部映射到任务；P2 约 92 条按 7 个主题批量吸收；P3 约 40 条进观察清单 |

## 1. 第一轮论证要点（v2 吸收）

三问法：代码可证吗；触发条件可达吗；修复方向是根治还是补丁。v1 有 6 处结论性错误：Dapper 方言 module 不跨程序集、PalORM 引用校验关闭、MemoryPack 非泛型反射阻断、`next_check_at` 哨兵不可改 NOT NULL、事件链归属无法判定、工期低估 3 倍。

## 1.1 第二轮论证：方案自身的缺陷与修正

第二轮审查对象是方案的结构、依赖、成本与可证伪性。结论：方案主体成立，但 14 处需要补强，其中 2 处改变修复方向。

| # | 论证发现 | 修正 |
|---|---|---|
| M-1 | **T1-09 修复方向不成立**。位置分配与事件写入放进同一事务并不能让"分配序等于提交序"：Hi/Lo 块内取号仍在事务内发生，提交顺序由 DB 决定，小号迟到仍会发生。真正候选有三：a 提交水位表（每次提交后推进水位，读侧只读水位以内）；b EventLog 单写者串行化；c 延迟窗口（读到 `max_seen - W`，W 覆盖提交延迟，属工程近似） | T1-09 改为设计决策任务，三候选各自给出成本与正确性等级；c 必须文档声明近似语义 |
| M-2 | T1-14 的"scope 生命周期跟随 handler"会引入新的泄漏路径（handler 永不完成时 scope 永不释放，与 O-11 同类） | T1-14 定稿为低风险方案：启动期校验禁止超时行为与 scoped 依赖组合，文档声明"要超时就自己管 scope" |
| M-3 | T2-01（位置数值化）与 T1-09（位置提交序）都改位置语义，先做 T1-09 再做 T2-01 会返工 | T1-09 先定位置语义，T2-01 依赖 T1-09 的定稿 |
| M-4 | T2-03（序列化所有权）与 T3-05（MemoryPack 泛型化）同改 MemoryPack 序列化器，并行会冲突 | 合并顺序：T3-05 先做（AOT 硬阻断），T2-03 在其上做所有权转移 |
| M-5 | Stream 所有者隔离与每 owner 配额是 P1，但 v3 只放在 P2 主题里，违反"P1 全单列"规则 | 新增 T1-19 |
| M-6 | Entity `GetType()` 精确匹配（ORM 代理同 Id 判不等）是 P1，O-04 只覆盖瞬时判定与事件链 | O-04 扩展为三项，含代理类型判定 |
| M-7 | 分析器跨 partial 增量问题只安排了"补用例"，没有修复任务 | T4-06 扩为"用例加修复"，人日 3 |
| M-8 | 性能四项预期全是 [推断]，没有放弃条件，按性能纪律会留技术债 | 每项预注册放弃条件，见 §7.1 |
| M-9 | 方案未处理已发布版本用户：O-08 异常类型、Saga 补偿终态、Entity 行为、投影租约语义都是行为变更 | 新增 T1-20 版本策略与迁移指南、T1-21 行为变更决策文档 |
| M-10 | 测试基建（真库容器、CI 夜间容量、AOT 样本）是隐藏成本，未入任务 | 新增 T0-12 环境与基建检查；人日口径声明含锁定测试 |
| M-11 | 可观测只有一句"统一 EventId"，没有指标清单，修复效果无法在生产验证 | 新增 T4-07 指标清单（租约获取、续期失败、过期被抢、重复投递、投影洞位、死信） |
| M-12 | 路线 A 的消息能力缺口没有明示：排除 Kafka/RabbitMQ 后，生产级重连、死信、顺序要自建 | §4 增加"能力缺口"表，路线 A 不承诺生产消息能力 |
| M-13 | EF Core AOT 结论基于当前官方文档，.NET 11 若有正式支持需复核 | §9 加复核条件与触发时间 |
| M-14 | 双轨并行的维护成本对当前团队规模可能过高 | §4 加"投入产出"评估：T3-09 与 T3-10 设为可选里程碑，可在阶段 4 后启动 |

## 1.2 方案评分（自评，附依据）

| 维度 | 分数 | 依据 |
|---|---|---|
| 问题真实性 | 9/10 | P0 与 P1 均有代码证据；6 条经主 agent 源码抽查；Kafka P0 经官方文档验证 |
| 修复方向 | 7/10 | T1-09 与投影三态需设计决策，其余为根治型 |
| 工期可信度 | 6/10 | 基于改动面估算，无试点数据；T0 结束按实测速率校准 |
| 风险可控性 | 8/10 | 高风险项有开关或双路径；补充放弃条件与指标后可控 |
| 覆盖度 | 9/10 | P0 与 P1 全映射；P2 按主题吸收；P3 观察 |

## 2. 已定稿的 6 个决策

| # | 决策 | 定稿方案 | 理由 |
|---|---|---|---|
| D-1 | Saga 主链租约形态 | 新增 `ExecuteLeasedAsync`，原 `ProcessEventAsync` 保留并标"调用方保证串行" | 不破坏现有调用方 |
| D-2 | 投影租约接口形态 | 新增增量能力接口，旧 store 回落旧路径 | 兼容四栈与第三方 store |
| D-3 | EF 物理结构对齐 | 兼容开关，默认保持现有表名，Major 再切换 | 避免存量库表改名 |
| D-4 | 位置数值化范围 | 仅内存与查询形态，列类型与文本格式不动 | schema 零迁移 |
| D-5 | MemoryPack 非泛型路径 | 泛型化并保留公开重载，重载标注 AOT 限制 | 不破坏 API |
| D-6 | AOT 产品承诺 | 核心包集加适配包矩阵，不承诺全量 | 上游限制不可绕 |

## 3. 组件级 AOT 支持矩阵（37 包）

| 包 | 状态 | 阻断或依据 | 路线 A 可用 |
|---|---|---|---|
| Core / Shared / CQRS / DependencyInjection / Messaging / Serialization / Serialization.Evolution / Compression / EventLog / Idempotency / Projections / Projections.EventLog | 支持 | 无 | 是 |
| Transactions / Hosting.AspNetCore / Hosting.AspNetCore.OutboxHealth | 支持（修后） | Saga 反射三处，T3-01 至 T3-03 | 是 |
| PalORM 与三方言 | 实测 | 引用校验关闭，T3-07 | 实测通过后是 |
| Dapper | 支持 | Dapper.AOT 已启用 | 是 |
| Dapper 三方言 | 改造 | 方言程序集无 module 属性，T3-08 | 改造后是 |
| Serialization.MemoryPack | 改造 | 非泛型重载反射，T3-05 | 改造后是 |
| Compression.Native | 实测 | P/Invoke，T3-06 | 实测通过后是 |
| Transactions.EFCore / EventLog.EFCore / Idempotency.EFCore / Projections.EFCore / Repository.EFCore | **不支持** | EF Core 官方实验性，动态查询不支持 | **否** |
| Messaging.Kafka / Messaging.RabbitMQ | **不支持** | 上游未声明 | **否** |
| Analyzers / Analyzers.CodeFixes / Core.SourceGen | 不适用 | Roslyn 组件 | 不参与运行时 |
| Prompts | 不适用 | 模板资产 | 不参与运行时 |
| Extension | **不支持** | 全量元包 | **否** |
| Base | 元包 | 聚合分析器与基础包 | 用 PalDDD.Aot 替代 |

## 4. 产品路线（已定：双轨并行）

**路线 B（主发布）**：全部 37 包，保留 EF、Kafka、RabbitMQ，JIT 或裁剪部署。
**路线 A（并行验证）**：AOT 核心包集，排除上表 7 个不支持包与 Extension，用 PalDDD.Aot 元包。

路线 A 的能力缺口（必须明示）：

| 能力 | 路线 A 状态 | 缺口 |
|---|---|---|
| ORM 与迁移 | PalORM 或 Dapper | 无 EF 迁移工具链 |
| Kafka 消息 | 不可用 | 需自建 AOT broker，生产级重连、死信、顺序无现成实现 |
| RabbitMQ 消息 | 不可用 | 同上 |
| 二进制序列化 | MemoryPack 泛型化后可用 | 非泛型调用受限 |
| 教程与样本 | 现有 EF 教程不适用 | 需补 PalORM/Dapper 版本 |

投入产出评估：T3-09（Aot 元包）与 T3-10（aot-matrix 门禁）维护成本为每次包变更同步矩阵。建议设为**可选里程碑**：T3-01 至 T3-08 在阶段 3 执行（恢复核心声明与实测），T3-09 与 T3-10 在阶段 4 后按真实 AOT 用户需求启动。

## 5. 阶段 0：止血（12 项，16 人日）

| 编号 | 问题 | 位置 | 改法 | 验收 |
|---|---|---|---|---|
| T0-00 | 基线采集 | 无 | 跑 bench 全车道、全量测试、AOT 样本，结果落盘 | 三份基线报告入库 |
| T0-01 | Kafka `Reject(true)` 丢消息（P0） | `KafkaBroker.cs:700-714,1076,1284-1323` | 非 manualStore 下 Reject 前 `StoreOffset`；或带 ack 订阅强制关闭 auto store | Kafka 崩溃注入：拒绝后杀进程重启，消息重投 |
| T0-02 | 任意 OCE 当外部关停 | `Saga.cs:526-529`、`SagaCompensation.cs:127-136`、`PeriodicBackgroundProcessor.cs:122`、`RetryExecutor.cs:151` | 补 `when (ct.IsCancellationRequested)` | 注入 linked CTS 超时，走重试与补偿 |
| T0-03 | PG NULLS LAST 饿死 NULL 行 | `SagaStateDbContext.cs:369-385`、`SqlTemplates.cs:437`、`PalOrmSagaStateStore.cs:148-151` | 统一 `NULLS FIRST`，不动哨兵 | 真库：NULL 行与满批到期行共存，NULL 行被租到 |
| T0-04 | 实体瞬时判定、事件链截断、代理类型判定 | `Entity.cs:54-57,102,117` | 瞬时判定加文档与可配置策略；事件链加检测告警；代理判定加虚方法或接口钩子 | 三项各有单测与告警 |
| T0-05 | 健康位 broker 级单值、退订污染 | `KafkaBroker.cs:990`、`RabbitMqBroker.cs:801-802,1001-1009` | 健康位按订阅聚合；退订用 token 排除 | 多订阅单死 Unhealthy；正常退订不变红 |
| T0-06 | 批量泵异常丢弃无日志；ack 聚合器异常不可重试 | `MessageBatchPump.cs:269-288`、`MessageBrokerBase.cs:112`、`MessageAck.cs:136-146` | 默认回调记录 Warning；聚合器异常回退逐条 | 有日志；不吞消息 |
| T0-07 | 投影调度器无顶层保护 | `ProjectionLeaseRenewalScheduler.cs:121-157` | 全段 try/catch；Renewing 复位进 finally | 注入抛错 TimeProvider，循环存活 |
| T0-08 | UoW 提交歧义 | `IUnitOfWork.cs:66-77,105-117` | Commit 失败不自动 Rollback；专用异常 | 模拟提交后断连，异常类型一致 |
| T0-09 | SQLite 时间编码不一致 | `DapperAotInitializer.cs:66`、`DapperIdempotencyStore.cs:510`、`PalOrmOutboxStore.cs:284/339/405` | 写入口归一 UTC；读兼容旧格式 | 非 UTC 偏移真库用例通过 |
| T0-10 | Outbox 毒消息饿死批次 | `OutboxBatchProcessor.cs:554-625` | 逐条隔离异常，走退避与死信 | 坏 payload 最终 Dead |
| T0-11 | Stream 超时名额泄漏 | `StreamRunRegistry.cs:204,295-303` | 强制终态释放名额；孤儿结果丢弃 | 挂起 handler 用例名额释放 |
| T0-12 | 环境与测试基建检查 | 无 | 真库容器、CI 夜间容量、AOT 样本环境就绪核对 | 清单全绿 |

## 6. 阶段 1：正确性主干（21 项，47 人日）

| 编号 | 内容 | 依赖 | 验收要点 |
|---|---|---|---|
| T1-01 | Saga 租约设计 ADR（获取、释放、失败模式、与 UoW 时序） | 无 | 决策含异常与关停路径 |
| T1-02 | 实现 `ExecuteLeasedAsync` 与 fencing | T1-01 | 两 worker 并发零重复副作用 |
| T1-03 | Saga 补偿终态迁移 | T1-02 | 补偿后二次扫描不再补偿 |
| T1-04 | Saga 超时判据改"当前步骤停滞" | 无 | **2026-12-12 用户裁决：取消本项**——保留 v43 P2「Active 卡死兜底」设计（步骤成功但状态不推进、超期仍判超时并补偿）。理由：与 8 个既有契约测试及 Dynamic 车道 key 语义（失败路径也记 ExecutedStepKeys）耦合，"只测执行中滞留"会移除有意设计的卡死兜底。现状即定案，代码注释已标注。 |
| T1-05 | Manager 门表与失效集释放顺序 | 无 | 取消窗口不永久失效 |
| T1-06 | 投影 `TryStart` 三态接口 | 无 | 遇 HeldByOther 停止，且定义避免活锁的归属规则 |
| T1-07 | 投影 worker 租约四栈实现 | T1-06 | 四栈契约用例通过 |
| T1-08 | PalORM 续租独立会话 | T1-07 | 与 handler 并发无门禁冲突 |
| T1-09 | EventLog 位置提交序设计决策（三候选） | 无 | 决策含正确性等级与成本；c 候选需文档声明近似 |
| T1-10 | Dapper/PalORM 部分命中回写或整批回滚 | 无 | 返回计数与内存版本一致 |
| T1-11 | Outbox 批量标记真实命中数 | T1-10 | 部分拒绝可观测 |
| T1-12 | EF 拦截器工厂注册 | 无 | 池化 context 用例 |
| T1-13 | EF immediate store 同事务化或禁止组合 | 无 | 业务失败无 outbox 残留 |
| T1-14 | 超时行为启动期校验（禁止与 scoped 依赖组合） | 无 | 违规组合启动即失败 |
| T1-15 | Outbox 租约续期与发布超时 | 无 | 慢 broker 下租约不被重租 |
| T1-16 | Rabbit 订阅与释放互斥、channel 恢复 | 无 | 释放窗口并发订阅无泄漏 |
| T1-17 | EF 物理结构对齐（兼容开关） | 无 | EF 与 docs/sql 跑同一契约 |
| T1-18 | PalORM EventLog 读主库开关 | 无 | 写后读一致 |
| T1-19 | Stream 所有者隔离与每 owner 配额 | 无 | owner 为空与未配置可区分；单 owner 限额生效 |
| T1-20 | 版本策略与迁移指南 | 无 | 列出 breaking 变更、Minor/Major 判定、迁移步骤 |
| T1-21 | 行为变更决策文档（V11 格式） | T1-20 | 每项行为变更先落 docs/review/decision-*.md |

## 7. 阶段 2：性能与 P2 收纳（13 项，49 人日）

| 编号 | 内容 | 依赖 | 验收 |
|---|---|---|---|
| T2-01 | 位置数值化（仅内存与查询，读兼容旧格式） | T1-09 定稿 | 回放耗时与分配双降 |
| T2-02 | 投影租约按 worker 加检查点组提交 | T1-07 | 在线投影车道；重复窗口入文档 |
| T2-03 | 序列化所有权转移（JSON 与 MemoryPack 统一 IBufferWriter） | T3-05 | 序列化分配基准 |
| T2-04 | PG `= ANY(@arr)`/`unnest` 加模板缓存 | 无 | 批量车道加执行计划 |
| T2-05 | SQLite Prepare 加多行 VALUES | 无 | SQLite 批量车道 |
| T2-06 | EventLog 批量 COPY/unnest 加 MySQL payload 预算 | 无 | 真库批量用例 |
| T2-07 | 流式宿主健壮性批次 | T1-19 | 3 个宿主用例 |
| T2-08 | 消息栈健壮性批次 | T1-16 | 消息栈集成用例 |
| T2-09 | 持久化语义批次 | T1-10 | 四栈契约用例 |
| T2-10 | Core 边角批次 | T0-04 | 单测 |
| T2-11 | 投影与序列化批次 | T1-06 | 单测 |
| T2-12 | 即时项批次（HasListeners、DIM 短路、规约缓存、Outbox 槽数组、Rabbit clearArray、Kafka 批量 Commit、心跳取消、Stream 字节与头长上限、catalog 记忆化、Retention 并行） | 无 | `--smoke` 分配预算 |
| T2-13 | 分析器批次 | 无 | 增量用例 |

### 7.1 性能放弃条件（预注册）

| 项 | 达标定义 | 放弃条件 |
|---|---|---|
| T2-01 | 回放车道分配下降 ≥ 30% 或耗时下降 ≥ 15% | 任一带宽下降则回滚 |
| T2-02 | 在线投影吞吐提升 ≥ 20% 或检查点往返下降 ≥ 50% | 吞吐无改善则回滚保留组提交 |
| T2-03 | 每消息分配下降 ≥ 20% | 下降 < 10% 则回滚 |
| T2-04 至 T2-06 | 批量车道耗时下降 ≥ 20% | 下降 < 10% 则回滚 |

阈值在 T0-00 基线后用实测噪声地板校准，判定按同会话交错 A/B。

## 8. 阶段 3：AOT（10 项，26 人日）

| 编号 | 内容 | 依赖 | 验收 |
|---|---|---|---|
| T3-01 | `IChildSagaRuntime` 接口加实现 | 无 | 双路径等价测试 |
| T3-02 | ChildSagaStep 解析委托，删除 SagaChildDispatch | T3-01 | 子 Saga 用例绿 |
| T3-03 | 移除 MakeGenericMethod 解析 | T3-02 | 反射扫描零命中 |
| T3-04 | Transactions 与 Hosting 声明恢复，aot-verify 扩三样本 | T3-03 | PublishAot 实跑 |
| T3-05 | MemoryPack 非泛型路径泛型化：MessageCatalog 增源生成反序列化委托 | 无 | 回放 AOT 实跑 |
| T3-06 | Compression.Native PublishAot 实测 | 无 | 三算法往返 |
| T3-07 | Kafka、RabbitMQ、PalORM 引用链实测 | 无 | 结论入矩阵；Kafka/RabbitMQ 不声明 |
| T3-08 | Dapper 方言补 `[module: DapperAot]` 并盘点 CommandDefinition 用法 | 无 | 三方言 AOT 直跑 |
| T3-09 | `PalDDD.Aot` 元包（可选里程碑，阶段 4 后启动） | T3-04 | 元包 PublishAot 样本 |
| T3-10 | `aot-matrix` 门禁（可选里程碑，随 T3-09） | T3-09 | 注入不支持包引用即红 |

## 9. 阶段 4：结构治理（7 项，19 人日）

| 编号 | 内容 | 验收 |
|---|---|---|
| T4-01 | 跨栈契约测试骨架（四实现共享用例） | 骨架跑通两栈 |
| T4-02 | Outbox/Inbox 契约用例 | 四栈全绿 |
| T4-03 | Saga/Checkpoint/Idempotency 契约用例 | 四栈全绿 |
| T4-04 | DI 注册模型重构（按请求类型互斥、单遍字典、实例注册禁 Scoped 行为） | 注册顺序矩阵用例 |
| T4-05 | 取消语义扫描门禁 | 存量违规清零 |
| T4-06 | 分析器增量管线用例与修复 | 跨 partial 编辑后生成物刷新 |
| T4-07 | 指标清单（租约获取、续期失败、过期被抢、重复投递、投影洞位、死信） | 指标接入健康检查与文档 |

## 10. P2 主题与 P3 处置

| 主题 | 条目范围 | 并入 |
|---|---|---|
| 流式宿主健壮性 | gap 帧、终态 Flush、注册扫描、健康检查、400 泄漏、problem+json、OutboxHealth 去重 | T2-07 |
| 消息栈健壮性 | 批量 ack 早返回、Rabbit 退避、关停顺序、闭包、SeekBackoff、context 可见性、channel 恢复 | T2-08 |
| 持久化语义 | ReloadAsync、Skip 分页、部分索引、Inbox 往返、双时钟、Hi/Lo、owner 长度、IN 分块、逐条 SaveChanges、检查点聚合、回滚内存超前、Notifier 重启 | T2-09 |
| Saga 边角 | AWD 重跑、路由静默、Route 异常、None 策略、状态守卫、Type.Name 匹配 | T1-03/T1-04 |
| Core 边角 | PipelineStateMachine 游标、IPalLogger 槽位、SmartEnum 双注册、Validator Equals、ValueObject 二义、Sqlite 边角 | T2-10 |
| 投影与序列化 | 尾批假追平、MemoryPack ClrType、SchemaVersion 演化、ActivityEvent、心跳顺序、InMemory 清理、BOM、解压上限、Rehydrate | T2-11 |
| 分析器 | 字面量副本、Location、命名空间、Guid 前缀、catalog 缺失、CodeFix 过滤 | T2-13 |
| P3 约 40 条 | 边角语义、注释失实、微分配 | 观察清单，注释勘正随手做 |

## 11. 双轨并行的执行规则

| 项 | 规则 |
|---|---|
| 主发布 | 路线 B 全功能 37 包；Release notes 分列两条路线组件清单 |
| AOT 包集 | Core、CQRS、DI、Messaging、Serialization、Compression、Transactions、Hosting、PalORM、Dapper 加 Aot 元包；排除 7 个不支持包与 Extension |
| 门禁 | `aot-matrix` 随包变更同步；矩阵漂移即红 |
| 能力声明 | 路线 A 明确不承诺生产级 Kafka/RabbitMQ 与 EF 迁移 |
| 可观测 | 两条路线共用 T4-07 指标；路线 A 额外验证 AOT 样本启动与运行 |

## 12. 风险与回滚

| 风险 | 缓解与回滚 |
|---|---|
| Saga 去反射改动面大 | 双路径一个版本，等价测试通过后删除旧路径 |
| 投影租约语义变更 | 增量接口加开关，旧路径可回退 |
| 位置提交序三候选难决 | T1-09 先出 ADR，未定稿前 T2-01 不启动 |
| EF 物理结构 | 兼容开关默认关闭，Major 再切换 |
| SQLite 时间编码 | 读双格式兼容，写入统一，无需强制迁移 |
| 真库资源与夜间容量 | T0-12 先核对；PR 门禁只跑 SQLite 子集 |
| 工期低估 | T0 后用实测速率校准；每周复核 |
| 行为变更影响存量用户 | T1-20 版本策略与 T1-21 决策文档先行 |

## 13. EF Core AOT 结论的复核条件

当前结论依据官方文档"Native AOT 与查询预编译高度实验性、不适合生产，动态查询与 LINQ 查询表达式语法不支持"。复核触发条件：EF Core 发布声明支持 Native AOT 的正式版本，或本项目 T3 阶段启动时。复核内容：动态查询、`Contains` 分块、值转换器捕获状态三项是否解除限制。未复核前维持"不支持"结论。

## 14. 交付节奏

| 阶段 | 任务数 | 人日 | 出口条件 |
|---|---|---|---|
| 0 止血 | 13 | 16 | 锁定测试红转绿，真库通过，基线入库 |
| 1 正确性 | 21 | 47 | 并发用例全绿，零重复副作用 |
| 2 性能与 P2 | 13 | 49 | 每项按预注册判据判定 |
| 3 AOT | 10 | 26 | 三个 PublishAot 样本实跑 |
| 4 治理 | 7 | 19 | 跨栈契约覆盖五类存储，指标接入 |
| 合计 | 64 | 157 | 3 人并行约 13 周 |
