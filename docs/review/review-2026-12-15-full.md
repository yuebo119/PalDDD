# Pal.DDD 全仓代码审查与性能优化方案

2026-12-15 · `dev` · 基线 `ea165fa50098ca232c9ec660c7505c12b3d0d7e8` · Windows x64 · SDK 11.0.101 · Release

**优先修复事件续读、Saga 提交和投影重置。** 目前可以在没有并发写入的情况下漏读事件，在业务步骤成功后丢掉 Saga 状态，也可以让重置前的处理者确认新一代检查点。扩大并发窗口会放大这些故障。性能投入优先给 SQLite 大批追加、动态规约构树、空批轮询和投影续读。

[复现与测量附录](review-2026-12-15-probes.md) 提供独立 C# 控制台源码和运行命令。本文只提交评审与方案，未修改生产代码或数据库结构。

## 一、先决定哪些行为可以发布

| 优先级 | 适用条件与影响 | 建议的发布条件 |
| --- | --- | --- |
| P0 | 全局增量消费者、EF 租约 Saga、带观察器的补偿流程、允许重置的在线投影可能发生静默漏读、业务重放或错误确认 | 启用相关能力前，先通过 R01、R05、R08、R10 的回归用例 |
| P1 | 批内冲突、取消、异常和跨组件组合导致部分写入、错误结果或停滞 | 每个适配器按相同输入核对返回值与持久状态。声明过的行为差异单列裁决 |
| P2 | 计数、引用寿命和扩展点的资源归还不符合契约 | 用计数器总和、弱引用及自定义异步源验证 |

下文 R01 至 R24 是 24 项运行观察，若干项有共同根因。除明确注明的源码推导，均有附录中的运行观察。P0 至 P2 是按后果和触发条件给出的实施顺序，不代表线上发生率。文件以仓库根目录为起点，正文中省略的目录与同段链接相同，行号对应上述提交。

### 先划清状态的归属

[项目引用](../../PalDDD.slnx) 与 [分层测试](../../test/PalDDD.DependencyInjection.Tests/ArchitectureBoundaryTests.cs#L88) 支持保留现有包边界。Core 定义实体与事件，CQRS 负责调用，Transactions 组织可靠交付，EventLog 和 Projections 分别拥有日志与投影进度，Dapper、PalORM、EF 实现存储。建议按业务不变量共享契约和测试，让 SQL 留在各适配器。不要用通用仓储或隐式命令事务把这些生命周期绑在一起。

| 谁决定结果 | 调用方依赖的事实 | 不能用来替代的信号 |
| --- | --- | --- |
| 事件日志 | 读者已看到所有更早的提交，后面不会再出现更小的可见位置 | 分配过的最大 ID |
| Saga 与投影 | 当前代的这一次租用成功提交了目标状态 | 对象仍在内存、owner 相同或重置后复用了版本号 |
| Outbox 与消费泵 | 每件消息都能追溯到已确认、待重试、已终止或明确待核实的结果 | 已开始发布、处理器返回、批次时间相同 |
| DI 与序列化 | 按显式注册调用并释放资源，返回对象符合目标类型 | 泛型约束通过、描述符相等或任务显示已完成 |

### 1. 事件日志必须区分已分配的位置与已经可以消费的前缀

**R01 · P0 · EF 全局游标越过后续提交。** [EventLogPositionReserver.cs](../../src/PalDDD.EventLog.EFCore/EventLogPositionReserver.cs#L88) 第 88、106–125、279–295 行为每个分配器保留一段位置。[EventLogDbContext.cs](../../src/PalDDD.EventLog.EFCore/EventLogDbContext.cs#L206) 第 29、103–130、206–216、675–679 行以最大提交位置限制全局读取。

在一个 SQLite 内存库中，A、B 各用默认分配器。对同一个流严格串行操作，每一步均等到完成。

| 步骤 | 已提交的流版本 | 分配的全局位置 | 读者看到的结果 |
| --- | ---: | ---: | --- |
| A 首次追加 | 0 | 0 | 尚未读取 |
| B 以 Exact(0) 追加 | 1 | 1000 | 全量读取版本 0、1，保存下次位置 1001 |
| A 以 Exact(1) 追加 | 2 | 1 | 从 1001 续读为空，从头全局读为 0、2、1，按流读为 0、1、2 |

数据库中三行都在。消费者只推进游标就会漏掉版本 2。分配器第 51–56 行提示了并发倒挂，但该反例没有并发事务。进程内共用分配器能避开此例的两段预留，不能保证跨进程提交顺序。按流的 [EventLogReplaySource](../../src/PalDDD.Projections.EventLog/EventLogReplaySource.cs#L84) 使用流版本，不属于这个复现范围。

**建议裁决**。保留现有物理位置，另建按日志分区维护的已发布序列。需要严格全局顺序时用单分区，先在短事务内锁定该分区的序号行，整批分配连续位置，事件与序号同事务提交。若写入吞吐不能承受串行点，改由独立发布者为已提交批次赋序，公开查询的可见延迟。跨分区只有局部顺序，不能继续对外承诺单一全序。旧游标无法仅按数字换算，迁移要从可核实边界重放，按事件 ID 去重并对账。

**验收**。把 A→B→A、分配后回滚、低位事务晚提交、两个进程重启放进 [EventLogWatermarkEfTests](../../test/PalDDD.Integration.Tests/EventLogWatermarkEfTests.cs#L118)。每轮读到的前缀拼接后，事件 ID 集合与全量记录一致且无重复，同一流版本严格递增。用独立连接和事务屏障补测 PostgreSQL、MySQL。

| 编号 | 观察与边界 | 根因、调整及验证 |
| --- | --- | --- |
| R02 · P1 | EF 在已跟踪事件、尚未写入时模拟保存取消。捕获异常后仍有 1 条 Added，同一上下文稍后普通保存实际写入 1 条 | [AppendCoreAsync](../../src/PalDDD.EventLog.EFCore/EventLogDbContext.cs#L409) 第 409–486 行只在成功与特定数据库异常中清理。把构造和保存放进统一清理边界，按本次新增的 Entry 精确分离。后续保存应写入 0 条该批事件，其他跟踪对象不受影响 |
| R03 · P1，契约选择 | SQLite 无外部事务，最后一条复用首条 ID。64、65、128 条失败后分别留下 0、64、127 条 | [DapperEventLog.cs](../../src/PalDDD.Dapper/DapperEventLog.cs#L228) 第 228–231 行已声明部分写入，275–318、407 行使其受批宽影响。[IEventLog](../../src/PalDDD.EventLog/IEventLog.cs#L10) 未区分。建议一次逻辑追加默认原子，无外部事务时只为多语句路径自建事务。有外部事务时约定回滚责任或保存点。若保留部分导入，另给明确的已提交范围 |
| R04 · P1 | Dapper 入口传已取消令牌仍写入 1 行。同类 EF、内存入口显式检查 | [AppendAsync](../../src/PalDDD.Dapper/DapperEventLog.cs#L77) 第 81–100 行收到令牌，110–113 行内层已没有该参数。入口和进入写事务前检查，向可取消命令传递令牌。提交结果不明时禁止直接重试，已提交后的辅助水位更新独立收尾 |

### 2. Saga 必须让业务状态服从同一份租约凭证

**R05 · P0 · 正常的 EF 单笔租用路径无法保存。** [SagaStateDbContext.cs](../../src/PalDDD.Transactions.EFCore/SagaStateDbContext.cs#L571) 第 591–592 行返回未跟踪对象，第 645–646 行保存时对 Detached 返回 0。[ExecuteLeasedAsync](../../src/PalDDD.Transactions/Saga/Saga.cs#L356) 第 356–399 行先执行业务，再把 0 解释为丢租。用三个上下文分别建行、执行、回读，业务计数 1，抛出 `SagaFenceLostException`，库中为 `Start@2`。没有其他持有者。不能简单把 0 改成 1，数据库仍没有保存 `Done`。

[内存端到端测试](../../test/PalDDD.Transactions.Tests/SagaExecuteLeasedTests.cs#L20) 与 [EF 租用释放测试](../../test/PalDDD.Integration.Tests/SagaCrossStackMatrixLeaseTests.cs#L100) 各自能通过。缺失的交叉断言是在 EF 租用返回的对象上执行业务，再通过新上下文验证保存。应将成功、补偿、原实例和替换实例都加入四种存储的同一套契约测试。

**R08 · P0 · 观察器超时导致业务重做。** [Saga.cs](../../src/PalDDD.Transactions/Saga/Saga.cs#L531) 第 531–544 行放过取消异常，第 618–659 行仅在外层令牌已取消时跳过重试，第 680–691 行将完成通知放在业务重试内。仅让 `SagaStepCompleted` 的接收器抛 `TaskCanceledException`，外部令牌正常，重试一次，延迟为零。观察到步骤执行 2 次，补偿 1 次。普通非取消异常被隔离，不能以它代替此测试。完成通知应在业务重试边界外，单独记录观察失败。业务已完成后收到取消也须先确定提交结果。

| 编号 | 运行观察 | 应保留的不变量 |
| --- | --- | --- |
| R06 · P1 | 步骤返回新状态对象，未复制 ID。[Saga.cs](../../src/PalDDD.Transactions/Saga/Saga.cs#L485) 合并轨迹后直接保存返回对象。[DapperSagaStateStore](../../src/PalDDD.Dapper/DapperSagaStateStore.cs#L265) 更新未命中又插入，方法成功，库中同时存在原 `Start@2` 和新 `Done@0` | 允许替换业务快照时也必须保留租用的 ID 与预期版本。创建与推进分开，推进不允许回退成新增。PalORM 第 300–320 行有同形分支，待实测 |
| R07 · P1 | 让 A、B 都到版本 1，仅在数据库把 B 推进到 2。批量返回 `[0,0]`，实际为 `A2@2,B@2`，调用方仍为 `1,1` | [逐行结果契约](../../src/PalDDD.Transactions/Saga/ISagaStateStore.cs#L247) 要求已生效返回 1。[Dapper](../../src/PalDDD.Dapper/DapperSagaStateStore.cs#L542) 与 [PalORM](../../src/PalDDD.PalORM/Stores/PalOrmSagaStateStore.cs#L545) 在部分命中时跳过整块回写。应按成功主键映射出 `[1,0]`，或回滚整块后才返回全 0。成功提交后再更新内存 |
| R09 · P1，终态语义待定 | 内存 Saga 第一次失败补偿后为 Compensated，仍保留 Start。同类型事件再次送达后执行、补偿计数都从 1 变为 2 | [FindStep 入口](../../src/PalDDD.Transactions/Saga/Saga.cs#L431) 与 [单笔租用](../../src/PalDDD.Transactions/Saga/InMemorySagaStateStore.cs#L213) 未共同限制终态。建议普通事件不重开终态，确有业务需要时定义带新操作号的显式重启。不要只靠改状态名绕过路由 |

**统一提交方案**。在 Transactions 中定义租约返回的不可变凭证，携带原始 ID、持有者、租约代号与预期版本。状态对象只带业务变更。适配器按凭证执行条件更新、版本递增和释放，返回成功、过期或冲突。异常路径也校验代号，避免同一 owner 重入后旧任务释放新租约。EF 可以使用独立短上下文或显式条件写入，避免将整张对象图无差别标成 Modified。直接更新与跟踪对象混用时须处理两个视图的一致性，参见 [EF Core 官方说明](https://learn.microsoft.com/en-us/ef/core/saving/execute-insert-update-delete#change-tracking)。

数据库条件更新无法撤销已经发生的外部操作。建议步骤使用稳定的业务操作号，同一业务重试复用该号，租约代号只用于并发控制。对外消息随状态一同写入事务性 Outbox，外部服务另行支持幂等。

### 3. 投影重建应切换代号，不能重用旧检查点身份

**R10 · P0 · 重置前的完成请求能确认重置后的工作。** 在同一投影 P、源 S、位置 0 上执行 A 取得租约、Reset、B 重新租用、A 迟到完成。A、B 的 revision 都是 1。内存存储保留 Processing，Dapper 与 EF 的 SQLite 实现均变为 Completed，此时 B 尚未处理消息。

[DapperProjectionCheckpointStore.cs](../../src/PalDDD.Dapper/DapperProjectionCheckpointStore.cs#L507) 第 507–537 行以三列键、revision 及状态完成，重置删除行。[EF 实现](../../src/PalDDD.Projections.EFCore/ProjectionCheckpointDbContext.cs#L214) 第 214–218、320、443、462–473 行也会重用版本。[内存实现](../../src/PalDDD.Projections/InMemoryProjectionCheckpointStore.cs#L185) 另比较对象引用。PalORM 同形条件见 [第 187、223 行](../../src/PalDDD.PalORM/Stores/PalOrmProjectionCheckpointStore.cs#L187)，尚未执行同一交错。仅在所有旧处理者都已退出后离线重建，可以避开这个交错。

**建议**。每个投影与源拥有持久代号。校验配置后，新建一代，租用、续期、完成、失败均同时比较代号和 revision。在线重建写入隔离的读模型版本，追平后原子切换当前代，旧代保留到验收结束。只改检查点无法撤销旧处理者对读模型的晚写。无法隔离读模型时，选择停写、排空和离线切换，明确恢复点。

| 编号 | 观察与证据 | 修复设计与锁定断言 |
| --- | --- | --- |
| R11 · P1 | 位置 0 已被占用，源只返回一条，默认批宽 1000，结果为 `(0,false)`。[ProjectionRebuilder.cs](../../src/PalDDD.Projections/ProjectionRebuilder.cs#L310) 第 317–321 行只为满批或时间触发分支设置停止标记，326–330 行尾批遗漏 | 满批、时间触发与尾批走同一结果归并，区分全已完成、持有中和已推进。宽度 2 和 1000 的持有中尾批都应返回 `(0,true)`，全已完成仍为 false |
| R12 · P1 | 先完成位置 0，再令刷新间隔等于默认处理超时 5 分钟。重建抛异常后原检查点已不存在。[同文件](../../src/PalDDD.Projections/ProjectionRebuilder.cs#L76) 第 82 行先重置，第 210–230 行才检查 | 在任何写入之前生成不可变的执行计划，校验刷新间隔、存储能力和目标。非法参数、缺少续读能力都应保持旧代不变 |
| R13 · P2 | 批宽 1、单个成功事件，方法返回 1，计数器总增量 2。[ProjectionProcessor](../../src/PalDDD.Projections/ProjectionProcessor.cs#L182) 与重建器第 343、347 行都记账。第 140 行及重建器第 90、128 行对失败也有双计数路径，后者为源码推导 | 事件成功只由处理器计一次，批量成功按实际条数计。独立区分重建调用失败。[ProjectionTests](../../test/PalDDD.Integration.Tests/ProjectionTests.cs#L108) 要对隔离监听区间求和，不能仅判断包含某个值。断言批宽 1、2、1000 的总量相同 |

### 4. Outbox 和批量消费必须逐条交代结果

当前串行和并发路径分别包含消息解析、发布、确认和重试逻辑。建议只让调度器控制同时在途数，其余状态转换由一处实现。每条消息都应处于可解释状态，包括尚未发送、已发待确认、写入已确认、可重试、已终止和结果未知。数据库事务内不能等待远程发布。

**R14 · P1 · 自动并发时，中间一条坏数据中断整批。** 用支持并发且不支持原始字节发布的替身，按顺序输入 JSON 字符串、数字、字符串，目标类型为字符串。[OutboxBatchProcessor.cs](../../src/PalDDD.Transactions/Outbox/OutboxBatchProcessor.cs#L231) 第 231–315 行串行路径把反序列化包在逐条处理内，第 584–611 行并发路径在单条发布保护之前解析，异常跳过第 659–660 行的完成队列排空。

| 模式 | 已调用发布 | 批后 Pending | 重试增量 | 仍持租约 |
| --- | ---: | ---: | ---: | ---: |
| Serial | 2 | 1 | 1 | 0 |
| Auto | 1 | 3 | 0 | 3 |

原始字节直发不经过此反序列化分支。回归用例应覆盖首、中、末条异常及异步完成乱序，要求有效消息继续、已发消息收尾、错误条目单独计次。进程退出等无法确认的情形仍需消费端幂等。

**R15 · P1 · 批量确认失败可产生不可再租的 Pending。** SQLite 内存库仅在写 Processed 时模拟失败，两条消息都已发布，`MaxRetryCount=1`。推进一天再轮询，两行仍为 Pending、重试次数 1，发布总数仍为 2。[批量异常分支](../../src/PalDDD.Transactions/Outbox/OutboxBatchProcessor.cs#L707) 第 707–739 行无条件逐条释放，与第 371、526 行的上限分支不同。应把发布失败与确认失败拆开，后者使用可复核的待确认状态、有限重试和人工对账出口。限制不变时不能出现既不可租、又不在终态查询中的行。

**R16 · P1 · 批量补偿会撤销其他处理者的确认。** A 租两条，过期后 B 重租其中一条并完成。让 A 以相同的 `processedAt` 批量确认，Dapper 返回 1，库中两条却都为 Pending。[DapperOutboxStore.cs](../../src/PalDDD.Dapper/DapperOutboxStore.cs#L556) 第 556–590 行对整批原始 ID 按时间戳回退，无法识别 B 的写入。[PalORM](../../src/PalDDD.PalORM/Stores/PalOrmOutboxStore.cs#L539) 第 539–579 行采用相同条件。该复现要求时间戳相同，只在 Dapper SQLite 验证。建议保留现有整批回退期望，在同一短事务或保存点内检查命中数，部分命中只回滚自己写入的行。扩充 [OutboxBatchMarkPartialHitTests](../../test/PalDDD.Integration.Tests/OutboxBatchMarkPartialHitTests.cs#L29)，要求 B 的完成状态不变且方法返回值等于净变更数。

| 编号 | 边界与复现 | 结构性调整 |
| --- | --- | --- |
| R17 · P1 | [InMemoryOutboxStore.cs](../../src/PalDDD.Transactions/Outbox/InMemoryOutboxStore.cs#L126) 第 126–166、353–370 行，租期 1 秒，失败后改为第 30 秒重试，第 2 秒查询 0 条却租到 1 条。旧队列项仍指向同一对象 | 入队携带调度代号，出队同时校验当前代号与实际到期时间。重排、死信重入和释放共用一条调度路径 |
| R18 · P1 | 同文件第 131–138、462–490 行，重试次数 2，上限 2 时队列弹出丢弃，再调到 3，查询 1 条、租到 0 条。压缩重建队列才可能恢复 | 受配置限制的消息单独索引，配置改变时重排，避免原地反复弹入。测试上限下调、恢复且期间无新增消息 |
| R19 · P1，时序相关 | [MessageBatchPump.cs](../../src/PalDDD.Messaging/MessageBatchPump.cs#L203) 第 203–241、297–325、352–363 行，组批等待取消时，已从通道取出但未交给处理器的列表没有被收尾。单条输入、宽度 8，三次均为处理 0、确认 0、拒绝 0。宽度 1 对照为 1、1、0 | 停止接收后由泵统一结算当前列表和通道余项，结算通道保持可用至结束。已接收数应等于已结算数加明确移交数。替身不能证明真实代理最终丢消息，需分别验证 RabbitMQ 重投与 Kafka 位点 |

### 5. 领域派发、异步资源和消息类型

| 编号 | 实测与位置 | 变更和验收 |
| --- | --- | --- |
| R20 · P1 | [Dispatcher.cs](../../src/PalDDD.CQRS/Dispatcher.cs#L321) 第 321–324 行同步释放自建作用域。只实现异步释放的 Scoped 处理器已执行 1 次，释放 0 次，调用方收到 InvalidOperationException | 自建作用域异步释放，借用作用域归调用者。超时放弃等待时要明确谁持有仍在运行的处理器及作用域。对 Inbox、Outbox、Saga、Retention 和通知器的自建作用域做相同组合测试 |
| R21 · P2 | [CommandHandler.cs](../../src/PalDDD.CQRS/CommandHandler.cs#L69) 第 69–74 行的 Unit 快速路径返回共享装箱，已成功的自定义异步源 GetResult 次数为 0，直接 await 为 1。[QueryHandler](../../src/PalDDD.CQRS/QueryHandler.cs#L34) 同形 | 同步成功先消费一次结果，再复用 Unit 箱。检查 Outbox 第 628–631 行和 [流式释放](../../src/PalDDD.Hosting.AspNetCore/AspNetCore/EndpointExtensions.cs#L535) 第 535、589 行。只透传原任务的路径不重复消费。依据 [CA2012](https://learn.microsoft.com/en-us/dotnet/fundamentals/code-analysis/quality-rules/ca2012) |
| R22 · P1 | [AddPalEventHandler](../../src/PalDDD.DependencyInjection/ServiceRegistration.cs#L565) 显式注册 Paid 与处理 DomainEvent 的逆变 Audit，泛型容器解析 1 个，实际派发调用 0 次。[EventHandler.cs](../../src/PalDDD.Messaging/EventHandler.cs#L54) 暴露实现形参，派发器按运行时精确匹配 | 启动时保留显式注册的事件类型，生成闭合的解析及调用委托。保持精确匹配，未显式订阅的派生类型不广播。测试同一实现注册两个目标、重复注册、调用顺序和 Scoped 实例身份 |
| R23 · P2 | [IMessageSerializer](../../src/PalDDD.Serialization/IMessageSerializer.cs#L42) 声明返回后不持有目标。[JsonMessageSerializer](../../src/PalDDD.Serialization/JsonMessageSerializer.cs#L245) 第 245–258 行复用线程静态 writer。直写 1 MiB 外部缓冲后弱引用仍存活，同线程改写另一缓冲再回收才释放 | 在 finally 解除外部目标引用，统一所有入口的重入与池归还策略。验证成功、转换器异常、大缓冲与长期空闲线程。证据只表明最后一个目标被延长持有 |
| R24 · P1 | 非泛型 [MessageUpgradeStep](../../src/PalDDD.Serialization.Evolution/MessageUpgradeStep.cs#L40) 配置同名 v1 String 到 v2 Int32，转换器原样返回输入。[Upgrade](../../src/PalDDD.Serialization.Evolution/MessageEvolutionPipeline.cs#L99) 第 99–123 行只核对描述符，实际返回 String | 在每步转换后验证实际返回类型和空值策略，错误应带消息名与版本。优先使用泛型注册，非泛型也需防止错误结果通过末步校验 |

### 6. 还需要验证的跨组件条件

以下为源码推导，未并入上面的运行发现数。

- **消息演进**。[KafkaBroker](../../src/PalDDD.Messaging.Kafka/KafkaBroker.cs#L315) 第 207–215、315–325、409–412、960–969 行与 [RabbitMqBroker](../../src/PalDDD.Messaging.RabbitMQ/RabbitMqBroker.cs#L405) 第 405–433、550–553、686–691 行均以名称路由。默认追踪头没有自动携带源版本，消费使用订阅描述符。业务手工升级或按版本拆分路由可避开。若承诺同名多版本混用，应给对象发布和 raw 发布同一套版本头及格式头，消费端先选源描述符，显式调用升级链。验收用 v1 缺字段、v2 必须由转换器补值的真实双代理回环。
- **单笔租用与回读**。[Dapper](../../src/PalDDD.Dapper/DapperSagaStateStore.cs#L208)、[PalORM](../../src/PalDDD.PalORM/Stores/PalOrmSagaStateStore.cs#L231)、EF 均有更新后按 ID 回读的路径。若在两命令间停顿至租约失效，原持有者可能读到继任者的版本。用命令拦截器暂停 A、推进时钟、B 接管、恢复 A，要求 A 不执行业务。另测同 owner 两次申请和旧释放。
- **MySQL 分片预算**。[EffectiveBatchRowLimit](../../src/PalDDD.Dapper/DapperEventLog.cs#L433) 从首段估算行数，第 292 行复用步长。仅计载荷，输入 1、1、5、5、5、5 MiB 时首组 7 MiB，次组 15 MiB，超过方法内 8 MiB 目标。每个偏移重新累加字节并受行数限制，单条超目标有明确策略。这里只证明内部预算失效，未证明服务器拒收。
- **幂等记录寿命**。[InMemoryIdempotencyStore](../../src/PalDDD.Idempotency/InMemoryIdempotencyStore.cs#L15) 第 15–40、56–111 行只在同键访问时移除过期行。该实现标注用于测试或原型。持续使用一次性键时，过期并不自动释放驻留对象。若用于长期运行进程，应测试固定吞吐跨多个保留周期的存活数，按到期时间增量清理，保留处理中的租约并防止旧索引删除新代。

## 二、性能投入顺序与验收

这里按故障影响、算法成本和已测分配决定顺序。没有生产请求分布、数据库往返延迟、消息大小分位数或业务 SLO，不能断言某个批宽或并发度在所有部署上都最优。所有数字来自当前提交的独立运行或明确标注的计算。没有使用历史跑分作为基线。

### A. 先消除 SQLite 大批追加的成本突变

[原始分支](../../src/PalDDD.Dapper/DapperEventLog.cs#L275) 在 64 条以内使用多值插入，超过 64 时 SQLite 跳过分块分支，改成逐条发送。在已开启的同一事务内，对相同事件比较一次公开调用与预先拆成最多 64 条的多次公开调用。两侧复用事件和输入数组，都用保存点复位，样本不含建库及输入准备。每组预热 32 次、采样 48 次，正反顺序各一组。使用仓库 SQLite DDL，没有额外水位表。附录的同步完成检查用来保证线程分配读数有效。

| 事件数 | 当前 B/批 | 分段对照 B/批 | 仅计事件 INSERT 语句数，按源码计算 |
| ---: | ---: | ---: | ---: |
| 64 | 609,672 | 609,672 | 1 → 1 |
| 65 | 1,066,368 | 627,544 | 65 → 2 |
| 128 | 2,096,040 | 1,216,864 | 128 → 2 |
| 256 | 4,188,072 | 2,431,248 | 256 → 4 |

128 条时每批少分配 879,176 B，约 41.94%。表中取附录复跑结果。每个公开调用还会检查版本，表末列并非全部 SQL 次数。SQLite 在进程内运行，语句数不能换算成远端网络往返。

**推荐实现**。让逻辑追加拥有事务、版本验证、冲突判别与最终位置。方言只负责把当前剩余事件切成受参数数、行数和字节约束的片段并写入。第一段验证预期版本，后续使用已确定的连续流版本，数据库唯一约束继续检查冲突。所有段成功后才推进水位和记录成功计数，外层事务由调用方提交时必须区分写入与提交。保留单条入口，禁止用全局位置连续性猜测末位。

**验收**。补测 1、2、63、64、65、127、128、256 条及大载荷，收集数据库命令数、B/批、每批提交次数与实际耗时分布。加入中间段重复、末段重复、版本冲突、外部事务取消与回滚。未通过 R03 时不扩大批次。对照片段提前构造，生产实现的切片成本仍须计入。

### B. 将规约构树改为只绑定一次参数

[ISpecification.cs](../../src/PalDDD.Core/ISpecification.cs#L119) 第 119–129、147–157、173–181 行对每层组合重新访问子树。对于每叶包含一次参数引用的左结合 `And` 链，参数访问次数为 `2 + 3 + … + n`。64 个条件对应 2,079 次访问。平衡组合可以降低树高，但每一层仍在重复绑定。

| 条件数 | 左结合 B/次 | 平衡树 B/次 | 共享根参数的纯 And 原型 B/次 |
| ---: | ---: | ---: | ---: |
| 2 | 504 | 504 | 472 |
| 8 | 5,544 | 4,664 | 952 |
| 32 | 54,504 | 25,144 | 2,872 |
| 64 | 191,464 | 55,864 | 5,432 |

预先构造 `x => x > i` 叶及两种规约树。每组预热 32 次，测 512 次，只计 `ToExpression()` 或对照构树，不含编译、查询翻译与数据库。正反顺序读数一致。64 条时纯 And 原型比分层重写少分配 97.16%。原型直接消费预建叶数组，未计通用树遍历，表达式字符串相同不能证明所有语义相同。

**推荐实现**。对内置 And、Or、Not 引入内部构树入口，一次创建根参数，按原顺序展开，叶子调用一次 `ToExpression()` 并仅替换其自由参数，最终生成一次 Lambda。保留第三方规约入口，避免缓存捕获可变状态的表达式。对高深度采用显式栈，保持短路顺序与嵌套 Lambda 作用域。不要改变公开接口或引入运行时反射。

**验收**。用 [SpecificationTests](../../test/PalDDD.Core.Tests/SpecificationTests.cs) 和 [EF 翻译测试](../../test/PalDDD.Repository.EFCore.Tests/SpecificationEfTranslationTests.cs) 追加混合树、空值、捕获值变化、相同参数名不同实例、短路右侧抛错，与 `IsSatisfiedBy` 和 SQLite 实际查询结果逐条比较。常见的 1–2 条条件路径若明显退化，应保留直接路径。仅使用简单规约的业务可后移此项。

### C. 让空轮询不建立消息调度器

使用同一内存存储、默认选项和支持并发的同步替身，无消息、无活动监听器。预热 32 次、每组 10,000 次，两种顺序结果一致。直接空租用分配 32 B/次，完整 Serial 为 232 B/次，Auto 为 2,696 B/次。直接租用只作成本参照，不承担完整处理器职责。

[ProcessBatchCoreAsync](../../src/PalDDD.Transactions/Outbox/OutboxBatchProcessor.cs#L95) 在租用后仍选择分区路径。[并发路径](../../src/PalDDD.Transactions/Outbox/OutboxBatchProcessor.cs#L567) 会分配窗口、通道和待确认集合。建议先记录租量、必要活动和空批结果，零条时直接返回无积压。非空批再按代理能力分配窗口。保留无消息时的唤醒机制、动态选项和故障可见性。

带负载时把并发上限定义在处理器总量上，同时约束分区数和每分区在途数。先按顺序要求分组，同一业务键有序发送，跨键才能并发。对 0、1、半批、满批和连续满批分别采样，记录在途峰值、租期剩余量、确认延迟、重复交付及分配。空批优化不能牺牲 R14–R19 的确认语义。

### D. 按持续负载重做数据库验证

| 目标 | 当前证据与建议 | 可证伪验收 |
| --- | --- | --- |
| 投影续读 | [ProjectionProbe](../../bench/PalDDD.Benchmarks/ProjectionProbe.cs#L16) 实测 100,000 条，批宽 1、100、1000 的 TryStart 与 Completed 合计分别为 200,000、4,000、400。装饰器未计 Get、续读、续租。宽度 1000、首次、无提前冲刷时，另有首尾各 100 次读取与 1 次续读，共推导 601 次存储接口调用 | 用数据库命令拦截器计量，不能把 400 当 SQL 总数。历史行数从 1,000 增到 1,000,000，增量固定为 0 或 1，比较扫描行、B/次、p95 与恢复正确性 |
| 连续完成游标 | [Dapper](../../src/PalDDD.Dapper/DapperProjectionCheckpointStore.cs#L342) 与 [PalORM](../../src/PalDDD.PalORM/Stores/PalOrmProjectionCheckpointStore.cs#L245) 续读做位置转换和聚合，[EF](../../src/PalDDD.Projections.EFCore/ProjectionCheckpointDbContext.cs#L351) 存在整源物化分支。对明确有序且位置可比较的源，按投影、源、代号持久化连续完成游标，单独记录未完成区间 | 无新增数据时只按主键读取游标，扫描量不随历史增长。组首或组末冲突、读模型已写但确认失败时均不跨缺口。任意字符串位置及非连续源保留原路径 |
| 单笔 Saga | Dapper 和 PalORM 的成功更新路径包含授予、取回、保存、释放四个主要命令。建议支持返回行的方言合并授予与取回，按代号合并保存与释放 | 目标是这四个主要命令降至两个，未实测。无返回行能力时在短事务内读取并校验代号。不能把业务处理包进长期持锁事务。分别测无争用、同键争用和租期过期 |
| 领域派发 | [DomainEventDispatcher](../../src/PalDDD.Messaging/DomainEventDispatcher.cs#L65) 首次派发解析全体处理器再分组冻结。结合 R22，在容器启动时构建按显式事件类型索引的闭合工厂，只在当前作用域解析命中者 | 固定一个命中者，注册 1、32、256 个无关处理器，比较构造次数、首派分配和后续吞吐。保留手工非泛型注册的兼容路径，不能把 Scoped 实例移入单例 |

### E. 怎样决定是否采纳

1. **以当前负载选顺序。** 已核对 [预算](../../perf-budgets.md)、[注册表](../../bench/bench-registry.json) 与本地 `.ai/perf-ledger.md` 的范围。以上建议来自当前实现和新增边界负载。源码中 [Dapper](../../src/PalDDD.Dapper/DapperEventLog.cs#L261) 与 [PalORM](../../src/PalDDD.PalORM/Stores/PalOrmEventLog.cs#L155) 有“登记延后”及后续批量分支并存的注释。MySQL 是否扩大批量策略留待异宽载荷实测和维护者裁决，不按注释断言整条路径缺失。
2. **先过正确性，再做性能对照。** 同一 SDK、构建模式、数据库版本和数据分布交错运行基线与候选。把新增场景放入对应的 `persist`、`framework`、`delivery`、`saga` 车道。用 BenchmarkDotNet 分配诊断器复核，单独统计 SQL、扫描行和重试数。异步跨线程负载不得套用附录的当前线程计数。
3. **分别观察容量与延迟。** 记录成功业务操作数、B/成功操作、命令数、p50/p95/p99、CPU、GC 和重复率。耗时只判断趋势，按仓库预算检查统计误差。经验收益小、负载罕见时，保留简单实现。没有新的数据前不扩大默认批宽、不更换序列化协议、不引入通用缓冲池。
4. **区分迁移和回退。** 新代号与新游标先增量建表或加列，影子读比对事件 ID 和最终状态，不双执行业务。切换前保存旧读模型和游标。出错先暂停推进、核实最后连续确认点、回切读模型，按稳定操作号对账。禁止按旧最大值直接续跑。纯构树与空批路径可以独立回退。

## 三、实施批次与验证记录

| 批次 | 变更边界 | 完成标准 |
| --- | --- | --- |
| 1 | 在现有测试工程引入 R01–R24 的失败断言，先锁定 P0。时序场景以同步点代替睡眠 | 在当前实现上观察预期的失败，成功对照继续通过。真实存储必须回读数据库 |
| 2 | EventLog、Projection、Saga 分别定义游标、代号和条件提交的契约，适配器共享行为测试 | 无漏读、旧代不能写入新代、单步正常保存、观察失败不重做。公共行为变更同步 API 快照、注释、文档和 CHANGELOG |
| 3 | 收敛 Outbox 状态转换及消费关闭流程，补领域派发和异步资源测试 | 每条已接收消息都有可核实的结果，回退不会覆盖别的持有者。分别执行真实 Kafka、RabbitMQ 和数据库故障用例 |
| 4 | 分开提交 SQLite 分片、规约构树和空批路径，之后评估持久化游标 | 基准证明目标负载获益且常见路径不退化。受影响的 AOT 支持组件重新 PublishAot 并运行样例。EF 等显式排除组件分开报告 |

**对方案最强的反对意见**。严格全局序列会引入串行提交点，代号和历史读模型会增加存储与切换成本。若应用只按单流订阅且重建始终离线，优先收紧能力声明并限制使用范围，避免为从未使用的全局有序消费付费。需要可靠全局续读的应用必须有可证明的发布顺序。

### 代码读取范围

在干净工作树上按 Git 跟踪文件逐个重新读取，未复用旧审查清单、索引或基准结果。Roslyn 解析全部 C# 语法树，提取方法、调用、循环中的异步操作与测试位置。另读取并解析工程 XML，核对工作流、SQL 和钩子。通过文件系统枚举与逐文件物理行数交叉核对，排除构建输出和 `scripts/.probe-dump` 生成片段。

| 目录 | C# 文件 | 物理行 |
| --- | ---: | ---: |
| src | 274 | 57,418 |
| test | 243 | 62,460 |
| scripts | 51 | 20,971 |
| bench | 18 | 6,890 |
| samples | 10 | 1,935 |
| 合计 | 596 | 149,674 |

加上 65 个项目、6 个 props、2 个 targets、1 个解决方案、5 个工作流、4 个 SQL、2 个 Git 钩子，清单共 681 个文件。机器读取覆盖全部上述文件，逐段语义复核集中在报告涉及的调用链。结束时按 SHA-256 复核上述清单，内容没有变化。全量读取不代表每个方法都经过逐行正确性证明。安全范围限于工程防护与测试边界，未进行漏洞挖掘或利用验证。已核对 [CodeQL 工作流](../../.github/workflows/codeql.yml) 的 C# 配置及 [CI 的 AOT 任务](../../.github/workflows/ci.yml#L306)。配置存在不证明任务实际通过。

### 实际执行与排除范围

- `dotnet build PalDDD.slnx -c Release --no-incremental -p:RestoreForce=true -p:RestoreNoCache=true -p:UseSharedCompilation=false -m:5` 退出 0，0 警告、0 错误。测试使用该次新构建的产物。
- 逐项目执行 `dotnet test <项目> -c Release --no-build --verbosity minimal`。13 个完整项目合计 1,398 项，涉及分析器、CQRS、压缩、Core 两个项目、DI、EventLog、Hosting、Messaging、Projections.EventLog、Repository.EFCore、Serialization 和 Transactions。
- 另在 Integration 选 9 个类共 73 项，PalORM 选 6 个类共 68 项。合计 **1,539 项通过，0 失败，0 跳过**。以最后一次同范围结果去重，逐项目控制台摘要与 TUnit HTML 内的测试记录独立核对。下面两条命令从仓库根目录执行。

```powershell
dotnet test test/PalDDD.Integration.Tests/PalDDD.Integration.Tests.csproj -c Release --no-build --verbosity minimal -- --treenode-filter '/*/*/(ProjectionTests|SagaCrossStackMatrixTests|EventLogWatermarkEfTests|SagaStateEfCoreTests|DapperBatchMarkSqliteTests|EfCoreBatchMarkSqliteTests|PalOrmBatchMarkSqliteTests|OutboxBatchMarkPartialHitTests|MessageEvolutionTests)/*'
dotnet test test/PalDDD.PalORM.Tests/PalDDD.PalORM.Tests.csproj -c Release --no-build --verbosity minimal -- --treenode-filter '/*/*/(PalOrmEventLogWatermarkTests|PalOrmProjectionCheckpointStoreTests|PalOrmSagaStateStoreTests|PalOrmOutboxStoreTests|PalOrmInboxStoreTests|PalOrmIdempotencyStoreTests)/*'
```

- `dotnet run --no-build -c Release --project bench/PalDDD.Benchmarks -- --smoke` 退出 0，6 项分配预算通过。每项 1,000,000 次，Success、Failed、SmartEnum、RaiseEvent、无监听 Outbox 和事件追加活动入口分别为 0.000、40.000、0.000、128.001、0.002、0.000 B/op，按程序输出精度记录。
- 同一入口改为 `--m2-probe` 退出 0。附录生成的临时控制台也已从 Markdown 提取复跑，退出 0。独立观察不计入 TUnit 通过数。
- **未覆盖** Integration 与 PalORM 其余测试、Messaging.Integration、外部 PostgreSQL、MySQL、Kafka、RabbitMQ、完整 BenchmarkDotNet、持续负载、故障重启、原生 AOT 发布与运行。未实施修复，也未证明候选方案的端到端吞吐收益或 AOT 兼容性。
