using PalORM;

namespace PalDDD.PalORM.Tests;

/// <summary>
/// 跨方言建表 DDL —— 按 PalORM SqlDialect 提供类型适配的建表脚本。
/// <para>
/// <b>关键差异</b>：
/// <list type="bullet">
/// <item>SQLite：全 TEXT/INTEGER（动态类型，无强类型校验）</item>
/// <item>PostgreSQL：TEXT→TEXT/uuid, INTEGER→BIGINT/INTEGER, BLOB→BYTEA, payload/metadata/response_payload→BYTEA（原生 byte[]）</item>
/// <item>MySQL：TEXT→VARCHAR(255), INTEGER→BIGINT, AUTOINCREMENT→AUTO_INCREMENT</item>
/// </list>
/// </para>
/// <para>枚举列 status 全部 INTEGER（v4 决策 2：统一 int）。</para>
/// <para>
/// TST-205 平行副本声明：PalORM 栈与 Dapper 栈 schema 刻意分离（栈内演化独立），
/// 对齐需双改——见 DapperStoreTests.CreateSchemaAsync（Integration.Tests）。
/// </para>
/// </summary>
public static class MultiDialectSchema
{
    /// <summary>SQLite 建表 SQL（与 PalOrmStoreFixture 一致，分号分隔 —— SQLite 支持多语句）。</summary>
    public static readonly string[] Sqlite =
    [
        "CREATE TABLE outbox_messages (id TEXT PRIMARY KEY, type TEXT NOT NULL, payload BLOB NOT NULL, content_type TEXT NOT NULL DEFAULT 'application/json', schema_version INTEGER NOT NULL DEFAULT 1, status INTEGER NOT NULL DEFAULT 0, retry_count INTEGER NOT NULL DEFAULT 0, error TEXT, created_at TEXT NOT NULL, processed_at TEXT, next_attempt_at TEXT, locked_by TEXT, locked_until TEXT, correlation_id TEXT, causation_id TEXT, trace_parent TEXT, trace_state TEXT)",
        "CREATE TABLE inbox_messages (id INTEGER PRIMARY KEY AUTOINCREMENT, message_id TEXT NOT NULL, consumer_name TEXT NOT NULL, status INTEGER NOT NULL DEFAULT 0, received_at TEXT NOT NULL, processing_started_at TEXT, processed_at TEXT, attempts INTEGER NOT NULL DEFAULT 1, last_error TEXT)",
        "CREATE UNIQUE INDEX idx_inbox_unique ON inbox_messages(consumer_name, message_id)",
        "CREATE TABLE saga_states (saga_id TEXT PRIMARY KEY, current_state TEXT NOT NULL, status INTEGER NOT NULL DEFAULT 0, created_at TEXT NOT NULL, completed_at TEXT, error TEXT, error_at TEXT, version INTEGER NOT NULL DEFAULT 0, saga_data TEXT, next_check_at TEXT, leased_by TEXT, leased_until TEXT)",
        "CREATE TABLE events (global_position INTEGER PRIMARY KEY AUTOINCREMENT, event_id TEXT NOT NULL, event_id_bin BLOB, event_name TEXT NOT NULL, stream_name TEXT NOT NULL, stream_version INTEGER NOT NULL, schema_version INTEGER NOT NULL DEFAULT 1, content_type TEXT NOT NULL DEFAULT 'application/json', payload BLOB NOT NULL, metadata BLOB, recorded_at TEXT NOT NULL, actor_id TEXT, reason TEXT, correlation_id TEXT, causation_id TEXT, trace_parent TEXT, trace_state TEXT)",
        "CREATE UNIQUE INDEX idx_events_stream ON events(stream_name, stream_version)",
        // 2026-10-11 CI 实证补齐：event_id 唯一索引是 EventId 重复分类契约的物理前提（Dapper 侧
        // DapperStoreTests 既有；本文件头注「对齐需双改」的漏改半边——缺它时重复 EventId 落不同
        // stream_version 直接插入成功，DuplicateEventId_ThrowsOriginal 断言红）
        "CREATE UNIQUE INDEX idx_events_event_id ON events(event_id)",
        "CREATE TABLE projection_checkpoints (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, position TEXT NOT NULL, status INTEGER NOT NULL, updated_at TEXT NOT NULL, lease_until TEXT NOT NULL, revision INTEGER NOT NULL DEFAULT 0, error TEXT, PRIMARY KEY (projection_name, source_name, position))",
        "CREATE TABLE projection_checkpoint_epochs (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (projection_name, source_name))",
        "CREATE TABLE projection_checkpoint_cursors (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, next_position INTEGER, min_incomplete INTEGER, incomplete_count INTEGER NOT NULL DEFAULT 0, fallback INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (projection_name, source_name))",
        "CREATE TABLE projection_checkpoint_incomplete_ranges (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, start_position INTEGER NOT NULL, end_position INTEGER NOT NULL, PRIMARY KEY (projection_name, source_name, generation, start_position))",
        "CREATE TABLE idempotency_records (operation_name TEXT NOT NULL, idempotency_key TEXT NOT NULL, status INTEGER NOT NULL, locked_until TEXT NOT NULL, expires_at TEXT NOT NULL, updated_at TEXT NOT NULL, response_payload BLOB, error TEXT, revision INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (operation_name, idempotency_key))",
    ];

    /// <summary>PostgreSQL 建表 SQL（原生类型；表名+列名全小写，与 PalORM 手写 SQL 一致）。
    /// 注：原 Dapper/EFCore 用 PascalCase 列名（PG 带双引号）。PalORM 手写 SQL 的 FormattableString
    /// 字面量不加引号，PG 折叠无引号标识符为小写 —— 建表 DDL 必须用全小写匹配。</summary>
    public static readonly string[] PostgreSql =
    [
        """CREATE TABLE outbox_messages (id TEXT PRIMARY KEY, type TEXT NOT NULL, payload BYTEA NOT NULL, content_type TEXT NOT NULL DEFAULT 'application/json', schema_version INTEGER NOT NULL DEFAULT 1, status INTEGER NOT NULL DEFAULT 0, retry_count INTEGER NOT NULL DEFAULT 0, error TEXT, created_at TIMESTAMPTZ NOT NULL, processed_at TIMESTAMPTZ, next_attempt_at TIMESTAMPTZ, locked_by TEXT, locked_until TIMESTAMPTZ, correlation_id TEXT, causation_id TEXT, trace_parent TEXT, trace_state TEXT)""",
        """CREATE TABLE inbox_messages (id BIGSERIAL PRIMARY KEY, message_id TEXT NOT NULL, consumer_name TEXT NOT NULL, status INTEGER NOT NULL DEFAULT 0, received_at TIMESTAMPTZ NOT NULL, processing_started_at TIMESTAMPTZ, processed_at TIMESTAMPTZ, attempts INTEGER NOT NULL DEFAULT 1, last_error TEXT)""",
        "CREATE UNIQUE INDEX idx_inbox_unique ON inbox_messages(consumer_name, message_id)",
        """CREATE TABLE saga_states (saga_id TEXT PRIMARY KEY, current_state TEXT NOT NULL, status INTEGER NOT NULL DEFAULT 0, created_at TIMESTAMPTZ NOT NULL, completed_at TIMESTAMPTZ, error TEXT, error_at TIMESTAMPTZ, version INTEGER NOT NULL DEFAULT 0, saga_data TEXT, next_check_at TIMESTAMPTZ, leased_by TEXT, leased_until TIMESTAMPTZ)""",
        """CREATE TABLE events (global_position BIGSERIAL PRIMARY KEY, event_id TEXT NOT NULL, event_id_bin BYTEA, event_name TEXT NOT NULL, stream_name TEXT NOT NULL, stream_version BIGINT NOT NULL, schema_version INTEGER NOT NULL DEFAULT 1, content_type TEXT NOT NULL DEFAULT 'application/json', payload BYTEA NOT NULL, metadata BYTEA, recorded_at TIMESTAMPTZ NOT NULL, actor_id TEXT, reason TEXT, correlation_id TEXT, causation_id TEXT, trace_parent TEXT, trace_state TEXT)""",
        """CREATE UNIQUE INDEX idx_events_stream ON events(stream_name, stream_version)""",
        // 同 SQLite 段注：event_id 唯一索引补齐（2026-10-11 CI 实证，对齐 Dapper 侧）
        """CREATE UNIQUE INDEX idx_events_event_id ON events(event_id)""",
        """CREATE TABLE projection_checkpoints (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, position TEXT NOT NULL, status INTEGER NOT NULL, updated_at TIMESTAMPTZ NOT NULL, lease_until TIMESTAMPTZ NOT NULL, revision BIGINT NOT NULL DEFAULT 0, error TEXT, PRIMARY KEY (projection_name, source_name, position))""",
        """CREATE TABLE projection_checkpoint_epochs (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, generation BIGINT NOT NULL DEFAULT 0, PRIMARY KEY (projection_name, source_name))""",
        """CREATE TABLE projection_checkpoint_cursors (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, generation BIGINT NOT NULL DEFAULT 0, next_position BIGINT, min_incomplete BIGINT, incomplete_count BIGINT NOT NULL DEFAULT 0, fallback INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (projection_name, source_name))""",
        """CREATE TABLE projection_checkpoint_incomplete_ranges (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, generation BIGINT NOT NULL DEFAULT 0, start_position BIGINT NOT NULL, end_position BIGINT NOT NULL, PRIMARY KEY (projection_name, source_name, generation, start_position))""",
        """CREATE TABLE idempotency_records (operation_name TEXT NOT NULL, idempotency_key TEXT NOT NULL, status INTEGER NOT NULL, locked_until TIMESTAMPTZ NOT NULL, expires_at TIMESTAMPTZ NOT NULL, updated_at TIMESTAMPTZ NOT NULL, response_payload BYTEA, error TEXT, revision BIGINT NOT NULL DEFAULT 0, PRIMARY KEY (operation_name, idempotency_key))""",
    ];

    /// <summary>MySQL 建表 SQL（VARCHAR/BIGINT，AUTO_INCREMENT）。</summary>
    public static readonly string[] MySql =
    [
        "CREATE TABLE outbox_messages (id VARCHAR(32) PRIMARY KEY, type VARCHAR(255) NOT NULL, payload LONGBLOB NOT NULL, content_type VARCHAR(64) NOT NULL DEFAULT 'application/json', schema_version INT NOT NULL DEFAULT 1, status INT NOT NULL DEFAULT 0, retry_count INT NOT NULL DEFAULT 0, error TEXT, created_at DATETIME(6) NOT NULL, processed_at DATETIME(6) NULL, next_attempt_at DATETIME(6) NULL, locked_by VARCHAR(64) NULL, locked_until DATETIME(6) NULL, correlation_id VARCHAR(32) NULL, causation_id VARCHAR(32) NULL, trace_parent VARCHAR(128) NULL, trace_state TEXT NULL)",
        "CREATE TABLE inbox_messages (id BIGINT AUTO_INCREMENT PRIMARY KEY, message_id VARCHAR(255) NOT NULL, consumer_name VARCHAR(128) NOT NULL, status INT NOT NULL DEFAULT 0, received_at DATETIME(6) NOT NULL, processing_started_at DATETIME(6) NULL, processed_at DATETIME(6) NULL, attempts INT NOT NULL DEFAULT 1, last_error TEXT NULL)",
        "CREATE UNIQUE INDEX idx_inbox_unique ON inbox_messages(consumer_name, message_id)",
        "CREATE TABLE saga_states (saga_id VARCHAR(32) PRIMARY KEY, current_state VARCHAR(128) NOT NULL, status INT NOT NULL DEFAULT 0, created_at DATETIME(6) NOT NULL, completed_at DATETIME(6) NULL, error TEXT NULL, error_at DATETIME(6) NULL, version INT NOT NULL DEFAULT 0, saga_data TEXT NULL, next_check_at DATETIME(6) NULL, leased_by VARCHAR(64) NULL, leased_until DATETIME(6) NULL)",
        "CREATE TABLE events (global_position BIGINT AUTO_INCREMENT PRIMARY KEY, event_id VARCHAR(32) NOT NULL, event_id_bin BINARY(16), event_name VARCHAR(255) NOT NULL, stream_name VARCHAR(255) NOT NULL, stream_version BIGINT NOT NULL, schema_version INT NOT NULL DEFAULT 1, content_type VARCHAR(64) NOT NULL DEFAULT 'application/json', payload LONGBLOB NOT NULL, metadata LONGBLOB NULL, recorded_at DATETIME(6) NOT NULL, actor_id VARCHAR(128) NULL, reason VARCHAR(255) NULL, correlation_id VARCHAR(32) NULL, causation_id VARCHAR(32) NULL, trace_parent VARCHAR(128) NULL, trace_state TEXT NULL)",
        "CREATE UNIQUE INDEX idx_events_stream ON events(stream_name, stream_version)",
        // 同 SQLite 段注：event_id 唯一索引补齐（2026-10-11 CI 实证，对齐 Dapper 侧）
        "CREATE UNIQUE INDEX idx_events_event_id ON events(event_id)",
        "CREATE TABLE projection_checkpoints (projection_name VARCHAR(128) NOT NULL, source_name VARCHAR(128) NOT NULL, position VARCHAR(255) NOT NULL, status INT NOT NULL, updated_at DATETIME(6) NOT NULL, lease_until DATETIME(6) NOT NULL, revision BIGINT NOT NULL DEFAULT 0, error TEXT NULL, PRIMARY KEY (projection_name, source_name, position))",
        "CREATE TABLE projection_checkpoint_epochs (projection_name VARCHAR(128) NOT NULL, source_name VARCHAR(128) NOT NULL, generation BIGINT NOT NULL DEFAULT 0, PRIMARY KEY (projection_name, source_name))",
        "CREATE TABLE projection_checkpoint_cursors (projection_name VARCHAR(128) NOT NULL, source_name VARCHAR(128) NOT NULL, generation BIGINT NOT NULL DEFAULT 0, next_position BIGINT NULL, min_incomplete BIGINT NULL, incomplete_count BIGINT NOT NULL DEFAULT 0, fallback INT NOT NULL DEFAULT 0, PRIMARY KEY (projection_name, source_name))",
        "CREATE TABLE projection_checkpoint_incomplete_ranges (projection_name VARCHAR(128) NOT NULL, source_name VARCHAR(128) NOT NULL, generation BIGINT NOT NULL DEFAULT 0, start_position BIGINT NOT NULL, end_position BIGINT NOT NULL, PRIMARY KEY (projection_name, source_name, generation, start_position))",
        "CREATE TABLE idempotency_records (operation_name VARCHAR(128) NOT NULL, idempotency_key VARCHAR(255) NOT NULL, status INT NOT NULL, locked_until DATETIME(6) NOT NULL, expires_at DATETIME(6) NOT NULL, updated_at DATETIME(6) NOT NULL, response_payload LONGBLOB NULL, error TEXT NULL, revision BIGINT NOT NULL DEFAULT 0, PRIMARY KEY (operation_name, idempotency_key))",
    ];

    /// <summary>按 PalORM SqlDialect 枚举获取对应 DDL。</summary>
    public static string[] For(SqlDialect dialect) => dialect switch
    {
        SqlDialect.PostgreSql => PostgreSql,
        SqlDialect.MySql => MySql,
        _ => Sqlite,
    };
}
