// ─────────────────────────────────────────────────────────────
// 🔔 PostgreSqlOutboxNotifier — LISTEN/NOTIFY 替代轮询
// ─────────────────────────────────────────────────────────────
// AOT 安全性：
//   ✅ Npgsql NOTIFY 协议 — PostgreSQL 原生功能，ADO.NET 标准事件回调。
//   ✅ 零反射 — Notification 事件通过 C# event 传递，无 IL 生成。
//   ✅ IsAotCompatible=true（此项目 csproj）。
//
// 架构设计（DDD/Clean Architecture 友好）：
//   此服务是 PostgreSQL 专属的 IHostedService 扩展。
//   - 不做侵入式修改：默认 OutboxProcessor（PeriodicTimer 轮询）保持不变。
//   - 通过 DI opt-in 注册：AddPalPostgreSqlOutboxNotifier()。
//   - 收到 NOTIFY 后触发 OutboxBatchProcessor.ProcessBatchAsync() — 复用现有批处理逻辑。
//
// PostgreSQL 端配置（PostgreSQL 10+ transition tables；每条 INSERT/UPDATE 语句最多一次通知）：
//   CREATE OR REPLACE FUNCTION notify_outbox_insert() RETURNS trigger AS $$
//   BEGIN
//     IF EXISTS (SELECT 1 FROM new_rows WHERE status = 0) THEN
//       PERFORM pg_notify('outbox_channel', 'new_message');
//     END IF;
//     RETURN NULL;
//   END;
//   $$ LANGUAGE plpgsql;
//
//   CREATE OR REPLACE FUNCTION notify_outbox_update() RETURNS trigger AS $$
//   BEGIN
//     -- 只在 Dead/Processed -> Pending 的重新入队时通知；租约 UPDATE（仅 locked_until/
//     -- next_attempt_at 变化）不触发，避免批量租约放大成 N 次 pg_notify。
//     IF EXISTS (
//       SELECT 1 FROM new_rows n JOIN old_rows o ON n.id = o.id
//       WHERE n.status = 0 AND o.status <> 0) THEN
//       PERFORM pg_notify('outbox_channel', 'new_message');
//     END IF;
//     RETURN NULL;
//   END;
//   $$ LANGUAGE plpgsql;
//
//   CREATE TRIGGER outbox_notify_insert
//     AFTER INSERT ON outbox_messages
//     REFERENCING NEW TABLE AS new_rows
//     FOR EACH STATEMENT EXECUTE FUNCTION notify_outbox_insert();
//
//   CREATE TRIGGER outbox_notify_update
//     AFTER UPDATE ON outbox_messages
//     REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows
//     FOR EACH STATEMENT EXECUTE FUNCTION notify_outbox_update();
// ─────────────────────────────────────────────────────────────

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PalDDD.Core.Logging;
using Npgsql;
using System.Diagnostics.CodeAnalysis;

using PalDDD.Transactions;
namespace PalDDD.Dapper.PostgreSql;

/// <summary>
/// PostgreSQL LISTEN/NOTIFY 后台服务。
/// 替换默认的 PeriodicTimer 轮询，实现零延迟 Outbox 处理。
/// </summary>
/// <remarks>
/// 注册方式（在 Program.cs 中）：
///   services.AddPalOutbox();                    // 注册 OutboxBatchProcessor（本服务的作用域依赖）
///   services.AddPalNpgsqlDataSource(connStr);
///   services.AddPalPostgreSqlOutboxNotifier();
///
/// ⚠️ 必须已通过 <c>AddPalOutbox()</c> 注册 <see cref="OutboxBatchProcessor"/>
///   （Scoped；默认轮询器随该入口一并注册）。此 Notifier 收到 NOTIFY 后立即触发
///   批处理以降低轮询延迟，默认轮询器仍可作为兜底保留。
/// </remarks>
public sealed class PostgreSqlOutboxNotifier : BackgroundService
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly string _channelName;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IPalLogger<PostgreSqlOutboxNotifier> _logger;
    private readonly TimeProvider _timeProvider;
    private int _reconnectAttempts;

    // 🟡 P1 修复 (2026-06-21): SemaphoreSlim 背压控制
    // 原实现 _ = Task.Run(...) 在 NOTIFY 风暴时启动数千个并发 Task 压垮 DB。
    // SemaphoreSlim(1,1) 保证同时最多只有一个批处理在执行，多个 NOTIFY 被合并。
    // OutboxBatchProcessor 本身会处理所有 pending 消息，一次批处理足以覆盖多次 NOTIFY。
    private readonly SemaphoreSlim _processGate = new(1, 1);

    // P2-1 修复 (2026-07-28): 自通知节流——避免高积压场景的 NOTIFY 风暴
    private DateTimeOffset _lastSelfNotify = DateTimeOffset.MinValue;
    private readonly TimeSpan _pollInterval = TimeSpan.FromSeconds(30);

    // R17 审计发现 D1（2026-11-24）：在飞 fire 任务引用。修前 `_ = Task.Run(...)` 是脱离
    // ExecuteAsync 的游离任务，BackgroundService.StopAsync 只等 ExecuteAsync 不等它——
    // 宿主随后 Dispose 释放 _processGate，在飞批的 finally 只能靠 ObjectDisposedException
    // 兜底，最后一批终态标记可能未落库（租约悬挂至超时重投），且 ODE 被吞无信号。
    // 现持有引用并由 StopAsync 等待收尾（对齐 PalOrm 版 PalOrmPostgreSqlOutboxNotifier
    // R16 F2 的修法）；finally 清引用，未赋值时表示无在飞批。
    private Task? _fireTask;

    /// <summary>可选唤醒信号（P1，2026-11-26）：非 null 时本通知器只做信号源。</summary>
    private readonly IOutboxWakeUpSignal? _wakeUpSignal;

    /// <summary>释放 SemaphoreSlim。</summary>
    /// <remarks>
    /// 正常关停路径由宿主先调 <see cref="StopAsync"/> 等待在飞 fire 任务收尾后再 Dispose，
    /// 故此处不再同步等待（Dispose 为同步 void，等待需有界放弃语义）。若宿主异常路径跳过
    /// StopAsync，在飞批的 gate Release 仍由 <see cref="FireBatchProcessAsync"/> 的
    /// ObjectDisposedException 兜底（无信号但进程已在退出）——与修前行为一致。
    /// </remarks>
    public override void Dispose()
    {
        _processGate.Dispose();
        base.Dispose();
    }

    /// <summary>
    /// 停止监听并等待在飞批处理收尾（R17 D1）。
    /// <para>
    /// 顺序：① base.StopAsync 取消 stoppingToken 并等 ExecuteAsync 退出（不再产生新 fire 任务）
    /// → ② 等待在飞 fire 任务协作收尾。等待不用宿主传入的 token：关停已在推进，宿主 token
    /// 常用于限制收尾时长，沿用它会在限时取消时退回「不等」的旧语义；批处理内部已收到
    /// stoppingToken 取消信号，其收尾时长受 ProcessBatchAsync 自身协作语义约束。
    /// </para>
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);

        var inFlight = _fireTask;
        if (inFlight is not null)
        {
            try
            {
                await inFlight.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // FireBatchProcessAsync 已自行 catch-log 全部异常，此处仅防御：
                // 关停路径不得因批处理异常中断后续释放。
                _logger.Warning($"PostgreSQL NOTIFY in-flight batch faulted during shutdown: {ex.Message}");
            }
            catch (OperationCanceledException)
            {
                // 批处理按协作语义取消收尾，属预期路径。
            }
        }
    }

    /// <summary>初始化 PostgreSQL Outbox 通知器。</summary>
    /// <param name="dataSource">Npgsql 数据源（由 <c>AddPalNpgsqlDataSource</c> 注册，Singletion）</param>
    /// <param name="scopeFactory">用于创建 Scoped OutboxBatchProcessor</param>
    /// <param name="channelName">PostgreSQL 通知通道名（默认 "outbox_channel"）</param>
    /// <param name="logger">日志</param>
    /// <param name="timeProvider">时间提供者（测试可注入 FakeTimeProvider）</param>
    /// <param name="wakeUpSignal">可选唤醒信号（P1，2026-11-26 性能轮）——注册后本通知器退化为
    /// 纯信号源：收到 NOTIFY 只唤醒 <c>OutboxProcessor</c> 的轮询循环，不再自起一条批处理循环
    /// （两条循环并发租同一张表、自通知节流、gate 与在飞任务引用这一整套复杂度随之消解）。
    /// 为 null 时保持原「自己跑一批」形态（未注册 AddPalOutbox 的场景仍可用）。</param>
    public PostgreSqlOutboxNotifier(
        NpgsqlDataSource dataSource,
        IServiceScopeFactory scopeFactory,
        IPalLogger<PostgreSqlOutboxNotifier> logger,
        TimeProvider? timeProvider = null,
        string channelName = "outbox_channel",
        IOutboxWakeUpSignal? wakeUpSignal = null)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _channelName = channelName ?? throw new ArgumentNullException(nameof(channelName));
        _wakeUpSignal = wakeUpSignal;
        ValidateChannelName(_channelName);
    }

    /// <summary>
    /// 校验 LISTEN/NOTIFY 通道名为合法 PostgreSQL 标识符。
    /// LISTEN/NOTIFY 通道名不可参数化（Npgsql 协议限制），必须字符串拼接，
    /// 故需在入口处做白名单校验防止 SQL 注入（与 PostgreSqlAuditor.QuoteIdentifier 同级防护）。
    /// <para>
    /// ITM-636：白名单仅放行 <c>[A-Za-z0-9_]</c>（首字符字母/下划线），拼接时通道名以双引号
    /// 标识符包裹——PG 对未引号标识符做小写折叠（<c>LISTEN OutboxChannel</c> → <c>outboxchannel</c>），
    /// 而 <c>pg_notify(text,...)</c> 的通道参数大小写敏感，大写通道名在 LISTEN 侧永收不到；
    /// 双引号保留用户输入的大小写。白名单已排除引号/分号等转义字符，引号内无注入面。
    /// </para>
    /// </summary>
    private static void ValidateChannelName(string channelName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelName, nameof(channelName));
        if (!IsIdentifierStart(channelName[0]))
            throw new ArgumentException(
                "PostgreSQL LISTEN/NOTIFY 通道名必须以字母或下划线开头。", nameof(channelName));
        for (int i = 1; i < channelName.Length; i++)
        {
            if (!IsIdentifierPart(channelName[i]))
                throw new ArgumentException(
                    "PostgreSQL LISTEN/NOTIFY 通道名只能包含字母、数字或下划线。", nameof(channelName));
        }
    }

    private static bool IsIdentifierStart(char c)
        => c is '_' or >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    private static bool IsIdentifierPart(char c)
        => IsIdentifierStart(c) || c is >= '0' and <= '9';

    [SuppressMessage("Design", "CA1031:Do not catch general exception",
        Justification = "LISTEN/NOTIFY 监听循环必须隔离任意异常以支持断线重连退避；OperationCanceledException 已由前一 catch 分支处理。")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // 🔴 P1 修复 (2026-06-21): 使用 NpgsqlDataSource.CreateConnection()
                // 替代 new NpgsqlConnection(connectionString)，复用连接池配置、类型映射器和 ApplicationName
                await using var conn = _dataSource.CreateConnection();
                await conn.OpenAsync(stoppingToken).ConfigureAwait(false);

                // 注册 LISTEN
                await using var cmd = conn.CreateCommand();
                // ITM-636：双引号标识符——避免 PG 未引号标识符小写折叠（见 ValidateChannelName 注释）
#pragma warning disable S2077 // _channelName 经 ValidateChannelName 白名单 + 双引号包裹
                // nosemgrep: csharp.lang.security.sqli.csharp-sqli.csharp-sqli -- _channelName 经 ValidateChannelName 白名单 [A-Za-z0-9_]，非用户输入
                cmd.CommandText = $"LISTEN \"{_channelName}\"";
#pragma warning restore S2077
                await cmd.ExecuteNonQueryAsync(stoppingToken).ConfigureAwait(false);

                _logger.Information($"PostgreSQL LISTEN started on channel '{_channelName}'");
                _reconnectAttempts = 0; // 连接成功，重置退避计数

                // 阻塞等待 NOTIFY — 零 CPU 消耗
                while (!stoppingToken.IsCancellationRequested)
                {
                    await conn.WaitAsync(stoppingToken).ConfigureAwait(false);

                    // NOTIFY 到达 → 有背压触发批处理
                    // 🟡 P1 修复 (2026-06-21): 使用 SemaphoreSlim 防止 NOTIFY 风暴。
                    // 多个 NOTIFY 只需要一次批处理（一次处理拿走所有 pending），
                    // 多余的并发请求只会竞争 DB 连接池。
                    _logger.Debug($"PostgreSQL NOTIFY received on channel '{_channelName}'");

                    // P1（2026-11-26 性能轮）：注册了唤醒信号时，本通知器退化为纯信号源——
                    // 只唤醒 OutboxProcessor 的轮询循环，由它独占「租约 → 发布 → 标记」这条
                    // 循环。修前本服务自起第二条批处理循环，与轮询循环并发租同一张表，
                    // 于是需要自通知、30 秒节流、gate 与在飞任务引用这一整套补丁。
                    if (_wakeUpSignal is not null)
                    {
                        _wakeUpSignal.Notify();
                        continue;
                    }

                    // P3 声明（gate 零超时边界，不动行为）：WaitAsync(0) 为非阻塞 try-enter——
                    // gate 被占用时本次 NOTIFY 被丢弃，at-least-once 由三重兜底保证（finally
                    // 自通知 + PeriodicTimer + 下次外部 NOTIFY）。stoppingToken 取消时本调用
                    // 抛 TaskCanceledException 且 gate 必未被获取（获取成功返回 true 不抛），
                    // 无 gate 泄漏——Task.Run 未调度即无 finally 释放义务；异常由外层
                    // OCE-when-stoppingToken catch 捕获后 break 正常关停。
                    if (await _processGate.WaitAsync(0, stoppingToken).ConfigureAwait(false))
                    {
                        // P2 修复：Task.Run 不再传 stoppingToken——传入时若调度前取消，
                        // 任务不执行、已获取的 gate 永不释放。去掉 token 后任务必然运行，
                        // 由 FireBatchProcessAsync 内部协作取消 + finally 兜底释放。
#pragma warning disable S8949 // 刻意不向 Task.Run 传 token（调度前取消会使 gate 永不释放，见上方注释）
                        // R17 D1：持有引用供 StopAsync 等待收尾（对齐 PalOrm 版）。
                        _fireTask = Task.Run(() => FireBatchProcessAsync(stoppingToken));
#pragma warning restore S8949
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException oce)
            {
                // 三十八轮 P3 修复：未请求取消时抛出的 OCE（如 conn.WaitAsync 内部超时转换）
                // 原会穿透两个 catch 逃出 ExecuteAsync 致 .NET 6+ 默认 StopHost——记 Warning
                // 后按连接丢失同款重连路径处理
                // v17 F-B-2 补：消息措辞明确"非停机请求的 OCE"（内部超时转换等），与上方
                // stoppingToken 分支（真关停）区分，避免日志误导排障方向
                // R6（第五十四轮片3，2026-09-20）：纳入退避计数——原固定 1s 且计数不增，
                // 内部超时反复时 1 次/秒重连风暴
                _reconnectAttempts++;
                _logger.Warning($"PostgreSQL NOTIFY wait cancelled without stop request (internal timeout/conversion): {oce.Message}, reconnecting (attempt {_reconnectAttempts})...");
                var oceDelay = (int)Math.Min(30_000, 1_000 * Math.Pow(2, Math.Min(_reconnectAttempts, 30)));
                // R18 审计缺陷 3：修前用 CancellationToken.None 使外层 catch(OCE) 永不触发，
                // 关停期要睡满退避（最长 30s）才退出。与下方普通 Exception 分支统一用
                // stoppingToken，退避期间的取消由内层 catch 静默退出循环（对齐 8c9e3a6 提交说明）。
                try { await Task.Delay(TimeSpan.FromMilliseconds(oceDelay), stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.Error(ex, "PostgreSQL NOTIFY connection lost, reconnecting...");
                // 指数退避：1s → 2s → 4s → 8s → 最大 30s
                // P1 修复（五轮评审溢出）：Math.Pow(2, attempts) 在 attempts≥31 时 int 溢出为负
                // → Task.Delay 抛 ArgumentOutOfRange → 逃出全部 catch → 服务永久死亡。
                // 改用 double 计算再 Math.Min 封顶，杜绝中间溢出。
                var delay = (int)Math.Min(30_000, 1_000 * Math.Pow(2, Math.Min(_reconnectAttempts, 30)));
                _reconnectAttempts++;
                // P3 修复：catch 体内的 Task.Delay 若因停机取消，OCE 从 catch 块逃逸绕过
                // 同级 OCE catch——包 try 使退避期间的取消静默退出循环（外层 while 条件已含 token 判定）
                try { await Task.Delay(TimeSpan.FromMilliseconds(delay), stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception",
        Justification = "后台批处理触发任务必须隔离任意异常，避免未处理异常终止后台服务；失败已通过 LogBatchProcessFailed 记录。")]
    private async Task FireBatchProcessAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var processor = scope.ServiceProvider.GetRequiredService<OutboxBatchProcessor>();
            await processor.ProcessBatchAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // ITM-094 修复：关停信号在批处理执行期间触发——fire-and-forget 任务不得向上抛
            // 未观察的 OCE（宿主关停路径，批处理结果已无意义），记录后静默退出；
            // gate 释放与自通知仍由 finally 兜底
            _logger.Information("PostgreSQL NOTIFY batch process canceled during shutdown");
        }
        catch (OperationCanceledException oce)
        {
            // v18 B1（PD24 孪生对称）：非关停 OCE（ProcessBatchAsync 内部超时转换等）按 Error
            // 记录——旧单分支两类混记 "canceled during shutdown"，失败被误定性无日志可查
            _logger.Error(oce, "PostgreSQL NOTIFY batch process cancelled without stop request (internal timeout/conversion)");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Error(ex, "PostgreSQL NOTIFY batch process failed");
        }
        finally
        {
            // R17 D1：清在飞引用（StopAsync 取走引用后由它等待本 Task；本 Task 的 finally
            // 先清引用再释放 gate，与 PalOrm 版同序）。
            _fireTask = null;

            // v38 P3：自通知节流检查与 _lastSelfNotify 读改写移到 gate Release 之前——
            // gate（SemaphoreSlim）内串行化读改写，消除原"Release 后节流"窗口：两个 fire
            // 任务（前批 finally 与下批 Task.Run 后的 finally）在 gate 外并发读到同一旧
            // _lastSelfNotify、各自判定通过 → 双自通知。gate 的 WaitAsync/Release 作为
            // 同步基元自带内存屏障，gate 内写入对下一个进入者可见。NOTIFY 为快速操作，
            // gate 内多驻留时长远小于批处理本身，无背压回归。

            // 🔴 P1 修复 (2026-07-28): 批处理完成后主动发送一次 NOTIFY 自唤醒。
            // 必要性：消息可能在批处理执行期间（_processGate 被占用，新的 NOTIFY 被 TryEnter(0) 丢弃）
            // 或在批处理刚结束、监听线程尚未重新进入 conn.WaitAsync() 之前被插入。
            // 通过此处主动自通知，唤醒主循环重新进入 WaitAsync，保证 at-least-once 语义。
            //
            // P2-1 修复 (2026-07-28): 用时间戳节流避免高积压场景的 NOTIFY 风暴——
            // 距上次自通知不足 _pollInterval 则跳过（此时 PeriodicTimer 会兜底触发）。
            // 失败可忽略——最坏情况下次外部 NOTIFY 或 PeriodicTimer 仍会触发；不影响正确性。
            var now = _timeProvider.GetUtcNow();
            if (now - _lastSelfNotify >= _pollInterval)
            {
                _lastSelfNotify = now;
                try
                {
                    await using var conn = _dataSource.CreateConnection();
                    if (conn.State != System.Data.ConnectionState.Open)
                        await conn.OpenAsync(ct).ConfigureAwait(false);
                    using var cmd = conn.CreateCommand();
                    // ITM-636：双引号标识符——与 LISTEN 侧大小写口径一致（见 ValidateChannelName 注释）
#pragma warning disable S2077 // _channelName 经 ValidateChannelName 白名单 + 双引号包裹
                    // nosemgrep: csharp.lang.security.sqli.csharp-sqli.csharp-sqli -- _channelName 经 ValidateChannelName 白名单 [A-Za-z0-9_]，非用户输入
                    cmd.CommandText = $"NOTIFY \"{_channelName}\"";
#pragma warning restore S2077
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                catch (Exception selfWakeEx)
                {
                    // R4（第五十四轮片3，2026-09-20）：自唤醒失败补 Warning——原裸 catch 零可见。
                    // 不影响主流程：外部 NOTIFY 或下次插入仍会触发
                    _logger.Warning($"PostgreSQL outbox self-wake NOTIFY failed (external NOTIFY or next insert will still trigger): {selfWakeEx.Message}");
                }
            }

            // P2 修复：Dispose 已释放 gate 时 in-flight 批处理的 Release 会抛
            // ObjectDisposedException 且无人观察——吞掉（停机路径，gate 已无意义）
            try { _processGate.Release(); }
            catch (ObjectDisposedException)
            {
                // 停机路径：gate 已释放，in-flight 批处理的 Release 无意义
            }
        }
    }
}
