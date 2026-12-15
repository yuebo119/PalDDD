-- ============================================================
-- Pal.DDD 数据库建表脚本（通用 ANSI 参考模板）
-- ============================================================
-- 使用说明：
--   1. 本文件是跨方言参考模板（AUTOINCREMENT/TIMESTAMP 为示意语法，非任一方言可直接执行）
--   2. 实际部署请使用 docs/sql/{postgresql,mysql,sqlite}/000_schema.sql 方言脚本
--   3. Dapper 适配器 + Dapper.AOT SG 已自动处理列名映射
-- ============================================================

-- ── Outbox 发件箱消息表 ──
CREATE TABLE outbox_messages (
    id              TEXT    PRIMARY KEY,   -- Ulid 26 字符（代码侧始终显式提供，非自增）；MySQL: CHAR(26)
    type            TEXT    NOT NULL,
    payload         BLOB    NOT NULL,  -- 代码侧 byte[]；PG: BYTEA / MySQL: LONGBLOB / SQLite: BLOB
    content_type    TEXT    NOT NULL DEFAULT 'application/json',
    schema_version  INTEGER NOT NULL DEFAULT 1,
    status          INT     NOT NULL DEFAULT 0,           -- OutboxStatus: Pending=0 | Processed=1 | Dead=2
    retry_count     INTEGER NOT NULL DEFAULT 0,
    error           TEXT,
    created_at      TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
    processed_at    TIMESTAMP,
    next_attempt_at TIMESTAMP,
    locked_by       TEXT,
    locked_until    TIMESTAMP,
    correlation_id  TEXT,   -- 审计：关联 Ulid（26 字符）
    causation_id    TEXT,   -- 审计：因果 Ulid（26 字符）
    trace_parent    TEXT,   -- 审计：W3C traceparent
    trace_state     TEXT    -- 审计：W3C tracestate
);

-- 租约候选扫描按 next_attempt_at（可用时刻）过滤并按 (next_attempt_at, created_at) 排序；
-- 有部分索引能力的方言用 WHERE status = 0。
CREATE INDEX idx_outbox_due ON outbox_messages(next_attempt_at, created_at);
CREATE INDEX idx_outbox_processed ON outbox_messages(status, processed_at);
-- 2026-10-21：不建 locked_by/locked_until 索引。SQLite/PG 租约走 UPDATE ... RETURNING，
-- 没有按租约列回读的查询；MySQL 方言脚本保留该索引（其两步回读需要）。

-- ── Inbox 收件箱幂等消费表 ──
CREATE TABLE inbox_messages (
    id                    INTEGER PRIMARY KEY AUTOINCREMENT,
    message_id            TEXT    NOT NULL,  -- 全局消息 ID
    consumer_name         TEXT    NOT NULL,  -- 消费者标识
    status                INT     NOT NULL DEFAULT 0,             -- InboxStatus: Pending=0 | Processing=1 | Processed=2 | Failed=3
    received_at           TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
    processing_started_at TIMESTAMP,
    processed_at          TIMESTAMP,
    attempts              INTEGER NOT NULL DEFAULT 1,
    last_error            TEXT,
    claim_token           CHAR(26)  -- MySQL 批量认领令牌（方言专属：MySQL 无 UPDATE...RETURNING，按本列回读本次认领的行；其它方言不写此列）
);

CREATE UNIQUE INDEX idx_inbox_unique ON inbox_messages(consumer_name, message_id);
CREATE INDEX idx_inbox_processed ON inbox_messages(status, processed_at);

-- ── Saga 状态持久化表 ──
CREATE TABLE saga_states (
    saga_id       TEXT    PRIMARY KEY,  -- Ulid 26 字符（代码传字符串，非 UUID）；MySQL: CHAR(26)
    current_state TEXT    NOT NULL,
    status        INTEGER NOT NULL DEFAULT 0,  -- 0:Active 1:Completed 2:Compensated 3:CompensationFailed 5:AwaitingHumanDecision（4 为永久空洞，不得复用）
    created_at    TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
    completed_at  TIMESTAMP,
    error         TEXT,
    error_at      TIMESTAMP,
    version       INTEGER NOT NULL DEFAULT 0,  -- 乐观并发控制
    saga_data     TEXT,                        -- 完整 Saga 状态快照（provider schema 可用 JSON/JSONB）
    leased_by     TEXT,
    leased_until  TIMESTAMP,
    step_started_at    TEXT,                    -- EF 栈：步骤开始时间字典（JSON），T1-17 补列
    executed_step_keys TEXT                     -- EF 栈：已执行步骤 key 列表（JSON），T1-17 补列
);

CREATE INDEX idx_saga_status ON saga_states(status, created_at);
CREATE INDEX idx_saga_lease ON saga_states(status, leased_until, created_at);

-- ── Event Log 事件流水表 ──
CREATE TABLE events (
    global_position BIGINT PRIMARY KEY AUTOINCREMENT,  -- PG: BIGSERIAL
    event_id        TEXT    NOT NULL,
    event_name      TEXT    NOT NULL,
    stream_name     TEXT    NOT NULL,
    stream_version  BIGINT  NOT NULL,
    schema_version  INTEGER NOT NULL DEFAULT 1,
    content_type    TEXT    NOT NULL DEFAULT 'application/json',
    payload         BLOB    NOT NULL,  -- 零拷贝：MEMORY/COPY 列读取
    metadata        BLOB,
    recorded_at     TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
    actor_id        TEXT,
    reason          TEXT,
    correlation_id  TEXT,   -- 审计：关联 Ulid（26 字符）
    causation_id    TEXT,   -- 审计：因果 Ulid（26 字符）
    trace_parent    TEXT,   -- 审计：W3C traceparent
    trace_state     TEXT    -- 审计：W3C tracestate
);

CREATE UNIQUE INDEX idx_events_stream ON events(stream_name, stream_version);
CREATE UNIQUE INDEX idx_events_event_id ON events(event_id);
-- global_position 是主键，独立索引纯冗余（2026-10-20 移除）。

-- ── Idempotency 幂等记录表（P3-010 补充）──
-- P2 修复（十轮）：列名 key → idempotency_key、唯一索引 → 复合主键——对齐
-- PalOrmIdempotencyStore 全部 DML 与测试 schema（此前按本脚本部署首条 DML 即报列不存在）
CREATE TABLE idempotency_records (
    operation_name    TEXT    NOT NULL,
    idempotency_key   TEXT    NOT NULL,
    status            INTEGER NOT NULL DEFAULT 0,  -- 0:Processing 1:Completed 2:Failed
    locked_until      TIMESTAMP NOT NULL,
    expires_at        TIMESTAMP NOT NULL,
    updated_at        TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
    response_payload  BLOB,                          -- 成功响应快照（代码侧 byte[]；PG: BYTEA / MySQL: LONGBLOB / SQLite: BLOB）
    error             TEXT,
        revision         INTEGER NOT NULL DEFAULT 0,                     -- 乐观并发令牌（单调递增，v53 P2）
    PRIMARY KEY (operation_name, idempotency_key)
);

CREATE INDEX idx_idempotency_expires ON idempotency_records(expires_at);

-- ── Projection Checkpoint 投影检查点表（P3-010 补充）──
-- P2 修复（九轮评审）：主键改为 (projection_name, source_name, position) 三列复合——
-- 代码侧全部 DML 以三列为键（DapperProjectionCheckpointStore），此前两列唯一索引
-- 会让同 (projection,source) 的第二个 position 被 ON CONFLICT 静默吞掉（位置互相覆盖）。
CREATE TABLE projection_checkpoints (
    projection_name   TEXT    NOT NULL,
    source_name       TEXT    NOT NULL,
    position          TEXT    NOT NULL,             -- 流位置（ULID/数字，按 source 类型；复合主键成员，无默认值）
    status            INTEGER NOT NULL DEFAULT 0,   -- 0:Processing 1:Completed 2:Failed（枚举 ProjectionCheckpointStatus）
    updated_at        TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
    lease_until       TIMESTAMP,
    revision          INTEGER NOT NULL DEFAULT 0,   -- 乐观并发控制令牌
    error             TEXT,
    PRIMARY KEY (projection_name, source_name, position)
);

CREATE INDEX idx_checkpoint_status ON projection_checkpoints(projection_name, source_name, status);

-- R10（2026-12-15 评审）：投影与源的持久代号（重置递增，旧代租约请求不得确认新代工作）
CREATE TABLE projection_checkpoint_epochs (
    projection_name   TEXT    NOT NULL,
    source_name       TEXT    NOT NULL,
    generation        BIGINT  NOT NULL DEFAULT 0,
    PRIMARY KEY (projection_name, source_name)
);

-- D1/D2（2026-12-16 评审）：持久化连续完成游标（按投影+源主键读取，无历史扫描）+ 未完成区间表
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

-- ── SQL Server 用户：请使用 EF Core 适配器 + DbContext.OnModelCreating ──
