using System.Text.Json.Serialization;
using PalDDD.Core.Repository;
using PalDDD.EventLog;
using PalDDD.Idempotency;
using PalDDD.PalORM.MySql;
using PalDDD.PalORM.PostgreSql;
using PalDDD.PalORM.Sqlite;
using PalDDD.Projections;
using PalDDD.Transactions;
using PalORM;
using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Sqlite;
using PalUlid = ByteAether.Ulid.Ulid;

var dialectArg = args.Length > 0 ? args[0].Trim() : "sqlite";
var dialect = dialectArg.Equals("postgres", StringComparison.OrdinalIgnoreCase)
    || dialectArg.Equals("postgresql", StringComparison.OrdinalIgnoreCase)
    ? "postgresql"
    : dialectArg.Equals("mysql", StringComparison.OrdinalIgnoreCase) ? "mysql" : "sqlite";
var repoRoot = args.Length > 1 ? args[1] : ".";
var sqlDir = dialect;
var ddl = File.ReadAllText(Path.Combine(repoRoot, "docs", "sql", sqlDir, "000_schema.sql"));
var watermarkDdl = dialect == "mysql"
    ? "CREATE TABLE event_log_watermark (id VARCHAR(64) PRIMARY KEY, watermark BIGINT NOT NULL);"
    : "CREATE TABLE event_log_watermark (id TEXT PRIMARY KEY, watermark BIGINT NOT NULL);";

switch (dialect)
{
    case "sqlite":
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"palddd-m0-probe-{Guid.NewGuid():N}.db");
        var cs = $"Data Source={dbPath}";
        await using var session = await DataSession<SqliteProvider>.CreateAsync(DbOptions.Development(cs));
        await ApplySchemaAsync(session, ddl + "\n" + watermarkDdl);
        await RunCoreAsync("sqlite", session,
            new SqliteOutboxStore(session), new SqliteInboxStore(session),
            new SqliteSagaStateStore<ProbeSagaState>(session, ProbeJsonContext.Default.ProbeSagaState),
            new SqliteEventLog(session), new SqliteIdempotencyStore(session),
            new SqliteProjectionCheckpointStore(session), new SqlitePalOrmUnitOfWork(session));
        break;
    }
    case "postgresql":
    {
        var cs = Environment.GetEnvironmentVariable("PALDDD_TEST_PG") ?? throw new InvalidOperationException("PALDDD_TEST_PG missing");
        await using var session = await DataSession<PostgreSqlProvider>.CreateAsync(DbOptions.Development(cs));
        await ApplySchemaAsync(session, ddl + "\n" + watermarkDdl);
        await RunCoreAsync("postgresql", session,
            new PostgreSqlOutboxStore(session), new PostgreSqlInboxStore(session),
            new PostgreSqlSagaStateStore<ProbeSagaState>(session, ProbeJsonContext.Default.ProbeSagaState),
            new PostgreSqlEventLog(session), new PostgreSqlIdempotencyStore(session),
            new PostgreSqlProjectionCheckpointStore(session), new PostgreSqlPalOrmUnitOfWork(session));
        break;
    }
    case "mysql":
    {
        var cs = Environment.GetEnvironmentVariable("PALDDD_TEST_MYSQL") ?? throw new InvalidOperationException("PALDDD_TEST_MYSQL missing");
        await using var session = await DataSession<MySqlProvider>.CreateAsync(DbOptions.Development(cs));
        await ApplySchemaAsync(session, ddl + "\n" + watermarkDdl);
        await RunCoreAsync("mysql", session,
            new MySqlOutboxStore(session), new MySqlInboxStore(session),
            new MySqlSagaStateStore<ProbeSagaState>(session, ProbeJsonContext.Default.ProbeSagaState),
            new MySqlEventLog(session), new MySqlIdempotencyStore(session),
            new MySqlProjectionCheckpointStore(session), new MySqlPalOrmUnitOfWork(session));
        break;
    }
    default:
        throw new ArgumentException($"Unknown dialect: {dialect}");
}

Console.WriteLine($"=== PalORM AOT probe PASSED ({dialect}) ===");

static async Task ApplySchemaAsync<TProvider>(DataSession<TProvider> session, string ddl) where TProvider : IDbProvider
{
    var conn = session.GetRawConnection();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = ddl;
    await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    await conn.CloseAsync().ConfigureAwait(false);
    await conn.OpenAsync().ConfigureAwait(false);
}

static async Task RunCoreAsync<TProvider>(
    string name,
    DataSession<TProvider> session,
    IPalOutboxStore outbox,
    IInboxStore inbox,
    ISagaStateStore<ProbeSagaState> saga,
    IEventLog eventLog,
    IIdempotencyStore idempotency,
    IProjectionCheckpointStore checkpointStore,
    IUnitOfWork uow) where TProvider : IDbProvider
{
    var now = TimeProvider.System.GetUtcNow();

    // 1) Outbox
    await outbox.AddMessageAsync(new OutboxMessage
    {
        Id = PalUlid.New(),
        Type = "probe.event.v1",
        Payload = System.Text.Encoding.UTF8.GetBytes("{\"probe\":1}"),
        ContentType = "application/json",
        SchemaVersion = 1,
    }).ConfigureAwait(false);
    var leased = await outbox.LeasePendingMessagesAsync(10, "probe-owner", TimeSpan.FromMinutes(2), 5, CancellationToken.None).ConfigureAwait(false);
    if (leased.Count != 1) throw new InvalidOperationException($"{name}: Outbox lease expected 1, got {leased.Count}");
    await outbox.MarkProcessedAsync(leased[0], now).ConfigureAwait(false);
    if (leased[0].Status != OutboxStatus.Processed) throw new InvalidOperationException($"{name}: Outbox mark processed failed");
    Console.WriteLine($"[{name}] OK Outbox");

    // 2) Inbox
    var inboxMsg = await inbox.TryStartProcessingAsync("probe-consumer", "probe-msg-1", now, TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
    if (inboxMsg is null) throw new InvalidOperationException($"{name}: Inbox first start null");
    await inbox.MarkProcessedAsync(inboxMsg, now, CancellationToken.None).ConfigureAwait(false);
    var dup = await inbox.TryStartProcessingAsync("probe-consumer", "probe-msg-1", now.AddSeconds(1), TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
    if (dup is not null) throw new InvalidOperationException($"{name}: Inbox duplicate accepted");
    Console.WriteLine($"[{name}] OK Inbox");

    // 3) Saga
    var sagaState = new ProbeSagaState { BusinessKey = "probe-42", CurrentState = "Started", Status = SagaStatus.Active };
    var saved = await saga.SaveChangesAsync(sagaState, CancellationToken.None).ConfigureAwait(false);
    if (saved <= 0) throw new InvalidOperationException($"{name}: Saga save returned {saved}");
    var loaded = await saga.GetByIdAsync(sagaState.SagaId, CancellationToken.None).ConfigureAwait(false);
    if (loaded is null || loaded.BusinessKey != "probe-42") throw new InvalidOperationException($"{name}: Saga round-trip failed");
    Console.WriteLine($"[{name}] OK Saga");

    // 4) EventLog
    var eventData = new EventData(PalUlid.New(), "probe.event.v1", 1, "application/json",
        System.Text.Encoding.UTF8.GetBytes("{\"event\":1}"), ReadOnlyMemory<byte>.Empty, EventAuditMetadata.Empty);
    var appended = await eventLog.AppendAsync("probe-stream", ExpectedStreamVersion.NoStream, [eventData], CancellationToken.None).ConfigureAwait(false);
    if (appended.LastStreamVersion != 0) throw new InvalidOperationException($"{name}: EventLog append result invalid");
    var readCount = 0;
    await foreach (var e in eventLog.ReadStreamAsync("probe-stream", 0, 10, CancellationToken.None).ConfigureAwait(false))
        readCount++;
    if (readCount != 1) throw new InvalidOperationException($"{name}: EventLog read expected 1, got {readCount}");
    Console.WriteLine($"[{name}] OK EventLog");

    // 5) Idempotency
    var rec = await idempotency.TryStartAsync("probe-op", "probe-key", now, IdempotencyPolicy.Default, CancellationToken.None).ConfigureAwait(false);
    if (rec is null) throw new InvalidOperationException($"{name}: Idempotency start null");
    await idempotency.MarkCompletedAsync(rec, System.Text.Encoding.UTF8.GetBytes("{\"ok\":true}"), now.AddSeconds(1), CancellationToken.None).ConfigureAwait(false);
    var got = await idempotency.GetAsync("probe-op", "probe-key", now.AddSeconds(2), CancellationToken.None).ConfigureAwait(false);
    if (got?.Status != IdempotencyRecordStatus.Completed) throw new InvalidOperationException($"{name}: Idempotency status {got?.Status}");
    Console.WriteLine($"[{name}] OK Idempotency");

    // 6) Projection checkpoint
    var cp = await checkpointStore.TryStartAsync("probe-proj", "probe-source", "0", now, TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
    if (cp is null) throw new InvalidOperationException($"{name}: Checkpoint start null");
    await checkpointStore.MarkCompletedAsync(cp, now.AddSeconds(1), CancellationToken.None).ConfigureAwait(false);
    var cpLoaded = await checkpointStore.GetAsync("probe-proj", "probe-source", "0", CancellationToken.None).ConfigureAwait(false);
    if (cpLoaded?.Status != ProjectionCheckpointStatus.Completed) throw new InvalidOperationException($"{name}: Checkpoint status {cpLoaded?.Status}");
    Console.WriteLine($"[{name}] OK ProjectionCheckpoint");

    // 7) UnitOfWork commit / rollback
    await uow.BeginTransactionAsync().ConfigureAwait(false);
    await outbox.AddMessageAsync(new OutboxMessage
    {
        Id = PalUlid.New(), Type = "probe.commit.v1", Payload = System.Text.Encoding.UTF8.GetBytes("[]"),
        ContentType = "application/json", SchemaVersion = 1,
    }).ConfigureAwait(false);
    await uow.CommitAsync().ConfigureAwait(false);
    var pendingAfterCommit = await outbox.GetPendingMessagesAsync(10, IPalOutboxStore.DefaultMaxRetryCount, CancellationToken.None).ConfigureAwait(false);
    if (pendingAfterCommit.Count != 1) throw new InvalidOperationException($"{name}: UoW commit pending={pendingAfterCommit.Count}");

    await uow.BeginTransactionAsync().ConfigureAwait(false);
    await outbox.AddMessageAsync(new OutboxMessage
    {
        Id = PalUlid.New(), Type = "probe.rollback.v1", Payload = System.Text.Encoding.UTF8.GetBytes("[]"),
        ContentType = "application/json", SchemaVersion = 1,
    }).ConfigureAwait(false);
    await uow.RollbackAsync().ConfigureAwait(false);
    var pendingAfterRollback = await outbox.GetPendingMessagesAsync(10, IPalOutboxStore.DefaultMaxRetryCount, CancellationToken.None).ConfigureAwait(false);
    if (pendingAfterRollback.Count != 1) throw new InvalidOperationException($"{name}: UoW rollback pending={pendingAfterRollback.Count}");
    Console.WriteLine($"[{name}] OK UnitOfWork");
}

public sealed class ProbeSagaState : SagaState
{
    public string BusinessKey { get; set; } = "";
}

[JsonSerializable(typeof(ProbeSagaState))]
internal sealed partial class ProbeJsonContext : JsonSerializerContext;
