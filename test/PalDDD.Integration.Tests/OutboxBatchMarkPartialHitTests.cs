using Dapper;
using Microsoft.Data.Sqlite;
using PalDDD.Dapper;
using PalDDD.Transactions;
using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.Integration.Tests;

// ─────────────────────────────────────────────────────────────
// T1-10（2026-12-12 全量审计 P1）：Outbox 批量标记的部分命中语义
// ─────────────────────────────────────────────────────────────
// 修前部分命中（批内某行已终态/被他人处理）执行「保守零回写」：命中的行已落库为
// Processed，而内存对象全部保持 Pending，返回值又非 0——内存与 DB 不一致，调用方
// 按返回值判断会把部分成功当成功、或对已终态行重试。
// 修后部分命中整批回滚（恢复本批已命中行为 Pending）并返回 0：整批未成功，调用方
// 重试整批；DB 与本批内存视图一致。

/// <summary>Outbox 批量标记部分命中语义（T1-10 锁定）。</summary>
public sealed class OutboxBatchMarkPartialHitTests
{
    private const string Ddl =
        "CREATE TABLE outbox_messages (id TEXT PRIMARY KEY, type TEXT NOT NULL, payload BLOB NOT NULL, "
        + "content_type TEXT NOT NULL DEFAULT 'application/json', schema_version INTEGER NOT NULL DEFAULT 1, "
        + "status INTEGER NOT NULL DEFAULT 0, retry_count INTEGER NOT NULL DEFAULT 0, error TEXT, "
        + "created_at TEXT NOT NULL, processed_at TEXT, next_attempt_at TEXT, locked_by TEXT, locked_until TEXT)";

    /// <summary>批内一行已终态：整批回滚、返回 0、内存保持 Pending。</summary>
    [Test]
    public async Task Dapper_PartialHit_RollsBackWholeBatchAndReturnsZero()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await conn.ExecuteAsync(Ddl);

        var now = DateTimeOffset.UtcNow;
        var until = now.AddMinutes(1);
        var first = PalUlid.New();
        var second = PalUlid.New();

        await conn.ExecuteAsync(
            "INSERT INTO outbox_messages (id, type, payload, status, retry_count, created_at, locked_by, locked_until) "
            + "VALUES (@a, 't', X'01', 0, 0, @at, 'w', @until), (@b, 't', X'02', 0, 0, @at, 'w', @until)",
            new { a = first.ToString(), b = second.ToString(), at = now.ToString("O"), until = until.ToString("O") });
        // 预置第二行为已终态（模拟他处已处理/人工重置前状态）。
        await conn.ExecuteAsync(
            "UPDATE outbox_messages SET status = 1, processed_at = @at WHERE id = @id",
            new { at = now.AddMinutes(-1).ToString("O"), id = second.ToString() });

        var store = new DapperOutboxStore(conn, DapperDbType.Sqlite);
        var m1 = NewMessage(first, until);
        var m2 = NewMessage(second, until);

        var total = await store.MarkProcessedBatchAsync([m1, m2], now);

        await Assert.That(total).IsEqualTo(0)
            .Because("部分命中必须整批回滚并返回 0（修前返回 1：命中行落库而内存 Pending）");
        await Assert.That(m1.Status).IsEqualTo(OutboxStatus.Pending)
            .Because("回滚后内存与 DB 一致（本批视为未成功）");

        var firstStatus = await conn.ExecuteScalarAsync<int>(
            "SELECT status FROM outbox_messages WHERE id = @id", new { id = first.ToString() });
        await Assert.That(firstStatus).IsEqualTo((int)OutboxStatus.Pending)
            .Because("已命中行必须被回滚为 Pending（修前留为 Processed 且无任何调用方可见信号）");

        // T3-10 锁定：回滚必须恢复可调度时间。标记语句把 next_attempt_at 置 NULL，
        // 修前回滚只回 status/processed_at，而领取谓词是 next_attempt_at <= now——
        // NULL 比较恒假，行永久滞留（只能人工修库）。
        var pending = await store.GetPendingMessagesAsync(10, 10, default);
        await Assert.That(pending.Any(m => m.Id == first)).IsTrue()
            .Because("回滚后的行必须能被下一轮 GetPending 取到（next_attempt_at 已恢复）");
    }

    /// <summary>全命中路径不回滚：返回批大小且内存回写为 Processed（回归保护）。</summary>
    [Test]
    public async Task Dapper_AllHit_MarksAndWritesBackMemory()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await conn.ExecuteAsync(Ddl);

        var now = DateTimeOffset.UtcNow;
        var until = now.AddMinutes(1);
        var id = PalUlid.New();
        await conn.ExecuteAsync(
            "INSERT INTO outbox_messages (id, type, payload, status, retry_count, created_at, locked_by, locked_until) "
            + "VALUES (@id, 't', X'01', 0, 0, @at, 'w', @until)",
            new { id = id.ToString(), at = now.ToString("O"), until = until.ToString("O") });

        var store = new DapperOutboxStore(conn, DapperDbType.Sqlite);
        var message = NewMessage(id, until);

        var total = await store.MarkProcessedBatchAsync([message], now);

        await Assert.That(total).IsEqualTo(1);
        await Assert.That(message.Status).IsEqualTo(OutboxStatus.Processed);
        await Assert.That(message.LockedBy).IsNull();
    }

    /// <summary>R16：另一处理者同刻完成的确认不得被本批部分命中的回滚撤销。</summary>
    [Test]
    public async Task Dapper_SameTimestampOtherWorkerCompletion_IsNotRolledBack()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await conn.ExecuteAsync(Ddl);

        var now = DateTimeOffset.UtcNow;
        var until = now.AddMinutes(1);
        var first = PalUlid.New();
        var second = PalUlid.New();
        await conn.ExecuteAsync(
            "INSERT INTO outbox_messages (id, type, payload, status, retry_count, created_at, locked_by, locked_until) "
            + "VALUES (@a, 't', X'01', 0, 0, @at, 'w', @until), (@b, 't', X'02', 0, 0, @at, 'w', @until)",
            new { a = first.ToString(), b = second.ToString(), at = now.ToString("O"), until = until.ToString("O") });

        var store = new DapperOutboxStore(conn, DapperDbType.Sqlite);
        // B 接管第二条并完成（使用与 A 相同的 processedAt）
        await conn.ExecuteAsync(
            "UPDATE outbox_messages SET locked_by = 'b' WHERE id = @id", new { id = second.ToString() });
        var bMessage = new OutboxMessage
        {
            Id = second,
            Type = "t",
            Payload = [2],
            Status = OutboxStatus.Pending,
            RetryCount = 0,
            LockedBy = "b",
            LockedUntil = until,
        };
        await store.MarkProcessedAsync(bMessage, now);

        var m1 = NewMessage(first, until);
        var m2 = NewMessage(second, until);
        var result = await store.MarkProcessedBatchAsync([m1, m2], now);

        await Assert.That(result).IsEqualTo(0)
            .Because("部分命中整批回滚，净变更数为 0");
        var firstStatus = await conn.ExecuteScalarAsync<int>(
            "SELECT status FROM outbox_messages WHERE id = @id", new { id = first.ToString() });
        var secondStatus = await conn.ExecuteScalarAsync<int>(
            "SELECT status FROM outbox_messages WHERE id = @id", new { id = second.ToString() });
        await Assert.That(firstStatus).IsEqualTo((int)OutboxStatus.Pending);
        await Assert.That(secondStatus).IsEqualTo((int)OutboxStatus.Processed)
            .Because("B 同刻完成的确认不得被 A 的回滚撤销（修前按 processed_at 回滚把两条都打回 Pending）");

        var pending = await store.GetPendingMessagesAsync(10, 10, default);
        await Assert.That(pending.Count).IsEqualTo(1);
    }

    private static OutboxMessage NewMessage(PalUlid id, DateTimeOffset until) => new()
    {
        Id = id,
        Type = "t",
        Payload = [1],
        Status = OutboxStatus.Pending,
        RetryCount = 0,
        LockedBy = "w",
        LockedUntil = until,
    };
}
