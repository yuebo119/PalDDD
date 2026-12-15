-- SQLite 建表脚本（WAL 模式推荐）
PRAGMA journal_mode=WAL;
PRAGMA foreign_keys=ON;

CREATE TABLE outbox_messages (
    id              TEXT PRIMARY KEY,  -- Ulid 26 字符（代码侧始终显式提供，非自增）
    type            TEXT NOT NULL,
    payload         BLOB NOT NULL,
    content_type    TEXT NOT NULL DEFAULT 'application/json',
    schema_version  INTEGER NOT NULL DEFAULT 1,
    status          INTEGER NOT NULL DEFAULT 0,
    retry_count     INTEGER NOT NULL DEFAULT 0,
    error           TEXT,
    created_at      TEXT NOT NULL DEFAULT (datetime('now')),
    processed_at    TEXT,
    next_attempt_at TEXT,
    locked_by       TEXT,
    locked_until    TEXT,
    correlation_id  TEXT,
    causation_id    TEXT,
    trace_parent    TEXT,
    trace_state     TEXT
);
-- 租约候选扫描按 next_attempt_at（可用时刻）过滤并按 (next_attempt_at, created_at) 排序；部分索引把扫描固定为 O(批次)。
CREATE INDEX idx_outbox_due ON outbox_messages(next_attempt_at, created_at) WHERE status = 0;
-- 保留清理按 processed_at 分批删除终态行；(status, processed_at) 让扫描按索引序取满批次。
CREATE INDEX idx_outbox_processed ON outbox_messages(status, processed_at);
-- 2026-10-21：不建 locked_by/locked_until 索引。SQLite 租约路径为 UPDATE ... RETURNING，
-- 终态写按主键 id 过滤；该索引只增加每次租约与标记的写成本（MySQL 脚本仍保留）。

CREATE TABLE inbox_messages (
    id                    INTEGER PRIMARY KEY AUTOINCREMENT,
    message_id            TEXT NOT NULL,
    consumer_name         TEXT NOT NULL,
    status                INTEGER NOT NULL DEFAULT 0,
    received_at           TEXT NOT NULL DEFAULT (datetime('now')),
    processing_started_at TEXT,
    processed_at          TEXT,
    attempts              INTEGER NOT NULL DEFAULT 1,
    last_error            TEXT
);
CREATE UNIQUE INDEX idx_inbox_unique ON inbox_messages(consumer_name, message_id);
-- 保留清理按 processed_at 分批删除已处理行；复合索引让 status 过滤与排序同索引。
CREATE INDEX idx_inbox_processed ON inbox_messages(status, processed_at);

CREATE TABLE saga_states (
    saga_id       TEXT PRIMARY KEY,
    current_state TEXT NOT NULL,
    status        INTEGER NOT NULL DEFAULT 0,
    created_at    TEXT NOT NULL DEFAULT (datetime('now')),
    completed_at  TEXT,
    error         TEXT,
    error_at      TEXT,
    version       INTEGER NOT NULL DEFAULT 0,
    saga_data     TEXT,
    next_check_at TEXT,
    leased_by     TEXT,
    leased_until  TEXT
);
CREATE INDEX idx_saga_status ON saga_states(status, created_at);
CREATE INDEX idx_saga_lease ON saga_states(status, leased_until, created_at);
CREATE INDEX idx_saga_due ON saga_states(status, next_check_at);
-- 2026-10-21：同 outbox，SQLite 不建 leased_by/leased_until 索引（RETURNING 路径无需回读）。

CREATE TABLE events (
    global_position INTEGER PRIMARY KEY AUTOINCREMENT,
    event_id        TEXT NOT NULL,
    event_id_bin    BLOB,
    event_name      TEXT NOT NULL,
    stream_name     TEXT NOT NULL,
    stream_version  INTEGER NOT NULL,
    schema_version  INTEGER NOT NULL DEFAULT 1,
    content_type    TEXT NOT NULL DEFAULT 'application/json',
    payload         BLOB NOT NULL,
    metadata        BLOB,
    recorded_at     TEXT NOT NULL DEFAULT (datetime('now')),
    actor_id        TEXT,
    reason          TEXT,
    correlation_id  TEXT,   -- 审计：关联 Ulid（26 字符）
    causation_id    TEXT,   -- 审计：因果 Ulid（26 字符）
    trace_parent    TEXT,   -- 审计：W3C traceparent
    trace_state     TEXT    -- 审计：W3C tracestate
);
CREATE UNIQUE INDEX idx_events_stream ON events(stream_name, stream_version);
CREATE UNIQUE INDEX IF NOT EXISTS idx_events_event_id ON events(event_id);
-- 2026-10-21：不建 event_id_bin 索引。该列只被 SELECT 回传，没有查询用它过滤；
-- 每次事件追加却要维护一份 B-tree。文本 event_id 的唯一索引保留（唯一性守卫）。
-- global_position 是主键（rowid），独立索引纯冗余（2026-10-20 移除）。

-- P3 修复（九轮评审）：补齐通用脚本已有而方言脚本缺失的两张表
-- ── Idempotency 幂等记录表 ──
CREATE TABLE idempotency_records (
    operation_name    TEXT NOT NULL,
    idempotency_key   TEXT NOT NULL,
    status            INTEGER NOT NULL DEFAULT 0,
    locked_until      TEXT NOT NULL,
    expires_at        TEXT NOT NULL,
    updated_at        TEXT NOT NULL DEFAULT (datetime('now')),
    response_payload  BLOB,
    error             TEXT,
    revision          INTEGER NOT NULL DEFAULT 0,  -- 乐观并发令牌（单调递增，v53 P2；v54 补 SQLite 方言遗漏）
    PRIMARY KEY (operation_name, idempotency_key)
);
CREATE INDEX idx_idempotency_expires ON idempotency_records(expires_at);

-- ── Projection Checkpoint 投影检查点表（三列复合主键，对齐代码 DML）──
CREATE TABLE projection_checkpoints (
    projection_name   TEXT    NOT NULL,
    source_name       TEXT    NOT NULL,
    position          TEXT    NOT NULL,
    status            INTEGER NOT NULL DEFAULT 0,
    updated_at        TEXT    NOT NULL DEFAULT (datetime('now')),
    lease_until       TEXT,
    revision          INTEGER NOT NULL DEFAULT 0,
    error             TEXT,
    PRIMARY KEY (projection_name, source_name, position)
);
CREATE INDEX idx_checkpoint_status ON projection_checkpoints(projection_name, source_name, status);

-- R10（2026-12-15 评审）：投影与源的持久代号（重置递增，旧代租约请求不得确认新代工作）
CREATE TABLE projection_checkpoint_epochs (
    projection_name   TEXT    NOT NULL,
    source_name       TEXT    NOT NULL,
    generation        INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (projection_name, source_name)
);

-- D1/D2（2026-12-16 评审）：持久化连续完成游标（按投影+源主键读取，无历史扫描）+ 未完成区间表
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
