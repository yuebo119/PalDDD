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
using PalORM.Sqlite;

namespace PalDDD.PalORM.Sqlite;

/// <summary>
/// PalORM SQLite DI 扩展 —— 一键注册 7 个 Store 接口 + UnitOfWork + Scoped DataSession。
///（2026-10-21 计数勘正：v34 的"6 Store"口径已被后续新增的
/// <c>IRetentionStore</c>（opt-in）推翻。当前注册：Outbox/Inbox/Saga/EventLog/
/// ProjectionCheckpoint/Idempotency + Retention = 7）。
/// </summary>
public static class SqlitePalOrmExtensions
{
    /// <summary>
    /// 注册 PalORM SQLite 适配包（7 个 Store 接口 + UnitOfWork + DataSession；
    /// 2026-10-21 计数勘正，含 opt-in 的 IRetentionStore）。
    /// <para>
    /// <b>事务自动传播</b>：DataSession 注册为 Scoped —— 同一请求作用域内所有 Store 注入同一实例，
    /// UnitOfWork.BeginTransactionAsync 后 CreateCommand 自动附加 GetActiveTransaction。
    /// </para>
    /// <para>
    /// <b>与 Dapper 适配器的编码契约（2026-08-22 统一后现状）</b>：
    /// outbox/inbox status 列两栈均为 <b>int 枚举值</b>（三十八轮统一），
    /// payload 系列列两栈均为<b>原生二进制</b>（BLOB/BYTEA/LONGBLOB，随 PalORM 5.3
    /// 原生 byte[] 支持统一）——表结构与编码已兼容。<b>⚠️ 时间列（next_attempt_at/
    /// locked_until）的 TEXT 编码与 Dapper 栈不兼容</b>（2026-09-19 第五十二轮评审实证
    /// 维度）：本栈与 EF SQLite 落库为 Microsoft.Data.Sqlite 原生空格分隔格式，Dapper 落库
    /// 为 <c>"O"</c> 格式——跨栈混用同一 SQLite 物理表时文本序时间比较错乱（正确性级）。
    /// 跨栈共用同一物理表虽无编码障碍，但租约/重试行为与时间列编码均未跨栈验证，
    /// <b>仍建议同一库选定单一适配器族</b>。
    /// </para>
    /// <para>
    /// <b>DI 工厂 sync-over-async</b>：默认路径 <see cref="DataSession{TProvider}"/>.<c>CreateAsync</c>
    /// 是异步方法，DI 工厂是同步的——用 <c>GetAwaiter().GetResult()</c> 同步阻塞。仅在 Scoped
    /// 解析时执行（请求起始），非热路径。启用 <paramref name="useSessionPool"/> 后改经
    /// <c>IDataSessionFactory&lt;TProvider&gt;.RentAsync</c> 租出：池内有空闲会话时同步完成，
    /// 空池冷启动仍付一次建连成本（PalORM 6.6.0 新 API）。
    /// </para>
    /// </summary>
    /// <param name="services">DI 容器。</param>
    /// <param name="connectionString">SQLite 连接串（如 "Data Source=:memory:" 或 "Data Source=app.db"）。</param>
    /// <param name="options">
    /// 可选 DbOptions。v36 P3 二义性声明：非 null 时 <paramref name="connectionString"/>
    /// 仅用于入口守卫校验（非空白检查），连接串以 options 为准——两参同传且不一致时
    /// 静默采用 options（<c>options ?? DbOptions.Development(connectionString)</c>），无告警；
    /// options 为 null 时以 connectionString 构造 Development 默认 DbOptions。
    /// </param>
    /// <param name="clock">可选时间提供者（用于 created_at/processed_at 应用层赋值）。</param>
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
    /// <see cref="DataSession{TProvider}.PreWarmAsync"/>；失败降级启动（记 Warning，不炸 host）。
    /// 生产场景与 <c>options.MinPoolSize</c> 配合（只预热不设下限会被空闲修剪清空，上游 XML 明示）。
    /// SQLite 无池：上游契约为空操作，传值无害（保持三方言对称）。
    /// </param>
    /// <param name="useSessionPool">
    /// 是否用 <c>IDataSessionFactory&lt;TProvider&gt;</c> 会话池承载 Scoped
    /// DataSession（默认 false，保持每作用域 <c>CreateAsync</c> 新建）。true 时注册单例
    /// <c>DataSessionPool&lt;TProvider&gt;</c>（PalORM 7.2.0 起池实现该接口，原
    /// <c>DataSessionFactory&lt;TProvider&gt;</c> 已删除），Scoped 解析经 <c>RentAsync</c> 租出、作用域
    /// 释放时归还；归还复位瞬态配置（WithTenant/WithRetry 等），复用槽/读连接跨租期保留。
    /// ⚠️ SQLite <c>Data Source=:memory:</c> 的内存库生命周期随池化会话延长（同一连接跨请求
    /// 复用），依赖每请求独立内存库的场景保持 false。池化工厂仅实现 IAsyncDisposable，
    /// 宿主应使用 DisposeAsync 释放根容器。
    /// </param>
    public static IServiceCollection AddPalOrmSqlite(
        this IServiceCollection services,
        string connectionString,
        DbOptions? options = null,
        TimeProvider? clock = null,
        Action<DataSession<SqliteProvider>>? configureResilience = null,
        int prewarmConnectionCount = 0,
        bool useSessionPool = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        // 解析最终 DbOptions——工厂与预热共用同一实例（预热经 TProvider.CreateConnection
        // Open/Dispose 进出的是 ADO.NET 进程级共享池，按连接串键控；同连接串才落在 DI
        // 会话的底层池上，预热才有效）
        var resolvedOptions = options ?? DbOptions.Development(connectionString);

        // 会话创建/租出后统一应用弹性回调；回调异常时释放或归还会话（v53 P2 / v54 P3）——
        // 默认路径 CreateAsync 创建并打开连接，池化路径 RentAsync 的会话 DisposeAsync 即归还；
        // 工厂委托抛异常则容器从未接管返回值，默认路径的物理连接滞留至 GC（同模式先例：
        // PostgreSqlSharding ITM-085）。DisposeQuietly 吞掉 dispose 次要异常保根因上抛。
        DataSession<SqliteProvider> ApplyResilience(DataSession<SqliteProvider> session)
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
            // PalORM 会话池：复用槽/读连接/构造税跨请求保留；空闲上限默认 16，
            // 超出部分归还时真实释放（不放大物理连接占用）。TryAdd 保留用户自定义工厂。
            // 2026-12-11 升 7.5.0：DataSessionFactory<T> 已删，池自 7.2.0 起实现接口，直接注册池。
            services.TryAddSingleton<IDataSessionFactory<SqliteProvider>>(
                _ => DataSessionPool<SqliteProvider>.Create(resolvedOptions));
            services.AddScoped(sp => ApplyResilience(
                sp.GetRequiredService<IDataSessionFactory<SqliteProvider>>()
                    .RentAsync(default).AsTask().GetAwaiter().GetResult()));
        }
        else
        {
            // 默认路径：Scoped 会话每作用域新建（同步阻塞，仅在请求起始）
            services.AddScoped(sp => ApplyResilience(
                DataSession<SqliteProvider>.CreateAsync(resolvedOptions, default).GetAwaiter().GetResult()));
        }

        // 时间提供者（默认 System）
        // P2/P3 修复（十七轮）：clock 显式实参分支改 AddSingleton 覆盖——显式传参=强意图，
        // TryAdd 会在容器已有 TimeProvider 时静默丢弃显式实参（调用方以为时钟生效实则沿用旧注册）；
        // 仅未传 clock 时保持 TryAdd（不覆盖用户先注册的 TimeProvider，八轮评审 P2 语义不变）。
        if (clock is not null)
        {
            services.AddSingleton(clock);
        }
        else
        {
            services.TryAddSingleton(TimeProvider.System); // TryAdd——用户先注册的 TimeProvider 不被覆盖
        }

        // 7 个 Store 接口 + UnitOfWork（全部 Scoped，共享同一 DataSession；2026-10-21 计数勘正）
        services.AddScoped<IPalOutboxStore, SqliteOutboxStore>();
        services.AddScoped<IInboxStore, SqliteInboxStore>();
        services.AddScoped(typeof(ISagaStateStore<>), typeof(SqliteSagaStateStore<>));
        // ⚠️ Saga Data 陷阱（四轮评审 P2；v18 行为变更注释缝合）：本开放泛型注册无
        // jsonTypeInfo 传入通道——调用 AddPalOrmSqliteSagaSnapshot<TState> 前，Save 时基类
        // fail-fast 抛 InvalidOperationException（ITM-228 后行为，v16 前为静默写 NULL）。
        // 需 Saga 快照持久化请用便捷注册方法。
        // P2/P3 修复（十七轮）：便捷注册 AddPalOrmSqliteSagaSnapshot<TState> 已提供——
        // 以具体泛型覆盖开放泛型并闭包传入 JsonTypeInfo，需 Saga 快照时调用。
        services.AddScoped<IEventLog, SqliteEventLog>();
        // T1-08（2026-12-12 审计）：可选注入会话池工厂——续租走独立会话，与 handler 业务会话解耦
        // （useSessionPool=false 时 GetService 返回 null，store 回落共享 Session 的旧行为）。
        services.AddScoped<IProjectionCheckpointStore>(sp =>
            new SqliteProjectionCheckpointStore(
                sp.GetRequiredService<DataSession<SqliteProvider>>(),
                sp.GetService<IDataSessionFactory<SqliteProvider>>()));
        services.AddScoped<IIdempotencyStore, SqliteIdempotencyStore>();
        services.AddScoped<IUnitOfWork, SqlitePalOrmUnitOfWork>();
        // 2026-10-21 审计 P0：保留清理是显式 opt-in（见 RetentionOptions/AddPalRetention 文档）。
        services.TryAddScoped<IRetentionStore, PalOrmRetentionStore<SqliteProvider>>();

        // 启动期连接池预热（2026-09-25 特性审计裁决项）：prewarmConnectionCount > 0 时注册
        // hosted 包装（Singleton工厂内从容器取可选日志面，缺省由服务内 NullPalLogger 兜底）。
        // SQLite 上游契约为无操作，注册无害（保持三方言对称）。
        if (prewarmConnectionCount > 0)
        {
            services.AddSingleton<IHostedService>(sp =>
                new PalOrmPreWarmHostedService<SqliteProvider>(
                    resolvedOptions,
                    prewarmConnectionCount,
                    sp.GetService<IPalLogger<PalOrmPreWarmHostedService<SqliteProvider>>>()));
        }

        return services;
    }

    /// <summary>
    /// P2/P3 修复（十七轮）：Saga 快照持久化（saga_data 列）便捷注册。
    /// <see cref="AddPalOrmSqlite"/> 的开放泛型注册 <c>SqliteSagaStateStore&lt;&gt;</c> 无
    /// <c>JsonTypeInfo</c> 传入通道——jsonTypeInfo 恒 null，TState 业务字段不持久化。
    /// 此方法以具体泛型注册覆盖开放泛型（MS DI 具体泛型优先），闭包构造传入
    /// <paramref name="jsonTypeInfo"/>。
    /// <para>⚠️ <b>不调用则 saga_data 不持久化（重启丢业务字段）</b>——须在
    /// <see cref="AddPalOrmSqlite"/> 之后调用（依赖其 DataSession 注册）。</para>
    /// </summary>
    public static IServiceCollection AddPalOrmSqliteSagaSnapshot<TState>(
        this IServiceCollection services,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TState> jsonTypeInfo)
        where TState : SagaState, new()
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);

        services.AddScoped(typeof(ISagaStateStore<TState>), sp =>
            // P3 修复（十八轮验证轮 F1）：解析容器 TimeProvider——开放泛型 DI 路径会注入容器注册的
            // TimeProvider（如 FakeTimeProvider），便捷注册此前回落 System 使租约/时间断言漂移
            new SqliteSagaStateStore<TState>(
                sp.GetRequiredService<DataSession<SqliteProvider>>(),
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
    private static void DisposeQuietly(DataSession<SqliteProvider> session)
    {
        try { session.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        catch { /* 保原始异常 */ }
    }

}
