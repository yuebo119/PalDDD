using ByteAether.Ulid;
using PalDDD.Dapper;
using PalDDD.EventLog;

namespace PalDDD.Integration.Tests;

// ═══════════════════════════════════════════════════════════════
// T2-06（2026-12-13）：EventLog 批量 payload 预算分块（MySQL）锁定
// ───────────────────────────────────────────────────────────────
// 背景：批量化行上限只约束占位符数，不约束单语句字节数。MySQL 文本协议把二进制
// 参数编码为十六进制（约 2× 放大），4000 行 × 16 KB payload 实测 132 MB 报文，
// 默认 max_allowed_packet 64 MB 直接拒绝。EffectiveBatchRowLimit 按 8 MB 原始
// 数据预算收紧分块行数。
// 本测试经 InternalsVisibleTo 直接验证预算算法；真库端到端（4000×16KB 分块成功）
// 由 bench 探针 --eventlog-payload-probe-mysql/-pg 覆盖。
// ═══════════════════════════════════════════════════════════════

/// <summary>EventLog 批量 payload 预算（T2-06）。</summary>
public sealed class DapperEventLogPayloadBudgetTests
{
    private static EventData[] MakeEvents(int count, int payloadBytes, int metadataBytes = 0)
    {
        var payload = new byte[payloadBytes];
        var metadata = metadataBytes == 0 ? Array.Empty<byte>() : new byte[metadataBytes];
        var events = new EventData[count];
        for (var i = 0; i < count; i++)
        {
            events[i] = new EventData(
                Ulid.New(), "probe.v1", 1, "application/json", payload, metadata, EventAuditMetadata.Empty);
        }
        return events;
    }

    [Test]
    public async Task MySql_PayloadBudget_CapsRowsByBytes()
    {
        // 8 MB / 16 KB = 512 行/块，且受 4000 行上限约束
        var events = MakeEvents(10_000, 16 * 1024);
        await Assert.That(DapperEventLog.EffectiveBatchRowLimit(DapperDbType.MySql, events))
            .IsEqualTo(512);
    }

    [Test]
    public async Task MySql_SmallPayload_ReturnsRowLimit()
    {
        var events = MakeEvents(100, 1024);
        await Assert.That(DapperEventLog.EffectiveBatchRowLimit(DapperDbType.MySql, events))
            .IsEqualTo(100);
    }

    [Test]
    public async Task MySql_SingleRowOverBudget_ReturnsOne()
    {
        var events = MakeEvents(1, 9 * 1024 * 1024);
        await Assert.That(DapperEventLog.EffectiveBatchRowLimit(DapperDbType.MySql, events))
            .IsEqualTo(1);
    }

    [Test]
    public async Task NonMySql_IgnoresPayloadBudget()
    {
        var events = MakeEvents(5000, 16 * 1024);
        await Assert.That(DapperEventLog.EffectiveBatchRowLimit(DapperDbType.PostgreSql, events))
            .IsEqualTo(4000);
        await Assert.That(DapperEventLog.EffectiveBatchRowLimit(DapperDbType.Sqlite, events))
            .IsEqualTo(64);
    }
}
