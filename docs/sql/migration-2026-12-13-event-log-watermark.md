# 事件日志提交水位表迁移（2026-12-13，T2-01）

## 1. 背景

`events.global_position` 由数据库自增列在写入事务内分配，提交顺序由数据库决定。并发写者中先取号的事务可能后提交：读者在位置 6 已可见而位置 5 仍在途时读到 6 并把续读游标推到 6，随后提交的位置 5 永久漏读。

决策与语义见 `docs/decisions/042-eventlog-position-commit-order.md`（候选 a，2026-12-13 勘正版）。水位表记录「已提交追加所覆盖的最大位置」，`ReadAllAsync` 只返回水位以内的行。

## 2. 变更

新增一张单行表：

```sql
-- SQLite / PostgreSQL
CREATE TABLE event_log_watermark (
    id        TEXT    PRIMARY KEY,
    watermark BIGINT  NOT NULL
);

-- MySQL
CREATE TABLE event_log_watermark (
    id        VARCHAR(64) PRIMARY KEY,
    watermark BIGINT      NOT NULL
);
```

不需要插入初始行：首次追加会以 UPSERT 自动建行，把水位写为本批最大位置。存量事件的 `global_position` 都小于此后追加的位置，读侧谓词是 `global_position <= watermark`，存量事件全部可见。

## 3. 启用与不启用

| 调用方是否执行本 DDL | 写入 | `ReadAllAsync` |
|---|---|---|
| 已执行 | 每次追加成功后推进水位 | 只返回水位以内的行 |
| 未执行 | 写入照常成功，跳过水位推进并累加 `paldd.eventlog.watermark_skipped` | 不限制上界，行为与升级前一致 |

栈覆盖：Dapper 栈、PalORM 栈（含三方言）与 EF Core 栈已实现。EF Core 栈的水位表由 `EventLogDbContext` 模型定义（表名与列名对齐本 DDL），新库经 `EnsureCreated` 或迁移自动建表，已部署的库需生成迁移或手工执行本 DDL。InMemory 栈的位置在进程锁内分配、无提交序问题，不需要水位。

未执行 DDL 时不存在位置洞保护。该指标持续增长即表示未建表。

建表后需要新建事件日志实例（Dapper/PalORM 栈为 Scoped）或重启进程才生效：实例一旦确认水位表不存在，本实例不再发水位语句，避免每次追加与读取多付一次必然失败的往返。

## 4. 迁移顺序

1. 在维护窗口或低峰执行 DDL。本迁移是纯新增表，不改变 `events` 表结构与既有查询，滚动升级安全。
2. 部署已包含水位逻辑的新版本。
3. 观察 `paldd.eventlog.watermark_skipped` 是否停止增长。

## 5. 行为变化

- 并发写入时 `ReadAllAsync` 的返回集合比升级前略小：追加已提交而水位推进语句尚未执行的窗口内，读者少读这几行，水位推进后的下一轮读取补上。**读者必须支持按游标续读，不得假定一次读取拿到全部。**
- 追加挂在外部事务上时，水位推进加入同一事务，随事件一起提交或回滚。
- 取号后回滚会留下永久间隙。水位会停在间隙之前，直到间隙之后的首次成功追加把它带过去。间隙位于日志尾部且此后再无写入时，间隙之后没有任何已提交行，不构成漏读。

## 6. 回滚

```sql
-- SQLite / PostgreSQL / MySQL
DROP TABLE event_log_watermark;
```

删除表后读写行为回到升级前状态，并开始累加 `paldd.eventlog.watermark_skipped`。无需回滚代码。

## 7. 实测（2026-12-13）

三方言的表缺失错误码与水位 UPSERT 语句在真库实测（pg186 18.6 / mysql84 8.4 / 内存 SQLite）：

| 项 | PG | MySQL | SQLite |
|---|---|---|---|
| 表缺失错误码 | `42P01` | `1146` | 基码 1 且消息含 `no such table` |
| 水位推进语句 | `ON CONFLICT ... GREATEST ... RETURNING watermark` | `ON DUPLICATE KEY UPDATE ... GREATEST`（行别名）后接 `SELECT ROW_COUNT()` | `ON CONFLICT ... MAX ... RETURNING watermark` |
| 守卫形态 | RETURNING | ROW_COUNT() | RETURNING |
| 事务内访问缺失表后 | 事务 aborted（`25P02`），需保存点保护 | 事务可继续 | 事务可继续 |

三方言在真库实测均为「首次写入 7、回拨到 3 后仍为 7、抬到 9 后为 9」，水位不回退。
MySQL 的多语句形态在 `ExecuteNonQuery` 与 `ExecuteScalar` 两种调用下都能正常执行。
PG 的 `MAX(a, b)` 不接受两个标量参数（报 `42883`），所以 PG 用 `GREATEST`。
