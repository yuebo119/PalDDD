using ByteAether.Ulid;
using PalORM;
using PalORM.Sqlite;
using PalDDD.PalORM.Sqlite;
using PalDDD.Idempotency;
using PalDDD.Transactions;

namespace PalDDD.PalORM.Tests;

/// <summary>
/// 真并发测试 —— 填补现有 Dapper/EFCore 共同盲区。
/// <para>
/// <b>PalORM 并发模型</b>：DataSession 不支持并发操作（AsyncLocal 门禁——同一 session 重叠 await 抛异常；
/// 指 PalORM DataSession 库内部门禁，非本仓 CWT 事务挂接）。
/// 真并发测试用<b>共享文件型 SQLite + 每 worker 独立 DataSession</b>——模拟多实例部署场景。
/// </para>
/// </summary>
public class PalOrmConcurrencyTests
{
    private static async Task<DataSession<SqliteProvider>> CreateSharedFileSessionAsync(string dbPath, CancellationToken ct = default)
    {
        var session = await DataSession<SqliteProvider>.CreateAsync(DbOptions.Development($"Data Source={dbPath}"), ct);
        // ITM-281（R44，原 TST-502 位置勘正）：busy_timeout 必须在每个连接上设置——原放
        // InitSchemaAsync 仅 setup session 获得，10-20 个并发 worker 连接（本工厂直建、
        // 不经 InitSchemaAsync）裸奔；移入共享工厂使全部连接获得等待
        await session.ExecuteAsync($"PRAGMA busy_timeout=5000", ct);
        return session;
    }

    /// <summary>
    /// 共享文件 DB 的建表 DDL。ITM-259 审议：<b>有意不引用</b> <see cref="MultiDialectSchema.Sqlite"/>——
    /// 本文件用共享磁盘文件 + 多 worker 独立连接，DDL 需 IF NOT EXISTS（幂等建表），
    /// 且只建并发测试涉及的 4 张表（无 saga_states/events）；payload/response_payload 列声明
    /// TEXT 系历史遗留（SQLite 动态类型不约束实际存储，byte[] 参数仍按 BLOB 写入，行为等价）。
    /// 与单一真源的结构差异不影响并发测试语义，强行对齐反而引入无谓的表/列膨胀。
    /// </summary>
    private static async Task InitSchemaAsync(DataSession<SqliteProvider> session, CancellationToken ct = default)
    {
        // busy_timeout 已上移至 CreateSharedFileSessionAsync（ITM-281：每个连接都需设置——查证注释见彼处）
        await session.ExecuteAsync($"CREATE TABLE IF NOT EXISTS outbox_messages (id TEXT PRIMARY KEY, type TEXT NOT NULL, payload TEXT NOT NULL, content_type TEXT NOT NULL DEFAULT 'application/json', schema_version INTEGER NOT NULL DEFAULT 1, status INTEGER NOT NULL DEFAULT 0, retry_count INTEGER NOT NULL DEFAULT 0, error TEXT, created_at TEXT NOT NULL, processed_at TEXT, next_attempt_at TEXT, locked_by TEXT, locked_until TEXT, correlation_id TEXT, causation_id TEXT, trace_parent TEXT, trace_state TEXT)", ct);
        await session.ExecuteAsync($"CREATE TABLE IF NOT EXISTS inbox_messages (id INTEGER PRIMARY KEY AUTOINCREMENT, message_id TEXT NOT NULL, consumer_name TEXT NOT NULL, status INTEGER NOT NULL DEFAULT 0, received_at TEXT NOT NULL, processing_started_at TEXT, processed_at TEXT, attempts INTEGER NOT NULL DEFAULT 1, last_error TEXT)", ct);
        await session.ExecuteAsync($"CREATE UNIQUE INDEX IF NOT EXISTS idx_inbox_unique ON inbox_messages(consumer_name, message_id)", ct);
        await session.ExecuteAsync($"CREATE TABLE IF NOT EXISTS projection_checkpoints (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, position TEXT NOT NULL, status INTEGER NOT NULL, updated_at TEXT NOT NULL, lease_until TEXT NOT NULL, revision INTEGER NOT NULL DEFAULT 0, error TEXT, PRIMARY KEY (projection_name, source_name, position))", ct);
        await session.ExecuteAsync($"CREATE TABLE IF NOT EXISTS projection_checkpoint_epochs (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (projection_name, source_name))", ct);
        await session.ExecuteAsync($"CREATE TABLE IF NOT EXISTS projection_checkpoint_cursors (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, next_position INTEGER, min_incomplete INTEGER, incomplete_count INTEGER NOT NULL DEFAULT 0, fallback INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (projection_name, source_name))", ct);
        await session.ExecuteAsync($"CREATE TABLE IF NOT EXISTS projection_checkpoint_incomplete_ranges (projection_name TEXT NOT NULL, source_name TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, start_position INTEGER NOT NULL, end_position INTEGER NOT NULL, PRIMARY KEY (projection_name, source_name, generation, start_position))", ct);
        await session.ExecuteAsync($"CREATE TABLE IF NOT EXISTS idempotency_records (operation_name TEXT NOT NULL, idempotency_key TEXT NOT NULL, status INTEGER NOT NULL, locked_until TEXT NOT NULL, expires_at TEXT NOT NULL, updated_at TEXT NOT NULL, response_payload TEXT, error TEXT, revision INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (operation_name, idempotency_key))", ct);
    }

    /// <summary>三栈 owner 守卫行为对照 · PalORM 侧（2026-09-19 系统优化增）——与 EF 侧
    /// LeasePending_NonPositiveBatchOrMaxRetry / Dapper 侧 Outbox_BlankOwner 同型，三栈同红
    /// 同绿：owner 空白在 SQL 执行前抛 ArgumentException（ITM-081/216 系列，v22 C-2）。
    /// 源码守卫在位（PalOrmOutboxStore.cs:75）但此前无行为锁定——防未来移除守卫静默漂移。</summary>
    [Test]
    public async Task Outbox_BlankOwner_ThrowsArgumentNullAcrossStacks()
    {
        var dbPath = $"blankowner_{Guid.NewGuid():N}.db";
        try
        {
            await using var session = await CreateSharedFileSessionAsync(dbPath);
            await InitSchemaAsync(session);
            var store = new SqliteOutboxStore(session);

            await Assert.That(async () =>
                await store.LeasePendingMessagesAsync(10, "", TimeSpan.FromMinutes(5), 10, default))
                .Throws<ArgumentException>();
            await Assert.That(async () =>
                await store.LeasePendingMessagesAsync(10, "   ", TimeSpan.FromMinutes(5), 10, default))
                .Throws<ArgumentException>();
        }
        finally
        {
            if (File.Exists(dbPath)) try { File.Delete(dbPath); } catch { /* 连接池延迟释放，Guid 命名不冲突 */ }
        }
    }

    /// <summary>
    /// Outbox LeasePending 多 worker 并发 —— 验证无重复分配。
    /// <para>100 条 Pending 消息 + 10 个 worker（每个独立 DataSession），Task.WhenAll 并发。</para>
    /// </summary>
    [Test]
    public async Task Outbox_Lease_Concurrent_NoDoubleDispatch()
    {
        var dbPath = $"concurrent_outbox_{Guid.NewGuid():N}.db";
        if (File.Exists(dbPath)) try { File.Delete(dbPath); } catch { /* SQLite 连接池延迟释放属预期，残留文件 Guid 命名不冲突 */ }

        // TST-117：断言失败也清理 DB 文件（对齐下方 fencing 测试 try/finally 形态）
        try
        {
            // 主 session 建表 + 插入数据
            await using (var setupSession = await CreateSharedFileSessionAsync(dbPath))
            {
                await InitSchemaAsync(setupSession);
                var setupStore = new SqliteOutboxStore(setupSession);
                for (var i = 0; i < 100; i++)
                {
                    await setupStore.AddMessageAsync(new OutboxMessage
                    {
                        Id = Ulid.New(),
                        Type = $"concurrent.event.{i}",
                        Payload = System.Text.Encoding.UTF8.GetBytes("[]"),
                    });
                }
            }

            // 10 个 worker 并发抢租约（每个独立 DataSession）
            var workers = Enumerable.Range(0, 10)
                .Select(async w =>
                {
                    await using var session = await CreateSharedFileSessionAsync(dbPath);
                    var store = new SqliteOutboxStore(session);
                    return await store.LeasePendingMessagesAsync(20, $"worker-{w}", TimeSpan.FromMinutes(5), 10, default);
                })
                .ToArray();

            var results = await Task.WhenAll(workers);
            var allLeased = results.SelectMany(r => r).ToList();

            var distinctCount = allLeased.DistinctBy(m => m.Id).Count();
            await Assert.That(distinctCount).IsEqualTo(allLeased.Count);
            await Assert.That(allLeased.Count).IsEqualTo(100);
        }
        finally
        {
            if (File.Exists(dbPath)) try { File.Delete(dbPath); } catch { /* SQLite 连接池延迟释放属预期，残留文件 Guid 命名不冲突 */ }
        }
    }

    /// <summary>Inbox 同一 consumer 并发 —— 验证只抢一次。</summary>
    [Test]
    public async Task Inbox_SameConsumer_Concurrent_OnlyOnce()
    {
        var dbPath = $"concurrent_inbox_{Guid.NewGuid():N}.db";
        if (File.Exists(dbPath)) try { File.Delete(dbPath); } catch { /* SQLite 连接池延迟释放属预期，残留文件 Guid 命名不冲突 */ }

        try
        {
            await using (var setupSession = await CreateSharedFileSessionAsync(dbPath))
                await InitSchemaAsync(setupSession);

            var now = DateTimeOffset.UtcNow;
            var workers = Enumerable.Range(0, 20)
                .Select(async _ =>
                {
                    await using var session = await CreateSharedFileSessionAsync(dbPath);
                    var store = new SqliteInboxStore(session);
                    return await store.TryStartProcessingAsync("consumer-same", "shared-msg", now, TimeSpan.FromMinutes(5), default);
                })
                .ToArray();

            var results = await Task.WhenAll(workers);
            var successCount = results.Count(r => r is not null);
            await Assert.That(successCount).IsEqualTo(1);
        }
        finally
        {
            if (File.Exists(dbPath)) try { File.Delete(dbPath); } catch { /* SQLite 连接池延迟释放属预期，残留文件 Guid 命名不冲突 */ }
        }
    }

    /// <summary>Projection TryStart 并发 —— 验证同一检查点只被一个 worker 抢到。</summary>
    [Test]
    public async Task Projection_TryStart_Concurrent_SingleAcquisition()
    {
        var dbPath = $"concurrent_proj_{Guid.NewGuid():N}.db";
        if (File.Exists(dbPath)) try { File.Delete(dbPath); } catch { /* SQLite 连接池延迟释放属预期，残留文件 Guid 命名不冲突 */ }

        try
        {
            await using (var setupSession = await CreateSharedFileSessionAsync(dbPath))
                await InitSchemaAsync(setupSession);

            var now = DateTimeOffset.UtcNow;
            var workers = Enumerable.Range(0, 20)
                .Select(async _ =>
                {
                    await using var session = await CreateSharedFileSessionAsync(dbPath);
                    var store = new SqliteProjectionCheckpointStore(session);
                    return await store.TryStartAsync("proj-1", "source-1", "pos-1", now, TimeSpan.FromMinutes(5), default);
                })
                .ToArray();

            var results = await Task.WhenAll(workers);
            var successCount = results.Count(r => r is not null);
            await Assert.That(successCount).IsEqualTo(1);
        }
        finally
        {
            if (File.Exists(dbPath)) try { File.Delete(dbPath); } catch { /* SQLite 连接池延迟释放属预期，残留文件 Guid 命名不冲突 */ }
        }
    }

    /// <summary>Idempotency TryStart 并发 —— 验证同一幂等键只被一个 worker 抢到。</summary>
    [Test]
    public async Task Idempotency_TryStart_Concurrent_SingleAcquisition()
    {
        var dbPath = $"concurrent_idem_{Guid.NewGuid():N}.db";
        if (File.Exists(dbPath)) try { File.Delete(dbPath); } catch { /* SQLite 连接池延迟释放属预期，残留文件 Guid 命名不冲突 */ }

        try
        {
            await using (var setupSession = await CreateSharedFileSessionAsync(dbPath))
                await InitSchemaAsync(setupSession);

            var now = DateTimeOffset.UtcNow;
            var workers = Enumerable.Range(0, 20)
                .Select(async _ =>
                {
                    await using var session = await CreateSharedFileSessionAsync(dbPath);
                    var store = new SqliteIdempotencyStore(session);
                    return await store.TryStartAsync("op-1", "shared-key", now, IdempotencyPolicy.Default, default);
                })
                .ToArray();

            var results = await Task.WhenAll(workers);
            var successCount = results.Count(r => r is not null);
            await Assert.That(successCount).IsEqualTo(1);
        }
        finally
        {
            if (File.Exists(dbPath)) try { File.Delete(dbPath); } catch { /* SQLite 连接池延迟释放属预期，残留文件 Guid 命名不冲突 */ }
        }
    }

    /// <summary>
    /// Outbox 租约 token fencing（三十四轮 ITM-210）——租约被重租（locked_until 变化 = 新 token）后，
    /// 旧 worker 的 MarkProcessed 必须影响 0 行：原 UpdateAsync 路径的 [ConcurrencyCheck]RetryCount
    /// 乐观锁无法防同 owner 复用（retry_count 不随租约变化）。
    /// </summary>
    [Test]
    public async Task Outbox_MarkProcessed_LeaseTakenOver_StaleWriteRejected()
    {
        var dbPath = $"fence_outbox_{Guid.NewGuid():N}.db";
        if (File.Exists(dbPath)) try { File.Delete(dbPath); } catch { /* SQLite 连接池延迟释放属预期，残留文件 Guid 命名不冲突 */ }

        try
        {
            await using (var setupSession = await CreateSharedFileSessionAsync(dbPath))
            {
                await InitSchemaAsync(setupSession);
                var setupStore = new SqliteOutboxStore(setupSession);
                await setupStore.AddMessageAsync(new OutboxMessage
                {
                    Id = Ulid.New(),
                    Type = "fence.event.v1",
                    Payload = System.Text.Encoding.UTF8.GetBytes("[]"),
                });
            }

            // worker-1 租约（捕获 token = (LockedBy, LockedUntil)）
            await using var session1 = await CreateSharedFileSessionAsync(dbPath);
            var store1 = new SqliteOutboxStore(session1);
            var leased = await store1.LeasePendingMessagesAsync(10, "stale-worker", TimeSpan.FromMinutes(5), 10, default);
            await Assert.That(leased).Count().IsEqualTo(1);
            var staleMsg = leased[0];

            // 模拟租约被重租（token 单调变化：locked_until 更晚、持有者更换）
            await using (var session2 = await CreateSharedFileSessionAsync(dbPath))
            {
                var newUntil = DateTimeOffset.UtcNow.AddMinutes(10);
                await session2.ExecuteAsync(
                    $"UPDATE outbox_messages SET locked_by = {"new-worker"}, locked_until = {newUntil} WHERE id = {staleMsg.Id.ToString()}",
                    default);
            }

            // 旧 worker 终态写——token 失配应影响 0 行
            await store1.MarkProcessedAsync(staleMsg, DateTimeOffset.UtcNow);

            var status = await session1.ScalarAsync<long>(
                $"SELECT status FROM outbox_messages WHERE id = {staleMsg.Id.ToString()}", ct: default);
            await Assert.That(status).IsNotEqualTo((long)OutboxStatus.Processed);
            var currentOwner = await session1.ScalarAsync<string>(
                $"SELECT locked_by FROM outbox_messages WHERE id = {staleMsg.Id.ToString()}", ct: default);
            await Assert.That(currentOwner).IsEqualTo("new-worker"); // 新租约未被旧写清除
        }
        finally
        {
            if (File.Exists(dbPath)) try { File.Delete(dbPath); } catch { /* SQLite 连接池延迟释放属预期，残留文件 Guid 命名不冲突 */ }
        }
    }
}
