# Pal.DDD 复现与测量附录

配套 [全仓审查与性能方案](review-2026-12-15-full.md)，基线 `ea165fa50098ca232c9ec660c7505c12b3d0d7e8`，2026-12-15。代码使用仓库项目引用、SQLite 内存库和进程内替身。投影与 Saga 的 EF 用例用 `EnsureCreatedAsync` 建模，Dapper 用例使用仓库 SQLite DDL。每个数据库只用于一个场景。

## 运行方法

在仓库根目录用 PowerShell 7 执行下方代码。它从本文提取唯一的 C# 块，在系统临时目录创建独立控制台项目，并输出其路径。需要仓库使用的 .NET SDK 及 NuGet 依赖。不会连接外部业务数据库或消息代理。临时项目保留供调试。

```powershell
$ErrorActionPreference = 'Stop'
$root = (Get-Location).Path
$md = Get-Content -Raw -Encoding utf8 'docs/review/review-2026-12-15-probes.md'
$body = [regex]::Match($md, '(?ms)^```csharp\r?\n(.*?)^```\r?$')
if (!$body.Success) { throw '未找到 C# 源码块' }
$dir = [IO.Directory]::CreateTempSubdirectory('palddd-repro-').FullName
Write-Host $dir
$modules = 'CQRS', 'Dapper', 'Transactions.EFCore', 'EventLog.EFCore',
           'Projections.EFCore', 'DependencyInjection', 'Serialization.Evolution'
$refs = foreach ($mod in $modules) {
    $path = Join-Path $root "src/PalDDD.$mod/PalDDD.$mod.csproj"
    '<ProjectReference Include="' + [Security.SecurityElement]::Escape($path) + '" />'
}
$project = Join-Path $dir 'Probe.csproj'
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <Features>runtime-async=on</Features>
    <JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>
  </PropertyGroup>
  <ItemGroup>
    $($refs -join [Environment]::NewLine)
    <PackageReference Include="Microsoft.EntityFrameworkCore.Sqlite" Version="11.0.1" />
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath $project -Encoding utf8
$body.Groups[1].Value | Set-Content -LiteralPath (Join-Path $dir 'Program.cs') -Encoding utf8
dotnet run --project $project -c Release -- (Join-Path $root 'docs/sql/sqlite/000_schema.sql')
if ($LASTEXITCODE -ne 0) { throw "探针进程异常 $LASTEXITCODE" }
```

## 如何判读

退出码只说明探针能否跑完。用输出和主报告的验收条件作比较，修复后的正确行为会改变输出。请勿把当前错误值写成回归测试期望。

| 输出前缀 | 比较方法 |
| --- | --- |
| `EF before`、`EF resumed` | 格式为流版本 @ 全局位置。保存第一遍末位加一，用它续读，核对增量与按流完整读取的差集。 |
| `EF saga`、`memory saga`、`observer`、`saga batch`、`saga replaced` | 比较回调次数、补偿次数、方法返回值和数据库回读。批量场景故意只推进 B 的版本。 |
| `Dapper n`、`pre-cancelled`、`EF cancelled` | 检查重复 ID、入口令牌已取消、保存阶段取消三种情况下的行数。最后一种由子类模拟保存被取消。 |
| `reset`、`tail`、`before invalid`、`after invalid`、`replay width` | 检查重置后的旧请求、未满批、非法配置和整次指标求和。 |
| `Unit bridge`、`direct`、`scope`、`executed`、`domain`、`upgrade` | 比较桥接与直接消费、完成与清理、泛型注册与实际派发、目标类型与实际类型。 |
| `destination`、`after next call` | 同线程用弱引用和强制回收验证外部缓冲的存活。单独的存活观察不足以判因，还需对照下一次写入和源码引用。 |
| `due`、`limit`、`outbox`、`batch mark`、`same timestamp` | 对照查询和租用结果，按发布、终态、待处理行数核对账目。状态 0 为 Pending，1 为 Processed。 |
| `pump` | 宽度 1 为对照。宽度 8 的三次观察依赖任务调度，150 ms 留给读取首条，不能当成稳定的并发断言。正式测试应在取走首条后设置同步点。 |
| `Spec`、`empty`、`Dapper alloc` | 单位均为每次调用的当前线程托管分配字节，整除取整。`reverse` 是逆序采样。SQLite 对比在一个外层事务中以保存点复位，预建输入和分片。 |

## 独立控制台源码

```csharp

using PalDDD.Messaging;
using PalDDD.DependencyInjection;
using PalDDD.Serialization.Evolution;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PalDDD.Core;
using PalDDD.CQRS;
using PalDDD.Dapper;
using PalDDD.EventLog;
using PalDDD.Projections;
using PalDDD.Serialization;
using PalDDD.Serialization.Json;
using PalDDD.Transactions;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Threading.Tasks.Sources;
using System.Linq.Expressions;
using System.Buffers;
using static System.Console;
using U = ByteAether.Ulid.Ulid;

static async Task<SqliteConnection> Conn()
{
    var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = ":memory:" }.ToString());
    await c.OpenAsync();
    return c;
}

static DbContextOptions<T> Opt<T>(SqliteConnection c)
    where T : DbContext => new DbContextOptionsBuilder<T>().UseSqlite(c).Options;
static EventData Ev(int i) => new(U.New(), $"e{i}", 1, "application/json", new byte[] { 1 }, ReadOnlyMemory<byte>.Empty, EventAuditMetadata.Empty);
static async Task<string> Read(IAsyncEnumerable<RecordedEvent> rows)
{
    var l = new List<string>();
    await foreach (var r in rows)
        l.Add($"{r.StreamVersion}@{r.GlobalPosition}");
    return string.Join(",", l);
}

static async Task Check(string name, Func<Task> f)
{
    try
    {
        await f();
    }
    catch (Exception e)
    {
        WriteLine($"ERROR {name} {e.GetType().Name}");
        Environment.ExitCode = 1;
    }
}

await Check("eventlog", async () =>
{
    await using var c = await Conn();
    await using var a = new EDb(Opt<EDb>(c));
    await using var b = new EDb(Opt<EDb>(c));
    await a.Database.EnsureCreatedAsync();
    await a.AppendAsync("s", ExpectedStreamVersion.NoStream, [Ev(0)]);
    var r = await b.AppendAsync("s", ExpectedStreamVersion.Exact(0), [Ev(1)]);
    var cursor = r.LastGlobalPosition + 1;
    WriteLine($"EF before={await Read(a.ReadAllAsync())} next={cursor}");
    await a.AppendAsync("s", ExpectedStreamVersion.Exact(1), [Ev(2)]);
    WriteLine($"EF resumed=[{await Read(a.ReadAllAsync(cursor))}] all={await Read(a.ReadAllAsync())} stream={await Read(a.ReadStreamAsync("s"))}");
});
await Check("saga", async () =>
{
    await using var c = await Conn();
    var st = new St
    {
        CurrentState = "Start",
        Status = SagaStatus.Active
    };
    await using (var seed = new SDb(Opt<SDb>(c)))
    {
        await seed.Database.EnsureCreatedAsync();
        seed.SagaStates.Add(st);
        await seed.SaveChangesAsync();
    }

    var flow = new Flow(false);
    await using (var ctx = new SDb(Opt<SDb>(c)))
    {
        try
        {
            await flow.ExecuteLeasedAsync(st, new object (), ctx, "a", TimeSpan.FromMinutes(1));
        }
        catch (Exception ex)
        {
            WriteLine($"EF saga {ex.GetType().Name}");
        }
    }

    await using var verify = new SDb(Opt<SDb>(c));
    var r = await verify.SagaStates.AsNoTracking().SingleAsync();
    WriteLine($"EF saga executions={flow.Count}, persisted={r.CurrentState}, version={r.Version}");
    var mem = new InMemorySagaStateStore<St>();
    mem.Add(st);
    var f = new Flow(true);
    for (int i = 0; i < 2; i++)
    {
        try
        {
            await f.ExecuteLeasedAsync(st, new object (), mem, "a", TimeSpan.FromMinutes(1));
        }
        catch (Exception ex)
        {
            WriteLine($"memory saga {ex.GetType().Name}");
        }

        WriteLine($"memory saga {i} status={(await mem.GetByIdAsync(st.SagaId, default))!.Status} calls={f.Count} undo={f.Undo}");
    }
});
foreach (var n in new[]
{
    64,
    65,
    128
}

)
    await Check("dapper", async () =>
    {
        await using var c = await Conn();
        using var cmd = c.CreateCommand();
        cmd.CommandText = File.ReadAllText(args[0]);
        await cmd.ExecuteNonQueryAsync();
        var events = Enumerable.Range(0, n).Select(Ev).ToArray();
        events[^1] = events[0];
        var el = new DapperEventLog(c);
        string error = "ok";
        try
        {
            await el.AppendAsync("s", ExpectedStreamVersion.NoStream, events);
        }
        catch (Exception e)
        {
            error = e.GetType().Name;
        }

        cmd.CommandText = "SELECT COUNT(*) FROM events";
        WriteLine($"Dapper n={n} {error} rows={await cmd.ExecuteScalarAsync()}");
    });
var now = DateTimeOffset.UtcNow;
var time = TimeSpan.FromMinutes(5);
foreach (var kind in new[]
{
    "mem",
    "dapper",
    "ef"
}

)
    await Check("checkpoint " + kind, async () =>
    {
        await using var c = await Conn();
        await using var ctx = new PDb(Opt<PDb>(c));
        if (kind == "ef")
            await ctx.Database.EnsureCreatedAsync();
        else if (kind == "dapper")
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = File.ReadAllText(args[0]);
            await cmd.ExecuteNonQueryAsync();
        }

        IProjectionCheckpointStore store = kind switch
        {
            "mem" => new InMemoryProjectionCheckpointStore(),
            "dapper" => new DapperProjectionCheckpointStore(c),
            _ => ctx
        };
        var a = await store.TryStartAsync("P", "S", "0", now, time);
        await store.ResetAsync("P", "S");
        var b = await store.TryStartAsync("P", "S", "0", now, time);
        var rev = $"{a!.Revision},{b!.Revision}";
        await store.MarkCompletedAsync(a, now);
        WriteLine($"reset {kind} rev={rev} status={(await store.GetAsync("P", "S", "0"))?.Status}");
    });
await Check("replay", async () =>
{
    var store = new InMemoryProjectionCheckpointStore();
    var lease = await store.TryStartAsync("P", "S", "0", now, time);
    var p = new ProjectionProcessor<int>(new PH(), store);
    var r = new ProjectionRebuilder<int>("P", "S", new Source(), store, p);
    WriteLine($"tail {await r.ReplayDetailedAsync()}");
    await store.MarkCompletedAsync(lease!, now);
    WriteLine($"before invalid={(await store.GetAsync("P", "S", "0"))?.Status}");
    r.CheckpointFlushInterval = time;
    try
    {
        await r.RebuildAsync();
    }
    catch (InvalidOperationException)
    {
        WriteLine($"after invalid={(await store.GetAsync("P", "S", "0"))?.Status.ToString() ?? "missing"}");
    }

    using var listener = new MeterListener();
    listener.InstrumentPublished = (i, l) =>
    {
        if (i.Name == "paldd.projection.replayed")
            l.EnableMeasurementEvents(i);
    };
    long total = 0;
    listener.SetMeasurementEventCallback<long>((i, v, t, s) => total += v);
    listener.Start();
    p.CheckpointBatchSize = 1;
    WriteLine($"replay width=1 result={await r.ReplayDetailedAsync()} emitted={total}");
});
await Check("CQRS", async () =>
{
    var h = new Handler();
    await ((IHandler)h).HandleAsync(new Cmd(), default);
    WriteLine($"Unit bridge GetResult={h.Calls}");
    await h.HandleAsync(new Cmd(), default);
    WriteLine($"direct GetResult={h.Calls}");
    Handler.Executed = 0;
    await using var sp = new ServiceCollection().AddScoped<Handler>().BuildServiceProvider();
    var d = new Dispatcher(sp.GetRequiredService<IServiceScopeFactory>());
    d.Register<Cmd, Unit, Handler>();
    try
    {
        await d.SendAsync(new Cmd());
    }
    catch (Exception ex)
    {
        WriteLine($"scope {ex.GetType().Name} {ex.Message}");
    }

    WriteLine($"executed={Handler.Executed} disposed={Handler.Disposed}");
});
await Check("json", () =>
{
    var ser = new JsonMessageSerializer(MessageCatalog.Empty);
    var d = MessageDescriptor.Create(J.Default.String);
    var weak = Hold(ser, d);
    GC.Collect();
    WriteLine($"destination after return={weak.IsAlive}");
    ser.Serialize((object)"test", d, new ArrayBufferWriter<byte>());
    GC.Collect();
    WriteLine($"after next call={weak.IsAlive}");
    return Task.CompletedTask;
});
[MethodImpl(MethodImplOptions.NoInlining)]
static WeakReference Hold(JsonMessageSerializer ser, MessageDescriptor d)
{
    var b = new ArrayBufferWriter<byte>(1024 * 1024);
    ser.Serialize("test", d, b);
    return new WeakReference(b);
}

await Check("observer", async () =>
{
    var f = new Flow(false, 1);
    using var o = new SagaExecutionObserver(new TimeoutSink());
    try
    {
        await f.ProcessEventAsync(new St { CurrentState = "Start", Status = SagaStatus.Active }, new object ());
    }
    catch (AggregateException)
    {
        WriteLine($"observer timeout calls={f.Count} undo={f.Undo}");
    }
});
await Check("domain", async () =>
{
    await using var sp = new ServiceCollection().AddPalEventHandler<Paid, Audit>().BuildServiceProvider();
    await using var sc = sp.CreateAsyncScope();
    var services = sc.ServiceProvider;
    var typed = services.GetServices<IEventHandler<Paid>>().Count();
    await services.GetRequiredService<IDomainEventDispatcher>().DispatchAsync([new Paid()]);
    WriteLine($"domain typed={typed} dispatched={Audit.Count}");
});
await Check("evolution", () =>
{
    var d1 = MessageDescriptor.Create(J.Default.String, "wire", 1);
    var d2 = MessageDescriptor.Create(J.Default.Int32, "wire", 2);
    var pipe = new MessageEvolutionBuilder().Add(new MessageUpgradeStep(d1, d2, x => x)).Build();
    var result = pipe.Upgrade("\"1\""u8, d1, d2, new JsonMessageSerializer(MessageCatalog.Empty));
    WriteLine($"upgrade expected={d2.ClrType.Name} got={result?.GetType().Name}");
    return Task.CompletedTask;
});
await Check("queue", async () =>
{
    var clock = new Clock(now);
    var st = new InMemoryOutboxStore(clock);
    await st.AddMessageAsync(new OutboxMessage());
    var a = (await st.LeasePendingMessagesAsync(1, "a", TimeSpan.FromSeconds(1), 3, default))[0];
    await st.ReleaseForRetryAsync(a, "retry", now.AddSeconds(30));
    clock.Now = now.AddSeconds(2);
    WriteLine($"due at +30, t=+2 query={(await st.GetPendingMessagesAsync(1, 3, default)).Count} leased={(await st.LeasePendingMessagesAsync(1, "b", time, 3, default)).Count}");
    var other = new InMemoryOutboxStore(clock);
    await other.AddMessageAsync(new OutboxMessage { RetryCount = 2 });
    var z = await other.LeasePendingMessagesAsync(1, "a", time, 2, default);
    WriteLine($"limit 2=>3 leaseAt2={z.Count} queryAt3={(await other.GetPendingMessagesAsync(1, 3, default)).Count} leaseAt3={(await other.LeasePendingMessagesAsync(1, "a", time, 3, default)).Count}");
});
foreach (var mode in new[]
{
    OutboxDeliveryMode.Serial,
    OutboxDeliveryMode.Auto
}

)
    await Check("outbox", async () =>
    {
        var st = new InMemoryOutboxStore();
        var b = new Broker();
        var desc = MessageDescriptor.Create(J.Default.String, "item");
        var catalog = new MessageCatalogBuilder().Add(desc).Build();
        var opts = new Opts(new OutboxOptions { DeliveryMode = mode, BatchSize = 3, MaxRetryCount = 3 });
        var proc = new OutboxBatchProcessor(st, b, new JsonMessageSerializer(catalog), catalog, opts, PalDDD.Core.Logging.NullPalLogger<OutboxBatchProcessor>.Instance);
        var start = DateTimeOffset.UtcNow;
        foreach (var j in new[]
        {
            0,
            1,
            2
        }

        )
            await st.AddMessageAsync(new OutboxMessage { Type = "item", CreatedAt = start.AddSeconds(j), NextAttemptAt = start, Payload = j == 1 ? "1"u8.ToArray() : "\"ok\""u8.ToArray() });
        string outcome = "ok";
        try
        {
            await proc.ProcessBatchAsync(default);
        }
        catch (Exception ex)
        {
            outcome = ex.GetType().Name;
        }

        var rows = await st.GetByStatusAsync(OutboxStatus.Pending, 10);
        WriteLine($"outbox {mode} {outcome} published={b.Count}, pending={rows.Count}, retries={rows.Sum(x => x.RetryCount)}, locked={rows.Count(x => x.LockedBy != null)}");
    });
await Check("saga batch", async () =>
{
    await using var c = await Conn();
    using var cmd = c.CreateCommand();
    cmd.CommandText = File.ReadAllText(args[0]);
    await cmd.ExecuteNonQueryAsync();
    var store = new DapperSagaStateStore<St>(c, jsonTypeInfo: J.Default.St);
    var a = new St
    {
        CurrentState = "A"
    };
    var b = new St
    {
        CurrentState = "B"
    };
    await store.SaveChangesAsync(a, default);
    await store.SaveChangesAsync(b, default);
    await store.SaveChangesAsync(a, default);
    await store.SaveChangesAsync(b, default);
    cmd.CommandText = "UPDATE saga_states SET version=version+1 WHERE current_state='B'";
    await cmd.ExecuteNonQueryAsync();
    a.CurrentState = "A2";
    b.CurrentState = "B2";
    var written = await store.SaveManyAsync([a, b], default);
    cmd.CommandText = "SELECT group_concat(current_state||'@'||version) FROM saga_states";
    WriteLine($"saga batch [{string.Join(',', written)}] db={await cmd.ExecuteScalarAsync()} caller={a.Version},{b.Version}");
    var s0 = new St
    {
        CurrentState = "Start"
    };
    await store.SaveChangesAsync(s0, default);
    var changed = await new NewInstance().ExecuteLeasedAsync(s0, new object (), store, "owner", time);
    cmd.CommandText = "SELECT group_concat(current_state||'@'||version) FROM saga_states";
    WriteLine($"saga replaced idMatch={s0.SagaId == changed.SagaId} db={await cmd.ExecuteScalarAsync()}");
});
await Check("cancellation", async () =>
{
    await using var c = await Conn();
    using var cmd = c.CreateCommand();
    cmd.CommandText = File.ReadAllText(args[0]);
    await cmd.ExecuteNonQueryAsync();
    var el = new DapperEventLog(c);
    try
    {
        await el.AppendAsync("x", ExpectedStreamVersion.NoStream, [Ev(0)], new CancellationToken(true));
    }
    catch (OperationCanceledException)
    {
        WriteLine("cancelled");
    }

    cmd.CommandText = "SELECT COUNT(*) FROM events";
    WriteLine($"pre-cancelled rows={await cmd.ExecuteScalarAsync()}");
});
await Check("mark fault", async () =>
{
    await using var c = await Conn();
    using var cmd = c.CreateCommand();
    cmd.CommandText = File.ReadAllText(args[0]);
    await cmd.ExecuteNonQueryAsync();
    cmd.CommandText = "CREATE TRIGGER mark_fault BEFORE UPDATE ON outbox_messages WHEN NEW.status=1 BEGIN SELECT RAISE(ABORT,'test mark fault'); END";
    await cmd.ExecuteNonQueryAsync();
    var clock = new Clock(now);
    var st = new DapperOutboxStore(c, DapperDbType.Sqlite, timeProvider: clock);
    var b = new Broker();
    var cat = new MessageCatalogBuilder().Add(MessageDescriptor.Create(J.Default.String, "item")).Build();
    var opts = new Opts(new OutboxOptions { BatchSize = 2, MaxRetryCount = 1 });
    var proc = new OutboxBatchProcessor(st, b, new JsonMessageSerializer(cat), cat, opts, PalDDD.Core.Logging.NullPalLogger<OutboxBatchProcessor>.Instance, clock);
    for (int j = 0; j < 2; j++)
        await st.AddMessageAsync(new OutboxMessage { Type = "item", Payload = "\"ok\""u8.ToArray() });
    await proc.ProcessBatchAsync(default);
    clock.Now = now.AddDays(1);
    await proc.ProcessBatchAsync(default);
    cmd.CommandText = "SELECT group_concat(status||'/'||retry_count) FROM outbox_messages";
    WriteLine($"batch mark fault published={b.Count} status/retries={await cmd.ExecuteScalarAsync()}");
});
await Check("batch collision", async () =>
{
    await using var c = await Conn();
    using var cmd = c.CreateCommand();
    cmd.CommandText = File.ReadAllText(args[0]);
    await cmd.ExecuteNonQueryAsync();
    var clock = new Clock(now);
    var st = new DapperOutboxStore(c, DapperDbType.Sqlite, timeProvider: clock);
    for (int j = 0; j < 2; j++)
        await st.AddMessageAsync(new OutboxMessage { Type = "item", Payload = "\"ok\""u8.ToArray() });
    var a = await st.LeasePendingMessagesAsync(2, "a", TimeSpan.FromSeconds(1), 3, default);
    clock.Now = now.AddSeconds(2);
    var b = await st.LeasePendingMessagesAsync(1, "b", time, 3, default);
    await st.MarkProcessedAsync(b.Single(), clock.Now);
    int result = await st.MarkProcessedBatchAsync(a, clock.Now);
    cmd.CommandText = "SELECT group_concat(status) FROM outbox_messages";
    WriteLine($"same timestamp rollback result={result} statuses={await cmd.ExecuteScalarAsync()}");
});
await Check("ef cancelled", async () =>
{
    await using var c = await Conn();
    await using var db = new CancelDb(Opt<CancelDb>(c));
    await db.Database.EnsureCreatedAsync();
    try
    {
        await db.AppendAsync("S", ExpectedStreamVersion.NoStream, [Ev(0)]);
    }
    catch (OperationCanceledException)
    {
    }

    var pending = db.ChangeTracker.Entries<StoredEvent>().Count(e => e.State == EntityState.Added);
    await db.SaveChangesAsync();
    WriteLine($"EF cancelled tracked={pending} after subsequent save={await db.Events.CountAsync()}");
});
foreach (int width in new[]
{
    1,
    8,
    8,
    8
}

)
    await Check("pump", async () =>
    {
        var b = new BatchBroker();
        int invoked = 0;
        var sub = await ((IMessageBroker)b).SubscribeBatchAsync<int>((items, ack, ct) =>
        {
            invoked++;
            return default;
        }, width, TimeSpan.FromMinutes(1));
        await b.Emit!();
        await Task.Delay(150);
        await sub.DisposeAsync();
        WriteLine($"pump width={width} handler={invoked} ack={b.Ack} reject={b.Reject}");
    });
static long Bytes(Action f, int n = 512)
{
    for (int i = 0; i < 32; i++)
        f();
    var start = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < n; i++)
        f();
    return (GC.GetAllocatedBytesForCurrentThread() - start) / n;
}

foreach (int n in new[]
{
    2,
    8,
    32,
    64
}

)
{
    var leaves = Enumerable.Range(0, n).Select(i => Spec<int>.Where(x => x > i)).ToArray();
    var left = leaves.Aggregate((l, r) => l.And(r));
    ISpecification<int> Balanced(int i, int count) => count == 1 ? leaves[i] : Balanced(i, count / 2).And(Balanced(i + count / 2, count / 2));
    var tree = Balanced(0, n);
    Expression<Func<int, bool>> Fused()
    {
        var p = Expression.Parameter(typeof(int));
        var rewriter = new Replace(p);
        Expression? body = null;
        foreach (var item in leaves)
        {
            var expr = item.ToExpression();
            rewriter.Old = expr.Parameters[0];
            var v = rewriter.Visit(expr.Body);
            body = body == null ? v : Expression.AndAlso(body, v);
        }

        return Expression.Lambda<Func<int, bool>>(body!, p);
    }

    if (Fused().ToString() != left.ToExpression().ToString())
        WriteLine("shape differs");
    Action a = () => GC.KeepAlive(left.ToExpression()), b = () => GC.KeepAlive(tree.ToExpression()), f = () => GC.KeepAlive(Fused());
    WriteLine($"Spec n={n} left/ balanced/ fused {Bytes(a)} {Bytes(b)} {Bytes(f)} reverse {Bytes(f)} {Bytes(b)} {Bytes(a)}");
}

foreach (var mode in new[]
{
    OutboxDeliveryMode.Serial,
    OutboxDeliveryMode.Auto
}

)
{
    var st = new InMemoryOutboxStore();
    var b = new Broker();
    var cat = MessageCatalog.Empty;
    var opts = new Opts(new OutboxOptions { DeliveryMode = mode });
    var proc = new OutboxBatchProcessor(st, b, new JsonMessageSerializer(cat), cat, opts, PalDDD.Core.Logging.NullPalLogger<OutboxBatchProcessor>.Instance);
    Action empty = () =>
    {
        var op = proc.ProcessBatchWithBacklogAsync(default);
        if (!op.IsCompletedSuccessfully || op.Result)
            throw new InvalidOperationException();
    };
    Action lease = () =>
    {
        var op = st.LeasePendingMessagesAsync(100, "a", time, 3, default);
        if (!op.IsCompletedSuccessfully || op.Result.Count != 0)
            throw new InvalidOperationException();
    };
    WriteLine($"empty {mode} processor/lease {Bytes(empty, 10000)} {Bytes(lease, 10000)} reverse {Bytes(lease, 10000)} {Bytes(empty, 10000)}");
}

foreach (int n in new[]
{
    64,
    65,
    128,
    256
}

)
    await Check("sqlite alloc", async () =>
    {
        await using var c = await Conn();
        using var cmd = c.CreateCommand();
        cmd.CommandText = File.ReadAllText(args[0]);
        await cmd.ExecuteNonQueryAsync();
        var events = Enumerable.Range(0, n).Select(Ev).ToArray();
        var segments = events.Chunk(64).ToArray();
        var one = new[]
        {
            events
        };
        using var tx = c.BeginTransaction();
        var log = new DapperEventLog(c, tx);
        void Trial(EventData[][] sets)
        {
            tx.Save("sample");
            int i = 0;
            foreach (var set in sets)
            {
                var op = log.AppendAsync("test", i == 0 ? ExpectedStreamVersion.NoStream : ExpectedStreamVersion.Exact(i - 1), set);
                if (!op.IsCompletedSuccessfully)
                    throw new InvalidOperationException("asynchronous operation");
                i += set.Length;
                if (op.Result.LastStreamVersion != i - 1)
                    throw new InvalidOperationException("version");
            }

            tx.Rollback("sample");
            tx.Release("sample");
        }

        Action a = () => Trial(one), b = () => Trial(segments);
        WriteLine($"Dapper alloc n={n} one/segmented {Bytes(a, 48)} {Bytes(b, 48)} reverse {Bytes(b, 48)} {Bytes(a, 48)}");
        tx.Rollback();
    });
sealed class EDb(DbContextOptions o) : EventLogDbContext(o);
sealed class SDb(DbContextOptions o) : SagaStateDbContext<St>(o);
sealed class PDb(DbContextOptions o) : ProjectionCheckpointDbContext(o);
sealed class St : SagaState;
sealed class Flow : Saga<St>
{
    public int Count, Undo;
    public Flow(bool fail, int n = 0)
    {
        MaxRetries = n;
        RetryDelay = TimeSpan.Zero;
        When("Start", new SagaStep("Step", (s, _, _) =>
        {
            Count++;
            if (fail)
                throw new InvalidOperationException();
            s.CurrentState = "Done";
            return ValueTask.FromResult(s);
        }, (_, _) =>
        {
            Undo++;
            return ValueTask.CompletedTask;
        }));
    }
}

sealed class PH : IProjectionHandler<int>
{
    public string ProjectionName => "P";

    public ValueTask ProjectAsync(int v, ProjectionContext ctx, CancellationToken ct = default) => ValueTask.CompletedTask;
}

sealed class Source : IEventReplaySource<int>
{
    public async IAsyncEnumerable<ReplayEvent<int>> ReadAsync(string name, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.CompletedTask;
        yield return new(name, "0", DateTimeOffset.UtcNow, 123);
    }
}

sealed record Cmd : ICommand;
sealed class Handler : ICommandHandler<Cmd, Unit>, IAsyncDisposable, IValueTaskSource<Unit>
{
    public int Calls;
    public static int Executed, Disposed;
    public ValueTask<Unit> HandleAsync(Cmd c, CancellationToken ct)
    {
        Executed++;
        return new(this, 0);
    }

    public ValueTask DisposeAsync()
    {
        Disposed++;
        return default;
    }

    public Unit GetResult(short t)
    {
        Calls++;
        return default;
    }

    public ValueTaskSourceStatus GetStatus(short t) => ValueTaskSourceStatus.Succeeded;
    public void OnCompleted(Action<object?> c, object? o, short t, ValueTaskSourceOnCompletedFlags f) => throw new InvalidOperationException();
}

[JsonSerializable(typeof(St))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(string))]
partial class J : JsonSerializerContext
{
}

sealed class NewInstance : Saga<St>
{
    public NewInstance()
    {
        When("Start", new SagaStep("Step", (_, _, _) => ValueTask.FromResult<SagaState>(new St { CurrentState = "Done" }), (_, _) => default));
    }
}

sealed class TimeoutSink : ISagaEventSink
{
    public ValueTask EmitAsync<T>(T e, CancellationToken ct)
        where T : notnull => e is SagaStepCompleted ? throw new TaskCanceledException() : default;
}

sealed class Paid : DomainEvent;
sealed class Audit : IEventHandler<DomainEvent>
{
    public static int Count;
    public ValueTask HandleAsync(DomainEvent e, CancellationToken ct)
    {
        Count++;
        return default;
    }
}

sealed class Clock(DateTimeOffset t) : TimeProvider
{
    public DateTimeOffset Now = t;
    public override DateTimeOffset GetUtcNow() => Now;
}

sealed class Opts(OutboxOptions v) : Microsoft.Extensions.Options.IOptionsMonitor<OutboxOptions>
{
    public OutboxOptions CurrentValue => v;

    public OutboxOptions Get(string? n) => v;
    public IDisposable? OnChange(Action<OutboxOptions, string?> l) => null;
}

class Broker : IMessageBroker
{
    public int Count;
    public bool SupportsConcurrentPublish => true;

    public ValueTask PublishAsync<T>(T m, CancellationToken ct = default)
    {
        Count++;
        return default;
    }

    public ValueTask PublishAsync(object m, MessageDescriptor d, U id, CancellationToken ct = default)
    {
        Count++;
        return default;
    }

    public ValueTask<IAsyncDisposable> SubscribeAsync<T>(Func<T, CancellationToken, ValueTask> h, CancellationToken ct = default) => throw new NotSupportedException();
}

sealed class BatchBroker : Broker, IMessageBroker, IAsyncDisposable, IMessageAck
{
    public int Ack, Reject;
    public Func<ValueTask>? Emit;
    public ValueTask<IAsyncDisposable> SubscribeAsync<T>(Func<T, MessageConsumeContext?, IMessageAck, CancellationToken, ValueTask> h, CancellationToken ct = default)
    {
        Emit = () => h(default!, null, this, default);
        return ValueTask.FromResult<IAsyncDisposable>(this);
    }

    public ValueTask DisposeAsync() => default;
    public ValueTask AcknowledgeAsync(CancellationToken ct = default)
    {
        Ack++;
        return default;
    }

    public ValueTask RejectAsync(bool requeue, CancellationToken ct = default)
    {
        Reject++;
        return default;
    }
}

sealed class CancelDb(DbContextOptions o) : EventLogDbContext(o)
{
    bool once;
    public override Task<int> SaveChangesAsync(CancellationToken ct = default)
    {
        if (!once && ChangeTracker.Entries<StoredEvent>().Any(e => e.State == EntityState.Added))
        {
            once = true;
            throw new OperationCanceledException();
        }

        return base.SaveChangesAsync(ct);
    }
}

sealed class Replace(ParameterExpression p) : ExpressionVisitor
{
    public ParameterExpression? Old;
    protected override Expression VisitParameter(ParameterExpression node) => node == Old ? p : node;
}
```
