using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using PalDDD.Serialization;
using PalDDD.Transactions;
using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.Repository.EFCore.Tests;

// ─────────────────────────────────────────────────────────────
// T1-13（2026-12-12 全量审计 P1）：EF 上下文 + 跨栈立即写 store 的禁止组合
// ─────────────────────────────────────────────────────────────
// 立即写 store（IImmediateWriteOutboxStore）在拦截器 SavingChanges 时独立提交 outbox 行；
// 业务 SaveChanges 失败时 outbox 残留（事件已可投递而业务状态未确认）。修前手动装配
//（显式 store 构造拦截器）无任何守卫，静默跨栈提交。
// 修后：立即写 store 必须是当前 EF 上下文本身，否则 SaveChanges 抛 InvalidOperationException。

/// <summary>跨栈立即写组合守卫（T1-13 锁定）。</summary>
public sealed class OutboxCrossStackImmediateCombinationTests
{
    /// <summary>EF 上下文 + 非同一上下文的立即写 store：SaveChanges 必须可见失败。</summary>
    [Test]
    public async Task EfContext_WithForeignImmediateStore_ThrowsOnSaveChanges()
    {
        var descriptor = MessageDescriptor.Create(
            TestJsonContext.Default.TestDomainEvent, "test.event.v1", schemaVersion: 1);
        var serializer = new OutboxDomainEventInterceptorTests.PassthroughSerializer();
        var catalog = new OutboxDomainEventInterceptorTests.SingleDescriptorCatalog(descriptor);

        var interceptor = new OutboxDomainEventInterceptor(new FakeImmediateStore(), serializer, catalog);

        await using var efConnection = new SqliteConnection("DataSource=:memory:");
        await efConnection.OpenAsync();
        var options = new DbContextOptionsBuilder<TestOutboxDbContext>()
            .UseSqlite(efConnection)
            .AddInterceptors(interceptor)
            .Options;
        await using var context = new TestOutboxDbContext(options);
        await context.Database.EnsureCreatedAsync();

        var entity = new TestEntity { Id = 1, Name = "alpha" };
        entity.AppendEventDirectly(new TestDomainEvent());
        context.TestEntities.Add(entity);

        await Assert.That(async () => await context.SaveChangesAsync())
            .Throws<InvalidOperationException>();
    }

    /// <summary>非上下文立即写 store 替身：所有成员抛 NotSupported（守卫必须在调用它之前抛出）。</summary>
    private sealed class FakeImmediateStore : IPalOutboxStore, IImmediateWriteOutboxStore
    {
        public ValueTask<IReadOnlyList<OutboxMessage>> GetPendingMessagesAsync(
            int batchSize, int maxRetryCount, CancellationToken ct)
            => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<OutboxMessage>> GetByStatusAsync(
            OutboxStatus status, int maxCount, CancellationToken ct = default)
            => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<OutboxMessage>> LeasePendingMessagesAsync(
            int batchSize, string owner, TimeSpan leaseDuration, int maxRetryCount, CancellationToken ct)
            => throw new NotSupportedException();

        public ValueTask AddMessageAsync(OutboxMessage message, CancellationToken ct = default)
            => throw new NotSupportedException();

        public ValueTask<int> AddMessagesAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken ct = default)
            => throw new NotSupportedException();

        public ValueTask MarkProcessedAsync(
            OutboxMessage message, DateTimeOffset processedAt, CancellationToken ct = default)
            => throw new NotSupportedException();

        public ValueTask MarkDeadAsync(
            OutboxMessage message, string failureReason, DateTimeOffset deadAt, CancellationToken ct = default)
            => throw new NotSupportedException();

        public ValueTask ReleaseForRetryAsync(
            OutboxMessage message, string failureReason, DateTimeOffset nextAttemptAt, CancellationToken ct = default)
            => throw new NotSupportedException();

        public ValueTask<int> RequeueDeadAsync(
            PalUlid messageId, DateTimeOffset nextAttemptAt, string retriedBy, CancellationToken ct)
            => throw new NotSupportedException();

        public ValueTask<int> SaveChangesAsync(CancellationToken ct)
            => throw new NotSupportedException();
    }
}
