// ─────────────────────────────────────────────────────────────
// 🗄️ DapperConfiguration — 按 DapperDbType 创建数据库连接
// ─────────────────────────────────────────────────────────────
//
// 💡 switch 表达式分发：3 个枚举值，JIT 生成跳表，与 FrozenDictionary 同为 O(1)。
//   ⚠️ 新增方言需同步 4 处：本文件 Create、DapperSqlDialect.For、DapperRetentionStore.Map、
//   SqlTemplates 的方言 SQL 常量（2026-10-21 评审 F15 勘正：原文“只加一个 case”失实）。
//
// ✅ AOT 安全：零反射、零 MakeGenericType。
//
// 📐 DDD 位置：基础设施层 — 数据库连接创建属于基础设施关注点。
// ─────────────────────────────────────────────────────────────

using System.Data.Common;

namespace PalDDD.Dapper;

/// <summary>
/// Dapper 数据库配置 — 根据 <see cref="DapperDbType"/> 创建对应的数据库连接。
/// </summary>
/// <remarks>
/// 使用示例：
/// <code>
///   var conn = DapperConfiguration.Create(DapperDbType.PostgreSql, connectionString);
///   var outbox = new DapperOutboxStore(conn, DapperDbType.PostgreSql);
/// </code>
/// </remarks>
public static class DapperConfiguration
{
    /// <summary>
    /// 根据数据库类型创建连接。<br/>
    /// 💡 返回 DbConnection——调用方负责 Open() 和管理生命周期。
    /// </summary>
    /// <param name="type">数据库类型（Sqlite / PostgreSql / MySql）</param>
    /// <param name="connectionString">数据库连接字符串</param>
    /// <returns>数据库连接</returns>
    /// <exception cref="ArgumentOutOfRangeException">未注册的数据库类型</exception>
    public static DbConnection Create(DapperDbType type, string connectionString)
    {
        // ITM-165 修复：补连接串守卫——空/空白连接串在 SqliteConnection/NpgsqlConnection/
        // MySqlConnection 构造时各自抛 provider 专属异常（或延迟到 Open），失败点与异常类型
        // 三方不一致；入口统一 ArgumentException 对齐框架其余工厂。
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        // 2026-10-21 评审 F24：与 DapperSqlDialect.For / DapperRetentionStore.Map 统一前置校验。
        if (!Enum.IsDefined(type))
            throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown Dapper database type.");

        return type switch
        {
            DapperDbType.Sqlite => CreateSqliteConnection(connectionString),
            DapperDbType.PostgreSql => new Npgsql.NpgsqlConnection(connectionString),
            DapperDbType.MySql => new MySqlConnector.MySqlConnection(connectionString),
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };
    }

    /// <summary>
    /// SQLite 连接统一启用外键（与 <c>AddPalSqlite</c> 同口径）。
    /// <para>
    /// Microsoft.Data.Sqlite 默认关闭外键，而本入口曾被 <c>AddPalDapperTransactions</c>
    /// 直接使用——走该入口的宿主全部 FK 约束不生效，与同仓推荐入口行为相反。
    /// 驱动在每条物理连接首开时自动发送 PRAGMA，无需每 scope 重跑。
    /// </para>
    /// </summary>
    private static Microsoft.Data.Sqlite.SqliteConnection CreateSqliteConnection(string connectionString)
    {
        var builder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(connectionString)
        {
            ForeignKeys = true,
        };
        return new Microsoft.Data.Sqlite.SqliteConnection(builder.ConnectionString);
    }
}
