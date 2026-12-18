using PalDDD.Transactions;

namespace PalDDD.Integration.Tests;

/// <summary>
/// T3（基础库优化清单）：方言枚举穷尽性。新增 RetentionDialect 成员
/// 而未登记映射时，本组测试变红；比注释清单可靠。
/// </summary>
public sealed class DialectEnumExhaustivenessTests
{
    [Test]
    public async Task RetentionDialect_AllValues_HaveAllSqlShapes()
    {
        foreach (var dialect in Enum.GetValues<RetentionDialect>())
        {
            await Assert.That(RetentionSql.OutboxDelete(dialect, includeDead: false)).IsNotEmpty();
            await Assert.That(RetentionSql.OutboxDelete(dialect, includeDead: true)).IsNotEmpty();
            await Assert.That(RetentionSql.InboxDelete(dialect, includeFailed: false)).IsNotEmpty();
            await Assert.That(RetentionSql.InboxDelete(dialect, includeFailed: true)).IsNotEmpty();
            await Assert.That(RetentionSql.IdempotencyDelete(dialect)).IsNotEmpty();
            // 时间编码不抛异常即视为该方言已登记（返回对象由后续存储层消费）。
            _ = RetentionSql.ToTimeParam(dialect, DateTimeOffset.UnixEpoch);
        }
    }
}
