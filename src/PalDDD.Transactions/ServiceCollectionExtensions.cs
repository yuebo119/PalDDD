// ─────────────────────────────────────────────────────────────
// 🔧 DI 注册 — AddPalOutbox / AddPalInbox / AddPalSaga 等
// ─────────────────────────────────────────────────────────────
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using PalDDD.Core.Logging;
using System.Diagnostics.CodeAnalysis;

namespace PalDDD.Transactions;

/// <summary>事务基础设施注册。</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// 注册历史表保留清理的处理器与后台服务（2026-10-20 性能轮）。本方法不注册
    /// <see cref="IRetentionStore"/>，由各存储栈（Dapper/PalORM/EF Core）在各自的 DI
    /// 入口注册。默认不调用；显式调用后才启动清理。
    /// </summary>
    /// <param name="services">DI 服务集合。</param>
    /// <param name="configure">可选保留策略配置。</param>
    public static IServiceCollection AddPalRetention(
        this IServiceCollection services,
        Action<RetentionOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<RetentionOptions>()
            .Configure(configure ?? (static _ => { }))
            .Validate(static options =>
                    options.PollInterval > TimeSpan.Zero
                    && options.OutboxRetention > TimeSpan.Zero
                    && options.InboxRetention > TimeSpan.Zero
                    && options.BatchSize > 0
                    && options.MaxBatchesPerTick > 0,
                "Retention options require positive intervals, batch size, and max batches per tick.")
            .ValidateOnStart();
        services.TryAddScoped<RetentionProcessor>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RetentionProcessorService>());
        return services;
    }

    /// <summary>注册发件箱发布器。调用方还需注册 <see cref="Serialization.IMessageSerializer"/>、<see cref="Serialization.IMessageCatalog"/> 和 <see cref="IPalOutboxStore"/>。</summary>
    /// <remarks>
    /// 2026-10-21 R7：本方法登记 <see cref="IPalLogger{T}"/> 门面（依赖宿主的
    /// <c>ILogger&lt;T&gt;</c>），因此不与 <c>AddPalCoreStack()</c>/<c>AddPalPipelineBehaviors()</c>
    /// 同用时也不会在宿主启动阶段抛「Unable to resolve service for type IPalLogger&lt;OutboxProcessor&gt;」。
    /// </remarks>
    public static IServiceCollection AddPalOutbox(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.EnsurePalLoggerFacade();

        services.AddOptions<OutboxOptions>()
            .Validate(static options => options.BatchSize > 0, "Outbox batch size must be greater than zero.")
            // M3-11（v2 审计 S-6，2026-09-19）：上界守卫——无上界时配置放大为单 tick
            // 全表搬移（Lease/GetPending 的 LIMIT {batchSize} 直通），内存与租约窗口
            // 同步放大。10_000 上界按 100ms 级 DB 往返的合理吞吐天花板校准（可按需调整）
            .Validate(static options => options.BatchSize <= 10_000, "Outbox batch size must not exceed 10000 (single-tick full-table sweep guard).")
            .Validate(static options => options.LeaseDuration > TimeSpan.Zero, "Outbox lease duration must be greater than zero.")
            // T1-15（2026-12-12 审计）：发布超时必须为正且小于租约时长——超时兜底的意义
            // 就是让发布失败先于租约到期发生（否则租约被慢 broker 拖到过期重租）。
            .Validate(static options => options.PublishTimeout is null
                || (options.PublishTimeout > TimeSpan.Zero && options.PublishTimeout < options.LeaseDuration),
                "Outbox PublishTimeout must be positive and less than LeaseDuration when set.")
            .Validate(static options => options.PollInterval > TimeSpan.Zero, "Outbox poll interval must be greater than zero.")
            .Validate(static options => options.MaxRetryCount > 0, "Outbox max retry count must be greater than zero.")
            .Validate(static options => options.MaxRetryDelay > TimeSpan.Zero, "Outbox max retry delay must be greater than zero.")
            // P3 修复（十七轮）：补 LeaseOwner 校验（对齐 AddPalSaga 侧）——LeaseOwner 为空时
            // 租约无法归属多实例中的节点，LockedBy 写入空白使租约抢占判断失效
            .Validate(static options => !string.IsNullOrWhiteSpace(options.LeaseOwner), "Outbox lease owner is required.")
            // v9 修复：显式置 null 时 OutboxBatchProcessor 的 catch 块内 NRE（RetryBackoffPolicy.ComputeDelay
            // 在 catch 内再次抛出且不被同类 catch 捕获）——逐 tick 整批中止、已租约消息滞留 LeaseDuration
            .Validate(static options => options.RetryBackoffPolicy is not null, "Outbox retry backoff policy is required.")
            // C1（perf-opt-sweep）：发布并行度守卫——负值无意义；scopeFactory 缺失的
            // 直构造场景在并行路径运行期 fail-fast（探针测试在案）
            .Validate(static options => options.MaxDegreeOfParallelism >= 1, "Outbox MaxDegreeOfParallelism must be at least 1.")
            // T3.1（2026-10-11 优化实施轮）：发布确认流水线窗口守卫——负值无意义（1 = 串行默认）
            .Validate(static options => options.MaxInFlightPublishes >= 1, "Outbox MaxInFlightPublishes must be at least 1.")
            // R4/P0-2（ADR-027，2026-10-14）：终态标记批量化阈值守卫——负值/零无意义（1 = 逐条默认）
            .Validate(static options => options.BatchMarkThreshold >= 1, "Outbox BatchMarkThreshold must be at least 1.")
            // 2026-10-19 性能实施轮：时间界冲刷必须早于租约到期至少 3 倍，避免“标记还没落库，
            // 租约已过期被另一 worker 重投”的重复窗口失控。
            .Validate(static options => options.BatchMarkFlushInterval > TimeSpan.Zero,
                "Outbox BatchMarkFlushInterval must be greater than zero.")
            .Validate(static options =>
                    options.BatchMarkFlushInterval <= TimeSpan.FromTicks(options.LeaseDuration.Ticks / 3),
                "Outbox BatchMarkFlushInterval must be at most one third of LeaseDuration.")
            .ValidateOnStart();
        // 2026-10-22 性能轮：进程内唤醒信号（写入方落库后通知处理循环立即续批）。
        // TryAddSingleton：允许宿主替换为自己的实现（如跨进程信号桥）。
        services.TryAddSingleton<IOutboxWakeUpSignal, OutboxWakeUpSignal>();
        services.TryAddScoped<OutboxBatchProcessor>();
        services.AddHostedService<OutboxProcessor>();
        return services;
    }

    /// <summary>注册收件箱幂等性处理器。</summary>
    /// <remarks>
    /// 2026-10-21 R7：本方法登记 <see cref="IPalLogger{T}"/> 门面（依赖宿主的
    /// <c>ILogger&lt;T&gt;</c>），组件级注册可独立于 <c>AddPalCoreStack()</c> 使用。
    /// </remarks>
    public static IServiceCollection AddPalInbox(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.EnsurePalLoggerFacade();

        services.AddOptions<InboxOptions>()
            .Validate(static options => !string.IsNullOrWhiteSpace(options.DefaultConsumerName), "Inbox default consumer name is required.")
            .Validate(static options => options.ProcessingTimeout > TimeSpan.Zero, "Inbox processing timeout must be greater than zero.")
            .ValidateOnStart();
        services.TryAddScoped<InboxProcessor>();
        return services;
    }

    /// <summary>注册 Saga 编排器和超时处理器。</summary>
    public static IServiceCollection AddPalSaga<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors
            | DynamicallyAccessedMemberTypes.NonPublicConstructors
            | DynamicallyAccessedMemberTypes.PublicFields
            | DynamicallyAccessedMemberTypes.NonPublicFields
            | DynamicallyAccessedMemberTypes.PublicProperties
            | DynamicallyAccessedMemberTypes.NonPublicProperties
            | DynamicallyAccessedMemberTypes.Interfaces)]
    TState,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    TOrchestrator>(
        this IServiceCollection services)
        where TState : SagaState, new()
        where TOrchestrator : Saga<TState>
    {
        ArgumentNullException.ThrowIfNull(services);
        // 2026-10-21 R7：SagaProcessor 构造要求 IPalLogger<SagaProcessor<TState>>——
        // 组件级注册同样自带门面，避免宿主启动阶段解析失败。
        services.EnsurePalLoggerFacade();

        services.AddOptions<SagaProcessorOptions>()
            .Validate(static options => options.PollInterval > TimeSpan.Zero, "Saga poll interval must be greater than zero.")
            .Validate(static options => options.TimeoutScanBatchSize > 0, "Saga timeout scan batch size must be greater than zero.")
            // M3-11（v2 审计 S-6）：同 Outbox BatchSize 的上界守卫（超时扫描整批物化）
            .Validate(static options => options.TimeoutScanBatchSize <= 10_000, "Saga timeout scan batch size must not exceed 10000.")
            // P3 修复（八轮）：补租约参数校验——LeaseDuration<=0 会让租约永不过期/立即过期，
            // LeaseOwner 为空则租约无法归属（与 AddPalOutbox 的校验集对齐）
            .Validate(static options => options.LeaseDuration > TimeSpan.Zero, "Saga lease duration must be greater than zero.")
            .Validate(static options => !string.IsNullOrWhiteSpace(options.LeaseOwner), "Saga lease owner is required.")
            .ValidateOnStart();
        services.TryAddSingleton<TOrchestrator>();
        // G1（2026-11-06）：SagaManager 是普通读写属性，DI 不会自动注入——只注册单例
        // 不赋值时 ExecuteInterruptStep 的 `is DefaultSagaManager` 判定整体跳过，AWD 滞留
        // 零改善。工厂 lambda 用 ??= 装配：保留用户派生构造函数里已有的显式赋值，
        // 不覆盖自定义 manager。
        services.TryAddSingleton<ISagaManager, DefaultSagaManager>();
        services.TryAddSingleton<Saga<TState>>(sp =>
        {
            var saga = sp.GetRequiredService<TOrchestrator>();
            saga.SagaManager ??= sp.GetRequiredService<ISagaManager>();
            return saga;
        });
        services.TryAddScoped<SagaTimeoutProcessor<TState>>();
        services.AddHostedService<SagaProcessor<TState>>();
        return services;
    }
}
