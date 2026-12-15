// ─────────────────────────────────────────────────────────────
// 📜 EventLogDbContext — EF Core 事件日志（Hi/Lo 位置分配 + 乐观并发）
// ─────────────────────────────────────────────────────────────
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using PalDDD.Core.Diagnostics;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using PalUlid = ByteAether.Ulid.Ulid;

namespace PalDDD.EventLog;

// ─────────────────────────────────────────────────────────────
// EF Core 事件日志持久化基类
// ─────────────────────────────────────────────────────────────

/// <summary>EF Core 持久化事件日志基础上下文。</summary>
[UnconditionalSuppressMessage("Trimming", "IL2026:Members annotated with RequiresUnreferencedCode require dynamic access",
    Justification = "EF Core DbContext base types are isolated in the optional EFCore adapter package.")]
[UnconditionalSuppressMessage("AOT", "IL3050:Members annotated with RequiresDynamicCode require dynamic access",
    Justification = "EF Core DbContext base types are isolated in the optional EFCore adapter package.")]
public abstract class EventLogDbContext(
    DbContextOptions options,
    TimeProvider? timeProvider = null,
    EventLogPositionReserver? positionReserver = null) : DbContext(options), IEventLog, IEventLogVersionReader
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly EventLogPositionReserver _positionReserver = positionReserver ?? new EventLogPositionReserver();  // P2-4: Scoped 下 Hi/Lo 缓存不可达，生产推荐 Singleton

    /// <summary>持久化事件日志表。</summary>
    public DbSet<StoredEvent> Events => Set<StoredEvent>();

    /// <summary>
    /// 读取时使用 16 字节 event_id_bin（M4）。默认 false 回退文本列。
    /// <para>
    /// true 为严格二进制投影：只 SELECT <c>EventIdBin</c>，存量为 NULL 的行会抛异常，
    /// 不再静默回退文本列。置 true 前必须确认
    /// <see cref="CountMissingBinaryEventIdsAsync"/> 为 0。
    /// </para>
    /// </summary>
    public bool UseBinaryEventId { get; set; }

    /// <summary>持久化全局事件位置分配器状态。</summary>
    public DbSet<EventLogGlobalPositionAllocator> GlobalPositionAllocators => Set<EventLogGlobalPositionAllocator>();

    /// <summary>事件日志提交水位（T2-01，ADR-042 勘正版；单行表）。</summary>
    public DbSet<EventLogWatermark> Watermarks => Set<EventLogWatermark>();

    /// <inheritdoc />
    public async ValueTask<AppendEventsResult> AppendAsync(
        string streamName,
        ExpectedStreamVersion expectedVersion,
        IReadOnlyList<EventData> events,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamName);
        ArgumentNullException.ThrowIfNull(events);
        cancellationToken.ThrowIfCancellationRequested();

        if (events.Count == 0)
            throw new ArgumentException("At least one event is required.", nameof(events));

        foreach (var @event in events)
        {
            if (@event is null)
                throw new ArgumentNullException(nameof(events), "The events collection contains a null element.");
        }

        using var activity = PalActivitySource.StartEventLogAppend(streamName, events.Count);

        // R5（P0-1，2026-10-14 性能实施轮）：版本校验与位置预留前移到事务外（关系型在
        // BeginTransaction 之前）——修复 v33 P3 勘正的「关系型路径 Hi/Lo 批量收益失效」：
        // 原形态 Reserve 在事务存活期内执行，AllocateNewChunkAsync 恒走
        // hasActiveTransaction 降级分支（_initialized=false 不发布内存游标）→ 每次
        // AppendAsync 都 SELECT+UPDATE 分配器行（恒 6 往返）。前移后预留经自身
        // SaveChanges 自持提交，内存游标与持久化 allocator 恒一致（ITM-226 场景 (a) 化：
        // 事件事务回滚只留间隙——类头声明为既定可接受；场景 (b) 的内存超前自此不可达），
        // Hi/Lo 批量收益兑现：1/N 追加付分配器 2 往返。
        // S1（A3+A4，2026-10-15 性能实施轮）：R5 此处「其余稳态 4 往返（BeginTx+MAX+
        // INSERT+Commit）」的形态已再收敛——删显式事务（单次 SaveChanges 自身原子，
        // EF7+ 默认 AutoTransactionBehavior.WhenNeeded 对单语句不开显式事务，微软官方
        // 文档实证省 BEGIN/COMMIT 两次往返）+ NoStream 跳 MAX 预查后：NoStream 建流
        // 稳态 1 往返（INSERT），Exact/Any/StreamExists 稳态 2 往返（MAX+INSERT）。
        // R5 的前移决策（预留出事务）与 Hi/Lo 收益不变，仍成立。
        // 版本校验移出事务不改变并发语义：非串行化读下本就是乐观检查，TOCTOU 由
        // (StreamName, StreamVersion) 唯一索引兜底（与原形态同一守卫，窗口宽度无实质差异）。
        // 失败路径语义变化声明：版本不匹配抛并发异常前已消耗预留位置（间隙，ReadAll >= 过滤兼容）。
        // A4（S1 轮）：NoStream 期望下跳过 MAX 预查——空流的约定版本即 -1，插入首条
        // 版本 0 若撞 (StreamName, StreamVersion) 唯一索引即证明流已存在（流版本自 0
        // 起连续分配是不变量：新流的 firstStreamVersion = actualVersion+1 = 0，已存在
        // 流的版本 0 必占），冲突分类路径与预查命中同一语义（重查 MAX 后转
        // EventStreamConcurrencyException）。仅关系型 provider 生效——唯一索引强制是
        // 关系型保证，InMemory 等无唯一约束的 provider 保持预查（否则陈旧 NoStream
        // 期望会静默重复建流）。Any 仍需 MAX 计算起始版本；Exact 需预查验证（同时防
        // 陈旧低期望造成版本间隙）；StreamExists 需预查判定存在性。
        var actualVersion = expectedVersion.Kind == ExpectedStreamVersionKind.NoStream && Database.IsRelational()
            ? -1
            : await GetActualStreamVersionAsync(streamName, cancellationToken)
                .ConfigureAwait(false);
        if (!expectedVersion.Matches(actualVersion))
            throw new EventStreamConcurrencyException(streamName, expectedVersion, actualVersion);

        // R01（2026-12-15 评审）：关系型路径 = 单分区序号行 + 事件与序号同事务提交。
        // 修前 Hi/Lo 预分配使「分配序」与「提交序」可倒挂：A 取低块后慢提交、B 取高块先
        // 提交，消费者游标越过低号后永久漏读。现在整批分配、插入在同一事务提交（序号行
        // 行锁串行化写入，提交顺序与位置顺序一致），回滚也随事务一起回滚（无间隙）。
        // 非关系型 provider（InMemory 等，无 SQL/事务语义）保留 Hi/Lo 预留路径。
        AppendEventsResult result;
        if (Database.IsRelational())
        {
            result = await AppendRelationalSerializedAsync(
                streamName, expectedVersion, actualVersion, events, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var firstGlobalPosition = await ReserveGlobalPositionsAsync(events.Count, cancellationToken)
                .ConfigureAwait(false);
            result = await AppendCoreAsync(
                streamName,
                expectedVersion,
                actualVersion + 1,
                firstGlobalPosition,
                events,
                cancellationToken)
                .ConfigureAwait(false);
        }
        PalMetrics.EventLogAppended.Add(events.Count);

        // T2-01（ADR-042 勘正版）：追加提交后把提交水位推进到本批最大位置。无显式事务时
        // SaveChanges 自持提交，随后的推进语句是新快照，精确覆盖本批；调用方显式事务时
        // 推进语句在同一事务内，保守但安全（更小号在途时水位不越过它）。
        // T3-09：append 已提交后水位是辅助语句——独立令牌 + 失败降级，不把成功写入报成失败。
        try
        {
            await AdvanceWatermarkAsync(result.LastGlobalPosition, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            PalMetrics.EventLogWatermarkSkipped.Add(1);
        }
        return result;
    }

    /// <summary>
    /// 统计尚未回填 16 字节二进制 EventId 的行数。开启 <see cref="UseBinaryEventId"/> 前必须为 0。
    /// </summary>
    public Task<int> CountMissingBinaryEventIdsAsync(CancellationToken cancellationToken = default)
        => Events.CountAsync(e => e.EventIdBin == null, cancellationToken);

    /// <inheritdoc />
    public async IAsyncEnumerable<RecordedEvent> ReadStreamAsync(
        string streamName,
        long fromVersion = 0,
        int maxCount = int.MaxValue,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamName);
        ArgumentOutOfRangeException.ThrowIfLessThan(fromVersion, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        using var activity = PalActivitySource.StartEventLogReadStream(streamName, fromVersion);

        var read = 0;
        // ITM-167 修复：metrics 尾部语句移入 finally——迭代器被消费方提前 Dispose
        //（await foreach 中 break/抛异常）时循环后语句不执行，已产出事件的计数丢失；
        // finally 在迭代器任何退出路径都会执行（对齐 InMemoryEventLog 二十一轮），
        // 且先于上方 using activity 的 Dispose（SetTag 先于 Activity 结束生效）。
        // 计数同样改为 yield 前（对齐 InMemoryEventLog ITM-120）。
        try
        {
            var query = ProjectReadRows(
                    Events
                        .AsNoTracking()
                        .Where(e => e.StreamName == streamName && e.StreamVersion >= fromVersion)
                        .OrderBy(e => e.StreamVersion)
                        .Take(maxCount))
                .AsAsyncEnumerable()
                .WithCancellation(cancellationToken)
                .ConfigureAwait(false);

            await foreach (var @event in query)
            {
                checked { read++; }
                yield return @event.ToRecordedEvent(UseBinaryEventId);
            }
        }
        finally
        {
            // v25 P3 指标族（D5）：pal.eventlog.read_count SetTag 移除——读取数量随
            // maxCount 无界，高基数命中 ITM-229 清理标准；计数保留在 EventLogRead 指标
            PalMetrics.EventLogRead.Add(read);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<RecordedEvent> ReadAllAsync(
        long fromPosition = 0,
        int maxCount = int.MaxValue,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(fromPosition, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        using var activity = PalActivitySource.StartEventLogReadAll(fromPosition);

        var read = 0;
        // ITM-167 修复：metrics 尾部语句移入 finally + yield 前计数（同 ReadStreamAsync，
        // 对齐 InMemoryEventLog 二十一轮 / ITM-120）。
        try
        {
            // T2-01（ADR-042 勘正版）：取提交水位作为上界。水位行或水位表缺失时返回 null，
            // 不加上界，行为与实施前一致。
            var watermark = await TryReadWatermarkAsync(cancellationToken).ConfigureAwait(false);
            var filtered = Events
                .AsNoTracking()
                .Where(e => e.GlobalPosition >= fromPosition);
            if (watermark is { } upper)
                filtered = filtered.Where(e => e.GlobalPosition <= upper);

            var query = ProjectReadRows(
                    filtered
                        .OrderBy(e => e.GlobalPosition)
                        .Take(maxCount))
                .AsAsyncEnumerable()
                .WithCancellation(cancellationToken)
                .ConfigureAwait(false);

            await foreach (var @event in query)
            {
                checked { read++; }
                yield return @event.ToRecordedEvent(UseBinaryEventId);
            }
        }
        finally
        {
            // v25 P3 指标族（D5）：pal.eventlog.read_count SetTag 移除——读取数量随
            // maxCount 无界，高基数命中 ITM-229 清理标准；计数保留在 EventLogRead 指标
            PalMetrics.EventLogRead.Add(read);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// ADR-039 / 审计 A1：单行聚合走 <c>(StreamName, StreamVersion)</c> 唯一索引，
    /// 零事件物化。流不存在返回 -1（与 <see cref="ExpectedStreamVersion.NoStream"/> 对齐）。
    /// </remarks>
    public virtual async ValueTask<long> GetStreamVersionAsync(
        string streamName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamName);

        var max = await Events
            .Where(e => e.StreamName == streamName)
            .MaxAsync(e => (long?)e.StreamVersion, cancellationToken)
            .ConfigureAwait(false);
        return max ?? -1L;
    }

    /// <summary>按读取模式投影：文本模式只拉 EventId，二进制模式只拉 EventIdBin。</summary>
    private IQueryable<EventReadRow> ProjectReadRows(IQueryable<StoredEvent> query)
    {
        if (UseBinaryEventId)
        {
            return query.Select(e => new EventReadRow
            {
                StreamName = e.StreamName,
                StreamVersion = e.StreamVersion,
                GlobalPosition = e.GlobalPosition,
                RecordedAt = e.RecordedAt,
                EventIdBin = e.EventIdBin,
                EventName = e.EventName,
                SchemaVersion = e.SchemaVersion,
                ContentType = e.ContentType,
                Payload = e.Payload,
                Metadata = e.Metadata,
                ActorId = e.ActorId,
                Reason = e.Reason,
                CorrelationId = e.CorrelationId,
                CausationId = e.CausationId,
                TraceParent = e.TraceParent,
                TraceState = e.TraceState,
            });
        }

        return query.Select(e => new EventReadRow
        {
            StreamName = e.StreamName,
            StreamVersion = e.StreamVersion,
            GlobalPosition = e.GlobalPosition,
            RecordedAt = e.RecordedAt,
            EventId = e.EventId,
            EventName = e.EventName,
            SchemaVersion = e.SchemaVersion,
            ContentType = e.ContentType,
            Payload = e.Payload,
            Metadata = e.Metadata,
            ActorId = e.ActorId,
            Reason = e.Reason,
            CorrelationId = e.CorrelationId,
            CausationId = e.CausationId,
            TraceParent = e.TraceParent,
            TraceState = e.TraceState,
        });
    }

    /// <summary>只读投影行：二进制模式不加载文本 EventId，文本模式不加载二进制列。</summary>
    private sealed class EventReadRow
    {
        public string StreamName { get; set; } = string.Empty;
        public long StreamVersion { get; set; }
        public long GlobalPosition { get; set; }
        public DateTimeOffset RecordedAt { get; set; }
        public PalUlid EventId { get; set; }
        public byte[]? EventIdBin { get; set; }
        public string EventName { get; set; } = string.Empty;
        public int SchemaVersion { get; set; }
        public string ContentType { get; set; } = string.Empty;
        public byte[] Payload { get; set; } = [];
        public byte[] Metadata { get; set; } = [];
        public string? ActorId { get; set; }
        public string? Reason { get; set; }
        public PalUlid? CorrelationId { get; set; }
        public PalUlid? CausationId { get; set; }
        public string? TraceParent { get; set; }
        public string? TraceState { get; set; }

        public RecordedEvent ToRecordedEvent(bool useBinaryEventId)
            => StoredEvent.CreateRecordedEvent(
                StreamName,
                StreamVersion,
                GlobalPosition,
                RecordedAt,
                EventId,
                EventIdBin,
                useBinaryEventId,
                requireBinaryEventId: useBinaryEventId,
                EventName,
                SchemaVersion,
                ContentType,
                Payload,
                Metadata,
                ActorId,
                Reason,
                CorrelationId,
                CausationId,
                TraceParent,
                TraceState);
    }

    /// <summary>配置持久化事件日志实体。</summary>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<StoredEvent>(e =>
        {
            e.HasKey(x => x.GlobalPosition);
            e.Property(x => x.GlobalPosition).ValueGeneratedNever();
            // P1 修复（二十一轮）：Ulid 属性需显式转换——关系型 provider 无 Ulid 原生映射，
            // 缺转换时 ctx.Model 即抛"无法映射类型"（探针实证关系型完全不可用；InMemory-only
            // 测试网掩盖）。对齐 OutboxDbContext.Id / SagaStateDbContext.SagaId 姊妹模式。
            e.Property(x => x.EventId).HasConversion(v => v.ToString(null, System.Globalization.CultureInfo.InvariantCulture), v => PalUlid.Parse(v));
            // M4：16 字节二进制 EventId 双写列；读取按 UseBinaryEventId 切换。
            e.Property(x => x.EventIdBin);
            e.Property(x => x.CorrelationId).HasConversion(v => v.HasValue ? v.Value.ToString(null, System.Globalization.CultureInfo.InvariantCulture) : default(string?), v => v != null ? PalUlid.Parse(v) : default(PalUlid?));
            e.Property(x => x.CausationId).HasConversion(v => v.HasValue ? v.Value.ToString(null, System.Globalization.CultureInfo.InvariantCulture) : default(string?), v => v != null ? PalUlid.Parse(v) : default(PalUlid?));
            e.Property(x => x.StreamName).HasMaxLength(512);
            e.Property(x => x.EventName).HasMaxLength(256);
            e.Property(x => x.ContentType).HasMaxLength(128);
            e.Property(x => x.ActorId).HasMaxLength(256);
            e.Property(x => x.Reason).HasMaxLength(2048);
            e.Property(x => x.TraceParent).HasMaxLength(128);
            e.Property(x => x.TraceState).HasMaxLength(512);
            e.Property(x => x.Payload).IsRequired();
            e.Property(x => x.Metadata).IsRequired();
            e.HasIndex(x => new { x.StreamName, x.StreamVersion }).IsUnique();
            e.HasIndex(x => x.EventId).IsUnique();
            // 2026-10-21：不为 EventIdBin 建索引。该列只被读取回传，没有查询用它过滤；
            // 每次追加都维护一份 B-tree 是纯写放大。存量库按 migration 文档删除。
        });

        modelBuilder.Entity<EventLogGlobalPositionAllocator>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(64);
            e.Property(x => x.NextGlobalPosition);
            e.Property(x => x.Revision).IsConcurrencyToken();
        });

        // T2-01（ADR-042 勘正版）：提交水位单行表。表名与列名对齐 docs/sql 的
        // event_log_watermark（Dapper/PalORM 栈同契约），EF 用户经 EnsureCreated
        // 或迁移获得该表；已部署的库需生成迁移或手工执行迁移文档的 DDL。
        modelBuilder.Entity<EventLogWatermark>(e =>
        {
            e.ToTable("event_log_watermark");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasMaxLength(64);
            e.Property(x => x.Watermark).HasColumnName("watermark");
        });
    }

    private async ValueTask<AppendEventsResult> AppendCoreAsync(
        string streamName,
        ExpectedStreamVersion expectedVersion,
        long firstStreamVersion,
        long firstGlobalPosition,
        IReadOnlyList<EventData> events,
        CancellationToken cancellationToken)
    {
        // R5（P1-1）：版本校验与位置预留由调用方（AppendAsync）在事务外前置完成——
        // 本方法只负责事件构建/落库/冲突分类；firstStreamVersion/firstGlobalPosition 为
        // 前置阶段产物直传
        var now = _timeProvider.GetUtcNow();
        var added = new List<EntityEntry<StoredEvent>>(events.Count);
        try
        {
            for (var i = 0; i < events.Count; i++)
            {
                added.Add(Events.Add(StoredEvent.From(
                    streamName,
                    firstStreamVersion + i,
                    firstGlobalPosition + i,
                    now,
                    events[i])));
            }

            await SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            // 2026-10-21：按本批 EntityEntry 精确 Detach。原 ChangeTracker.Entries<StoredEvent>()
            // 会触发 DetectChanges + 全跟踪扫描，每次 append 多付一次全量扫描；allocator 由
            // EventLogPositionReserver 保存成功后自清。
            DetachAddedEvents(added);
        }
        catch (DbUpdateException ex)
        {
            // R02（2026-12-15 评审）：统一清理边界——任何异常（含取消、构造期异常）都必须
            // 精确分离本次新增的 Entry，避免残留 Added 实体被后续无关 SaveChanges 写入。
            DetachAddedEvents(added);
            // 🔴 P1 修复 (2026-07-28): 仅当异常来源于唯一约束冲突时才视为流并发冲突
            // （(StreamName,StreamVersion) 或 EventId 唯一索引）。
            // 其它 DbUpdateException（外键约束、CHECK 约束、字段过长、空值违约等）
            // 是真实的数据错误，必须原样向上传播，否则会掩盖真实错误并误导重试策略。
            if (!IsUniqueConstraintViolation(ex))
                throw;

            // ITM-126 修复：PG 显式事务内 SaveChanges 抛 23505 后事务进入 aborted 状态，
            // 同事务重查会抛 25P02 并替换原始 DbUpdateException——重查失败时放弃分类，
            // 走外层 throw 原样上抛原始冲突异常（对齐 DapperEventLog/PalOrmEventLog 姊妹实现）
            long? currentVersion = null;
            var eventIdExists = false;
            var requerySucceeded = false;
            try
            {
                currentVersion = await GetActualStreamVersionAsync(streamName, cancellationToken).ConfigureAwait(false);
                // ITM-247 修复（F5）：EventId 冲突探测覆盖批内全部事件——原实现只探测
                // events[0].EventId，批内非首位事件撞库中既有 EventId 时漏检 → 误判为
                // 流版本冲突 → 调用方按乐观并发重试 → 数据错误变永久冲突无限重试。
                // Distinct 去重后 List.Contains 由 EF 翻译为 SQL IN（EventId 的 Ulid→string
                // 值转换器沿用既有 == 比较的同一路径应用到 IN 列表元素）。
                var batchEventIds = events.Select(e => e.EventId).Distinct().ToList();
                eventIdExists = await Events.AsNoTracking()
                    .AnyAsync(e => batchEventIds.Contains(e.EventId), cancellationToken).ConfigureAwait(false);
                requerySucceeded = true;
            }
            catch (DbException)
            {
                // PG aborted transaction（25P02）等重查失败——保留原始 DbUpdateException 语义
            }
            // 验证轮返工（V-R2-1）：重查失败必须 `throw;` 保留原始 DbUpdateException——
            // 初版实现重查失败仍抛 EventStreamConcurrencyException(-1)，与姊妹实现
            // （DapperEventLog/PalOrmEventLog 重查失败走外层 throw）不一致，重试契约依旧失真
            if (!requerySucceeded)
                throw;
            // P2 修复（EventId 冲突误译）：版本仍满足期望说明不是流版本冲突
            // 而是 EventId 唯一索引撞——重复事件 ID 是数据错误，原样上抛（转并发异常会让
            // 盲目重试的调用方无限循环）
            // 三十八轮 P2 修复：上述 Matches 判定对 Any/StreamExists 失效（恒 true）——
            // 并发写者推进流后原样上抛 provider 异常，重试契约失真。改为精确判定：
            // ① 批内 EventId 重复 或 ② 表中已存在批内任一 EventId（ITM-247：全批探测，
            // 非仅首事件）→ 数据错误，原样上抛；
            // ③ 否则（EventId 全新但流已被并发推进）→ 流版本冲突，转统一并发异常。
            // Exact/NoStream 场景下新判定与旧 Matches 判定结论一致。
            var hasDuplicateEventIdInBatch = events.Select(e => e.EventId).Distinct().Count() != events.Count;
            if (hasDuplicateEventIdInBatch || eventIdExists)
                throw;
            throw new EventStreamConcurrencyException(streamName, expectedVersion, currentVersion!.Value);
        }
        catch
        {
            // R02：非 DbUpdateException 异常（取消 OCE、构造期异常等）同样精确分离本批 Entry。
            DetachAddedEvents(added);
            throw;
        }

        return new AppendEventsResult(
            streamName,
            firstStreamVersion,
            firstStreamVersion + events.Count - 1,
            firstGlobalPosition,
            firstGlobalPosition + events.Count - 1);
    }

    // v25 P3 指标族（D5）：原 SetAppendActivityTags（first/last_stream_version 与
    // first/last_global_position 四个 SetTag）移除——版本/位置值每事件唯一递增，高基数
    // 命中 ITM-229 清理标准（与 InMemoryEventLog 同步清理）；位置信息由
    // AppendEventsResult 返回值承载

    // A5（S1 轮，2026-10-15）：固定形状单行查询编译化——EF Core 每次执行都把表达式树
    // 重新翻译成 SQL（无自动计划缓存；EF.CompileAsyncQuery 的官方存在理由即消除重复
    // 编译开销）。本查询是 append 路径每批次一次的固定形状热点。
    // 按 IModel 引用各缓存一份委托：编译委托与单一模型绑定（EF 官方约束，跨模型执行抛
    // InvalidOperationException），同上下文类型跨 provider（InMemory 测试/SQLite/PG
    // 生产）模型实例不同，按模型分持。查找为引用哈希，相对表达式翻译可忽略。
    // R14：ConcurrentDictionary 强引用键改为 ConditionalWeakTable——多租户/多
    // DbContextOptions 场景下每个 options 生成独立 IModel，静态字典会让历史模型及其
    // 全部元数据永不回收；弱引用表随 service provider 一同释放。
    private static readonly ConditionalWeakTable<
        Microsoft.EntityFrameworkCore.Metadata.IModel,
        CompiledMaxQuery> MaxStreamVersionByModel = new();

    /// <summary>编译查询委托的容器（ConditionalWeakTable 的值必须是引用类型）。</summary>
    private sealed class CompiledMaxQuery
    {
        public required Func<EventLogDbContext, string, CancellationToken, Task<long?>> Query { get; init; }
    }

    private async ValueTask<long> GetActualStreamVersionAsync(string streamName, CancellationToken cancellationToken)
    {
        // 合并为单次 MaxAsync：无事件时返回 -1（NoStream 语义），省去 AnyAsync 预检查的一次 DB 往返。
        // MaxAsync 在 SQL 上翻译为 SELECT MAX(StreamVersion) ... WHERE StreamName=@p，
        // 无匹配行时 MAX 返回 NULL → EF Core 映射为 nullable long，空流落到 default(-1) 分支。
        // A5（S1 轮）：改走按模型缓存的编译查询委托（形状恒定，参数化 streamName）。
        // MIG-008：ConfigureAwait 补齐——原裸 await 被旧 G12 文件级差值计数漏检（该文件
        // 多余 CA 名额抵消），节点级 SourceCodeGuardTests 守卫 4 抓出（偏差账本同步销账）。
        var compiled = MaxStreamVersionByModel.GetValue(Model, static _ =>
            new CompiledMaxQuery
            {
                Query = EF.CompileAsyncQuery<EventLogDbContext, string, long?>(
                    (ctx, name, ct) => ctx.Events
                        .Where(e => e.StreamName == name)
                        .Max(e => (long?)e.StreamVersion)),
            }).Query;
        return await compiled(this, streamName, cancellationToken)
            .ConfigureAwait(false)
            ?? -1;
    }

    private async ValueTask<long> ReserveGlobalPositionsAsync(int count, CancellationToken cancellationToken)
    {
        return await _positionReserver.ReserveAsync(this, count, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// R01（2026-12-15 评审）：关系型严格提交序追加——在事务内锁定单行序号
    /// <see cref="EventLogGlobalPositionAllocator"/>，整批分配连续位置并与事件 INSERT
    /// 同事务提交。序号行行锁在提交/回滚前独占，故「位置分配序 == 提交序」；
    /// 消费者按 GlobalPosition 游标续读不会漏读（旧 Hi/Lo 预分配的倒挂窗口消除）。
    /// 调用方已有显式事务时并入该事务（提交/回滚责任归调用方）。
    /// </summary>
    private async ValueTask<AppendEventsResult> AppendRelationalSerializedAsync(
        string streamName,
        ExpectedStreamVersion expectedVersion,
        long actualVersion,
        IReadOnlyList<EventData> events,
        CancellationToken cancellationToken)
    {
        var ownTransaction = Database.CurrentTransaction is null
            ? await Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        try
        {
            var firstGlobalPosition = await AllocateSerializedPositionsAsync(events.Count, cancellationToken)
                .ConfigureAwait(false);
            var result = await AppendCoreAsync(
                streamName,
                expectedVersion,
                actualVersion + 1,
                firstGlobalPosition,
                events,
                cancellationToken).ConfigureAwait(false);
            if (ownTransaction is not null)
                await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch
        {
            if (ownTransaction is not null)
            {
                try
                {
                    await ownTransaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollbackEx) when (rollbackEx is InvalidOperationException or DbException)
                {
                    // 事务已失效/连接已断：保持原始异常传播。
                }
            }
            throw;
        }
        finally
        {
            if (ownTransaction is not null)
                await ownTransaction.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// R01：在活动事务内原子分配 <paramref name="count"/> 个连续全局位置（返回首个）。
    /// 方言策略：PG 单语句 UPDATE..RETURNING；MySQL/SQL Server 先锁行再更新；SQLite
    /// 靠事务内 UPDATE 取得写锁后读回新值（同连接可见）。标识符取自 EF 模型映射。
    /// </summary>
    private async ValueTask<long> AllocateSerializedPositionsAsync(int count, CancellationToken ct)
    {
        var entityType = Model.FindEntityType(typeof(EventLogGlobalPositionAllocator))
            ?? throw new InvalidOperationException(
                $"Entity type '{typeof(EventLogGlobalPositionAllocator).FullName}' is not mapped in this model.");
        var provider = Database.ProviderName;
        var isMySql = provider?.Contains("MySql", StringComparison.OrdinalIgnoreCase) == true;
        var isPg = provider?.Contains("Npgsql", StringComparison.Ordinal) == true;
        var isSqlServer = provider?.Contains("SqlServer", StringComparison.Ordinal) == true;
        var quote = isMySql ? (Func<string, string>)QuoteMySqlIdentifier : QuoteSqliteIdentifier;

        var table = quote(entityType.GetTableName()
            ?? throw new InvalidOperationException($"Entity type '{typeof(EventLogGlobalPositionAllocator).FullName}' has no table mapping."));
        if (entityType.GetSchema() is { } schema)
            table = quote(schema) + "." + table;
        var idCol = quote(AllocatorColumn(entityType, nameof(EventLogGlobalPositionAllocator.Id)));
        var nextCol = quote(AllocatorColumn(entityType, nameof(EventLogGlobalPositionAllocator.NextGlobalPosition)));
        var revCol = quote(AllocatorColumn(entityType, nameof(EventLogGlobalPositionAllocator.Revision)));

        var connection = Database.GetDbConnection();
        await Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            var tx = Database.CurrentTransaction?.GetDbTransaction();
            // 首次使用先建分配器行（幂等；并发首个写者由唯一约束/事务串行兜底）。
            var ensureSql = isMySql
                ? $"INSERT IGNORE INTO {table} ({idCol}, {nextCol}, {revCol}) VALUES (@id, 0, 0)"
                : isSqlServer
                    ? $"IF NOT EXISTS (SELECT 1 FROM {table} WHERE {idCol} = @id) INSERT INTO {table} ({idCol}, {nextCol}, {revCol}) VALUES (@id, 0, 0)"
                    : $"INSERT INTO {table} ({idCol}, {nextCol}, {revCol}) VALUES (@id, 0, 0) ON CONFLICT ({idCol}) DO NOTHING";
            await ExecuteAllocatorCommandAsync(connection, tx, ensureSql, includeCount: false, count, ct).ConfigureAwait(false);

            if (isPg)
            {
                var sql = $"UPDATE {table} SET {nextCol} = {nextCol} + @count, {revCol} = {revCol} + 1 WHERE {idCol} = @id RETURNING {nextCol} - @count";
                return await ExecuteAllocatorScalarAsync(connection, tx, sql, count, ct).ConfigureAwait(false);
            }
            if (isMySql)
            {
                var old = await ExecuteAllocatorScalarAsync(
                    connection, tx, $"SELECT {nextCol} FROM {table} WHERE {idCol} = @id FOR UPDATE", count, ct).ConfigureAwait(false);
                await ExecuteAllocatorCommandAsync(
                    connection, tx,
                    $"UPDATE {table} SET {nextCol} = {nextCol} + @count, {revCol} = {revCol} + 1 WHERE {idCol} = @id",
                    includeCount: true, count, ct).ConfigureAwait(false);
                return old;
            }
            if (isSqlServer)
            {
                var old = await ExecuteAllocatorScalarAsync(
                    connection, tx, $"SELECT {nextCol} FROM {table} WITH (UPDLOCK, ROWLOCK) WHERE {idCol} = @id", count, ct).ConfigureAwait(false);
                await ExecuteAllocatorCommandAsync(
                    connection, tx,
                    $"UPDATE {table} SET {nextCol} = {nextCol} + @count, {revCol} = {revCol} + 1 WHERE {idCol} = @id",
                    includeCount: true, count, ct).ConfigureAwait(false);
                return old;
            }
            // SQLite（及默认关系型）：UPDATE 取得写锁 → 同事务读回新值 → 首个位置 = 新值 - count
            await ExecuteAllocatorCommandAsync(
                connection, tx,
                $"UPDATE {table} SET {nextCol} = {nextCol} + @count, {revCol} = {revCol} + 1 WHERE {idCol} = @id",
                includeCount: true, count, ct).ConfigureAwait(false);
            var newValue = await ExecuteAllocatorScalarAsync(
                connection, tx, $"SELECT {nextCol} FROM {table} WHERE {idCol} = @id", count, ct).ConfigureAwait(false);
            return newValue - count;
        }
        finally
        {
            await Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    private static string AllocatorColumn(IEntityType entityType, string propertyName)
        => entityType.FindProperty(propertyName)?.GetColumnName()
            ?? throw new InvalidOperationException($"Property '{propertyName}' has no column mapping in the model.");

    private static string QuoteSqliteIdentifier(string identifier)
        => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static string QuoteMySqlIdentifier(string identifier)
        => "`" + identifier.Replace("`", "``", StringComparison.Ordinal) + "`";

    private static void AddAllocatorParameters(DbCommand cmd, bool includeCount, int count)
    {
        var id = cmd.CreateParameter();
        id.ParameterName = "@id";
        id.Value = EventLogGlobalPositionAllocator.SingletonId;
        cmd.Parameters.Add(id);
        if (!includeCount)
            return;
        var c = cmd.CreateParameter();
        c.ParameterName = "@count";
        c.Value = count;
        cmd.Parameters.Add(c);
    }

    private static async Task ExecuteAllocatorCommandAsync(
        DbConnection connection, DbTransaction? tx, string sql, bool includeCount, int count, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
#pragma warning disable S2077 // SQL 由模型映射的受信标识符（加引号）与静态片段拼接，值侧全部参数化
        cmd.CommandText = sql;
#pragma warning restore S2077
        AddAllocatorParameters(cmd, includeCount, count);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<long> ExecuteAllocatorScalarAsync(
        DbConnection connection, DbTransaction? tx, string sql, int count, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
#pragma warning disable S2077 // SQL 由模型映射的受信标识符（加引号）与静态片段拼接，值侧全部参数化
        cmd.CommandText = sql;
#pragma warning restore S2077
        // @count 仅当语句实际引用时绑定（PG RETURNING 需 @count；其余标量查询只用 @id）。
        AddAllocatorParameters(cmd, includeCount: sql.Contains("@count", StringComparison.Ordinal), count);
        var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 追加失败上抛前复位本上下文的追加期跟踪状态（v34 P3 扩展：事件 + allocator 两类）。
    /// </summary>
    /// <remarks>
    /// v34 P3 同族收口（"幽灵跟踪状态"唯一漏点）：外层追加失败回滚后，本轮经
    /// <see cref="EventLogPositionReserver"/> 跟踪并推进的 <see cref="EventLogGlobalPositionAllocator"/>
    /// 实体（SaveChanges 成功 → Unchanged，携带已被 DB 回滚的 NextGlobalPosition/Revision 内存值）
    /// 此前不复位——长驻 context 重试时跟踪查询经标识解析返回同一实例且不覆盖当前值，
    /// AllocateChunk 在幽灵值上继续推进，UPDATE WHERE Revision=幽灵值 0 行命中 → 重试首轮
    /// 空转一轮并罕见误报 DbUpdateConcurrencyException（其 catch 分支可自愈，但多一次往返）。
    /// 与 <see cref="EventLogPositionReserver"/> 各异常分支的 <c>Entry(allocator).State = Detached</c>
    /// 手法同源；一并 Detach 后重试从 DB 真值重读。
    /// <para>
    /// v35 P3 家族边界声明（纯文档，不修）：本方法仅覆盖 <c>DbUpdateException</c> 路径——
    /// OCE（OperationCanceledException）与非 DbUpdateException 异常路径的幽灵清理属全库
    /// 同型家族边界（Outbox/Inbox/Checkpoint/Idempotency 各 EFCore Store 一致），触发需
    /// 取消后同 scope 复用 context（违背正常生命周期：取消即应弃置 scope）。v4.0 统一收敛。
    /// </para>
    /// </remarks>
    private static void DetachAddedEvents(IReadOnlyList<EntityEntry<StoredEvent>> added)
    {
        foreach (var entry in added)
            entry.State = EntityState.Detached;
    }

    /// <summary>
    /// 判定 <see cref="DbUpdateException"/> 内部异常是否为唯一约束冲突。<br/>
    /// 覆盖支持的主要 provider：
    /// <list type="bullet">
    ///   <item>PostgreSQL: <c>PostgresException.SqlState == "23505"</c>（unique_violation）</item>
    ///   <item>MySQL: <c>MySqlException.Number == 1062</c>（ER_DUP_ENTRY，兼容 1586）</item>
    ///   <item>SQL Server: <c>SqlException.Number == 2601 / 2627</c>（unique index / constraint）</item>
    ///   <item>SQLite: 异常消息包含 <c>"UNIQUE constraint"</c></item>
    /// </list>
    /// 此处不直接引用任何 provider 包，避免 EventLog.EFCore 对具体 provider 的硬依赖；
    /// 而是通过反射鸭子类型读取属性，保证可移植性。
    /// </summary>
    /// <param name="exception">EF Core 抛出的 DbUpdateException。</param>
    /// <returns>内部异常是唯一约束冲突时返回 true；否则 false。</returns>
    private static bool IsUniqueConstraintViolation(DbUpdateException exception)
    {
        for (var inner = exception.InnerException; inner is not null; inner = inner.InnerException)
        {
            var type = inner.GetType();
            var typeName = type.Name;

            // PostgreSQL: Npgsql.PostgresException.SqlState == "23505"
            if (typeName.Equals("PostgresException", StringComparison.Ordinal)
                && type.GetProperty("SqlState")?.GetValue(inner) is string sqlState
                && sqlState == "23505")
            {
                return true;
            }

            // MySQL: MySqlException.Number == 1062（ER_DUP_ENTRY）或 1586
            if (typeName.Equals("MySqlException", StringComparison.Ordinal)
                && type.GetProperty("Number")?.GetValue(inner) is int mysqlNumber
                && (mysqlNumber == 1062 || mysqlNumber == 1586))
            {
                return true;
            }

            // SQL Server: SqlException.Number == 2601 (unique index) 或 2627 (unique constraint / PK)
            if (typeName.Equals("SqlException", StringComparison.Ordinal)
                && type.GetProperty("Number")?.GetValue(inner) is int sqlServerNumber
                && (sqlServerNumber == 2601 || sqlServerNumber == 2627))
            {
                return true;
            }

            // SQLite: Microsoft.Data.Sqlite.SqliteException 消息包含 "UNIQUE constraint"
            // P2 修复（二十一轮）：补 SqliteException 类型限定——裸消息匹配会把文案恰好含该词组的
            // 非唯一约束异常误判（在 AppendAsync 主路径被误转 EventStreamConcurrencyException 诱导重试）。
            // 镜像 InboxDbContext 十七轮修复（PD17 姊妹同步）；局限声明中的字符串匹配风险由此收窄。
            var message = inner.Message;
            if (typeName.Equals("SqliteException", StringComparison.Ordinal)
                && !string.IsNullOrEmpty(message)
                && message.Contains("UNIQUE constraint", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // ── 提交水位（T2-01，ADR-042 勘正版）──

    /// <summary>水位表状态：已确认存在。</summary>
    private const int WatermarkTablePresent = 1;

    /// <summary>
    /// 水位表状态：已确认不存在。本实例不再发水位语句，避免已部署但未迁移的库在每次
    /// 追加与读取上多付一次必然失败的往返。
    /// </summary>
    private const int WatermarkTableAbsent = 2;

    private int _watermarkTableState;

    /// <summary>
    /// 把提交水位推进到 <paramref name="lastGlobalPosition"/>（取较大值，不回退）。
    /// <para>
    /// 水位表由模型定义（<see cref="Watermarks"/>），EnsureCreated 或迁移建表；已部署的库
    /// 需生成迁移或执行 <c>docs/sql/migration-2026-12-13-event-log-watermark.md</c> 的 DDL。
    /// 表缺失时跳过推进并计数 <see cref="PalMetrics.EventLogWatermarkSkipped"/>，已完成的
    /// 写入不受影响。
    /// </para>
    /// </summary>
    private async Task AdvanceWatermarkAsync(long lastGlobalPosition, CancellationToken ct)
    {
        if (Volatile.Read(ref _watermarkTableState) == WatermarkTableAbsent)
        {
            PalMetrics.EventLogWatermarkSkipped.Add(1);
            return;
        }

        // 水位是关系型提交边界概念；非关系型提供方（InMemory 等）无表、无提交水位，
        // 直接执行关系型 SQL 会抛 InvalidOperationException。按「无水位表」同口径跳过。
        if (!Database.IsRelational())
        {
            PalMetrics.EventLogWatermarkSkipped.Add(1);
            return;
        }

        // 方言 UPSERT：SQLite/PG 用 ON CONFLICT，MySQL 用 ON DUPLICATE KEY UPDATE。
        // PG 的 MAX() 是聚合函数，两值取大必须用 GREATEST（PG 18.6 实测 42883）。
        var provider = Database.ProviderName;
        var sql = provider switch
        {
            not null when provider.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) =>
                "INSERT INTO event_log_watermark (id, watermark) VALUES ('default', {0}) ON CONFLICT (id) DO UPDATE SET watermark = GREATEST(event_log_watermark.watermark, excluded.watermark)",
            not null when provider.Contains("MySql", StringComparison.OrdinalIgnoreCase) =>
                "INSERT INTO event_log_watermark (id, watermark) VALUES ('default', {0}) ON DUPLICATE KEY UPDATE watermark = GREATEST(event_log_watermark.watermark, VALUES(watermark))",
            _ => "INSERT INTO event_log_watermark (id, watermark) VALUES ('default', {0}) ON CONFLICT (id) DO UPDATE SET watermark = MAX(event_log_watermark.watermark, excluded.watermark)",
        };

        try
        {
            await Database.ExecuteSqlRawAsync(sql, [lastGlobalPosition], ct).ConfigureAwait(false);
            Volatile.Write(ref _watermarkTableState, WatermarkTablePresent);
        }
        catch (Exception ex) when (IsTableMissing(ex))
        {
            Volatile.Write(ref _watermarkTableState, WatermarkTableAbsent);
            PalMetrics.EventLogWatermarkSkipped.Add(1);
        }
    }

    /// <summary>
    /// 读取提交水位；水位行或水位表不存在时返回 null（调用方按「不限制上界」处理）。
    /// </summary>
    private async ValueTask<long?> TryReadWatermarkAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _watermarkTableState) == WatermarkTableAbsent)
            return null;

        // 同推进侧：非关系型提供方无水位表，按无上限返回。
        if (!Database.IsRelational())
            return null;

        try
        {
            var value = await Watermarks
                .AsNoTracking()
                .Where(x => x.Id == EventLogWatermark.SingletonId)
                .Select(x => (long?)x.Watermark)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            // 查询成功即证明表存在；无行时返回 null（首次追加前的新库）。
            Volatile.Write(ref _watermarkTableState, WatermarkTablePresent);
            return value;
        }
        catch (Exception ex) when (IsTableMissing(ex))
        {
            Volatile.Write(ref _watermarkTableState, WatermarkTableAbsent);
            return null;
        }
    }

    /// <summary>
    /// 「表不存在」判定（T2-01）。码集经真库探针实测（2026-12-13）：PG <c>42P01</c>、
    /// MySQL <c>1146</c>（SqlState <c>42S02</c>）、SQLite 消息含 <c>no such table</c>。
    /// PG 的 <c>DbException.ErrorCode</c> 实测退化为 <c>E_FAIL</c>，故一律用 <c>SqlState</c>。
    /// EF 的查询与 ExecuteSqlRaw 直接抛 provider 异常，未被包装为 DbUpdateException。
    /// </summary>
    private static bool IsTableMissing(Exception exception)
    {
        for (var inner = exception; inner is not null; inner = inner.InnerException)
        {
            var typeName = inner.GetType().Name;

            if (typeName.Equals("PostgresException", StringComparison.Ordinal)
                && inner is System.Data.Common.DbException { SqlState: "42P01" })
                return true;

            if (typeName.Equals("MySqlException", StringComparison.Ordinal)
                && inner is System.Data.Common.DbException mySql
                && (mySql.SqlState == "42S02" || mySql.ErrorCode == 1146))
                return true;

            if (typeName.Equals("SqliteException", StringComparison.Ordinal)
                && !string.IsNullOrEmpty(inner.Message)
                && inner.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
