namespace PalDDD.Core.Repository;

/// <summary>
/// 事务提交结果未知——<see cref="IUnitOfWork.CommitAsync"/> 在提交请求发出后失败
/// （典型：连接断开、超时），数据库可能已提交也可能未提交。
/// </summary>
/// <remarks>
/// <para>
/// T0-08（2026-12-12 审计）：<see cref="UnitOfWorkExtensions.ExecuteInTransactionAsync{T}"/> 与
/// 无返回值重载此前在提交失败时也执行自动回滚——对可能已提交的事务回滚会失败，并把原始
/// 异常掩盖成 <see cref="AggregateException"/>。现在提交失败不再回滚，统一以本异常抛出
/// （外部取消优先时除外）。
/// </para>
/// <para>
/// 处理建议：以业务幂等键读回实际结果，再决定补偿或重试；不要假定事务已回滚。
/// </para>
/// </remarks>
public sealed class CommitOutcomeUnknownException : Exception
{
    /// <summary>创建实例。</summary>
    public CommitOutcomeUnknownException()
    {
    }

    /// <summary>创建实例。</summary>
    public CommitOutcomeUnknownException(string message) : base(message)
    {
    }

    /// <summary>创建实例（保留原始提交异常）。</summary>
    public CommitOutcomeUnknownException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
