# ADR 047：Projection 2.0 —— 读模型抽象与在线双代重建

> 状态：**已采纳（2026-12-18，按 6.x 路线方案完整实施批准）**
> 日期：2026-12-18
> 关联：[方案 §5.6](../design/palddd-6x-roadmap-2026-12-18.md)、任务 M0-05/M5、ADR-028（增量回放续读）、ADR-044（Ops）、ADR-049（DDL/迁移）

## 消费状态

| 项 | 值 |
|------|-----|
| 落盘日期 | 2026-12-18 |
| 评审状态 | 已采纳：2026-12-18 用户批准按 6.x 路线方案完整实施；M0 探针结果已归档 |
| 兼容性 | 旧 `ProjectionProcessor`/`ProjectionRebuilder` 保持可用；旧 `RebuildAsync` 标为离线/破坏性 legacy；新表新增 |
| 触发原因 | Projection 仅到检查点层：无读模型存储抽象；全量 `RebuildAsync` 先 `ResetAsync` 再重放，不是在线双代原子切换；2026-12-15 评审曾暴露跨代重置确认缺陷 |

## 背景

1. `PalDDD.Projections` 目前提供 `IProjectionCheckpointStore`（`TryStartAsync`/`MarkCompletedAsync`/`MarkFailedAsync`/`ResetAsync`）、`IResumableProjectionCheckpointStore`（`GetResumePositionAsync`）、`IProjectionLeaseRenewalStore` 与三态 `IProjectionStartStateStore`；`ProjectionProcessor<TMessage>` 以租约方式处理事件并在 handler 成功后标记 Completed（at-least-once，handler 必须幂等）。
2. `ProjectionRebuilder<TMessage>.RebuildAsync` 先 `ValidateBatchConfiguration` 再 `ResetAsync`，随后从源全量重放；`ReplayAsync` 从续读水位增量补齐。没有读模型存储抽象，没有检查点与读模型同事务提交；全量重建期间读模型被清空/重放，无法在线服务。
3. 2026-12-15 全仓评审 R10 曾指出“重置前的完成请求能确认重置后的工作”（固定三元键 + revision 重用）；`3f3d25e` 引入 `ProjectionCheckpointEpoch`/`ProjectionCheckpointCursor` 修复了部分问题，但“在线双代 + 原子切换”仍未作为框架能力提供。
4. `EventLogReplaySource` 按流版本作为 position；EventLog 全局位置水位在并发写者下为近似（ADR-042），投影重建需要明确的源水位/切换协议。

## 方案

### 读模型存储抽象

| 方案 | 做法 | 优点 | 缺点 | 结论 |
|---|---|---|---|---|
| A 不做抽象，由应用自行写读库 | 仅保留检查点 | 不增加 API | 无法提供原子提交/双代读写路由；每次应用重复实现 | 否决（初始版本可保留自定义 store 回退） |
| **B 显式键文档/键值抽象 + 原子提交能力接口（推荐）** | `IProjectionReadModelStore<TKey,TModel>`（Get/Upsert/Delete/ApplyBatch），源生成 `JsonTypeInfo`；可选 `IProjectionAtomicCommitStore` 把检查点迁移与读模型批量写入同事务 | 覆盖常见读模型；AOT 安全；不重造 ORM；旧自定义 store 可回落旧路径 | 复杂查询仍需应用自建；新增表/DDL | **采纳** |
| C 通用 ORM/查询 DSL | 做完整仓储与 LINQ 查询层 | 功能强 | 范围失控、与 PalORM 职责重叠、AOT/性能风险 | 否决 |

### 在线双代重建

| 方案 | 做法 | 优点 | 缺点 | 结论 |
|---|---|---|---|---|
| A 继续在线下先清空再 Rebuild | 停写/清空后重放 | 实现简单 | 读模型服务中断；回滚困难；不符合“在线”目标 | 仅保留为 legacy |
| **B 代隔离 + 追平 + 切换门（推荐）** | 每投影/源持久 generation（Building/Ready/Active/RetiredPending/Retired/Failed/Cancelled）；G+1 后台回放；G 继续服务；追平后以切换锁暂停在飞批、校验源水位一致、单事务切 active；读侧解析 active generation；旧代清理 | 读服务不中断；可观测进度；旧代迟到写入可被 fence 拒绝 | 设计复杂、需大量并发/崩溃测试；无水位源需要停写窗口 | **采纳** |
| C 双写实时维护两代 | 活跃投影同时写 G 与 G+1 | 理论上缩短窗口 | 双重写失败/幂等/一致性复杂；handler 副作用翻倍 | 否决为首版（可在后续按需求另立 ADR） |

## 决策

**采纳读模型抽象方案 B + 在线双代重建方案 B。**

1. **读模型抽象**：在 `PalDDD.Projections` 新增 `IProjectionReadModelStore<TKey,TModel>`（显式键，支持 `GetAsync`/`UpsertAsync`/`DeleteAsync`/`ApplyBatchAsync`，仅接受 `JsonTypeInfo<TModel>`）；读模型文档携带 `schema_version` 与内容类型以便演进；复杂查询由应用自己的读库/仓储承担（非目标：替代 ORM）。
2. **原子提交**：新增可选能力接口（如 `IProjectionAtomicCommitStore`），PalORM 实现利用同一 `DataSession`/事务把检查点状态迁移与读模型批量写入原子提交；未实现该能力的自定义 store 保持旧行为（at-least-once + handler 幂等）。
3. **新表（演练形，最终以 ADR-049/DDL 为准）**：`projection_read_models`、`projection_generations`、`projection_generation_checkpoints`；按 generation 隔离检查点与读模型；旧 `projection_checkpoints` 保持兼容，不强制迁移旧投影实现。
4. **在线重建**：
   - `IProjectionGenerationStore` 管理生命周期；
   - `IOnlineProjectionRebuilder` 创建 G+1（Building）并从源起点回放到新代表/检查点；G 继续在线；
   - 需要源水位能力 `IProjectionSourceWatermark`（EventLog 源提供；无水位源要求停写/静默窗口，否则 fail-fast）；
   - `Promote`：取投影级切换锁/租约 → 暂停 G 在飞批（有界等待）→ 校验源水位未变且 G+1 已追平 → PalORM 事务内切 active generation、标记 G RetiredPending → 释放；旧代迟到写入被 generation/fence 拒绝；
   - 读侧 `IProjectionGenerationResolver` 解析 active generation（短 TTL 缓存/版本轮询），多实例切换时延有界；
   - 旧代保留期后 `Retire` 并清理读模型/检查点；默认 Promote 后不回滚（旧代缺切换后写入）；如需回滚须重建/追平后切回，写入文档。
5. **观测与 Ops**：构建进度、回放条数、追平滞后、切代耗时/失败/旧代拒绝等指标/Activity（低基数标签）；Ops/CLI 提供状态、generations、start rebuild、job 查询/取消、promote/retire（授权/审计/上限遵循 ADR-044）。
6. **兼容与验收**：旧 `RebuildAsync` 保留并标离线/破坏性 legacy；新增迁移指南与模板投影示例；三方言真库并发/崩溃/切换测试、持续写入下 Promote 无丢事件/旧代 fenced、读切代正确、AOT 样本覆盖；旧处理器路径回归不变。

## 后果

### 正面
- 读模型具备统一 AOT 安全的键值存储与原子检查点提交能力，减少应用重复实现。
- 在线重建允许读服务不停机，旧代保留可观测/排障，切换可审计。
- generation/fence 语义系统性解决重置前后处理者交错与迟到写入问题。

### 负面
- 新增表、DDL、迁移与清理策略；PalORM Store/Ops 实现工作量较大。
- 在线切换存在短暂写暂停窗口（有界等待），不是零停顿双写。
- 读侧缓存 active generation 带来最终一致切换窗口（≤ TTL），需在文档声明。

### 风险
- 并发/崩溃下切代丢事件或双写：M5 必须先做故障注入与多实例真库测试；无法证明则退回更强同步协议。
- 源无精确水位的自定义 replay source：fail-fast 要求停写；不得静默切代。
- 旧代清理与读模型保留策略配置不当：提供保守默认与运维入口（S1/S5）。

## 替代方案（已评估并拒绝）

- **只做文档化重建脚本**：无法提供原子切换、代隔离与运维可见性，拒绝。
- **双写 G/G+1 在线切换**：复杂度和一致性代价高，首版不做；后续确有零停写需求时另立 ADR。
- **把读模型抽象做成完整仓储/查询 DSL**：与 PalORM 职责重叠且超出框架边界，拒绝。
- **重置旧检查点后原地重建**：继续存在读服务中断与旧请求交错风险，仅保留为 legacy。
