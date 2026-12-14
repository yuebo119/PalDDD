using Microsoft.Data.Sqlite;
using PalDDD.Dapper;

namespace PalDDD.Integration.Tests;

// ─────────────────────────────────────────────────────────────
// T3-15（2026-12-14 审计）：Dapper 栈的 SQLite 连接外键
// ─────────────────────────────────────────────────────────────
// Microsoft.Data.Sqlite 默认关闭外键。`AddPalDapperTransactions(DapperDbType.Sqlite, ...)`
// 曾直接 new SqliteConnection(原始串)，而 `AddPalSqlite` 显式 ForeignKeys=true——
// 两个推荐入口对同一份数据给出相反的完整性语义：走前者时孤儿行与删除父行全部静默放行。
// 本测试锁定 DapperConfiguration.Create 的统一口径。

/// <summary>Dapper SQLite 连接创建的外键语义（T3-15 锁定）。</summary>
public sealed class DapperSqliteConnectionTests
{
    /// <summary>Create 产出的连接默认启用外键（PRAGMA foreign_keys = 1）。</summary>
    [Test]
    public async Task Create_Sqlite_EnablesForeignKeys()
    {
        await using var conn = DapperConfiguration.Create(
            DapperDbType.Sqlite, "Data Source=:memory:");
        await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys";
        var value = (long)(await cmd.ExecuteScalarAsync())!;

        await Assert.That(value).IsEqualTo(1L)
            .Because("与 AddPalSqlite 同口径；修前为 0，FK 约束整体不生效");
    }

    /// <summary>调用方显式声明的其它连接串选项保持不变（只补外键）。</summary>
    [Test]
    public async Task Create_Sqlite_PreservesOtherOptions()
    {
        var conn = DapperConfiguration.Create(
            DapperDbType.Sqlite, "Data Source=:memory:;Cache=Shared");
        var builder = new SqliteConnectionStringBuilder(conn.ConnectionString);

        await Assert.That(builder.DataSource).IsEqualTo(":memory:");
        await Assert.That(builder.ForeignKeys).IsTrue();
    }
}
