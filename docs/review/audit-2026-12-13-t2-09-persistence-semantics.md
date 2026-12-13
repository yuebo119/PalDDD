# T2-09 持久化语义批次查证记录（2026-12-13）

> 范围：`docs/review/optimization-plan-2026-12-12.md` T2-09 的 12 项关键词。
> 方法：逐项在 `src/` 定位实现形态与既有锁定测试/决策注释，判定「已实现 / 无缺陷 / 待修」。
> 本轮结论：12 项均未定位到与条目描述相符的缺陷，不改代码。
> 边界：本记录是**实现形态核对**，不是独立故障注入；「未定位缺陷」不等于「已证明无缺陷」。

| 关键词 | 结论 | 证据位置 |
|---|---|---|
| ReloadAsync | 已实现 | `SagaStateDbContext.cs:355` 租约后 `Entry(state).ReloadAsync(ct)` 重载被并发修改的状态 |
| Skip 分页 | 热路径不适用 | 三方言租约均走单语句原生语句（`LeaseViaPostgreSqlAsync` / `LeaseViaMySqlAsync` / `LeaseViaSingleStatementSqliteAsync`）；`SagaStateDbContext.cs:185` 的 `Skip/Take` 仅是无法识别 provider 的保底路径，且循环内对未选中实体逐页 `Detach`（v27 P3） |
| 部分索引 | 已实现 | `docs/sql/postgresql/000_schema.sql:23,25,43`：`idx_outbox_due ... WHERE status = 0`、`idx_outbox_processed ... WHERE status <> 0`、`idx_inbox_processed ... WHERE status = 2` |
| Inbox 往返 | 已实现 | PG/SQLite 批量认领单语句 UPSERT + RETURNING（每块 1 往返）；MySQL 令牌回读（每块 2 往返）；批量标记按 `ProcessingStartedAt` 分组后每 400 行 1 条 UPDATE（T2-04 起 PG 为 `= ANY(@ids)` 固定模板） |
| 双时钟 | 已实现 | `src/PalDDD.Transactions/` 与 `src/PalDDD.Projections/` 零 `DateTimeOffset.UtcNow`，全部经 `TimeProvider` 注入 |
| Hi/Lo | 已实现 | EF EventLog 位置由 Hi/Lo 分配（`EventLogDbContext`）；T2-01 水位测试按追加返回的实际位置断言（`EventLogWatermarkEfTests`） |
| owner 长度 | 无缺陷 | `LeaseOwnerFactory.Create()` = `{MachineName}:{ULID}`，最长约 90 字符；PG `TEXT` 无限制，MySQL `VARCHAR(255)`（`docs/sql/mysql/000_schema.sql:14,58`）余量充分 |
| IN 分块 | 已实现 | 批量标记/认领按 400 行分块（SQLite 999 参数上限防御）；T2-04 起 PG 改为单数组参数，行分块保留用于其他方言 |
| 逐条 SaveChanges | 无缺陷 | 批量终态写走 `ExecuteUpdateAsync`（`OutboxDbContext.cs:286,340`、`InboxDbContext.cs:220`），单条 `SaveChanges` 仅用于逐条语义与 InMemory provider 分支 |
| 检查点聚合 | 已实现 | `ProjectionProcessor.CheckpointBatchSize` 默认 1000 + `ProjectionRebuilder` 时间上界（未攒满按时间冲刷） |
| 回滚内存超前 | 已按契约处理 | 三栈标记路径均为「全命中才回写内存，部分拒绝零回写」（`OutboxDbContext.cs:244`、`InboxDbContext.cs` 同款注释、T1-10/T1-11 统一契约）；调用方事务回滚后的内存超前属调用方事务责任（T1-13 已限制跨栈立即写组合） |
| Notifier 重启 | 已裁决 | PG 通知器断线重连耗尽后不自动重启（R15 审计：上游设计如此），`OnError` 转 logger.Error 可观测（`PalOrmPostgreSqlOutboxNotifier`） |

## 与后续项的关系

- 「检查点聚合」的**跨 worker 组提交**属 T2-02（投影租约按 worker 加检查点组提交），不在本项范围。
- 「Hi/Lo」与 T2-01 数值化（回放管线 `string`→`long` 旁路通道）相互独立：位置列本身已是数值，Hi/Lo 只影响分配方式。
