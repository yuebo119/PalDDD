// ─────────────────────────────────────────────────────────────
// 🔧 SQLite 类型处理器 — Dapper TypeHandler
// ─────────────────────────────────────────────────────────────
// 💡 为什么需要？
//   ｜ SQLite 的 TEXT 列返回 string，无法直接 cast 为 Ulid/Guid/DateTimeOffset。
//   ｜ 通过 Dapper.SqlMapper.TypeHandler<T> 继承，经典 Dapper 运行时路径注册。
//
// ⚠️ AOT 状态：[module:DapperAot] **已启用**（experiment/dapper-aot-full 实验分支全量，
//   34 调用点改直接重载 + 声明式 [Dapper.TypeHandler] 接管——本文件处理器经
//   DapperAotInitializer.cs 的程序集级声明绑定，生成代码据此接管）。
//   历史脉络：2026-09-13 探针实证 ct 与拦截器互斥曾裁决"铺垫不动"，实验分支以调用点
//   全量迁移解锁。边界：绕过封装直用 Dapper 原生 API 在 NativeAOT 下仍不受支持——
//   PalORM 适配层（PalDDD.PalORM）为另一 AOT 路径。
//
// 📐 DDD 位置：基础设施层 — Dapper SQLite 特定，不影响领域/应用层。
// ─────────────────────────────────────────────────────────────

using Dapper;
using System.Data;
using System.Globalization;
using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.Dapper;

/// <summary>Dapper 运行时 Ulid 类型处理器（SQLite TEXT ↔ Ulid）</summary>
public sealed class SqliteUlidTypeHandler : SqlMapper.TypeHandler<PalUlid>
{
    /// <inheritdoc/>
    public override void SetValue(IDbDataParameter parameter, PalUlid value)
        => parameter.Value = value.ToString(null, System.Globalization.CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public override PalUlid Parse(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value switch
        {
            string s => PalUlid.Parse(s, CultureInfo.InvariantCulture), // v64 对齐族形态标准（v62 Guid 先例）
            PalUlid u => u,
            byte[] b when b.Length == 16 => PalUlid.New(new ReadOnlySpan<byte>(b)),
            Guid g => PalUlid.New(g),
            _ => throw new InvalidCastException($"Cannot convert {value.GetType()} to Ulid")
        };
    }
}

/// <summary>Dapper 运行时 Guid 类型处理器（SQLite TEXT ↔ Guid）</summary>
public sealed class SqliteGuidTypeHandler : SqlMapper.TypeHandler<Guid>
{
    /// <inheritdoc/>
    public override void SetValue(IDbDataParameter parameter, Guid value)
        => parameter.Value = value.ToString("D", CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public override Guid Parse(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value switch
        {
            string s => Guid.Parse(s, CultureInfo.InvariantCulture),
            Guid g => g,
            byte[] b when b.Length == 16 => new Guid(b),
            _ => throw new InvalidCastException($"Cannot convert {value.GetType()} to Guid")
        };
    }
}

/// <summary>Dapper 运行时 DateTimeOffset 类型处理器（SQLite TEXT ↔ DateTimeOffset）</summary>
public sealed class SqliteDateTimeOffsetTypeHandler : SqlMapper.TypeHandler<DateTimeOffset>
{
    /// <inheritdoc/>
    /// <remarks>
    /// T0-09（2026-12-12 审计）：写入口归一 UTC——修前直接 ToString("O")，调用方传非零偏移
    /// （如 +08:00）时库内文本带本地偏移，而谓词参数与既有存量行是 +00:00；SQLite 按字符串
    /// 比较时间列，同格式下字典序才等于时间序，混合偏移会错序（早/晚判反）。
    /// ToUniversalTime 保持瞬时不变，只把文本统一为 +00:00。
    /// </remarks>
    public override void SetValue(IDbDataParameter parameter, DateTimeOffset value)
        => parameter.Value = value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public override DateTimeOffset Parse(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value switch
        {
            // v27 P3（B 片 N10）：解析样式统一 AssumeUniversal——与姊妹 SqliteRowFactory.
            // ParseDateTimeOffset 的 string 分支对齐（原 RoundtripKind 为两文件仅存分叉）。
            // 库存均经 SetValue 以 "O" 带偏移格式写入，两种样式 round-trip 等价；差异仅在
            // 无偏移脏数据（手工运维写入等）：AssumeUniversal 按 UTC 解释（偏移 +00:00），
            // 与库内 UTC 存储约定一致且不依赖宿主时区，语义统一。
            string s => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal),
            DateTimeOffset d => d,
            // P1 修复（七轮评审）：Npgsql timestamptz / MySqlConnector DATETIME 的
            // GetValue 返回 DateTime——此 handler 经 [ModuleInitializer] 全局注册，
            // Dapper 对注册类型把原始盒装值直接喂给 Parse。缺 DateTime 分支时
            // PG/MySQL 读路径全部 InvalidCastException。
            // v65 P3：按 Kind 分派（姊妹 SqliteRowFactory.ParseDateTimeOffset 同款）——
            // 原 `new DateTimeOffset(dt, TimeSpan.Zero)` 对 Kind=Local 抛 ArgumentException；
            // Utc/Unspecified→零偏移（对齐库内 UTC 存储约定）。
            // R13 F5：Local **不是**真本地时间——MySqlConnector 的 DateTimeKind=Local 只是
            // 给库内 UTC 墙钟贴上本地标签（框架写入始终用 .UtcDateTime）。旧实现
            // new DateTimeOffset(dt) 会平移瞬时（-8h），store 再用 .UtcDateTime 重编码
            // fence 参数 → locked_until/processing_started_at 谓词恒不命中。统一按 UTC
            // 墙钟解释（与 EventLog 的 SpecifyKind(Utc) 修复同口径，R11 C-20）。
            DateTime dt => dt.Kind switch
            {
                DateTimeKind.Local => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
                _ => new DateTimeOffset(dt, TimeSpan.Zero)
            },
            _ => throw new InvalidCastException($"Cannot convert {value.GetType()} to DateTimeOffset")
        };
    }

}

