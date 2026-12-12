using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PalDDD.Serialization;
using PalDDD.Transactions;

namespace PalDDD.Repository.EFCore.Tests;

// ─────────────────────────────────────────────────────────────
// T1-12（2026-12-12 全量审计 P1）：EF 拦截器的池化 context 注册
// ─────────────────────────────────────────────────────────────
// 修前拦截器注册为 Scoped，而 AddDbContextPool 的 optionsAction 在池首次创建 context 时
// 以 root provider 执行：解析 Scoped 拦截器在 ValidateScopes=true（ASP.NET Core Development
// 默认开启）下直接抛「Cannot resolve scoped service from root provider」。
// 修后拦截器为单例（无实例状态，暂存状态在按 context 键控的 static 弱表），store 解析改为
// SavingChanges 上下文优先——池化 context 的装配校验与运行路径均可用。

/// <summary>拦截器池化注册语义（T1-12 锁定）。</summary>
public sealed class OutboxInterceptorPooledRegistrationTests
{
    /// <summary>ValidateScopes 下池化 context 的拦截器可从 root 解析且上下文可创建。</summary>
    [Test]
    public async Task PooledDbContext_InterceptorResolvesFromRootProvider_WithScopeValidation()
    {
        var descriptor = MessageDescriptor.Create(
            TestJsonContext.Default.TestDomainEvent, "test.event.v1", schemaVersion: 1);
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMessageCatalog>(new OutboxDomainEventInterceptorTests.SingleDescriptorCatalog(descriptor));
        services.AddSingleton<IMessageSerializer>(new OutboxDomainEventInterceptorTests.PassthroughSerializer());
        services.AddDbContextPool<TestOutboxDbContext>((sp, options) => options
            .UseSqlite(connection)
            .UsePalOutboxInterceptor(sp));
        services.AddPalOutboxUnitOfWorkForContext<TestOutboxDbContext>();
        services.AddScoped<IPalOutboxStore>(sp => sp.GetRequiredService<TestOutboxDbContext>());

        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true });

        // 修前：Scoped 拦截器在池化 options 的 root provider 解析处抛 scoped-from-root。
        var interceptor = provider.GetRequiredService<OutboxDomainEventInterceptor>();
        await Assert.That(interceptor is null).IsFalse()
            .Because("拦截器必须可从 root provider 解析（单例注册），池化 context 才能装配");

        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TestOutboxDbContext>();
        await context.Database.EnsureCreatedAsync();
        await Assert.That(context.Database.GetDbConnection().State)
            .IsEqualTo(System.Data.ConnectionState.Open);
    }
}
