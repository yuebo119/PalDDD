using Microsoft.Data.Sqlite;
using PalDDD.Dapper;

namespace PalDDD.Integration.Tests;

// ─────────────────────────────────────────────────────────────
// T0-09（2026-12-12 全量审计 P1）：SQLite 时间编码归一
// ─────────────────────────────────────────────────────────────
// 修前：SqliteDateTimeOffsetTypeHandler.SetValue 直接 ToString("O")——调用方传非零
// 偏移（如 +08:00）时库内文本带本地偏移，而谓词参数与存量行为 +00:00。SQLite 按
// 字符串比较时间列，同格式下字典序才等于时间序；混合偏移使早/晚判反（锁失效、
// 清理错杀）。修后写入口 ToUniversalTime 归一 +00:00，瞬时不变、读路径兼容旧文本。

/// <summary>SQLite 时间编码归一语义（T0-09 锁定）。</summary>
public sealed class SqliteTimeEncodingTests
{
    /// <summary>非 UTC 偏移入参必须写为 +00:00 文本，且往返瞬时不变。</summary>
    [Test]
    public async Task TypeHandler_WritesNormalizedUtcText_ForNonUtcOffset()
    {
        var handler = new SqliteDateTimeOffsetTypeHandler();
        var original = new DateTimeOffset(2026, 12, 12, 8, 0, 0, TimeSpan.FromHours(8)); // 等于 00:00Z

        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        await using (var create = conn.CreateCommand())
        {
            create.CommandText = "CREATE TABLE t (d TEXT NOT NULL)";
            await create.ExecuteNonQueryAsync();
        }

        await using (var insert = conn.CreateCommand())
        {
            insert.CommandText = "INSERT INTO t (d) VALUES ($d)";
            var parameter = insert.CreateParameter();
            parameter.ParameterName = "$d";
            handler.SetValue(parameter, original);
            insert.Parameters.Add(parameter);
            await insert.ExecuteNonQueryAsync();
        }

        string raw;
        await using (var select = conn.CreateCommand())
        {
            select.CommandText = "SELECT d FROM t";
            raw = (string)(await select.ExecuteScalarAsync())!;
        }

        await Assert.That(raw).EndsWith("+00:00")
            .Because($"非 UTC 偏移入参必须归一为 +00:00 文本（修前带 +08:00，SQLite 字符串比较与时间序错位）；实际 {raw}");
        await Assert.That(handler.Parse(raw)).IsEqualTo(original)
            .Because("归一不得改变瞬时（读回等于原值）");
    }

    /// <summary>读路径兼容旧格式：既有的 +08:00 文本按偏移正确解析（不回退兼容性）。</summary>
    [Test]
    public async Task TypeHandler_ParsesLegacyOffsetText_WithoutShift()
    {
        var handler = new SqliteDateTimeOffsetTypeHandler();
        var parsed = handler.Parse("2026-12-12T08:00:00.0000000+08:00");

        await Assert.That(parsed).IsEqualTo(new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero));
    }
}
