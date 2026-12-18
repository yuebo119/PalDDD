# Pal.DDD

**English** | [中文](README.md)

**A DDD/CQRS/Event Sourcing infrastructure framework for .NET 11: zero runtime reflection, complete Native AOT pipeline, no over-abstraction.**

<!-- doc-truth:begin nuget-badge -->
[![NuGet](https://img.shields.io/badge/nuget-v6.0.0-orange)](https://www.nuget.org/packages/PalDDD.Base)
<!-- doc-truth:end nuget-badge -->
[![.NET](https://img.shields.io/badge/.NET-11.0-purple)](https://dotnet.microsoft.com/)
[![CI](https://github.com/yuebo119/PalDDD/actions/workflows/ci.yml/badge.svg)](https://github.com/yuebo119/PalDDD/actions/workflows/ci.yml)
[![AOT](https://img.shields.io/badge/Native_AOT-✅_Core_+_PalORM-green)](docs/aot.md)
[![License](https://img.shields.io/badge/license-Apache--2.0-blue)](LICENSE)

> [!IMPORTANT]
> **Experimental project — not recommended for production.** All code in this project is **generated entirely by AI**, for learning and experimentation only.

<!-- doc-truth:begin overview -->
| Item | Current value |
|------|---------------|
| Current version | `6.0.0` |
| Packable NuGet packages | 27 |
| Source projects | 29 |
| Test projects | 15 |
| Compile-time diagnostics | 38 |
| Telemetry instruments | 36 |
| Activity factories | 14 (all wired) |
| ADRs | 49 |
| AOT matrix | conditional 4 · metapackage 2 · supported 16 · tooling 4 · unsupported 3 (29 entries) |
<!-- doc-truth:end overview -->

---

Pal.DDD standardizes the equality semantics of Entity, allocation-free collection of domain events, lease-lock concurrency and dead-letter recovery of the Outbox, and compensation orchestration with timeout detection for Sagas — into 27 independent NuGet packages (plus 5 third-party PalORM engine packages; see the [Package List](#package-list)). It does not provide `IRepository<T>`, does not define `IIntegrationEvent`, and does not perform assembly scanning: business code stays pure C#, and the framework only delivers infrastructure.

| NuGet packages | Compile-time diagnostics | Persistence stacks | Measured tests |
|:---:|:---:|:---:|:---:|
| **27** | **38** | **1** | see footnote ¹ |

¹ 15 test projects (TUnit + MTP); see [Testing](docs/testing.md) and CI results for local and Docker/Testcontainers (PalORM multi-dialect + Integration) test scope.

---

## Contents

- [Features](#features)
- [Comparison with Existing Solutions](#comparison-with-existing-solutions)
- [Installation](#installation)
- [Quick Start](#quick-start)
- [Usage](#usage)
- [Performance](#performance)
- [AOT Compatibility](#aot-compatibility)
- [Feature Matrix](#feature-matrix)
- [Package List](#package-list)
- [Project Structure](#project-structure)
- [Documentation](#documentation)
- [FAQ](#faq)
- [Contributing](#contributing)
- [License](#license)

---

## Features

**Complete DDD tactical patterns, no over-abstraction**. Full coverage of Entity / AggregateRoot / DomainEvent / ValueObject / SmartEnum / Specification / Saga / EventLog / Projection. DbContext *is* the Unit of Work + Repository; DomainEvent *is* the integration event; `AddPalCommandHandler<T>` replaces assembly scanning. The framework eliminates duplication instead of adding indirection. Validation is result-based (`IPalValidator` + `PalValidationResult`, not exception-driven) and layered separately from HTTP request validation (see the [Usage Guide](docs/usage.md)).

**AOT as a first-class citizen**. `IsAotCompatible=true` is enforced across the core layer; PalORM generates RowFactory/CommandFactory at compile time, and all three dialects (SQLite/PostgreSQL/MySQL) are published with `PublishAot` and run in CI by `PalOrmAotProbe`; non-AOT-safe dependencies (Kafka, RabbitMQ) are isolated within adapter projects that explicitly declare `IsAotCompatible=false` (see [AOT Compatibility](#aot-compatibility) and the [AOT matrix](docs/aot-matrix.json)). AOT is an architectural decision about startup latency, memory footprint, and deployment safety.

**Architectural constraints enforced at compile time**. 38 compile-time diagnostics check domain-model compliance: 15 strategic Roslyn analyzers (PDDD001-015) plus 23 source-generator diagnostics (PALID001-007 / PALMSG001-007 / PALENUM001-009). A DomainEvent not declared `sealed`, a ProcessManager missing `[BoundedContext]`, or a message contract name that violates the lowercase-kebab convention fails at compile time. Constraints do not depend on documentation discipline or Code Review memory.

**Lease-lock concurrent Outbox**. Message rows are written atomically within the database transaction; row-level leases on `(LockedBy, LockedUntil)` plus token fencing enable multi-instance concurrent publishing: once a lease expires, the stale worker's UPDATE is rejected on token mismatch — zero loss, zero duplication, no distributed lock. Dead-letter queue with operation re-injection and exponential-backoff retry.

**Consumer-side idempotency chain**. Inbox prevents duplicate consumption with a `(ConsumerName, MessageId)` composite unique constraint + four-state lifecycle; Idempotency provides `(OperationName, Key)` idempotent execution: Executed/Cached/Skipped three states + result payload caching, with a Revision CAS token preventing side-effect re-execution after a Completed flip.

**Full-scope Saga orchestration**. Explicit state machines + None/Backward/Forward compensation strategies (scope and order follow the execution sequence `ExecutedStepKeys`), timeout-detection background scanning (including the `AwaitingHumanDecision` interrupted-state fallback scan), manual approval interrupt+resume, FanOut parallel subtasks, and ChildSaga child-flow orchestration (reflection limitations honestly declared at the AOT boundary).

**Zero-allocation hot paths**. ref struct singly-linked-list event enumerator (zero-allocation foreach), FrozenDictionary routing, ValueTask + `IsCompletedSuccessfully` zero-heap synchronous completion. Zero allocation is not a comment claim: AllocationContractTests assert budgets at runtime with `GC.GetAllocatedBytesForCurrentThread` (single event append ≤130B/iter, measured ~120B).

**Message version evolution with startup contract verification**. `MessageEvolutionBuilder` builds adjacent-version step-by-step upgrade pipelines (executed explicitly on the consumer side); `AddPalMessageContractVerification` verifies upgrade-path completeness at startup (an incomplete chain refuses to start with `PalPlatformVerificationException`). Serialization is pluggable: JSON (AOT-safe, default) vs MemoryPack (faster, adapter not AOT).

**Pluggable compression**. `ICompressionProvider` / `ICompressor` abstractions with two implementations: the System built-in compressor and the native LZ4/ZStandard binding (`PalDDD.Compression.Native`, not AOT — P/Invoke native binaries), swappable via DI.

**Built-in observability**. `PalActivitySource` (14 Start methods) + `PalMetrics` (36 telemetry instruments) are pre-embedded on critical paths; your OpenTelemetry configuration only needs to reference the Source to capture everything. All 14 Activity factories are wired: `StartCommandDispatch` covers `Dispatcher` command/query dispatch, `StartSagaTransition` covers real Saga state transitions, and the rest cover events, Outbox/Inbox/idempotency/projections/event log/streaming reads and broker publish/consume hops.

**Single PalORM persistence stack (since 6.0.0)**. PalORM (source-generated SQL, true AOT) is the only persistence stack; Outbox / Inbox / Saga / EventLog / Projection / Idempotency / UnitOfWork are fully covered, with ambient and explicit transaction boundaries. The four Dapper packages and five EF Core packages were retired and removed in 6.0.0 ([ADR-043](docs/decisions/043-persistence-single-stack.md)); old versions remain on NuGet/Git history, and migration steps are in the [6.0.0 migration guide](docs/migration/6.0.0-single-stack-palorm.md).

**Dialect capabilities (PalORM)**. PostgreSQL: LISTEN/NOTIFY Outbox wake-up (`PalOrmPostgreSqlOutboxNotifier`, 5 retry cap + `OnError` observation) and RETURNING/COPY write paths; MySQL: BulkCopy / multi-row INSERT write paths; SQLite: FTS5 full-text search and JSON1 functions (external-content and standalone forms, quoted paths) plus DDL lifecycle extensions. All three dialects use `docs/sql/{dialect}/000_schema.sql` as the DDL source of truth and are exercised by `PalOrmAotProbe` under NativeAOT. Multi-tenant filtering (`[TenantAware]`) comes from the PalORM engine (see the [adapter docs](docs/palorm-adapter.md)).

**Full-pipeline InMemory testing and hosting integration**. All six Store types have InMemory implementations and the default message broker is `NullMessageBroker`, so unit tests need zero external dependencies (`PalDDD.Testing` provides test primitives); the ASP.NET Core integration ships `MapCommand`/`MapQuery` Minimal API endpoint mapping, SSE streaming-read endpoints (`MapStreamQuery`, GET/POST with typed event/id frames, heartbeats and a `Last-Event-ID` entry point), detached stream runs (`AddDetachedStreamRuns` plus start/attach/cancel endpoints), `UsePalExceptionHandler` global exception middleware, `AddPalHealthChecks` health checks, and `AddPalLogging` logging integration.

## Comparison with Existing Solutions

| Solution | Positioning | Pal.DDD's Incremental Value |
|------|------|:---------------|
| **MediatR** | In-process command/query dispatch | Adds Outbox, Inbox, Saga, EventLog, Projection, and idempotent execution. Dispatch is the starting point, not the endpoint. Handler registration uses compile-time type constants (`AddPalCommandHandler<T>`) with no assembly scanning; the synchronous-completion path is zero-heap. |
| **MassTransit / NServiceBus** | Distributed message bus | Not bound to a specific transport. The Outbox adapts to any Broker via the `IMessageBroker` abstraction, and persistence uses the single PalORM stack (since 6.0.0). Message ownership stays on the application side. |
| **EventStoreDB / Marten** | Event store | Provides the `IEventLog` abstraction; the storage layer is provided by the single PalORM stack (since 6.0.0), with optimistic concurrency and a globally increasing Position. No vendor lock-in. |
| **ABP Framework** | Full-stack DDD application framework (module system, layered templates, authorization, prebuilt UI conventions) | Pal.DDD delivers only infrastructure primitives: no forced base classes, no directory conventions, no module system; business code stays pure C#. Packages can be adopted incrementally and coexist with an existing Service layer. |
| **dotnetcore/CAP** | Distributed event bus + local message table (Outbox delivery reliability) | Beyond delivery reliability, it completes the tactical layer: aggregate roots/domain events, Saga compensation orchestration, EventLog, Projection checkpoint resumption, compile-time governance, and the AOT pipeline. |
| **Hand-written DDD** | Fully custom | Eliminates the repeated implementation of Entity, DomainEvent, Dispatcher, Outbox, and Saga in every project. Infrastructure should not be differentiating code. |

Framework boundary: only DDD/CQRS/Event Sourcing infrastructure primitives are provided; application-framework responsibilities (module system, authorization, UI conventions) are deliberately out of scope, and application-layer composition stays entirely with the host.

## Installation

Requirement: .NET SDK 11.

```bash
# Metapackages (recommended for a quick start)
# L1 base metapackage: domain core + serialization + compression + source generation + compile-time analyzers
dotnet add package PalDDD.Base
# L2 full metapackage: CQRS + event log + idempotency + projections + messaging + transactions + DI
dotnet add package PalDDD.Extension

# Pick one persistence adapter
dotnet add package PalDDD.PalORM.Sqlite       # full-pipeline Native AOT (or PostgreSql / MySql)
# Message brokers (optional)
dotnet add package PalDDD.Messaging.Kafka
dotnet add package PalDDD.Messaging.RabbitMQ
```

Verify with `dotnet list package` — the PalDDD packages should be listed. All abstract interfaces have InMemory implementations, so unit tests and prototyping require no external dependencies.

| Scenario | Recommended References |
|------|---------|
| Learning / Prototyping | Base + Extension + PalORM.Sqlite |
| Production microservice | Core + CQRS + Transactions + PalORM.PostgreSql + Messaging.Kafka |
| Domain model only | Core + Serialization |
| Simple CRUD API | Core + CQRS + PalORM.Sqlite + Hosting.AspNetCore |

For precise dependency control, skip the metapackages and reference individual packages from the [Package List](#package-list) (XML form: `<PackageReference Include="PalDDD.Core" />`).

## Quick Start

### Domain Model

```csharp
using PalDDD.Core;
using ByteAether.Ulid;   // Framework source alias is PalUlid = ByteAether.Ulid.Ulid; examples use the real type

// Strongly-typed ID — generated at compile time, zero reflection
[GenerateId(typeof(Ulid))]
public readonly partial record struct OrderId;

// Aggregate root — singly-linked-list event storage, thread-safe
public sealed class Order : AggregateRoot<OrderId>
{
    public string CustomerName { get; private set; } = "";
    public decimal Amount { get; private set; }

    public static Order Create(string name, decimal amount)
    {
        var order = new Order(OrderId.New());   // AggregateRoot<TId> has only protected ctor(TId) — Id is read-only, fixed at construction
        order.RaiseEvent(new OrderCreated(order.Id, name, amount));
        return order;
    }

    public void Cancel(string reason)
        => RaiseEvent(new OrderCancelled(Id, reason));
}

// Domain event — sealed class + init properties + [GenerateMessage] source-generated registration
// ⚠️ The host must be a class: a record cannot inherit the non-record DomainEvent (CS8864 compile error),
//    and a class host must be annotated [BoundedContext] (PDDD001 Error)
[BoundedContext("ordering")]
[GenerateMessage(Name = "ordering.order-created.v1")]
public sealed class OrderCreated : DomainEvent, IDomainEvent
{
    public Ulid OrderId { get; init; }
    public string Name { get; init; } = "";
    public decimal Amount { get; init; }
    static string IDomainEvent.EventName => "ordering.order-created.v1";  // hand-written; must match Name (PDDD015)
}

[BoundedContext("ordering")]
[GenerateMessage(Name = "ordering.order-cancelled.v1")]
public sealed class OrderCancelled : DomainEvent, IDomainEvent
{
    public Ulid OrderId { get; init; }
    public string Reason { get; init; } = "";
    static string IDomainEvent.EventName => "ordering.order-cancelled.v1";
}
```

### Command Handler

```csharp
using PalDDD.CQRS;

public sealed record CreateOrder(string Name, decimal Amount) : ICommand<OrderId>;

public sealed class CreateOrderHandler(IUnitOfWork uow) : ICommandHandler<CreateOrder, OrderId>
{
    public async ValueTask<OrderId> HandleAsync(CreateOrder cmd, CancellationToken ct)
    {
        var order = Order.Create(cmd.Name, cmd.Amount);
        await uow.SaveChangesAsync(ct);  // Transaction commit + atomic Outbox write
        return order.Id;
    }
}
```

### DI Registration and Dispatch

```csharp
// 1. Register the core stack (Dispatcher + Pipeline + Identity; serialization/persistence/brokers are
//    NOT included — register them explicitly from their own packages, see AddPalCoreStack remarks)
services.AddPalCoreStack();

// 2. Register command handlers (compile-time type constants, no assembly scanning)
services.AddPalCommandHandler<CreateOrder, OrderId, CreateOrderHandler>();

// 3. Choose a persistence adapter (PalORM recommended for true AOT)
services.AddPalOrmSqlite(connectionString);    // or PostgreSql / MySql

// 4. Register the Outbox (atomic message row write within the transaction + background polling publisher)
services.AddPalOutbox();

// 5. Dispatch the command (⚠️ Handler registration is Host-driven — HandlerRegistrar scans and
//    registers handlers at Host startup; register via builder.Services and dispatch after app start.
//    Fetching the Dispatcher from a bare ServiceCollection and calling SendAsync throws
//    HandlerNotFound — see the tutorial §3 for a complete runnable example)
var orderId = await dispatcher.SendAsync(new CreateOrder("Alice", 99.9m));
```

For a step-by-step path from scratch, see the [Tutorial](docs/tutorial.md).

## Usage

The five most common scenarios follow. Complete code examples for every component are in the [Usage Guide](docs/usage.md).

### Outbox: Lease-Lock Concurrency, Multi-Instance Without Duplicate Delivery

```csharp
// Registration: Outbox + background processor auto-polling
services.AddPalOrmPostgreSql(connectionString);
services.AddPalOutbox();   // ⚠️ Registers processor/Options ONLY — Store/serializer/Catalog/Broker are
                           // registered by the caller (see usage.md "Use Outbox")

// Command handler: business write and Outbox message share one transaction (DomainEventOutboxBridge.PersistAsync);
// OutboxProcessor acquires leases in the background and publishes
public sealed class CreateOrderHandler(IOrderRepository orders) : ICommandHandler<CreateOrder, OrderId>
{
    public async ValueTask<OrderId> HandleAsync(CreateOrder cmd, CancellationToken ct)
    {
        var order = Order.Create(cmd.Name, cmd.Amount);
        orders.Add(order);                          // ⚠️ explicit Add required — the interceptor only sees tracked entities
        await orders.SaveChangesAsync(ct).ConfigureAwait(false);
        return order.Id;                            // At-least-once delivery guaranteed
    }
}
// ⚠️ Single-stack semantics (since 6.0.0): PalORM is the only persistence stack. PalOrmUnitOfWork.SaveChangesAsync
// has no ChangeTracker (no-op) — persist domain events into Outbox in the same transaction through
// DomainEventOutboxBridge.PersistAsync, or call AddMessageAsync explicitly. Dapper/EF Core adapters are removed (ADR-043).

// Publish-side token fencing (PalORM/InMemory): OutboxProcessor holds the lease snapshot (owner, lockedUntil)
// when calling MarkProcessed/MarkDead — the terminal-write SQL carries AND locked_by = @owner AND locked_until = @until
// as a dual guard: once the lease is re-acquired by another worker, the stale snapshot's UPDATE affects 0 rows.

// Consumer-side idempotency: Inbox prevents duplicate processing
services.AddPalInbox();  // Composite unique constraint on (ConsumerName, MessageId)
```

### Saga: Explicit State Machine + Compensation Orchestration + Timeout Detection

> ⚠️ **PalORM persistence snapshot is mandatory**: without a registered source-generated `JsonTypeInfo<TState>`, `PalOrmSagaStateStore<TState>`'s `SaveChangesAsync` fails fast with an exception. Three-dialect convenience registrations: `services.AddPalOrmSqliteSagaSnapshot<TState>()` / `AddPalOrmPostgreSqlSagaSnapshot<TState>()` / `AddPalOrmMySqlSagaSnapshot<TState>()`. See [usage.md](docs/usage.md).

```csharp
public sealed class OrderSaga : Saga<OrderSagaState>
{
    public OrderSaga()
    {
        // Policy configuration (template-mandated; defaults are Backward/3)
        CompensationPolicy = CompensationPolicy.Backward;   // reverse compensation — scope/order follow the execution sequence (ExecutedStepKeys)
        MaxRetries = 3;

        // Register state transitions in the constructor via When (real API; no Configure method)
        // Note: the execute lambda's state parameter is the base SagaState — cast to access subclass members
        When<PaymentCompleted>("Initial", new SagaStep(
            "CompletePayment",
            execute: (state, evt, ct) =>
            {
                state.CurrentState = "Paid";
                return ValueTask.FromResult(state);
            },
            compensate: (state, ct) =>
            {
                state.CurrentState = "Compensated_CompletePayment";
                return ValueTask.CompletedTask;
            },
            timeout: TimeSpan.FromMinutes(30)));    // Timeout auto-triggers compensation
    }
}

// DI registration (generic order: TState, TOrchestrator)
services.AddPalSaga<OrderSagaState, OrderSaga>();
// → SagaProcessor background polling + SagaTimeoutDetector timeout scanning
```

### EventLog and Projection: Event Sourcing with Resumable Checkpoints

EventLog provides named streams + optimistic concurrency + a global monotonically increasing position; Projections consume events from the EventLog to rebuild read models, with checkpoint persistence guaranteeing resumption after restart.

```csharp
// Append events (optimistic concurrency — throws EventStreamConcurrencyException on conflict)
// EventData has a 7-parameter ctor (audit is required non-null):
var result = await eventLog.AppendAsync("order-01HXY...", ExpectedStreamVersion.NoStream, new[]
{
    new EventData(
        PalUlid.New(),                                  // eventId
        "ordering.order-created.v1", 1, "application/json",
        payload, ReadOnlyMemory<byte>.Empty,
        EventAuditMetadata.Capture(actorId: "user-123", reason: "submit order", correlationId: corrId))
}, ct);
// First write uses NoStream; subsequent appends use ExpectedStreamVersion.Exact(result.LastStreamVersion)

// Read a stream (IAsyncEnumerable)
await foreach (var e in eventLog.ReadStreamAsync("order-01HXY...", ct)) { ... }

// Global ordered read (each event carries a globally increasing Position for Projection resumption)
await foreach (var e in eventLog.ReadAllAsync(checkpoint, ct)) { ... }
```

```csharp
using PalDDD.Projections;

// Projection implementation — must be [BoundedContext]-annotated (PDDD004 Error, IProjectionHandler implementations)
[BoundedContext("ordering")]
public sealed class OrderProjection : IProjectionHandler<OrderCreated>
{
    public string ProjectionName => "ordering.order-view";

    public ValueTask ProjectAsync(OrderCreated evt, ProjectionContext context, CancellationToken ct = default)
        => _readStore.UpsertAsync(evt.OrderId, new OrderView(evt.Name, evt.Amount), ct);
}
// Registration: plain DI for the handler + checkpoint store registered by the persistence adapter
// Checkpoint semantics: (ProjectionName, SourceName, Position) composite key + monotonic Revision token

// Two replay modes: ReplayAsync incremental (recommended safe mode — old data intact on failure)
// vs RebuildAsync full rebuild
await projectionRebuilder.ReplayAsync(ct);    // resume incremental events from the Checkpoint
await projectionRebuilder.RebuildAsync(ct);   // ⚠️ clears the read model first, then replays in full
```

### Compile-Time DDD Governance: Errors Stopped at Compile Time

```csharp
// ✅ Domain event host must be a sealed class (a record inheriting the non-record DomainEvent fails CS8864)
//    A class host must be [BoundedContext]-annotated (PDDD001 Error) and sealed (PDDD012 Error)
[BoundedContext("ordering")]
public sealed class OrderCreated : DomainEvent, IDomainEvent { ... }

// ❌ Forgot sealed — direct compile error
public class OrderCreated : DomainEvent, IDomainEvent { ... }  // PDDD012 + PDDD001 (missing BoundedContext)

// ✅ Message name lowercase-kebab + .vN — PDDD009/PDDD010 compile warnings
[GenerateMessage(Name = "ordering.order-created.v1")]

// ❌ [GenerateId] target missing partial — source generator fails directly
[GenerateId(typeof(Ulid))]
public readonly record struct OrderId;  // PALID002 (non-partial record struct; generated code cannot merge)
```

### Message Version Evolution: V1→V2 Auto-Upgrade

> **Serialization prerequisite**: `AddPalJsonSerialization(catalog => ...)` (default, AOT-safe) vs `AddPalMemoryPackSerialization` (faster but the adapter is non-AOT) — both register into the same `IMessageSerializer` singleton slot; the later registration overwrites the earlier one. Switching changes the ContentType; historical payload compatibility must be assessed.

```csharp
// Evolution messages are pure message contracts (plain records, no DomainEvent inheritance)
public sealed record OrderSubmittedV1(Guid OrderId, decimal Amount);
public sealed record OrderSubmittedV2(Guid OrderId, decimal Amount, string? CouponCode);

// ① Startup contract validation — incomplete adjacent-version paths refuse to start (PalPlatformVerificationException)
services.AddPalMessageContractVerification(b => b.Add<OrderSubmittedV1, OrderSubmittedV2>(
    AppJsonContext.Default.OrderSubmittedV1, AppJsonContext.Default.OrderSubmittedV2,
    old => new OrderSubmittedV2(old.OrderId, old.Amount, null)));

// ② Runtime upgrade pipeline — explicit consumer-side chain (adjacent versions only)
var pipeline = new MessageEvolutionBuilder()
    .Add<OrderSubmittedV1, OrderSubmittedV2>(oldDescriptor, currentDescriptor,
        old => new OrderSubmittedV2(old.OrderId, old.Amount, null))
    .Build();
var current = pipeline.Upgrade(payload.Span, oldDescriptor, currentDescriptor, serializer);  // v1 payload → v2 instance
```

More usage is in the [Usage Guide](docs/usage.md): idempotent execution (Revision CAS token), multi-tenant filtering (`[TenantAware]`, see the [PalORM adapter docs](docs/palorm-adapter.md)), InMemory full-pipeline testing (zero external dependencies), ASP.NET Core Minimal API endpoints, and Kafka / RabbitMQ integration.

## Performance

> ⚠️ The following are `--smoke` smoke-test data (Stopwatch + GC allocation; 2026-10-08, Windows 10 x64, .NET SDK 11.0.100-rc.1, BenchmarkDotNet 0.15.8). Elapsed times are medians of 3 runs (same-day range ±5%; cross-SDK runs can differ ±20% — timing is trend-only); allocations are byte-stable across runs, and `--smoke` asserts allocation budgets (non-zero exit code on breach). Formal reports are produced via the InProcess modes (`--framework` / `--infra` / `--persist*`, covering all 15 benchmark classes).

| Operation | Count | Elapsed (median of 3) | Allocation |
|------|:--:|------|:--:|
| PalValidationResult.Success | 1M | 33.00 ms | 0.000 B/op |
| SmartEnum.FromValue (FrozenDictionary) | 1M | 24.54 ms | 0.000 B/op |
| PalValidationResult.Failed | 1M | 39.25 ms | 40.000 B/op |
| Entity.RaiseEvent (singly-linked-list append) | 1M | 152.84 ms | 128.001 B/op |

Verification command:

```bash
dotnet run --configuration Release --project bench/PalDDD.Benchmarks/PalDDD.Benchmarks.csproj -- --smoke
```

For full data, the MediumRun formal baselines, and the historical archive, see [Performance Records](docs/performance.md).

## AOT Compatibility

| Layer | Status | Description |
|----|:--:|------|
| PalDDD.Core · Serialization · Compression · CQRS · EventLog · Idempotency · Projections · Transactions · Messaging · DI · Serialization.Evolution | ✅ supported | `IsAotCompatible=true` inherited globally; AotSample / PalOrmSample CI PublishAot runs cover the main pipeline |
| **PalDDD.PalORM + Sqlite / PostgreSql / MySql** | ✅ supported | Source-generated RowFactory/CommandFactory; SQLite covered by PalOrmSample, all three dialects by PalOrmAotProbe (CI `palorm-aot-probe`, real PG 18.6 / MySQL 8.4.11) with PublishAot + run |
| PalDDD.Hosting.AspNetCore · OutboxHealth · Compression.Native · Serialization.MemoryPack | ⚠️ conditional | Documented boundaries (FrameworkReference / P/Invoke / library declaration); see [AOT matrix](docs/aot-matrix.json) and [AOT guide](docs/aot.md) |
| PalDDD.Messaging.Kafka · RabbitMQ · Extension | ❌ unsupported | Upstream driver / aggregate metapackage limitations; explicit `IsAotCompatible=false` or excluded from metapackage |

`IsAotCompatible=true` + 0 warnings ≠ runtime safety: AOT compatibility claims require `PublishAot` plus running the published binary. See the [AOT guide](docs/aot.md), [persistence AOT status](docs/persistence-aot-status.md), and [PalORM adapter docs](docs/palorm-adapter.md).

## Feature Matrix

### Source Generators (compile time, zero runtime reflection)

| Generator | Output | Companion diagnostics |
|-----------|--------|----------------------|
| IdentityGenerator | `New`/`From`/`Parse`/`TryParse` + JsonConverter/TypeConverter + ISpanParsable | PALID001-007 |
| EnumGenerator | SmartEnum registration code (FrozenDictionary O(1)) | PALENUM001-009 |
| MessageRegistryGenerator | MessageCatalog registration + GetTypeInfo bridge | PALMSG001-007 |

### Messaging Infrastructure

| Component | Core Mechanism |
|------|---------|
| **Outbox** | Atomic write within the DB transaction + lease lock + token fencing for multi-instance concurrent publishing, exponential-backoff retry, dead-letter queue + operation re-injection (retry cap `MaxRetryCount` configurable; re-injection requires idempotent consumers — see the dead-letter ops section in [usage.md](docs/usage.md)) |
| **Inbox** | `(ConsumerName, MessageId)` composite unique constraint, four-state lifecycle (Pending → Processing → Processed/Failed), zombie record timeout reclaim |
| **Saga** | Explicit state/event transition registration → FrozenDictionary lookup, None/Backward/Forward compensation strategies (**compensation scope and order follow the execution sequence via ExecutedStepKeys, not registration order**), timeout detection background service (including AwaitingHumanDecision interrupted-state fallback scanning), manual approval interrupt+resume, FanOut parallel subtasks (⚠️ **whole-batch attempt-level retry — executors must be idempotent**; see the `FanOutStep` replay-semantics declaration) |
| **EventLog** | Named streams + optimistic concurrency (ExpectedStreamVersion), global monotonically increasing position, `RehydrateFromBytes` zero-copy read path |
| **Idempotency** | `(OperationName, Key)` idempotent execution + result payload caching (Executed/Cached/Skipped), Revision CAS token prevents side-effect re-execution after Completed flip, expired records reclaimable |
| **Projection** | `IProjectionCheckpointStore` checkpoint persistence, `EventLogReplaySource<T>` full replay, independent of the storage adapter |

### Persistence Adapters (single PalORM stack)

Since 6.0.0, PalORM is the only persistence stack ([ADR-043](docs/decisions/043-persistence-single-stack.md)); the four Dapper packages and five EF Core packages were removed (old NuGet packages remain deprecated). See the [ADR-043 disposition table](docs/decisions/043-persistence-single-stack.md) and the [6.0.0 migration guide](docs/migration/6.0.0-single-stack-palorm.md).

| Adapter | AOT | Database | Coverage |
|--------|:--:|:--:|------|
| **PalDDD.PalORM + Sqlite / PostgreSql / MySql** | ✅ **True AOT** | PG / MySQL / SQLite | Outbox / Inbox / Saga / EventLog / Projection / Idempotency / UnitOfWork (source generation + compile-time SQL, [see adapter docs](docs/palorm-adapter.md)) |

### Database Dialect Capabilities

| Dialect | Capabilities |
|------|---------|
| PostgreSQL | Source-generated SQL; `PalOrmPostgreSqlOutboxNotifier` (LISTEN/NOTIFY wake-up, 5 retry cap + `OnError` observation); RETURNING/COPY write paths |
| MySQL | Source-generated SQL; BulkCopy / multi-row INSERT write paths; connection strings and pooling configured by the host via `MySqlConnector` |
| SQLite | FTS5 full-text search (external-content and standalone), JSON1 functions and quoted paths (`PalDDD.PalORM.Sqlite`); DDL lifecycle extensions |
| All three | DDL source of truth `docs/sql/{postgresql,mysql,sqlite}/000_schema.sql`; NativeAOT verified for all dialects by `PalOrmAotProbe`; Dapper-only dialect extensions were removed or already had PalORM equivalents per [ADR-043](docs/decisions/043-persistence-single-stack.md) |

## Package List

PalDDD ships 27 packages of its own plus 5 third-party PalORM engine packages (`PalORM.Core` · `PalORM.SourceGen` · `PalORM.PostgreSql` · `PalORM.MySql` · `PalORM.Sqlite`, independent version line). The per-package release list and versions are in the [release package scope](docs/release.md); the current version is authoritative on the [NuGet](https://www.nuget.org/packages/PalDDD.Base) badge and in the [CHANGELOG](CHANGELOG.md).

| Layer | Packages |
|----|----|
| Domain (pure domain layer) | PalDDD.Core · PalDDD.Core.SourceGen · PalDDD.Analyzers · PalDDD.Analyzers.CodeFixes |
| App-Abstractions | PalDDD.Serialization · PalDDD.Serialization.Evolution · PalDDD.Serialization.MemoryPack · PalDDD.Messaging · PalDDD.Compression · PalDDD.Compression.Native |
| App-Core | PalDDD.CQRS · PalDDD.EventLog · PalDDD.Idempotency · PalDDD.Projections · PalDDD.Transactions |
| Infra-PalORM (only persistence stack) | PalDDD.PalORM · PalDDD.PalORM.PostgreSql · PalDDD.PalORM.MySql · PalDDD.PalORM.Sqlite |
| Infra-Serialization | PalDDD.Projections.EventLog |
| Infra-Messaging | PalDDD.Messaging.Kafka · PalDDD.Messaging.RabbitMQ |
| Hosting | PalDDD.DependencyInjection · PalDDD.Hosting.AspNetCore |
| Metapackages | PalDDD.Base (L1) · PalDDD.Extension (L2) |

## Project Structure

```
src/                         29 source projects · Clean Architecture (folders match PalDDD.slnx)
├── Domain/                  Core · SourceGen · Analyzers · Analyzers.CodeFixes
├── App-Abstractions/        Serialization · Messaging · Compression · Compression.Native
├── App-Core/                CQRS · EventLog · Idempotency · Projections · Transactions
├── Infra-PalORM/            PalORM (true AOT) · PalORM.Sqlite · PalORM.PostgreSql · PalORM.MySql
├── Infra-Serialization/     Projections.EventLog · Serialization.Evolution · Serialization.MemoryPack
├── Infra-Messaging/         Messaging.Kafka · Messaging.RabbitMQ
├── Hosting/                 DependencyInjection · Hosting.AspNetCore
├── Metapackages/            Base · Extension · Aot · Prompts (Prompts not packed, IsPackable=false)
└── Shared/                  Cross-adapter shared source (FTS/JSON core/Health name dedup)

test/                        15 test projects (TUnit; measurement basis in footnote ¹ at the top)
bench/                       BenchmarkDotNet performance benchmarks
samples/                     PalOrmSample (AOT verification) · PalOrmAotProbe (three-dialect AOT probe) · ECommerce · MinimalApi · AotSample
docs/                        Architecture · usage · tutorial · ADR · migration guides
```

Dependency direction: Domain → App → Infra → Hosting. Each packable src/ project maps to one NuGet package (Prompts / OutboxHealth are explicitly `IsPackable=false`).

```mermaid
flowchart TB
    Core --> CQRS
    Core --> EventLog
    Core --> Idempotency
    Core --> Projections
    Serialization --> Messaging
    Core --> Messaging
    Messaging --> Transactions
    CQRS --> DI[DI + Hosting]
    Messaging --> DI
    Transactions --> PalORM["PalORM (only persistence stack)"]
    EventLog --> PalORM
    Projections --> PalORM
    Idempotency --> PalORM
    PalORM --> PG[PostgreSql]
    PalORM --> MySQL
    PalORM --> SQLite
```

## Documentation

| Document | Description |
|------|------|
| [Architecture](docs/architecture.md) | Layering, dependency direction, project responsibilities |
| [Feature Panorama](docs/features.md) | Full feature inventory across all 29 source projects (source-derived, with type anchors) |
| [Usage Guide](docs/usage.md) | Complete code examples for each component |
| [Tutorial](docs/tutorial.md) | Build a DDD application from scratch |
| [Idempotency Rationale](docs/idempotency-rationale.md) | Why it is designed this way: trade-offs and boundaries |
| [PalORM Adapter](docs/palorm-adapter.md) | Six Stores / fixed classes / Row DTO mapping to PalORM |
| [Engineering Conventions](docs/conventions.md) | Naming, file organization, DI, AOT |
| [AOT Guide](docs/aot.md) | Native AOT rules and checklist |
| [Performance Records](docs/performance.md) | Benchmark data |
| [Testing](docs/testing.md) | Test pyramid, scenario matrix, BenchmarkDotNet config |
| [Release SOP](docs/release.md) | Versioning, package scope, CHANGELOG conventions & workflow |
| [Pitfalls](docs/pitfalls.md) | 88 real-world DDD/AOT/concurrency pitfalls |
| [Development](docs/development.md) | Dev environment, Git hooks, test running |
| [Architecture Decisions](docs/decisions/) | 49 ADRs |
| [Deployment Performance Knobs](docs/deployment-performance.md) | GC mode / PG·MySQL server knobs with measured trade-offs |
| [6.0.0 Migration Guide](docs/migration/6.0.0-single-stack-palorm.md) | Dapper/EF Core → PalORM single-stack migration, DDL and behavior differences |
| [Changelog](CHANGELOG.md) | Version history (consumer-facing changes + engineering appendix) |

## FAQ

### Authentication & Authorization

Pal.DDD is a library, not a host — it ships and enables no authentication/authorization middleware by default (delegating to the host is the intended design). Two things to know (ITM-695):

- **Endpoint authorization**: `MapCommand`/`MapQuery` (including streaming endpoints) return `IEndpointConventionBuilder` — chain `.RequireAuthorization("policy-name")` directly to attach the authorization convention (policy metadata mounting is locked by a test; 401/403 enforcement is performed by the ASP.NET Core authorization middleware per policy). The sample code omits authorization to stay focused — **chain authorization onto every write endpoint in production**, and add `AddAuthentication`/`UseAuthentication`/`UseAuthorization` as needed.
- **`/health` exposure**: `AddPalHealthChecks` registers `/health` which reports component topology and dependency status. Fine for internal deployments; when exposed to the public internet, bind the health endpoint to a restricted port/network face or replace it with an anonymous minimal probe.

**What is the relationship with MediatR?**
MediatR is an in-process command dispatcher. Pal.DDD ships an equivalent Dispatcher + PipelineBehavior, and on top of that provides Outbox, Inbox, Saga, EventLog, and Projection. If you only need command dispatch, the CQRS layer can replace MediatR; if you also need reliable message delivery and Saga orchestration, Pal.DDD provides the entire chain. For the relationship with MassTransit, see the [comparison table](#comparison-with-existing-solutions): the framework does not bind a transport — the Outbox adapts to any Broker via the `IMessageBroker` abstraction.

**What is the relationship with Dapper / EF Core?**
Since 6.0.0, Pal.DDD ships only the PalORM persistence stack; the four Dapper packages and five EF Core packages were removed from current source and releases ([ADR-043](docs/decisions/043-persistence-single-stack.md)). Projects still on 5.x can keep using old versions; upgrade steps, column naming/time encoding/status enum/DDL differences are in the [6.0.0 migration guide](docs/migration/6.0.0-single-stack-palorm.md). Pal.DDD does not take over ORM/query ecosystems; domain persistence uses PalORM or the application's own repositories/queries.

**Can it be adopted incrementally into an existing project?**
Yes. Every NuGet package is independently installable: start with `PalDDD.Base` (domain primitives), gradually introduce the CQRS Dispatcher alongside your existing Service layer, and add Outbox or Saga as needed — no one-shot rewrite. Legacy code keeps using MediatR, new features use Pal.DDD, and both coexist without conflict.

**Why target only net11.0?**
It relies on .NET 11 static features (JsonSerializerContext source-generation enhancements, Runtime Async state machine optimizations, new AOT analyzers); multi-targeting is technically infeasible. See [ADR-005](docs/decisions/005-net11-single-target.md) for details.

**What are the known limitations?**
Does not support .NET 8/9/10 (single target net11.0). Three AOT limitations (honestly declared via source `[RequiresDynamicCode]`): ① Saga ChildSaga child-flow dispatch (`MakeGenericMethod`/`MakeGenericType`, see `Saga.cs`) and ② dynamic event routing share the same root; ③ `ISpecification.Compile()` expression-tree compilation is unsupported under Native AOT — in AOT scenarios use `ToExpression()` and pass it to your query provider (the in-memory path `IsSatisfiedBy` uses `Expression.Compile`, unsupported under Native AOT). No built-in EventStore snapshot mechanism — projects that need a snapshot strategy must implement it themselves. CQRS pipeline note: the parameterless open-generic `AddPalPipelineBehaviors()` triggers `AotCannotCreateGenericValueType` for value-type responses under Native AOT; AOT apps use `AddPalCommandHandler<T...>` or the explicit `AddPalPipelineBehaviors<TRequest, TResponse>()` (the two registrations are first-wins and mutually exclusive).

**Who is using it in production?**
The current development version is 6.0.0 (`VersionPrefix=6.0.0` in `Directory.Build.props`; release preparation is complete, tag and NuGet publishing await explicit authorization). The main 6.0.0 changes are convergence to a single PalORM persistence stack (removing the four Dapper and five EF Core packages), wiring the command dispatch and Saga transition observability spans, doc-truth single-source gates, and the three-dialect NativeAOT probe; read [CHANGELOG](CHANGELOG.md) and the [migration guide](docs/migration/6.0.0-single-stack-palorm.md) before upgrading. The previous published version is 5.0.0 (2026-11-25, Apache-2.0, tag `v5.0.0`). You are welcome to try it in non-production environments and provide feedback.

## Contributing

Issues and PRs are welcome. The first build after cloning automatically configures the pre-commit hooks (`core.hooksPath=.githooks`; 12 local guards take effect automatically; skip once with `git commit --no-verify`). Please run the relevant test suites before submitting; changes touching public APIs must synchronize the API snapshot and CHANGELOG within the same commit. For the dev environment and test commands, see [Development](docs/development.md).

## License

License is determined by release version, not by when code was introduced:

- **`v1.0.0` – `v4.0.0`** (published 2026-07-30 to 2026-10-11, including packages already on NuGet.org): AGPL-3.0-or-later (a published grant is not revoked by later relicensing)
- **v5.0 and later** (including `5.0.0-preview.1`, published from 2026-10-27): [Apache-2.0](LICENSE) (covers all source code of that release, including code inherited from earlier versions)

All source code in this repository is currently licensed under Apache-2.0 (relicensing decision: [ADR-036](docs/decisions/036-license-apache-2.0.md)).

Copyright (C) 2026 SuperLee
