# 投影检查点代号表迁移（2026-12-15）

## 1. 背景

投影重置（`ResetAsync`）会删除该投影源的检查点行，随后重新租用时 `Revision` 从 1 重新开始。重置前已持有租约、但迟到完成的旧请求携带的 `Revision` 数值与新代租约相同，会在 Dapper/PalORM/EF Core 存储上把新代行误标为 `Completed`（内存实现按引用隔离不受影响）。

修复方案引入每个「投影 + 源」的持久代号（`Generation`）：`ResetAsync` 递增代号；租用、续期、完成、失败的条件更新同时比较代号与 `Revision`。代号表是纯新增表；EF Core 模型另在检查点实体上新增 `Generation` 列（并发令牌）。

## 2. 变更 DDL

```sql
-- SQLite
CREATE TABLE projection_checkpoint_epochs (
    projection_name   TEXT    NOT NULL,
    source_name       TEXT    NOT NULL,
    generation        INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (projection_name, source_name)
);

-- PostgreSQL
CREATE TABLE projection_checkpoint_epochs (
    projection_name   TEXT    NOT NULL,
    source_name       TEXT    NOT NULL,
    generation        BIGINT  NOT NULL DEFAULT 0,
    PRIMARY KEY (projection_name, source_name)
);

-- MySQL
CREATE TABLE projection_checkpoint_epochs (
    projection_name   VARCHAR(255) NOT NULL,
    source_name       VARCHAR(255) NOT NULL,
    generation        BIGINT NOT NULL DEFAULT 0,
    PRIMARY KEY (projection_name, source_name)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
```

EF Core 栈使用独立的 PascalCase 物理契约（默认表名 `ProjectionCheckpoints`）：`ProjectionCheckpointDbContext` 模型新增实体 `ProjectionCheckpointEpoch`（表 `ProjectionCheckpointEpochs`）与检查点列 `Generation`。新库经 `EnsureCreated` 或迁移自动创建；已部署的库需生成 EF 迁移或手工新增表与列（列默认 0）。

## 3. 启用要求

Dapper/PalORM 栈在 `TryStartAsync` / `ResetAsync` / `Mark*` / `RenewLeaseAsync` 读取并使用代号表：**未建表时上述调用会因表不存在而失败**，升级前必须执行第 2 节 DDL。EF Core 栈同理需同步模型迁移。代号表与既有检查点表无外键关联，纯新增，滚动升级安全。

无检查点行的「投影 + 源」首次 `TryStartAsync` 时读取代号为 0，新租约携带代号 0；首次 `ResetAsync` 后代号变为 1。

## 4. 回滚

停用新版本并删除代号表即可（EF Core 栈需同时移除 `Generation` 列/迁移）。回滚后恢复旧的「仅 Revision 守卫」语义。
