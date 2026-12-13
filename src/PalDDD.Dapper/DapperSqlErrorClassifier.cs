// ─────────────────────────────────────────────────────────────
// 🔎 DapperSqlErrorClassifier — 唯一约束冲突错误分类（ITM-796 收口）
// ─────────────────────────────────────────────────────────────
// 原五处私有副本（Inbox/EventLog/Saga/Checkpoint/Idempotency）码集与方言覆盖
// 分叉（MySQL 1062/1586 vs 1062/1022；SQLite 码 vs message；SqlServer 仅部分
// 副本含）——收口为单一分类器，码集取并集。
// 2026-10-21 AOT 勘正：PG/MySQL/SQLite 改强类型判定。Npgsql/MySqlConnector/
// Microsoft.Data.Sqlite 已是本包的实现私有依赖（PrivateAssets=all，不进 nuspec），
// 强类型不扩大消费方依赖面；原鸭子类型反射在 NativeAOT 裁剪后属性元数据不可见，
// 唯一冲突被误判为非冲突（Inbox 幂等重复插入逃逸为 provider 异常）。SqlServer
// 分支保持鸭子类型（本包不引用 SqlClient）。
// 📐 DDD 位置：基础设施层 — Dapper 栈内部共用，对齐 PalORM 侧 SqlErrorClassifier。
// ─────────────────────────────────────────────────────────────

namespace PalDDD.Dapper;

using System.Runtime.CompilerServices;

internal static class DapperSqlErrorClassifier
{
    /// <summary>唯一约束冲突判定（内层异常链逐层下钻）。
    /// 码集：PG 23505 / MySQL 1062+1586+1022 / SQLite 类型限定 message（基码 19 覆盖
    /// 全部约束家族不可用作唯一判据，R54-P2-1 勘正）/ SqlServer 2601+2627（v20 F1
    /// 防御性保留——DapperDbType 无 SqlServer 值现状下不删）。</summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075:This",
        Justification = "仅 SqlServer 防御分支保留鸭子类型（本包不引用 SqlClient，DapperDbType 亦无 SqlServer 值）。PG/MySQL/SQLite 已改强类型判定，不再依赖裁剪后可能消失的属性元数据。")]
    internal static bool IsUniqueConstraintViolation(Exception exception)
    {
        for (var inner = exception; inner is not null; inner = inner.InnerException)
        {
            // R13 F12（P1）：三驱动是 PrivateAssets=all 的实现私有依赖，消费方只引用自己的
            // provider。直接写 `inner is MySqlConnector.MySqlException` 会在缺失程序集时于
            // **异常过滤器内**抛 FileNotFoundException——C# 过滤器吞掉该异常并判定 false，
            // 原 provider 异常原样逃逸（PG-only 消费方的唯一冲突分类整体失效）。先按类型
            // 全名短路，只有名字命中才触发类型加载/转换（此时程序集必然已加载）。
            //
            // 2026-10-22（R14 F1，P1）：仅类型名短路不够——方法体内的强类型 `is` 仍会在
            // **本方法 JIT 时**解析 MySqlConnector/Npgsql/Sqlite 程序集，单驱动消费方首个
            // 唯一冲突即抛 FileNotFoundException（过滤器中吞掉后分类恒 false）。三个 provider
            // 判定拆成 NoInlining 独立方法：主方法 JIT 只解析 string 与成员引用，命中哪个
            // 类型名才 JIT 哪个 helper。NativeAOT 仍要求三驱动参与链接（AOT 消费方形态不变）。
            var typeName = inner.GetType().FullName;

            if (string.Equals(typeName, "Npgsql.PostgresException", StringComparison.Ordinal)
                && IsPostgresUniqueViolation(inner))
                return true;

            if (string.Equals(typeName, "MySqlConnector.MySqlException", StringComparison.Ordinal)
                && IsMySqlUniqueViolation(inner))
                return true;

            if (string.Equals(typeName, "Microsoft.Data.Sqlite.SqliteException", StringComparison.Ordinal)
                && IsSqliteUniqueViolation(inner))
                return true;

            // SqlServer 分支保持鸭子类型：本包不引用 SqlClient，且当前 DapperDbType 无
            // SqlServer 值，仅作防御性保留（v20 F1）。
            var type = inner.GetType();
            if (type.Name.Equals("SqlException", StringComparison.Ordinal)
                && type.GetProperty("Number")?.GetValue(inner) is int sqlServerNumber
                && (sqlServerNumber == 2601 || sqlServerNumber == 2627))
                return true;
        }
        return false;
    }

    /// <summary>PG 唯一冲突（23505）。NoInlining：未命中的 provider 分支不参与调用方 JIT。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsPostgresUniqueViolation(Exception exception)
        => exception is Npgsql.PostgresException pg && pg.SqlState == "23505";

    /// <summary>MySQL 唯一冲突码集（1062 / 1586 / 1022）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsMySqlUniqueViolation(Exception exception)
        => exception is MySqlConnector.MySqlException mySql && mySql.Number is 1062 or 1586 or 1022;

    /// <summary>SQLite 仅保留类型限定的 message 匹配。
    /// R54-P2-1 勘正（2026-09-19 第五十四轮片1，四码探针实证）：SqliteErrorCode
    /// 基码对全部 SQLITE_CONSTRAINT 家族恒 19（NOT NULL=19/1299、UNIQUE=19/2067、
    /// CHECK=19/275、PK=19/1555）——码判定会把 NOT NULL/CHECK 违规误判为唯一冲突，
    /// 正是 ITM-188/192 勘正明令防的「掩盖真实数据错误」。2067 只存在于
    /// SqliteExtendedErrorCode 属性（基码属性上永不出现）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsSqliteUniqueViolation(Exception exception)
    {
        if (exception is not Microsoft.Data.Sqlite.SqliteException)
            return false;
        var message = exception.Message;
        return !string.IsNullOrEmpty(message)
            && message.Contains("UNIQUE constraint", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 「表或视图不存在」判定（T2-01，ADR-042：水位表由调用方建表，库不自动创建）。
    /// 码集经真库探针实测（2026-12-13，pg186 / mysql84 / 内存 SQLite）：PG <c>42P01</c>、
    /// MySQL <c>1146</c>、SQLite 基码 1 且消息含 <c>no such table</c>。
    /// SQLite 的基码 1 同时覆盖语法错误等情形，必须叠加消息判定，否则 SQL 拼写错误会被
    /// 当成「表缺失」而静默跳过。形态对齐 <see cref="IsUniqueConstraintViolation"/>：
    /// 先按类型全名短路，再进入 NoInlining 的强类型 helper。
    /// </summary>
    internal static bool IsTableMissing(Exception exception)
    {
        for (var inner = exception; inner is not null; inner = inner.InnerException)
        {
            var typeName = inner.GetType().FullName;

            if (string.Equals(typeName, "Npgsql.PostgresException", StringComparison.Ordinal)
                && IsPostgresUndefinedTable(inner))
                return true;

            if (string.Equals(typeName, "MySqlConnector.MySqlException", StringComparison.Ordinal)
                && IsMySqlNoSuchTable(inner))
                return true;

            if (string.Equals(typeName, "Microsoft.Data.Sqlite.SqliteException", StringComparison.Ordinal)
                && IsSqliteNoSuchTable(inner))
                return true;
        }
        return false;
    }

    /// <summary>PG 未定义表（42P01）。NoInlining：未命中的 provider 分支不参与调用方 JIT。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsPostgresUndefinedTable(Exception exception)
        => exception is Npgsql.PostgresException pg && pg.SqlState == "42P01";

    /// <summary>MySQL 表不存在（1146）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsMySqlNoSuchTable(Exception exception)
        => exception is MySqlConnector.MySqlException mySql && mySql.Number == 1146;

    /// <summary>SQLite 表不存在：基码 1 加消息 <c>no such table</c>（基码单独不足以判定）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsSqliteNoSuchTable(Exception exception)
    {
        if (exception is not Microsoft.Data.Sqlite.SqliteException sqlite || sqlite.SqliteErrorCode != 1)
            return false;
        var message = exception.Message;
        return !string.IsNullOrEmpty(message)
            && message.Contains("no such table", StringComparison.OrdinalIgnoreCase);
    }
}
