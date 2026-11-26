using PalORM;
using PalDDD.Transactions;

namespace PalDDD.PalORM.Models;

/// <summary>
/// Inbox 消息持久化 Row DTO（PalORM 源生成注册实体）。
/// <para>
/// <b>设计决策</b>：
/// <list type="bullet">
/// <item>主键：Id 为 long 自增（DB 生成）—— PalORM 自增回填自动写入此属性（Row DTO 用 set，领域类型 InboxMessage.Id 保持 init）。<c>PreventIdReuse = true</c> 保留 SQLite <c>AUTOINCREMENT</c>（PalORM 7.1.0 起默认为 false），因为本表会被 Retention 按 processed_at 物理删除且 Id 经 <see cref="InboxMessage.Id"/> 对外暴露，ROWID 复用会让旧 Id 指向新消息。</item>
/// <item>枚举存储：统一 int（与 Outbox/Saga 一致）。</item>
/// <item>乐观锁：<see cref="Attempts"/> 标 <see cref="ConcurrencyCheckAttribute"/>（int 自增令牌，每次 UPDATE 自增）。PalORM [ConcurrencyCheck] 仅支持 int/long 自增，不支持 DateTimeOffset 时间戳。<see cref="ProcessingStartedAt"/> 用于僵尸 Processing 检测，非乐观锁。</item>
/// <item>唯一约束：(consumer_name, message_id) —— 靠建表 DDL 的 UNIQUE INDEX 保证，与 PalORM 实体注册无关。</item>
/// </list>
/// </para>
/// <para>表名/列名 snake_case，与 Dapper 表结构兼容。</para>
/// </summary>
[Table("inbox_messages")]
public sealed partial class InboxMessageRow
{
    /// <summary>
    /// 自增主键（DB 生成，PalORM 自动回填）。
    /// </summary>
    /// <remarks>
    /// PalORM 7.1.0 起 SQLite 的 <c>[Key]</c> 默认不生成 <c>AUTOINCREMENT</c>（顺序插入快 43%），
    /// 但本表符合上游升级指南列出的两个条件：① Retention 会按 processed_at 物理删除行
    /// （<c>RetentionSql.InboxDelete*</c>，可能删到当前最大 Id）；② Id 经 <see cref="InboxMessage.Id"/>
    /// 暴露给调用方，且 <c>GetByStatusAsync</c> 按 id 排序返回。ROWID 复用会让已交付的旧 Id
    /// 指向新消息，故显式 <c>PreventIdReuse = true</c> 保留旧 DDL 语义（与 Dapper/EFCore 共用表兼容）。
    /// </remarks>
    [Key(PreventIdReuse = true)]
    [Column("id")]
    public long Id { get; set; }

    /// <summary>消息唯一标识（参与 UNIQUE(consumer_name, message_id) 约束）。</summary>
    [Column("message_id")]
    public string MessageId { get; set; } = "";

    /// <summary>消费者名称（参与 UNIQUE 约束）。</summary>
    [Column("consumer_name")]
    public string ConsumerName { get; set; } = "default";

    /// <summary>状态（InboxStatus → int；Pending=0/Processing=1/Processed=2/Failed=3）。</summary>
    [Column("status")]
    public int Status { get; set; }

    /// <summary>接收时间（store 插入时赋值）。</summary>
    [Column("received_at")]
    public DateTimeOffset ReceivedAt { get; set; }

    /// <summary>处理完成时间（nullable）。</summary>
    [Column("processed_at")]
    public DateTimeOffset? ProcessedAt { get; set; }

    /// <summary>处理开始时间（僵尸 Processing 检测；非乐观锁 —— PalORM [ConcurrencyCheck] 仅支持 int/long 自增）。</summary>
    [Column("processing_started_at")]
    public DateTimeOffset? ProcessingStartedAt { get; set; }

    /// <summary>处理尝试次数（乐观锁令牌 —— 每次 UPDATE 自增；替代 EFCore 的 ProcessingStartedAt 时间戳并发）。</summary>
    [ConcurrencyCheck]
    [Column("attempts")]
    public int Attempts { get; set; }

    /// <summary>最近错误（Failed 状态时填充）。</summary>
    [Column("last_error")]
    public string? LastError { get; set; }

    // ─── 领域类型映射 ────────────────────────────────────────────

    /// <summary>Row DTO → 领域类型 <see cref="InboxMessage"/>。</summary>
    /// <remarks>Id 通过 object-initializer 赋值（领域类型用 init），其他属性用 set。</remarks>
    public InboxMessage ToDomain() => new()
    {
        Id = Id,
        MessageId = MessageId,
        ConsumerName = ConsumerName,
        Status = (InboxStatus)Status,
        ReceivedAt = ReceivedAt,
        ProcessedAt = ProcessedAt,
        ProcessingStartedAt = ProcessingStartedAt,
        Attempts = Attempts,
        LastError = LastError,
    };

    /// <summary>领域类型 <see cref="InboxMessage"/> → Row DTO（用于 UPDATE 路径）。</summary>
    public static InboxMessageRow FromDomain(InboxMessage m) => new()
    {
        Id = m.Id,
        MessageId = m.MessageId,
        ConsumerName = m.ConsumerName,
        Status = (int)m.Status,
        ReceivedAt = m.ReceivedAt,
        ProcessedAt = m.ProcessedAt,
        ProcessingStartedAt = m.ProcessingStartedAt,
        Attempts = m.Attempts,
        LastError = m.LastError,
    };
}
