# 投影检查点连续完成游标表迁移（2026-12-16）

## 1. 背景

投影续读 `GetResumePositionAsync` 原先对 `projection_checkpoints` 全表做数值 CAST 聚合：已完成历史越长，扫描行数越大（1,000 行到 1,000,000 行线性增长）。D1/D2 评审要求持久化「按投影、源、代号」的连续完成游标，并单独记录未完成区间，使无新增数据时续读只按主键读取游标（扫描量不随历史增长）。

本次新增两张纯增量表，不改既有检查点表结构：

- `projection_checkpoint_cursors`：每个「投影 + 源」一行，保存当前代号、最大已完成位置 + 1、最小未完成位置、未完成区间数量与「非数值位置回退」标记。
- `projection_checkpoint_incomplete_ranges`：未完成位置区间（当前记录单点区间 `[P, P]`），与游标表分离，热路径不查询。

游标由 Dapper / PalORM / EF Core 关系型栈在 `TryStartAsync`、`MarkCompletedAsync`、`MarkFailedAsync` 中增量维护，`ResetAsync` 在递增代号的事务内同时清空游标与未完成区间。非数值位置会写入 `fallback=1`，续读自动回退旧聚合路径；任意字符串位置与非连续源保持原语义。

## 2. 变更 DDL

```sql
-- SQLite
CREATE TABLE projection_checkpoint_cursors (
    projection_name   TEXT    NOT NULL,
    source_name       TEXT    NOT NULL,
    generation        INTEGER NOT NULL DEFAULT 0,
    next_position     INTEGER,
    min_incomplete    INTEGER,
    incomplete_count  INTEGER NOT NULL DEFAULT 0,
    fallback          INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (projection_name, source_name)
);

CREATE TABLE projection_checkpoint_incomplete_ranges (
    projection_name   TEXT    NOT NULL,
    source_name       TEXT    NOT NULL,
    generation        INTEGER NOT NULL DEFAULT 0,
    start_position    INTEGER NOT NULL,
    end_position      INTEGER NOT NULL,
    PRIMARY KEY (projection_name, source_name, generation, start_position)
);

-- PostgreSQL
CREATE TABLE projection_checkpoint_cursors (
    projection_name   TEXT    NOT NULL,
    source_name       TEXT    NOT NULL,
    generation        BIGINT  NOT NULL DEFAULT 0,
    next_position     BIGINT,
    min_incomplete    BIGINT,
    incomplete_count  BIGINT  NOT NULL DEFAULT 0,
    fallback          INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (projection_name, source_name)
);

CREATE TABLE projection_checkpoint_incomplete_ranges (
    projection_name   TEXT    NOT NULL,
    source_name       TEXT    NOT NULL,
    generation        BIGINT  NOT NULL DEFAULT 0,
    start_position    BIGINT  NOT NULL,
    end_position      BIGINT  NOT NULL,
    PRIMARY KEY (projection_name, source_name, generation, start_position)
);

-- MySQL
CREATE TABLE projection_checkpoint_cursors (
    projection_name   VARCHAR(255) NOT NULL,
    source_name       VARCHAR(255) NOT NULL,
    generation        BIGINT NOT NULL DEFAULT 0,
    next_position     BIGINT NULL,
    min_incomplete    BIGINT NULL,
    incomplete_count  BIGINT NOT NULL DEFAULT 0,
    fallback          INT NOT NULL DEFAULT 0,
    PRIMARY KEY (projection_name, source_name)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE projection_checkpoint_incomplete_ranges (
    projection_name   VARCHAR(255) NOT NULL,
    source_name       VARCHAR(255) NOT NULL,
    generation        BIGINT NOT NULL DEFAULT 0,
    start_position    BIGINT NOT NULL,
    end_position      BIGINT NOT NULL,
    PRIMARY KEY (projection_name, source_name, generation, start_position)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
```

EF Core 栈使用独立 PascalCase 物理契约：`ProjectionCheckpointDbContext` 模型新增实体 `ProjectionCheckpointCursor`（表 `ProjectionCheckpointCursors`）与 `ProjectionCheckpointIncompleteRange`（表 `ProjectionCheckpointIncompleteRanges`），`Fallback` 列以整数存储（`HasConversion<int>()`）。新库经 `EnsureCreated` 或迁移自动创建；已部署库需生成 EF 迁移或手工执行等价 DDL。

## 3. 启用要求与旧数据

Dapper / PalORM 栈在上述写方法与 `GetResumePositionAsync` 中使用新表：**未建表时这些调用会因表不存在而失败**，升级前必须执行第 2 节 DDL。新表与既有表无外键关联，纯新增，滚动升级安全。

升级前已存在的检查点历史不需要停机回填：首次写入时若游标行缺失，会在事务内从现有检查点表初始化一次游标与未完成区间；此后续读走主键游标。`GetResumePositionAsync` 在游标行缺失（例如只读旧库访问）时继续使用原聚合查询，保证只读兼容。若存在非数值位置，首次写入将记录 `fallback=1`，续读沿用原路径返回全量回退结果。

## 4. 回滚

停用新版本并删除两张新表即可（EF Core 栈需同时移除对应实体/迁移）。回滚后恢复旧的聚合续读语义，既有 `projection_checkpoints` 数据不受影响。
