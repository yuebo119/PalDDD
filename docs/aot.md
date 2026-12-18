# AOT 与性能约束

> **方言级 AOT publish 验证状态（2026-12-18 M1-02 更新）**：
> `samples/PalDDD.PalOrmAotProbe` 在 CI `palorm-aot-probe` job 中对真实 PostgreSQL 18.6 / MySQL 8.4.11（SQLite 走文件库）执行 `PublishAot=true` 六组件 + UnitOfWork 并实跑；M0-08 win-x64 本地探针亦 7/7 通过。三方言条目状态与理由以 `docs/aot-matrix.json` 为单一事实源。

> **路线 A 元包（T3-09/T3-10）**：`PalDDD.Aot` 聚合 AOT 核心包集，成员与排除项以
> `docs/aot-matrix.json` 为单一事实源；`scripts/aot-matrix.cs` 在元包引用不支持 AOT 的包时阻断；
> `samples/PalDDD.AotMetapackageSample` 由 CI aot-verify 发布并实跑。

<!-- doc-truth:begin matrix-summary -->
| 状态 | 数量 | 项目（按项目名排序） |
|---|---:|---|
| `supported` | 16 | `PalDDD.CQRS` · `PalDDD.Compression` · `PalDDD.Core` · `PalDDD.DependencyInjection` · `PalDDD.EventLog` · `PalDDD.Idempotency` · `PalDDD.Messaging` · `PalDDD.PalORM` · `PalDDD.PalORM.MySql` · `PalDDD.PalORM.PostgreSql` · `PalDDD.PalORM.Sqlite` · `PalDDD.Projections` · `PalDDD.Projections.EventLog` · `PalDDD.Serialization` · `PalDDD.Serialization.Evolution` · `PalDDD.Transactions` |
| `conditional` | 4 | `PalDDD.Compression.Native` · `PalDDD.Hosting.AspNetCore` · `PalDDD.Hosting.AspNetCore.OutboxHealth` · `PalDDD.Serialization.MemoryPack` |
| `unsupported` | 3 | `PalDDD.Extension` · `PalDDD.Messaging.Kafka` · `PalDDD.Messaging.RabbitMQ` |
| `tooling` | 4 | `PalDDD.Analyzers` · `PalDDD.Analyzers.CodeFixes` · `PalDDD.Core.SourceGen` · `PalDDD.Prompts` |
| `metapackage` | 2 | `PalDDD.Aot` · `PalDDD.Base` |
<!-- doc-truth:end matrix-summary -->

Pal.DDD 的默认设计是 AOT-first。`Directory.Build.props` 对全仓库启用：

```xml
<IsAotCompatible>true</IsAotCompatible>
<IsTrimmable>true</IsTrimmable>
<VerifyReferenceAotCompatibility>true</VerifyReferenceAotCompatibility>
<JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>
```

这意味着新增代码必须优先选择可被 trim/AOT analyzer 静态分析的实现。

## JSON 序列化规则

允许：

```csharp
[JsonSerializable(typeof(OrderSubmitted))]
internal sealed partial class AppJsonContext : JsonSerializerContext;

builder.Add(AppJsonContext.Default.OrderSubmitted, name: "order-submitted");
```

禁止在生产路径使用：

```csharp
JsonSerializer.Serialize(message);
JsonSerializer.Deserialize<OrderSubmitted>(payload);
```

原因：

- 默认反射序列化不适合 Native AOT。
- 仓库已关闭 `JsonSerializerIsReflectionEnabledByDefault`，反射路径会在运行时快速失败。
- `MessageDescriptor` 要求 `JsonTypeInfo`，使消息类型、wire name、schema version 和 serializer metadata 在启动时显式绑定。

## Handler 注册规则

允许：

```csharp
services.AddPalCommandHandler<CreateOrderCommand, Guid, CreateOrderHandler>();
services.AddPalQueryHandler<GetOrderQuery, string, GetOrderHandler>();
services.AddPalEventHandler<OrderCreated, OrderCreatedHandler>();
```

`AddPalCommandHandler<TCommand, TResponse, THandler>()` / `AddPalQueryHandler<TQuery, TResponse, THandler>()` 内部**自动闭合注册**内置管道行为（`ValidationBehavior<TRequest, TResponse>` + `LoggingBehavior<TRequest, TResponse>`）。闭合泛型注册在 AOT 下走 `TryCreateExact` 路径——闭合类型编译期可见，native code 已生成，不经值类型校验，因此 `Unit`、`int`、`Guid` 等值类型响应均安全。

> **互斥语义**：闭合注册与开放注册（`AddPalPipelineBehaviors()`）先到先得。旧代码同时调用两者时，后调用的注册会被跳过，解析结果始终收敛为 2 个 behavior——不会叠加成 4 个导致验证/日志重复执行。

禁止：

- 按程序集扫描 handler。
- 使用 `Activator.CreateInstance` 动态创建 handler。
- 使用 `MakeGenericType` 在运行时拼接泛型 handler。
- 使用 request attribute 隐式声明事务策略。
- **AOT 发布下使用开放泛型管道行为注册** `services.AddPalPipelineBehaviors()`（无类型参数的重载）。该重载注册开放泛型 `IPipelineBehavior<,>`，运行时解析 + 值类型响应（`Unit`/`int`/`Guid`）会触发 DI 的 `AotCannotCreateGenericValueType`（`NotSupportedException`，无配置可关闭）。改用闭合注册：`AddPalPipelineBehaviors<TRequest, TResponse>()`（显式闭合）或直接使用 `AddPalCommandHandler<T...>()` / `AddPalQueryHandler<T...>()`（自动闭合）。**`AddPalCoreStack()` 内部调用开放版，因此同样不可用于 AOT**——AOT 应用改用 `AddPalDDD()` + 闭合 handler 注册。

`PalDDD.CQRS` 只保留 request/handler/dispatcher/pipeline 核心能力。事务由应用层或外层持久化适配层显式处理，避免 CQRS 包依赖 repository 抽象，也避免 attribute 驱动的隐藏策略。

## 源码生成器

### 强类型 ID

```csharp
[GenerateId(typeof(Guid))]
public readonly partial record struct CustomerId;

var id = CustomerId.New();
var parsed = CustomerId.From(Guid.Parse("3d58a70e-cb5c-4abc-9693-a765f8fb4a88"));
```

生成器会补充 factory、`Value`、`JsonConverter` 和 `TypeConverter`。

### 智能枚举

```csharp
[GenerateEnum]
public sealed partial class OrderStatus : SmartEnum<OrderStatus, int>
{
    public static readonly OrderStatus Draft = new(1, nameof(Draft));
    public static readonly OrderStatus Submitted = new(2, nameof(Submitted));

    private OrderStatus(int value, string name) : base(value, name) { }
}
```

生成器会在静态构造路径注册所有已知值，使 `FromValue` 和 `TryFromValue` 使用 `FrozenDictionary` 查找。

### 消息

`[GenerateMessage]` 用于标记可生成消息目录辅助代码的类型。消息必须声明稳定 wire name；`SchemaVersion` 必须大于等于 1，且同一编译单元中的 `(wire name, SchemaVersion)` 不能重复。稳定 wire name 只允许小写字母、数字、`.` 和 `-`；版本后缀可选——省略时表示跨版本稳定的 wire name（演化管线要求相邻版本同名），若写成 `.v{n}` 则必须与 `SchemaVersion` 一致（`PALMSG005`）；领域事件的 `IDomainEvent.EventName` 仍由 `PDDD010` 强制 `.v{n}` 后缀。违反这些规则时，源码生成器会报告 `PALMSG001`-`PALMSG005` 编译期错误；消息类型若声明在泛型类型内（含自身带类型参数）报告 `PALMSG006`；可访问性低于 internal 报告 `PALMSG007`。

领域事件类型必须是 `sealed`，否则 analyzer 会报告 `PDDD012`；领域事件也必须声明 `[GenerateMessage]`，否则 analyzer 会报告 `PDDD005`。这些规则保证 Outbox、broker、EventLog replay 和 schema evolution 不依赖可继承事件层级、CLR 类型名或运行时反射推断消息契约。
领域事件的 message name 必须是稳定小写 wire name，否则 analyzer 会报告 `PDDD009`。
领域事件的 message name 必须以 `.v{SchemaVersion}` 结尾，否则 analyzer 会报告 `PDDD010`。
领域事件的 `SchemaVersion` 必须大于等于 1，否则 analyzer 会报告 `PDDD011`。
领域事件的 message name 还必须以 bounded context 为前缀；例如 `[BoundedContext("orders")]` 对应 `orders.order-submitted.v1`。不匹配时 analyzer 会报告 `PDDD008`。
领域事件的 `IDomainEvent.EventName` 必须是 string literal，并与 `[GenerateMessage(Name = "...")]` 完全一致；不匹配时 analyzer 会报告 `PDDD015`。

```csharp
[BoundedContext("orders")]
[GenerateMessage(Name = "orders.order-submitted.v1", SchemaVersion = 1)]
public sealed record OrderSubmitted(Guid OrderId) : DomainEvent, IDomainEvent
{
    public static string EventName => "orders.order-submitted.v1";
}
```

实际运行时仍需要 source-generated `JsonTypeInfo` 加入 `MessageCatalogBuilder`。

## 后台服务规则

`BackgroundService` 默认是 singleton。需要 scoped store、DbContext 或业务服务时，必须使用 `IServiceScopeFactory` 创建 scope，再在 scope 中解析 scoped processor。

Pal.DDD 当前做法：

- `OutboxProcessor` -> scoped `OutboxBatchProcessor`
- `SagaProcessor<TState>` -> scoped `SagaTimeoutProcessor<TState>`
- `InboxProcessor` 本身是 scoped processor，不是 hosted service

## 已退役的 Dapper / EF Core 适配层

EF Core 5 包与 Dapper 4 包已随 6.0.0 删除（ADR-043）；旧版本 AOT 实测与边界见 Git 历史 / tag `v5.0.0` 与迁移指南。核心抽象保持不依赖持久化实现。

## PalORM 适配层 — 推荐 AOT 路径（真 AOT）

PalORM 是面向 Native AOT 的 .NET 11 微 ORM，通过源生成器在编译期生成 RowFactory/CommandFactory，零反射、零 IL.Emit。

- **PalDDD.PalORM**：核心层，6 Store + UnitOfWork，`IsAotCompatible=true`，`PublishAot=true` 验证通过。
- **PalDDD.PalORM.Sqlite / PostgreSql / MySql**：方言包，固化 Provider 类型供 DI 注册，`IsAotCompatible=true`。
- 底层依赖 PalORM 7.8.0（`PalORM.Core` + `PalORM.SourceGen` + 方言 Provider，5.4 含弹性层 configureResilience 回调）。

PalORM 是 6.0.0 起唯一持久化栈（库级源生成零反射）；Dapper/EF Core 9 包已按 ADR-043 删除。

## Dapper 适配层（5.x 历史，6.0.0 已删除）

Dapper 4 包已随 6.0.0 退役；5.x 实测记录保留在 tag `v5.0.0` 与历史文档中，当前 AOT 路径为 PalORM 三方言（`PalOrmAotProbe`）与核心主干（`AotSample`）。

## 检查清单

新增生产代码时确认：

- 没有新增 `JsonSerializer.Serialize(value)` / `Deserialize<T>()` 反射重载。
- 没有新增 `Assembly.GetTypes()` / `Activator.CreateInstance()` / `MakeGenericType()` 动态路径。
- 没有把 PalORM、repository、messaging 或 transaction 引用引入 `PalDDD.CQRS`。
- 没有把 `PalDDD.Core` 引用引入持久化适配层（`IUnitOfWork` 已并入 `PalDDD.Core` 的 `PalDDD.Core.Repository` 命名空间）。
- 没有新增未接入执行链的 public 抽象。
- 没有新增通用 repository wrapper 或 service-provider-backed repository cache。
- 没有新增跨进程消息 payload marker interface 或孤立 upcaster 占位。
- 没有新增自定义 ambient context carrier 或 HTTP tracing middleware。
- 新 EventLog API 只保存 bytes + metadata，不引用持久化实现、broker 或具体 serializer。
- 新 Projection/Idempotency API 不引用持久化实现、broker 或具体 serializer。
- EventLog 到 Projection 的桥接必须放在 `PalDDD.Projections.EventLog` adapter，不反向污染核心 projection 包。
- 新 schema evolution step 有真实执行链和测试。
- 新消息已声明稳定 `[GenerateMessage(Name = "...", SchemaVersion = n)]`，并加入 `JsonSerializerContext` 和 `MessageCatalogBuilder`。
- 新 handler 使用显式 DI 注册。
- 新后台服务正确处理 scoped dependency。

## 官方参考

- [MemoryPack](https://github.com/Cysharp/MemoryPack) — 零反射二进制序列化器，设计目标 NativeAOT（见 [ADR 002](decisions/002-non-json-serialization.md)）

- [System.Text.Json source generation](https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/source-generation)
- [Reflection versus source generation in System.Text.Json](https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/reflection-vs-source-generation)
- [Native AOT deployment](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
- [Prepare .NET libraries for trimming](https://learn.microsoft.com/dotnet/core/deploying/trimming/prepare-libraries-for-trimming)
- [Use scoped services within a BackgroundService](https://learn.microsoft.com/dotnet/core/extensions/scoped-service)
