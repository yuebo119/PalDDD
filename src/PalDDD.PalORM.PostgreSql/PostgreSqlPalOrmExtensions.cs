using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using PalDDD.Core.Logging;
using PalDDD.Core.Repository;
using PalDDD.EventLog;
using PalDDD.Idempotency;
using PalDDD.Projections;
using PalDDD.Transactions;
using PalDDD.PalORM.Stores;
using PalORM;
using PalORM.PostgreSql;

namespace PalDDD.PalORM.PostgreSql;

/// <summary>
/// PalORM PostgreSQL DI 扩展 —— 一键注册 6 Store + UnitOfWork + Scoped DataSession。
///（v34 P3 计数勘正：原"7 Store"不实——抽象层 Store 接口共 6 个
/// Outbox/Inbox/Saga/EventLog/ProjectionCheckpoint/Idempotency，本方法全数注册 + UnitOfWork）。
/// <para>
/// <b>PG 优势</b>：支持 RETURNING 子句 —— Outbox LeasePending / Inbox TryStart 走单语句原子路径（无两步回读）。
/// BulkInsert 走 Npgsql Binary COPY（性能最优）。
/// </para>
/// </summary>
public static class PostgreSqlPalOrmExtensions
{
    /// <summary>
    /// 注册 PalORM PostgreSQL 适配包。
    /// <para>
    /// <b>DI 工厂 sync-over-async（ITM-166 声明，v34 P3 补齐——对齐 MySQL/SQLite 版同款声明）</b>：
    /// 默认路径 <see cref="DataSession{TProvider}"/>.<c>CreateAsync</c> 是异步方法，DI 工厂是
    /// 同步的——用 <c>GetAwaiter().GetResult()</c> 同步阻塞。仅在 Scoped 解析时执行（请求起始），
    /// 非热路径。启用 <paramref name="useSessionPool"/> 后改经
    /// <c>IDataSessionFactory&lt;TProvider&gt;.RentAsync</c> 租出：池内有空闲会话时同步完成，
    /// 空池冷启动仍付一次建连成本（PalORM 6.6.0 新 API）。
    /// </para>
    /// </summary>
    /// <param name="services">DI 容器。</param>
    /// <param name="connectionString">PostgreSQL 连接串（如 "Host=localhost;Username=user;Password=pass;Database=mydb"）。</param>
    /// <param name="options">
    /// 可选 DbOptions。v36 P3 二义性声明：非 null 时 <paramref name="connectionString"/>
    /// 仅用于入口守卫校验（非空白检查），连接串以 options 为准——两参同传且不一致时
    /// 静默采用 options（<c>options ?? DbOptions.Development(connectionString)</c>），无告警；
    /// options 为 null 时以 connectionString 构造 Development 默认 DbOptions。
    /// </param>
    /// <param name="clock">可选时间提供者。</param>
    /// <param name="configureResilience">
    /// 可选弹性配置回调（PalORM 5.4 弹性层）——CreateAsync/RentAsync 后对会话调用，如
    /// <c>s => s.WithRetry(3, i => TimeSpan.FromMilliseconds(50 * i))</c> 与
    /// <c>s => s.WithCircuitBreaker(5, TimeSpan.FromSeconds(30))</c>。作用域为连接建立 +
    /// 只读查询内置管线（SELECT/Get/聚合）；写入路径与事务内查询维持直连（非幂等写不重试）。
    /// null（默认）= 弹性直通，热路径零额外开销。
    /// <para>v53 P3 次序语义：DI 工厂中创建/租出先于回调执行，本会话的<b>首个连接建立</b>
    /// 永远发生在弹性配置之前（连接重试是 CreateAsync 自有循环）——回调配置的连接重试
    /// 仅对后续重连生效，首个连接使用 DbOptions 默认弹性。</para>
    /// <para>⚠️ 熔断作用域声明（2026-09-25 特性审计，上游 6.6.0 XML 契约，2026-10-20 升位复核）：本仓 DataSession
    /// 注册为 <b>Scoped</b>（一请求一会话）——上游明示该形态下会话级熔断「默认阈值 5 几乎
    /// 不可能达到，熔断器形同虚设」。启用 <c>WithCircuitBreaker</c> 时<b>必须</b>同步在传入的
    /// <paramref name="options"/> 上设 <c>CircuitBreakerScope = CircuitBreakerScope.Process</c>
    /// （DataSession 不暴露 Options，回调内不可达，只能在构造期设置）；未传 options 时先构造
    /// <c>DbOptions.Development/Production(...)</c> 设好作用域再传入。</para>
    /// </param>
    /// <param name="prewarmConnectionCount">
    /// 启动期连接池预热条数（0 = 默认，不预热）。&gt;0 时经
    /// <see cref="PalOrmPreWarmHostedService{TProvider}"/> 在宿主启动期执行
    /// <see cref="DataSession{TProvider}.PreWarmAsync"/>（远程建连实测 ~8.5 ms/条，上游 XML）；
    /// 失败降级启动（记 Warning，不炸 host）。生产场景与 <c>options.MinPoolSize</c> 配合
    /// （只预热不设下限会被空闲修剪清空，上游 XML 明示）。
    /// </param>
    /// <param name="useSessionPool">
    /// 是否用 <c>IDataSessionFactory&lt;TProvider&gt;</c> 会话池承载 Scoped
    /// DataSession（默认 false，保持每作用域 <c>CreateAsync</c> 新建）。true 时注册单例
    /// <c>DataSessionPool&lt;TProvider&gt;</c>（PalORM 7.2.0 起池实现该接口，原
    /// <c>DataSessionFactory&lt;TProvider&gt;</c> 已删除），Scoped 解析经 <c>RentAsync</c> 租出、作用域
    /// 释放时归还；归还复位瞬态配置（WithTenant/WithRetry 等），复用槽/读连接跨租期保留。
    /// 池化工厂仅实现 IAsyncDisposable，宿主应使用 DisposeAsync 释放根容器。
    /// </param>
    public static IServiceCollection AddPalOrmPostgreSql(
        this IServiceCollection services,
        string connectionString,
        DbOptions? options = null,
        TimeProvider? clock = null,
        Action<DataSession<PostgreSqlProvider>>? configureResilience = null,
        int prewarmConnectionCount = 0,
        bool useSessionPool = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        // 解析最终 DbOptions——工厂与预热共用同一实例（预热经 TProvider.CreateConnection
        // Open/Dispose 进出的是 ADO.NET 进程级共享池，按连接串键控；同连接串才落在 DI
        // 会话的底层池上，预热才有效）
        var resolvedOptions = options ?? DbOptions.Development(connectionString);

        // 会话创建后统一应用弹性回调；回调异常时释放已打开的会话（v53 P2 / v54 P3）。
        DataSession<PostgreSqlProvider> ApplyResilience(DataSession<PostgreSqlProvider> session)
        {
            try
            {
                configureResilience?.Invoke(session);
                return session;
            }
            catch
            {
                DisposeQuietly(session);
                throw;
            }
        }

        if (useSessionPool)
        {
            services.TryAddSingleton<IDataSessionFactory<PostgreSqlProvider>>(
                _ => DataSessionPool<PostgreSqlProvider>.Create(resolvedOptions));
            services.AddScoped(sp => ApplyResilience(
                sp.GetRequiredService<IDataSessionFactory<PostgreSqlProvider>>()
                    .RentAsync(default).AsTask().GetAwaiter().GetResult()));
        }
        else
        {
            services.AddScoped(sp => ApplyResilience(
                DataSession<PostgreSqlProvider>.CreateAsync(resolvedOptions, default).GetAwaiter().GetResult()));
        }

        // P2 修复（八轮评审）：改 TryAddSingleton 对齐 Sqlite 版（SqlitePalOrmExtensions）——
        // AddSingleton(clock ?? System) 会覆盖用户先注册的 TimeProvider（如测试注入
        // FakeTimeProvider），时钟覆盖导致租约/审计时间失真；TryAdd 保用户注册优先。
        // P2/P3 修复（十七轮）：clock 显式实参分支改回 AddSingleton 覆盖——显式传参=强意图，
        // TryAdd 会在容器已有 TimeProvider 时静默丢弃显式实参（调用方以为时钟生效实则沿用旧注册）；
        // 仅未传 clock 时保持 TryAdd（不覆盖用户先注册的 TimeProvider，八轮评审语义不变）。
        if (clock is not null)
        {
            services.AddSingleton(clock);
        }
        else
        {
            services.TryAddSingleton(TimeProvider.System);
        }

        services.AddScoped<IPalOutboxStore, PostgreSqlOutboxStore>();
        services.AddScoped<IInboxStore, PostgreSqlInboxStore>();
        services.AddScoped(typeof(ISagaStateStore<>), typeof(PostgreSqlSagaStateStore<>));
        // ⚠️ Saga Data 陷阱（四轮评审 P2；v18 行为变更注释缝合）：本开放泛型注册无
        // jsonTypeInfo 传入通道——调用 AddPalOrmPostgreSqlSagaSnapshot<TState> 前，Save 时基类
        // fail-fast 抛 InvalidOperationException（ITM-228 后行为，v16 前为静默写 NULL）。
        // 需 Saga 快照持久化请用便捷注册方法。
        // P2/P3 修复（十七轮）：便捷注册 AddPalOrmPostgreSqlSagaSnapshot<TState> 已提供——
        // 以具体泛型覆盖开放泛型并闭包传入 JsonTypeInfo，需 Saga 快照时调用。
        services.AddScoped<IEventLog, PostgreSqlEventLog>();
        // T1-08（2026-12-12 审计）：可选注入会话池工厂——续租走独立会话，与 handler 业务会话解耦
        // （useSessionPool=false 时 GetService 返回 null，store 回落共享 Session 的旧行为）。
        services.AddScoped<IProjectionCheckpointStore>(sp =>
            new PostgreSqlProjectionCheckpointStore(
                sp.GetRequiredService<DataSession<PostgreSqlProvider>>(),
                sp.GetService<IDataSessionFactory<PostgreSqlProvider>>()));
        services.AddScoped<IIdempotencyStore, PostgreSqlIdempotencyStore>();
        services.AddScoped<IUnitOfWork, PostgreSqlPalOrmUnitOfWork>();
        // 2026-10-21 审计 P0：保留清理是显式 opt-in（RetentionOptions/AddPalRetention 文档契约）。
        // 仅注册存储能力，不启动后台删除；需要清理的宿主在 AddPalOrm* 之后显式 AddPalRetention()。
        services.TryAddScoped<IRetentionStore, PalOrmRetentionStore<PostgreSqlProvider>>();

        // 启动期连接池预热（2026-09-25 特性审计裁决项）：prewarmConnectionCount > 0 时注册
        // hosted 包装（Singleton 工厂内从容器取可选日志面，缺省由服务内 NullPalLogger 兜底）。
        if (prewarmConnectionCount > 0)
        {
            services.AddSingleton<IHostedService>(sp =>
                new PalOrmPreWarmHostedService<PostgreSqlProvider>(
                    resolvedOptions,
                    prewarmConnectionCount,
                    sp.GetService<IPalLogger<PalOrmPreWarmHostedService<PostgreSqlProvider>>>()));
        }

        return services;
    }

    /// <summary>
    /// 注册 PalORM PG 栈的 LISTEN/NOTIFY Outbox 唤醒（2026-11-23 性能轮，审计在册候选
    /// #3 收口）——PG 跨进程唤醒此前只在 Dapper 栈，PalORM 栈的 Outbox 延迟受轮询周期
    /// 钳制。NOTIFY 到达即触发 <see cref="OutboxBatchProcessor"/>（<c>AddPalOutbox()</c>
    /// 注册，Scoped），消除轮询延迟；默认轮询器保留作兜底。
    /// <para>
    /// 监听载体是 PalORM 6.9.0 的 <c>PgNotificationListener</c>（30s 心跳 + 线性递增
    /// 全量抖动重连，上限 30s），免去手写重连循环。通道契约与 Dapper 版
    /// <c>PostgreSqlOutboxNotifier</c> 完全一致（outbox_channel + 过渡表触发器，
    /// DDL 见其头注释）——同一库两栈共用触发器面。
    /// </para>
    /// <para>
    /// ⚠️ <paramref name="connectionString"/> 必须与
    /// <see cref="AddPalOrmPostgreSql"/> 一致——listener 持有独立长连接（LISTEN 不可与
    /// 业务会话共用），不走 PalORM 会话池。
    /// </para>
    /// </summary>
    /// <param name="services">DI 容器（须已调用 AddPalOutbox 注册 OutboxBatchProcessor）。</param>
    /// <param name="connectionString">与 AddPalOrmPostgreSql 相同的 PG 连接串（listener 独立长连接用）。</param>
    /// <param name="channelName">通知通道名（默认 "outbox_channel"，白名单 [A-Za-z0-9_]）。</param>
    public static IServiceCollection AddPalOrmPostgreSqlOutboxNotifier(
        this IServiceCollection services,
        string connectionString,
        string channelName = "outbox_channel")
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.EnsurePalLoggerFacade();

        // ITM-637 姊妹 + v66 P1（对齐 Dapper 版 AddPalPostgreSqlOutboxNotifier）：
        // TryAddEnumerable 双泛型去重（重复调用不追加多个监听器），channelName 静默以
        // 首次为准（描述符层不可比较——多通道场景手动注册不同实现类型）。
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, PalOrmPostgreSqlOutboxNotifier>(sp =>
            new PalOrmPostgreSqlOutboxNotifier(
                connectionString,
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<IPalLogger<PalOrmPostgreSqlOutboxNotifier>>(),
                channelName,
                // P1（2026-11-26）：注入唤醒信号后退化为纯信号源（见 Dapper 版同款注释）。
                sp.GetService<PalDDD.Transactions.IOutboxWakeUpSignal>())));

        return services;
    }

    /// <summary>
    /// P2/P3 修复（十七轮）：Saga 快照持久化（saga_data 列）便捷注册。
    /// <see cref="AddPalOrmPostgreSql"/> 的开放泛型注册 <c>PostgreSqlSagaStateStore&lt;&gt;</c> 无
    /// <c>JsonTypeInfo</c> 传入通道——jsonTypeInfo 恒 null，TState 业务字段不持久化。
    /// 此方法以具体泛型注册覆盖开放泛型（MS DI 具体泛型优先），闭包构造传入
    /// <paramref name="jsonTypeInfo"/>。
    /// <para>⚠️ <b>不调用则 saga_data 不持久化（重启丢业务字段）</b>——须在
    /// <see cref="AddPalOrmPostgreSql"/> 之后调用（依赖其 DataSession 注册）。</para>
    /// </summary>
    public static IServiceCollection AddPalOrmPostgreSqlSagaSnapshot<TState>(
        this IServiceCollection services,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TState> jsonTypeInfo)
        where TState : SagaState, new()
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);

        services.AddScoped(typeof(ISagaStateStore<TState>), sp =>
            // P3 修复（十八轮验证轮 F1）：解析容器 TimeProvider——开放泛型 DI 路径会注入容器注册的
            // TimeProvider（如 FakeTimeProvider），便捷注册此前回落 System 使租约/时间断言漂移
            new PostgreSqlSagaStateStore<TState>(
                sp.GetRequiredService<DataSession<PostgreSqlProvider>>(),
                jsonTypeInfo,
                sp.GetService<TimeProvider>()));

        return services;
    }
    /// <summary>
    /// 释放会话且吞掉 dispose 次要异常——工厂回调抛异常的清理路径中，dispose 失败
    /// 不得掩盖根因异常（v54 P3）。
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "dispose 次要异常被有意吞掉以保住工厂回调的原始异常上抛——根因优先")]
    private static void DisposeQuietly(DataSession<PostgreSqlProvider> session)
    {
        try { session.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        catch { /* 保原始异常 */ }
    }

}
