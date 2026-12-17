# Pal.DDD 工程规范

> 本文档是 Pal.DDD 框架的唯一规范入口，系统化记录散落在 `.editorconfig`、`Directory.Build.props`、代码注释、ADR、AI 模板、架构测试中的隐式规范。
>
> 所有规范已在代码中强制执行（编译期诊断 + CI 门禁 + 架构边界测试），本文档是显式化记录，供新贡献者快速上手。

---

## 目录

1. [代码规范](#1-代码规范)
2. [注释规范](#2-注释规范)
3. [命名规范](#3-命名规范)
4. [工程规范](#4-工程规范)
5. [测试规范](#5-测试规范)
6. [文档规范](#6-文档规范)
7. [AI 提示模板规范](#7-ai-提示模板规范)
8. [DDD/Clean Architecture 约束](#8-dddclean-architecture-约束)
9. [Git 提交规范](#9-git-提交规范)
10. [AI Agent 编码约束](#10-ai-agent-编码约束)
11. [依赖注入规范](#11-依赖注入规范)
12. [性能契约](#12-性能契约)
13. [评审纪律](#13-评审纪律)
14. [诊断三步骤](#14-诊断三步骤)
附录（测试框架守护方法名等）

---

## 1. 代码规范

### 1.1 目标框架

- **单目标 `net11.0`**（ADR-005），不多目标。原因：依赖 .NET 11 的 `static abstract`、`FrozenDictionary`、`ref struct` 枚举器等特性，多目标在技术上不可行。
- `global.json` 锁定 SDK 版本 + `rollForward: latestMajor` + `allowPrerelease: true`。

### 1.2 编译策略

| 配置项 | 值 | 含义 |
|--------|---|------|
| `Nullable` | `enable` | 全项目可空引用类型 |
| `ImplicitUsings` | `enable` | 隐式 using |
| `LangVersion` | `latest` | 最新 C# 语言版本 |
| `TreatWarningsAsErrors` | `true` | 警告即错误（零警告门禁） |
| `AnalysisLevel` | `latest-all` | 启用所有最新分析器规则 |
| `GenerateDocumentationFile` | `true` | 生成 XML 文档 |
| `EmbedAllSources` + `DebugType=embedded` | — | 源码嵌入 PDB |

### 1.3 AOT 硬约束

```xml
<IsAotCompatible>true</IsAotCompatible>
<IsTrimmable>true</IsTrimmable>
<VerifyReferenceAotCompatibility>true</VerifyReferenceAotCompatibility>
<JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>
```

EF Core / Kafka / RabbitMQ / MemoryPack 等不支持 AOT 的项目**显式覆盖为 `false`**，并在 ArchitectureBoundaryTests 中断言此覆盖。

### 1.4 零反射红线

以下 API 在生产代码中**零容忍**（ArchitectureBoundaryTests 通过源码扫描强制执行）：

- `MakeGenericType` — 用 DIM 桥接 + `typeof(T)` 编译时常量替代
- `Activator.CreateInstance` — 用显式 DI 注册替代
- `Assembly.GetTypes()` — 用源码生成器 `[ModuleInitializer]` 替代
- `Type.GetType(string)` — 用 `typeof(T)` 编译时常量替代

> **口径（2026-10-21 修订）**：以上是默认红线，不是绝对零反射。两处反射路径为
> **显式豁免**并有注释/测试锁定：① `Saga` 的子 Saga 分发（`MakeGenericMethod`/
> `MakeGenericType`，Native AOT 场景不使用子 Saga）；② `ISpecification.Compile()`
> 的表达式树编译（内存求值；AOT 场景改用 `ToExpression()`）。「零反射」的准确表述是
> 「默认零反射，反射路径必须标注」。

### 1.5 异步模式

- **`ValueTask` / `ValueTask<T>` 优先**于 `Task`，热路径零分配
- **`IsCompletedSuccessfully` 快速路径**：同步完成时直接 `.Result`，避免异步状态机分配
- **`ConfigureAwait(false)` 全层使用**（库代码 await 调用均显式该后缀——机械保证为 `SourceCodeGuardTests` 守卫 4（Roslyn 逐 await 表达式判定，MIG-008 下沉自原 G12 差值计数），NoWarn CA2007；不锚定裸数字计数：该计数随每次提交漂移，曾致 444/447 振荡，PD34 后口径去数字化）
- **禁止 `async void`**（机械保证为 `SourceCodeGuardTests` 守卫 3——方法/局部函数/显式 void 返回类型 lambda 三形态全覆盖，MIG-T2 下沉自原 G9 并补齐 lambda 形态）

### 1.6 null 校验

- 公共入口用 `ArgumentNullException.ThrowIfNull` / `ArgumentException.ThrowIfNullOrWhiteSpace`
- 内部调用链信任非 null，不重复检查
- NoWarn CA1062（公共 API null 验证），因为框架内部调用链已保证非 null

### 1.7 性能优先类型选择

| 场景 | 选择 | 原因 |
|------|------|------|
| 不可变字典 | `FrozenDictionary` | O(1) 查找，零 GC，AOT 安全 |
| 枚举器 | `ref struct` | 栈分配，零堆分配 |
| 编译时常量 | `static abstract` 接口成员 | AOT 安全，无反射 |
| 值对象 | `readonly record struct` | 栈分配，值相等性自动生成 |
| 后台轮询基类 | `PeriodicBackgroundProcessor` | 共享异常隔离 + 定时逻辑 |

### 1.8 NoWarn 抑制策略

每项 NoWarn 都有**逐条 Justification**（`Directory.Build.props` 第 11-38 行块注释）。不是「关掉警告」，是「已评估，有理由」。例如：

- `CA1031`（catch general exception）：后台处理器必须隔离任意异常保护批处理循环，每处带 `[SuppressMessage]` 具体理由
- `CA2007`（ConfigureAwait(false)）：库代码不绑定 SynchronizationContext，全层已显式 ConfigureAwait(false)
- `CS1591`（缺少 XML 文档）：仅针对 internal/private，公共 API 仍需文档

### 1.9 中央包管理

```xml
<ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
<CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
```

所有 NuGet 版本集中在 `Directory.Packages.props`，csproj 中不写版本号。

### 1.10 流式读（IStreamQuery / SSE，ADR-030）

**形态选择（二元性规则）**：单值响应用 `IQuery<T>`（经 Dispatcher），流式响应用 `IStreamQuery<TItem>`（不经 Dispatcher）。两者与 BCL 的 Task/IAsyncEnumerable 同构，一句话规则可治理。`IStreamQuery<TItem>` 刻意**不**继承 `IBaseRequest`——`QueryAsync` 因此无法接受流式查询，「禁止经 dispatcher 路由流式查询」由编译器强制而非用户纪律。

**入口规则（端点即作用域边界）**：流式查询的唯一入口是 `MapStreamQuery` 端点（GET 形态 `bindQuery` 绑定，浏览器原生 EventSource 兼容；POST 形态 JSON body，浏览器侧需 fetch 加 ReadableStream 手工解析）。handler 从 `HttpContext.RequestServices` 解析、枚举在端点方法执行期内完成，请求作用域天然覆盖全枚举期。**禁止把 `IAsyncEnumerable` 传出端点**：Dispatcher 的 per-request scope 随管道完成销毁（`Dispatcher.ExecutePipelineAsync` 的 using scope），枚举期触碰任何 scoped 依赖（仓储、DbContext、流结束追加 EventLog）即 `ObjectDisposedException`（ADR-030 背景，属运行期地雷）。

**注册**：`AddPalStreamQueryHandler<TQuery, TItem, THandler>`（AOT 安全，闭合泛型 DI）。同一 `(TQuery, TItem)` 注册两个不同 `THandler` 注册期快速失败（ITM-220 同族裁决：静默覆盖是配置错误）。不经 Dispatcher ⇒ 不注册 HandlerMarker、不走管道行为；验证由端点在 SSE 头写出前经 `PalValidatorRunner` 跑（与 `ValidationBehavior` 单一出处，含「IsValid=false 且 Errors 为空时构造占位条目」语义），失败 400 ProblemDetails 且状态码可回退。

**帧格式（D4 + Phase 2 收窄实施 + P1 性能轮）**：默认帧 data-only JSON（`data: {json}\n\n`，framing 经 `PipeWriter` span 直写零分配；序列化经 `StreamFrameSerializer` ThreadStatic 池化，稳态每项零堆分配，P1 实测 56B→0B/项，默认路径 framing 与序列化双零分配）。分型事件流两条路：`formatFrame` 委托产出完整帧文本（优先级最高），或 `eventSelector`/`idSelector` 选择器由框架富化帧（`event: {名}\nid: {id}\ndata: {json}\n\n`，缺项行省略，event/id 字符串 UTF-8 直写 span 零分配）。中途异常补 `event: error` 帧后结束——SSE 头已写出无法回退 500，消费方须同时处理截断。

**心跳与重连（Phase 2 收窄实施，2026-10-18）**：`keepAliveInterval`（默认 null 关闭）应对 agent 场景结构性静默间隙（首 token 等待、工具轮间隙）导致的中间设备空闲断连，心跳为注释帧 `:keepalive`（规范内客户端忽略，不计入 item 数）；心跳路径取消优先于心跳（挂起项落地后统一走 OCE 静默收尾）。`StreamResumeExtensions.GetLastEventId()` 读 EventSource 重连环的 `Last-Event-ID` 请求头，续传语义留应用层（框架不缓冲已产出项；实时生成走整轮重开，持久流回放的位置游标即天然事件 ID）。PipeWriter 零拷贝化、per-stream Channel 缓冲、dispatcher 流式管道、WebSocket 传输四项经用途评估收窄暂不建（触发条件未满足，记录在 ADR-030 分期节实施附记）。

**ct 纪律（D5）**：handler 契约必须响应 ct（`[EnumeratorCancellation]` 语义：`await foreach` 消费者传入的令牌优先于实现内部令牌，接口层无法携带该特性故以约定成文）；端点传 `HttpContext.RequestAborted`，客户端断开时取消传播进 handler 的 finally（停计费、释放 provider 连接）。取消按流截断静默收尾，不记 Error 级日志。

**审计模式（D6）**：响应内容审计由 handler 在流结束后追加 EventLog——框架不自动捕获载荷（隐私、体积、领域语义三样均属应用层）；框架只记机械生命周期（流开始/结束/item 数/错误，`IPalLogger<T>` 门面 + `IsEnabled` 门控 + `TimeProvider` 可注入，与 LoggingBehavior 语义对齐）。

**已知约束**：响应压缩中间件会缓冲事件流——端点与压缩交互需实测，必要时端点级禁用并记载中间件排序（随 ADR-030 已知约束进 usage.md）。

**部署层旋钮（框架外，需宿主侧按自身负载 A/B；框架 bench 不含网络，2026-10-18 收敛评估）**：①压缩中间件排除 `text/event-stream`（否则事件流被缓冲，破坏流式语义）；②代理/负载均衡空闲超时与 `keepAliveInterval` 对齐（nginx 默认 60s、部分云 LB 4 分钟上限，心跳取设备空闲超时的约三分之一）；③高并发流走 HTTP/2（EventSource 受 HTTP/1.1 每域 6 连接限制，POST+fetch 形态可享多路复用）；④并发流数上去后评估 Server GC（选型结论见 `deployment-performance.md` §1）。框架侧每请求可控成本已收敛到 8.2% CPU / 0 B 分配（`performance.md` 收敛读数节），优化重心在传输与部署层。

### 1.11 断线续跑（Detached Stream Run，ADR-031）

**何时用**：run 时长与用户耐心不匹配的场景（长 agent run、分钟级工具轮）。**不要用**在短请求或不需要重连的场景——它多一个进程内注册表与缓冲，`MapStreamQuery`（ADR-030）更简单。

**形态（单写者 + 单附着 + 有界环形缓冲）**：`AddDetachedStreamRuns` 注册选项与注册表；`MapDetachedStreamQuery` 启动并附着（GET 与 POST 双形态，响应头 `X-Run-Id`；POST 用于 prompt 类请求体超过 URL 长度的场景）；`MapStreamRunAttach` 重连附着（遵守 `Last-Event-ID`，先回放缓冲再转 live）；`MapStreamRunCancel` 幂等取消。缓冲按项计数（默认 1024），溢出丢最旧并发 `event: gap` 带最旧可用 index。

**遥测（与普通流式读同口径）**：注册表泵开启同一个 `Stream Query` Activity（tag 为查询/元素类型名），首个产出项记 `first-item` 事件（TTFT），终态计入 `paldd.stream.started/completed/failed/cancelled/items`（取消独立于失败）。注册表特有行为另计 `paldd.stream.attached`（成功附着数，含首次/重连/接管）与 `paldd.stream.gap`（gap 帧写出次数）。run 未附着时也计 started（产出由泵驱动，与客户端是否在看无关）。

**生命周期硬边界（三条都要配）**：`MaxRunDuration`（默认 10 分钟）、`MaxItems`（默认 10 万）、`DetachGrace`（默认 5 分钟无附着即取消——「不白烧 token」的落点）。取消用 run 自有 CTS，**不用** `RequestAborted`：连接断开只 detach，handler 的 finally 与审计照常完成。

**作用域所有权（强制）**：run 活过请求作用域，handler 必须从 run 自有 `IServiceScope` 解析（框架已在 `Register` 内完成）；run 终态时释放该 scope。**禁止**把请求作用域的 scoped 实例传进 run。

**调用方所有权（可选，`RunOwnerSelector`）**：默认只按 runId 做存在性检查。多租户或需绑定用户的部署在 `DetachedStreamOptions.RunOwnerSelector`（`Func<HttpContext, string?>`，通常取 `ctx.User` 的 claim）里声明提取方式；run 创建时固化 owner，附着与取消的 owner 不等时答 404（不区分 403，避免用状态码枚举 runId）。未配置时保持原行为（任何持有 runId 的调用方可附着），这是**应用层职责**，框架不引入身份抽象。

**与相邻组件的分工（别混）**：run 注册表 = 传输层会话状态，进程内可丢（重启即丢进行中 run）；完成态审计与回放走 `IEventLog`（`samples/PalDDD.AgentSample` 示范 `Last-Event-ID` 即 `fromVersion`）；run 内部业务编排走 Saga；对外发布走 Outbox；工具副作用去重走 `IdempotencyProcessor`。本机制**不是** EventBus（单写者单附着、无订阅模型、无跨请求投递保证）。

**客户端约束**：断线用取消请求（abort 连接）而非 `HttpResponseMessage.Dispose()`——后者在 SSE 流未读完时会同步等连接关闭，与仍在写的服务端互相等待；重连用新连接（连接池在 abort 后可能进入异常态）；终态收尾帧（`done`/`cancelled`）不带 id，按 id 解析时须过滤。

### 1.12 重试执行器（RetryExecutor，Transactions）

**何时用**：应用层调用 HTTP、LLM、第三方服务需要指数退避重试，且不需要跨进程恢复。复用 `IRetryBackoffPolicy`（与 Outbox/Saga 同一套策略实现），零新依赖，AOT 安全。

**语义**：总尝试 `MaxRetries + 1`；调用方 `CancellationToken` 取消后立即传播且不计入重试；委托自身超时抛出的 OCE（ct 未取消）按普通失败处理可重试；耗尽原样重抛最后一次异常（不包装）；退避策略自身抛异常降级 1 秒后继续。`TimeProvider` 可注入，测试用 `PalDDD.Testing.FakeTimeProvider`。

**与持久化重试的分界（强制）**：`RetryExecutor` 在进程内重试，进程退出即丢。需要跨重启保证的业务消息走 Outbox（`MaxRetryCount` + `RetryBackoffPolicy` 落库）；步骤级编排走 Saga。**禁止**用本执行器替代 Outbox/Saga 的可靠性承诺。

---

## 2. 注释规范

### 2.1 文件头双分隔线模式

**强分隔（`═══` 双线）** — 用于核心/复杂文件：

```csharp
// ═══════════════════════════════════════════════════════════════
// 👑 Entity（实体）— DDD 核心抽象
// ═══════════════════════════════════════════════════════════════
//
// 💡 设计原则 / 怎么做 / 为什么：
//   ｜ <要点1>
//   ｜ <要点2>
// ═══════════════════════════════════════════════════════════════
```

**轻分隔（`───` 单线）** — 用于常规文件：

```csharp
// ─────────────────────────────────────────────────────────────
// 📤 OutboxPublisher — 租约模式 + 重试 + 死信的 Outbox 发布
// ─────────────────────────────────────────────────────────────
```

### 2.2 Emoji 语义化头标

| Emoji | 含义 | 示例 |
|:-----:|------|------|
| 👑 | 领域核心 | Entity, AggregateRoot, ValueObject |
| 📬 | 事件 | DomainEvent, EventLog |
| 📤 | 发布 | OutboxProcessor, MessageBroker |
| 📥 | 消费 | InboxProcessor |
| 🔄 | 编排 | Saga, MessageEvolutionPipeline |
| ⚙️ | 配置 | TransactionOptions |
| 🏷️ | 属性 | Attributes.cs |
| 🎯 | 路由 | Dispatcher |
| 🏗️ | DI | ServiceRegistration |
| ⏰ | 超时 | SagaTimeoutDetector |
| 📐 | 抽象 | IUnitOfWork, ISpecification |
| 🔬 | 测试 | *Tests.cs |
| 📦 | 序列化 | JsonMessageSerializer |
| 🧪 | 内存实现 | InMemoryEventLog |

### 2.3 💡 段落式注释三模式

**模式 1：设计原则（文件头 `｜` 缩进）**

```csharp
// 💡 Saga 是什么？
//   ｜ 一个跨多个步骤的业务流程编排器...
//   ｜
// 💡 步骤查找用 Dictionary 而非 List.Find：
//   ｜ List.Find 是 O(n)...Dictionary 是 O(1)...
```

**模式 2：通俗解释（XML doc `<para>`）**

```csharp
/// <summary>
/// 💡 通俗解释 —— 什么是值对象？
/// <para>值对象是没有独立身份的对象，它的"值"就是它的身份。</para>
/// </para>
/// </summary>
```

**模式 3：关键设计（单句 `<para>`）**

```csharp
/// <para>💡 性能优化：O(1) 追加，零堆分配。用 _tail 指针避免遍历。</para>
```

### 2.4 辅助标记

| 标记 | 用途 |
|------|------|
| 📐 设计决策 | 多点论证（如 DomainEvent.TimeProvider 为何 internal） |
| 📁 文件拆分 | 标注拆分关系（如 Saga 拆为 6 个文件） |
| ⚡ 性能提示 | 关键路径性能说明 |
| ⚠️ 约束/警告 | 运行时校验或限制说明 |

### 2.5 XML doc 语言策略

- **中文 summary 为主**：领域概念、设计决策、通俗解释
- **英文用于技术接口**：方法签名描述、参数说明（如 `IUnitOfWork.BeginTransactionAsync`）
- 公共 API 强制 `<summary>`（CS1591 仅抑制 internal/private）
- 使用 `<para>` + `<br/>` 多段、`<see cref="..."/>` 交叉引用、`<inheritdoc/>` 实现接口时

### 2.6 `[SuppressMessage]` 规范

一律带 `Justification` 英文说明抑制理由：

```csharp
[SuppressMessage("Design", "CA1031:Do not catch general exception types",
    Justification = "Outbox batch processor must isolate any exception to protect the polling loop.")]
```

---

## 3. 命名规范

### 3.1 项目命名

`PalDDD.<能力>.<技术适配>` 层级递进：

```
PalDDD.Core                    ← 领域能力
PalDDD.Transactions            ← 事务能力（抽象）
PalDDD.Dapper                  ← Dapper 适配（事务+事件日志+投影+仓储）
PalDDD.Dapper.PostgreSql       ← PostgreSQL 方言扩展
```

### 3.2 类型修饰符策略

| 类型 | 修饰符 | 用途 | 示例 |
|------|--------|------|------|
| 具体实现类 | `sealed class` | 默认，禁止继承 | `Dispatcher`, `OutboxProcessor` |
| 基类 | `abstract class` | 共享逻辑 | `Entity`, `Saga<TState>` |
| 值/数据载体 | `sealed record` | 不可变数据 | `EventAuditMetadata`, `IdempotencyPolicy` |
| 值对象 | `readonly record struct` | 栈分配值语义 | `ValueObject<T>`, `Deleted` |
| 工具/扩展 | `static class` | 无状态 | `PalActivitySource`, `Spec<T>` |
| 枚举 | `enum` | 有限状态 | `SagaStatus`, `CompensationPolicy` |

### 3.3 接口命名

- **`I*` 前缀**，按能力/角色命名（不按实现）
- **框架自有用 `IPal*` 前缀**（区分标准库抽象）：`IPalIdentity<TKey>`、`IPalValidator<T>`、`IPalOutboxStore`、`IPalLogger`、`IPalIdGenerator`
- 标准抽象用 `I*`：`IUnitOfWork`、`IMessageBroker`、`ISpecification<T>`

### 3.4 特定后缀

| 后缀 | 用途 | 示例 |
|------|------|------|
| `*Exception` | 异常（`sealed class`） | `HandlerNotFoundException`, `EventStreamConcurrencyException` |
| `*Options` | 配置选项（`sealed class`） | `OutboxOptions`, `SagaProcessorOptions` |
| `*Extensions` | 扩展方法类 | `ServiceCollectionExtensions`, `UnitOfWorkExtensions` |
| `*Tests` | 测试类 | `SagaTests`, `SpecificationTests` |
| `*Base` | 抽象基类 | `MessageBrokerBase`, `PeriodicBackgroundProcessor` |

### 3.5 DI 扩展方法命名

- 统一 `AddPal*` 前缀 + `this IServiceCollection`
- 入口聚合：`AddPalDDD()`、`AddPalCoreStack()`、`AddPalFullStack()`
- Handler 显式注册：`AddPalCommandHandler<TCmd,TResp,THandler>()`
- 能力注册：`AddPalOutbox()`、`AddPalInbox()`、`AddPalSaga<TState,TOrchestrator>()`
- 数据源：`AddPalNpgsqlDataSource()`、`AddPalMySqlDataSource()`、`AddPalSqlite()`
- 注册策略：`TryAddSingleton` / `TryAddScoped` 优先（避免覆盖）

### 3.6 测试方法命名

`Method_Scenario` 下划线格式（≥1 个下划线），推荐在有多场景/多结果时使用多段：

```
Method_Scenario                        → 简单场景
Method_Scenario_ExpectedResult         → 多场景/多结果
AppendAsync_WithStaleExpectedVersion_ThrowsConcurrencyException
Serialize_NullMessage_ThrowsArgumentNullException
```

此约定已由 `ArchitectureBoundaryTests.TestMethods_MustFollowUnderscorePattern` 强制执行
（ITM-645 诚实改名：原名 `...TripleUnderscorePattern` 与实断言"≥1 个下划线"不符）。

### 3.7 文档文件命名

| 文档类型 | 命名格式 | 示例 |
|----------|---------|------|
| **ADR** | `{nnn}-{slug}.md` | `001-outbox-batch-publish.md` |
| **核心文档** | 单英文词 kebab-case | `architecture.md`, `conventions.md`, `tutorial.md` |
| **Trellis spec** | kebab-case | `error-handling.md`, `logging-guidelines.md` |

规则：
- ADR：编号从 001 三位零填充，slug 用英文 kebab-case
- 核心文档：无日期（持续维护文档），全小写英文
- **审计产出**（`docs/review/`）的命名规范见 `docs/review/NAMING.md`——格式 `{type}-{date}[-v{n}].md`
- 禁止：主观形容词（final/definitive/ultimate）、工具名混入（serena-）、中文、大写、空格

---

## 4. 工程规范

### 4.1 目录结构

```
Pal.DDD/
├── .editorconfig              # IDE 样式策略
├── Directory.Build.props      # 全局编译配置
├── Directory.Packages.props   # 中央包管理（CPM）
├── global.json                # SDK 版本锁定
├── PalDDD.slnx                # 解决方案（按层分 Folder）
├── src/                       # 38 个源项目，Clean Architecture 分层
│   ├── PalDDD.Core/           # 领域层
│   ├── PalDDD.Serialization/  # 应用抽象层
│   ├── PalDDD.CQRS/           # 应用核心层
│   ├── PalDDD.Dapper/            # Dapper 基础设施层（事务+事件日志+投影+仓储）
│   ├── PalDDD.*.EFCore/       # EF Core 基础设施层
│   └── PalDDD.Prompts/        # AI 提示模板
├── test/                      # 16 个测试项目（1:1 映射 src，不含共享基础设施 PalDDD.Testing）
├── bench/                     # BenchmarkDotNet 基准
├── samples/                   # AotSample / ECommerce / MinimalApi / PalOrmSample 示例（PalOrmSample 为 CI AOT publish 验证载体）
└── docs/                      # 架构 / 使用 / 教程 / ADR / 评审
```

### 4.2 解决方案分层

`PalDDD.slnx` 用 `<Folder>` 显式表达 Clean Architecture 分层：

```
/src/Domain/            ← Core + Analyzers + SourceGen
/src/App-Abstractions/  ← Serialization + Serialization.Evolution + Messaging + Compression + Compression.Native
/src/App-Core/          ← CQRS + EventLog + Transactions + Idempotency + Projections + Projections.EventLog + Repository.EFCore
/src/Infra-Dapper/      ← Dapper 适配器（+ MySql/PostgreSql/Sqlite 方言子 Folder）
/src/Infra-EFCore/      ← EF Core 适配器（Transactions/EventLog/Idempotency/Projections 五包）
/src/Infra-PalORM/      ← PalORM 适配器（+ MySql/PostgreSql/Sqlite 方言子 Folder，ADR-020 第三栈）
/src/Infra-Serialization/ ← MemoryPack 序列化实现
/src/Infra-Messaging/   ← Kafka + RabbitMQ 代理适配器
/src/Hosting/           ← DI + AspNetCore
/src/Metapackages/      ← PalDDD.Aot（路线 A）+ Base + Extension 元包 + PalDDD.Prompts
```

### 4.3 文件命名

| 规则 | 示例 |
|------|------|
| **主类型或主抽象名 = 文件名** | `Entity.cs` → `class Entity`；`Dispatcher.cs` → `class Dispatcher` |
| **关系紧密的小类型可聚合** | `TransactionOptions.cs` 含 `OutboxOptions` + `InboxOptions` + `SagaProcessorOptions` |
| **接口 + DIM 桥接可同文件** | `CommandHandler.cs` 含 `ICommandHandler<T,R>` + `ICommand<T>` + DIM 桥接 |
| **同类标记属性可聚合** | `Attributes.cs` 含 `GenerateIdAttribute` + `GenerateMessageAttribute` + `BoundedContextAttribute` |
| **DI 注册** | 每包一个 `ServiceCollectionExtensions.cs`（或带适配前缀，见 §4.5） |
| **扩展方法类** | `*Extensions` 后缀用于任何扩展方法类（不限 IServiceCollection） |
| **禁止** | 空文件、仅含单个 `using` 的文件、`Helpers`/`Utils`/`Common`/`Manager` 等模糊词 |

**合规状态**（2026-12-16 D1/D2 投影游标轮复验）：276 源文件·38 项目·0 违规（2026-12-16 新增 `Projections.EFCore/ProjectionCheckpointCursor.cs` 一个源文件（275→276）；2026-12-15 评审修复轮复验：275 个源文件·38 项目·0 违规（2026-12-15 新增 `Projections.EFCore/ProjectionCheckpointEpoch.cs` 一个源文件（274→275）；此前 2026-12-14 T3-09/T3-10 元包与矩阵门禁轮复验：274 个源文件·38 项目·0 违规（2026-12-14 新增 `PalDDD.Aot` 元包项目（37→38，无源码）；此前 2026-12-14 T3-05 MemoryPack 注册表轮复验为 274 个源文件、37 项目（新增 `Serialization.MemoryPack/MemoryPackMessageCodecRegistry.cs` 一个源文件（273→274）；此前 2026-12-14 T3-01/T3-02 Saga AOT 改造轮复验为 273（新增 `Saga/IChildSagaRuntime.cs` 与 `Saga/NullInvalidationFence.cs`，删除 `Saga/SagaChildDispatch.cs`，净 +1（272→273）；2026-12-13 T2-07 健康检查去重轮复验为 272（新增 `PalDDD.Shared/HealthCheckNameDeduplication.cs` 与 `PalDDD.Shared/OutboxHealthProbe.cs` 两个源文件（270→272）；2026-12-13 T2-01 水位轮复验为 270（新增 `EventLog.EFCore/EventLogWatermark.cs` 一个源文件（269→270）；2026-12-12 阶段 0 止血轮复验为 269（2026-12-12 新增 `Core/CommitOutcomeUnknownException.cs` 一个源文件（268→269）（2026-11-26 性能轮新增 `PalDDD.Projections/ProjectionLeaseRenewalScheduler.cs` 一个源文件（267→268）；沿革：2026-11-23 特性挖掘轮复验后为 267（2026-11-23 性能轮新增 `PalDDD.PalORM.PostgreSql/PalOrmPostgreSqlOutboxNotifier.cs` 一个源文件（266→267）；2026-11-23 日志零分配轮新增 `PalDDD.Core/Logging/PalLogHandlers.cs` 一个源文件（265→266）；2026-11-07 批 G 新增 `Saga/SagaStepDescriptor.cs` 一个源文件（264→265）；2026-11-07 批 A 新增 `Messaging/DeferredAckRegistry.cs` 一个源文件（263→264）；2026-11-04 公共 API 缺口 C 批复验（当时 263 个源文件、37 项目·0 违规）（2026-11-04 批次 C 新增 `StatusFilterGuard.cs` 一个源文件（262→263）；2026-11-04 批次 B 新增 `Saga/SagaStatusGuard.cs` 一个源文件（261→262）；2026-11-04 批次 A：37 项目·0 违规（新增 `Messaging/MessageAck.cs` 一个源文件（260→261）；2026-11-04 管道超时行为轮：37 项目·0 违规（2026-11-04 新增 `CQRS/TimeoutBehavior.cs` 一个源文件（259→260）；2026-11-01 B 级缝隙补齐轮复验（2026-10-27 v5.0 发版轮兑现移除承诺：删 `Models/VersionProbeRow.cs` 与 `Transactions.EFCore/SqlServerOutboxDbContext.cs`（259→257），同轮 ISagaManager 公开化新增 `Saga/SagaChildDispatch.cs`（257→258）；2026-10-22 性能轮新增 `OutboxWakeUpSignal` 一个源文件（258→259）；2026-10-22 R14 审计优化轮新增 `IMessageBrokerHealth`、`ProjectionReplayResult` 两个源文件（256→258）；2026-10-21 R7：`PalLogger` 迁入 Core 并新增单一定义点 `PalLoggerRegistration`，净 +1（255→256）；本轮净 +3：新增可选的 `PalDDD.Hosting.AspNetCore.OutboxHealth` 两文件；`VersionProbeRow` 以 `[Obsolete]` 回归一个 Minor 兼容窗口；`GeneratorSymbols` 为此前 `GeneratorSharedHelpers` 的合规改名，不增计数；2026-10-21 双评审修复轮新增 `DomainEventOutboxBridge`、`PostgreSqlDataSourceRegistration` 并删除 0 引用的 `VersionProbeRow`；2026-10-21 批量消费轮新增 `MessageBatchPump`、`InboxBatchConsumer` 两个源文件；同轮此前新增 `EventLogBinaryRow` 一个源文件；2026-10-20 数据面续轮新增 3 个源文件：RetentionSql、PalOrmRetentionStore、EfCoreRetentionStore；数据面轮新增 5 个源文件：Retention 四件 + DapperRetentionStore；2026-10-19 ADR-032 双栈 FTS5/JSON1 新增 10 个源文件：共享核心 3、Dapper 公开类型 2、PalORM 公开类型与门面 5；2026-10-21 契约盘点修复轮新增 `DapperConnectionGuard` 一个源文件（253→254）；2026-10-21 后续项轮新增 `EfCoreDialectGuard` 一个源文件（254→255）；2026-11-01 B 级缝隙补齐新增 `Retry/RetryExecutor.cs` 一个源文件（258→259）；此前 227 文件）。子目录例外见 §4.7（11 个已注册）。

### 4.4 csproj 极简

csproj 只写 `<Project Sdk>` + `<PackageReference Include="..." />`（无 Version）+ `<ProjectReference>`。所有公共属性由 `Directory.Build.props` 继承。

### 4.5 DI 注册文件命名（严格）

| 规则 | 示例 |
|------|------|
| 项目仅一个 DI 注册类 → `ServiceCollectionExtensions.cs` | `PalDDD.Transactions/ServiceCollectionExtensions.cs` |
| 技术适配前缀 → `<Adapter>ServiceCollectionExtensions.cs` | `PalDDD.Dapper.PostgreSql/PostgreSqlServiceCollectionExtensions.cs` |
| 数据库方言前缀 → `<Dialect>ServiceCollectionExtensions.cs` | `PalDDD.Dapper.MySql/MySqlServiceCollectionExtensions.cs` |
| 所有 DI 方法统一 `AddPal*` 前缀 | `AddPalOutbox()` |

**违反后果**：命名守护（ArchitectureBoundaryTests `DependencyInjectionMethods_MustStartWithAddPalPrefix`）已在 CI 中强制执行。

### 4.6 AssemblyInfo.cs 与 GlobalUsings.cs（已废弃）

`InternalsVisibleTo` 已移入 csproj `<InternalsVisibleTo Include="..."/>` 项。
`global using` 别名已移入 csproj `<Using Include="..." Alias="..."/>` 项。

**禁止在 `src/` 中新建 `AssemblyInfo.cs` 或 `GlobalUsings.cs`**。此项无机械守护（gate-check 与 ArchitectureBoundaryTests 均未覆盖——boundary 测试仅在文档引用扫描中把 AssemblyInfo.cs 列为跳过对象），由评审拦截。

### 4.7 项目内子目录规范

| 规则 | 详情 |
|------|------|
| **默认扁平** | 所有 `.cs` 文件在项目根目录。31/38 项目遵循（6 个项目有已注册子目录，PalDDD.Aot 为无源码元包）。 |
| **例外 1** | `AspNetCore/`（PalDDD.Hosting.AspNetCore）— 中间件/端点映射（`RequestDelegate`/`IApplicationBuilder` 类型域与纯 DI 注册分离） |
| **例外 2** | `.pal/prompts/`（PalDDD.Prompts）— AI 提示模板（9 个 `.prompt.md` 文件），非源码文件 |
| **例外 3** | `Identity/`·`Logging/`（PalDDD.Core）— ID 生成与日志抽象子域 |
| **例外 4** | `Logging/`（PalDDD.DependencyInjection）— PalLogger 适配 |
| **例外 5** | `Converters/`·`Models/`·`Stores/`（PalDDD.PalORM）— 转换器/Row DTO/六 Store |
| **例外 6** | `Saga/`·`Outbox/`·`Inbox/`（PalDDD.Transactions，2026-08-26 组织重组零破坏拆分，命名空间不变）— 18+5+3 文件 |
| **禁止** | `Properties/`·`Services/`·`Helpers/`·`Utils/` 等子目录。新增子目录须在本表注册 |

**合规状态**：38 项目 11 个例外目录（均为已注册）。0 违规。

### 4.8 项目结构自检清单

每次新增文件时，自动回答以下问题：

```
□ 文件名是否等于主类型名？（§4.3）
□ DI 注册是否在 ServiceCollectionExtensions.cs 中？（§4.5）
□ 是否放在了正确的项目目录中？（§4.1·Clean Architecture 分层）
□ 是否避免了创建不必要的子目录？（§4.7）
□ 是否避免了新建 AssemblyInfo.cs / GlobalUsings.cs？（§4.6）
□ csproj 是否极简（仅 PackageReference/ProjectReference）？（§4.4）
```

此清单无机械守护（原 gate-check G2/G3 判定已随 MIG 下沉/删除），由评审拦截。

### 4.9 逐类型文件创建决策矩阵（强制·约定大于配置）

**原则**：开发者不需要决定文件放在哪、叫什么名字。约定已经替你做完了所有决策。本表是唯一允许的文件创建方式。

**新增任何 `.cs` 文件前，必须在本表找到匹配行。找不到 = 框架设计不支持该类型 = 禁止创建。**

| 你要新建什么 | 放在哪个项目 | 叫什么文件名 | 在哪个目录 |
|------------|------------|------------|-----------|
| **领域实体** | `PalDDD.Core` | `{EntityName}.cs` | 项目根目录 |
| **聚合根** | `PalDDD.Core` | `{AggregateName}.cs` | 项目根目录 |
| **值对象** | `PalDDD.Core` | `{ValueName}.cs` | 项目根目录 |
| **领域事件** | `PalDDD.Core` | `{EventName}.cs` | 项目根目录 |
| **领域接口**(IDomainService等) | `PalDDD.Core` | `I{Name}.cs` | 项目根目录 |
| **规约(Specification)** | `PalDDD.Core` | `{Name}Spec.cs` | 项目根目录 |
| **框架标记属性** | `PalDDD.Core` | `Attributes.cs`（追加到已有文件） | 项目根目录 |
| **命令/查询接口** | `PalDDD.CQRS` | `IRequest.cs`（追加）或 `{Name}.cs` | 项目根目录 |
| **命令处理器** | `PalDDD.CQRS` | `{Name}Handler.cs` | 项目根目录 |
| **查询处理器** | `PalDDD.CQRS` | `{Name}Handler.cs` | 项目根目录 |
| **管道行为** | `PalDDD.CQRS` | `PipelineBehaviors.cs`（追加） | 项目根目录 |
| **CQRS 异常** | `PalDDD.CQRS` | `{Name}Exception.cs` | 项目根目录 |
| **序列化接口/契约** | `PalDDD.Serialization` | `I{Name}.cs` 或 `{Name}.cs` | 项目根目录 |
| **序列化实现(JSON)** | `PalDDD.Serialization` | `Json{Name}.cs` | 项目根目录 |
| **序列化实现(MemoryPack)** | `PalDDD.Serialization.MemoryPack` | `MemoryPack{Name}.cs` | 项目根目录 |
| **消息演化/升级** | `PalDDD.Serialization.Evolution` | `Message{Name}.cs` 或 `{Name}.cs` | 项目根目录 |
| **消息 Broker 抽象** | `PalDDD.Messaging` | `Message{Name}.cs` 或 `I{Name}.cs` | 项目根目录 |
| **事件处理器接口** | `PalDDD.Messaging` | `EventHandler.cs`（追加） | 项目根目录 |
| **Kafka 实现** | `PalDDD.Messaging.Kafka` | `KafkaBroker.cs`（追加） | 项目根目录 |
| **RabbitMQ 实现** | `PalDDD.Messaging.RabbitMQ` | `RabbitMqBroker.cs`（追加） | 项目根目录 |
| **Outbox 抽象** | `PalDDD.Transactions` | `Outbox{Name}.cs` | `Outbox/` 子目录 |
| **Inbox 抽象** | `PalDDD.Transactions` | `Inbox{Name}.cs` | `Inbox/` 子目录 |
| **Saga 组件** | `PalDDD.Transactions` | `Saga{Name}.cs` | `Saga/` 子目录 |
| **后台处理器** | `PalDDD.Transactions` | `OutboxProcessor.cs`·`InboxProcessor.cs`·`SagaProcessor.cs`（入对应子目录）或 `PeriodicBackgroundProcessor.cs`（留根） | 见左 |
| **重试/退避策略** | `PalDDD.Transactions` | `RetryBackoffPolicy.cs`（追加）或 `{Name}Policy.cs` | 项目根目录 |
| **事务配置** | `PalDDD.Transactions` | `TransactionOptions.cs`（追加） | 项目根目录 |
| **Dapper 存储实现** | `PalDDD.Dapper` | `Dapper{Name}Store.cs` | 项目根目录 |
| **Dapper SQL 模板** | `PalDDD.Dapper` | `SqlTemplates.cs`（追加） | 项目根目录 |
| **EF Core 存储实现** | `PalDDD.Transactions.EFCore` | `{Name}DbContext.cs` | 项目根目录 |
| **PostgreSQL 方言** | `PalDDD.Dapper.PostgreSql` | `PostgreSql{Name}.cs` | 项目根目录 |
| **MySQL 方言** | `PalDDD.Dapper.MySql` | `MySql{Name}.cs` | 项目根目录 |
| **SQLite 方言** | `PalDDD.Dapper.Sqlite` | `Sqlite{Name}.cs` | 项目根目录 |
| **投影抽象** | `PalDDD.Projections` | `Projection{Name}.cs` 或 `I{Name}.cs` | 项目根目录 |
| **投影存储实现** | `PalDDD.Projections.{EFCore/Dapper}` | `{Name}DbContext.cs` 或 `Dapper{Name}.cs` | 项目根目录 |
| **幂等抽象** | `PalDDD.Idempotency` | `Idempotency{Name}.cs` | 项目根目录 |
| **幂等存储实现** | `PalDDD.Idempotency.EFCore` | `IdempotencyDbContext.cs`（追加） | 项目根目录 |
| **事件日志抽象** | `PalDDD.EventLog` | `Event{Name}.cs` 或 `IEventLog.cs`（追加） | 项目根目录 |
| **事件日志存储(Dapper)** | `PalDDD.Dapper` | `DapperEventLog.cs` 等 | 项目根目录 |
| **事件日志存储(EFCore)** | `PalDDD.EventLog.EFCore` | `EventLogDbContext.cs`（追加） | 项目根目录 |
| **ASP.NET 中间件** | `PalDDD.Hosting.AspNetCore` | `ExceptionMiddleware.cs`（追加） | `AspNetCore/` 子目录 |
| **ASP.NET 端点** | `PalDDD.Hosting.AspNetCore` | `EndpointExtensions.cs`（追加） | `AspNetCore/` 子目录 |
| **DI 注册入口** | 对应项目的 `ServiceCollectionExtensions.cs` | `ServiceCollectionExtensions.cs` 或 `{Adapter}ServiceCollectionExtensions.cs` | 项目根目录 |
| **Roslyn 分析器** | `PalDDD.Analyzers` | `StrategicDddAnalyzer.cs`（追加） | 项目根目录 |
| **源码生成器** | `PalDDD.Core.SourceGen` | `{Name}Generator.cs` | 项目根目录 |
| **日志接口** | `PalDDD.Core` | `IPalLogger.cs` | `Logging/` 子目录 |
| **ID 生成器接口** | `PalDDD.Core` | `IPalIdGenerator.cs` | `Identity/` 子目录 |
| **压缩器接口** | `PalDDD.Compression` | `ICompressor.cs` | 项目根目录 |
| **压缩提供器接口** | `PalDDD.Compression` | `ICompressionProvider.cs` | 项目根目录 |
| **压缩算法/级别枚举** | `PalDDD.Compression` | `CompressionAlgorithm.cs` / `CompressionLevel.cs` | 项目根目录 |
| **压缩器实现（托管）** | `PalDDD.Compression` | `SystemCompressor.cs`（追加） | 项目根目录 |
| **压缩器实现（原生）** | `PalDDD.Compression.Native` | `NativeCompressors.cs`（追加） | 项目根目录 |
| **压缩 DI 注册** | `PalDDD.Compression` | `CompressionServiceCollectionExtensions.cs` | 项目根目录 |
| **原生压缩 DI 注册** | `PalDDD.Compression.Native` | `NativeCompressionServiceCollectionExtensions.cs` | 项目根目录 |

**若表中找不到匹配行**：说明该类型不在框架设计范围内。在 `docs/decisions/` 新建 ADR 论证必要性后，方可追加新行。

### 4.10 禁止创建的文件类型（约定大于配置·零例外）

以下文件/目录类型在框架中**不存在**，也**不允许被创建**。不是"不推荐"——是"不存在于框架设计中"：

| 禁止创建 | 原因 | 如果确实需要 |
|---------|------|------------|
| `IRepository<T>.cs` | 通用仓储抽象——`DbContext` 就是 UoW+Repository | 不需要。架构测试会阻断 |
| `IUpcaster.cs` | 消息升级标记接口——框架使用执行链而非标记 | 不需要。架构测试会阻断 |
| `EventBus.cs` | 进程内事件总线——框架使用 Outbox 模式 | 不需要。架构测试会阻断 |
| `[Transaction].cs` | 事务 Attribute——事务由 `IUnitOfWork` 显式管理 | 不需要 |
| `Helpers/` 或 `Utils/` 目录 | 模糊词——所有代码必须有明确的 DDD 归属 | 把代码放入正确的业务项目 |
| `Models/` 目录 | MVC 思维——DDD 中模型分实体/值对象/聚合根 | 按 DDD 类型放入对应项目 |
| `Services/` 目录 | 模糊词——应用服务 = CQRS Handler | 放入 CQRS 项目 |
| `*Manager.cs` | 模糊词——DDD 中无 Manager 概念 | 改为聚合根或领域服务 |
| `AssemblyInfo.cs` | 已废弃——内容已移入 csproj | 直接编辑 csproj |
| `GlobalUsings.cs` | 已废弃——内容已移入 csproj | 直接编辑项目根 csproj |
| `Properties/` 子目录 | 已废弃 | 文件放项目根目录 |

## 5. 测试规范

<!-- P3 修复（系统元审计 S7）：§5 父标题缺失——目录声明 5. 测试规范但正文 5.1-5.7 悬挂在 §4 之下，
     engine/gate 声称的"14 章"结构破缺。 -->

### 5.1 项目命名

- 单元测试：`PalDDD.<能力>.Tests`（与 src 1:1 映射）
- 集成测试：`PalDDD.<能力>.Integration.Tests`（需 Docker/Testcontainers）
- 共享基础设施：`PalDDD.Testing`（非测试项目，提供 `FakeTimeProvider` 等）

### 5.2 测试类组织

**按行为主题切分**，非严格一被测类一测试类。一个文件可含多个测试类：

```csharp
// SagaTests.cs 含 8 个测试类
public sealed class SagaNormalTransitionTests { ... }
public sealed class SagaRetryAndCompensationTests { ... }
public sealed class SagaTimeoutTests { ... }
public sealed class SagaKeyValidationTests { ... }
```

### 5.3 测试方法命名

`Method_Scenario[_ExpectedResult]` 下划线分段（见 3.6），至少 1 个下划线分隔，推荐三段。

### 5.4 测试设置模式

**不使用 xUnit 构造函数或 `IClassFixture`**，采用轻量模式：

- **静态工厂方法**：`private static MemoryPackMessageSerializer CreateSerializer()`
- **直接 new**：`var saga = new TestSaga();`
- **派生类突破 protected**：`TestSaga : Saga<TestSagaState>`，封装 `PublicWhen()`

### 5.5 InMemory 实现规范

- **生产级实现**：带真实并发语义（`Lock` + 租约模式），非简化 mock
- **放在 src 不放 test**：与接口共置，可被 samples/benchmarks 复用
- **TimeProvider 注入**：构造函数接受可选 `TimeProvider?`，测试可注入 `FakeTimeProvider`

### 5.6 PalDDD.Testing 共享基础设施

| 工具 | 用途 |
|------|------|
| `FakeTimeProvider` | 可控时间 + 计时器快进 |
| `RecordingActivityListener` | OTel Activity 录制（并行隔离） |
| `RecordingMeterListener` | OTel Meter 录制 |
| `FixedOptionsMonitor<T>` | 固定值 IOptionsMonitor |

### 5.7 架构边界测试

`ArchitectureBoundaryTests.cs`（39 个测试方法 / 107 断言点）将 ADR 和 Clean Architecture 落地为可执行断言：

- 项目引用禁令矩阵（`[Theory]` + InlineData）
- 源码内容关键字禁令（扫描 `.cs`，过滤注释行）
- 设计决策守护（如 `RepositoryLayer_DoesNotExposeGenericRepositoryAbstraction` 断言 `RepositoryBase.cs` 不存在且 `IUnitOfWork.cs` 不含 `IRepository<`）
- 配置守护（断言 AOT 属性值）
- 测试自身质量守护（断言每个 BackgroundService 有对应 *Tests.cs）

---

## 6. 文档规范

### 6.1 README.md 结构

1. 标题 + badge（.NET/AOT/Tests/Warnings/DDD）
2. 核心理念表（7 条原则）
3. 项目结构（ASCII 树 + 分层编号）
4. 快速开始（5 步代码示例）
5. 性能数据（表格 + 1M 迭代）
6. 质量指标（emoji 块）
7. 文档索引表

### 6.2 ADR 模板

文件名 `NNN-kebab-case-topic.md`，统一结构：

```markdown
# ADR NNN：<中文标题>

> 状态：提案 | 已采纳
> 日期：YYYY-MM-DD

### 背景
### 方案       ← 方案 A/B/C 各列优缺点
### 决策       ← 粗体一句话结论 + 编号理由
### 后果       ← 正面 / 负面 / 风险 三段
### 替代方案（已评估并拒绝）
```

### 6.3 文档更新流程

代码变更时，以下文档必须同步更新：

| 变更类型 | 必须同步的文档 |
|---------|--------------|
| 公共 API 签名变更 | `README.md`·`docs/usage.md`·`docs/tutorial.md` |
| 新增/删除项目 | `README.md`·`docs/architecture.md`·`docs/release.md` §2 包清单·`PalDDD.slnx` 分层描述 |
| AOT 配置变更 | `docs/aot.md`·`docs/pitfalls.md` §3 AOT 陷阱 |
| 性能契约变更 | `docs/performance.md`·`docs/conventions.md` §12·`docs/testing.md` §3.2 性能基准矩阵 |
| 验证命令变更 | `docs/development.md`·`docs/testing.md` §10 提交前必检清单·`docs/release.md` §4 发布前验证清单 |
| 新增测试约定 | `docs/conventions.md` §5·`docs/testing.md` |
| 新增/修改包发布范围 | `docs/release.md` §2 发布清单 |
| 新增踩坑/陷阱 | `docs/pitfalls.md`·`CHANGELOG.md` `[Unreleased]` |
| 版本号升级 | `Directory.Build.props`·`README.md` badge·`CHANGELOG.md`·git tag（详见 `docs/release.md` §1） |

**同步原则**：代码、文档、注释三方一致。变更后 `grep` 旧事实值确认零残留。

### 6.4 文档文件命名

- **审计产出**（`docs/review/`）：`{type}-{date}[-v{n}].md`，详见 `docs/review/NAMING.md`
- **ADR**：`{nnn}-{slug}.md`，编号三位零填充
- **核心文档**（`docs/`根目录）：单英文词 kebab-case，无日期（持续维护文档）
- **Trellis spec**：kebab-case
- 全局命名规范见 §3.7

- **中文为主** + 表格 + Mermaid/ASCII 图
- **先代码后解释**：先给可编译代码块，再散文解释设计取舍
- **显式说明"不做什么"**：如"不提供 `IRepository<T>`"及理由
- **诚实陈述 trade-off**：ADR 后果段分正面/负面/风险

---

## 7. AI 提示模板规范

### 7.1 位置

`src/PalDDD.Prompts/.pal/prompts/`，随 `PalDDD.Prompts` NuGet 包分发。

### 7.2 统一六段结构

```markdown
# <场景名称>

### 角色
你是 Pal.DDD 框架专家...

### 框架约束（编译期强制执行）
| 规则 | 说明 |      ← 映射 PDDD001-015

### 必须遵守
- <硬约束>

### 禁止
- ❌ <反模式 + 原因>

### 输出格式
<可填充代码骨架>

### 示例（来自 samples/）
<真实可编译代码>
```

### 7.3 约束映射

模板的「框架约束」段落**直接映射 `StrategicDddAnalyzer` 的 PDDD001-015 规则**，形成「分析器规则—AI 模板—架构测试」三位一体。

### 7.4 五条跨模板核心原则

1. 零反射（禁 `MakeGenericType` / `Activator` / `Assembly.GetTypes()`）
2. AOT 兼容（`JsonSerializerIsReflectionEnabledByDefault=false`）
3. 不做 `IRepository<T>`
4. 显式注册（零 Assembly Scanning）
5. 基础设施层 `ConfigureAwait(false)`

---

## 8. DDD/Clean Architecture 约束

### 8.1 分层依赖方向

```
Infrastructure / Adapters → App-Core → App-Abstractions → Domain
```

- 零循环依赖（ArchitectureBoundaryTests 强制）
- 领域层零基础设施依赖（Core 无任何 ProjectReference）
- 依赖方向从外到内（Serena `find_referencing_symbols` 验证）

### 8.2 战术 DDD 模式

| 构建块 | 实现 | 约束 |
|--------|------|------|
| Entity | `Entity<TId>` | 标识相等性，`GetType()` 精确匹配 |
| AggregateRoot | `AggregateRoot<TId>` | 极薄标记基类 |
| ValueObject | `ValueObject<T>` / `IValueObject` | `readonly record struct` |
| DomainEvent | `DomainEvent` + `IDomainEvent` | `static abstract EventName`，`sealed` |
| Repository | 不提供 `IRepository<T>` | DbContext 就是 UoW+Repository |
| UnitOfWork | `IUnitOfWork` | 纯事务抽象，零 DDD 概念泄漏 |

### 8.3 战略 DDD 治理

`StrategicDddAnalyzer` 15 条编译期规则（PDDD001-015）：

- 领域模型必须声明 `[BoundedContext]`
- 领域事件必须 `sealed` + `[GenerateMessage]`
- 消息名必须含 BC 前缀 + `.v{N}` 后缀
- ProcessManager / ProjectionHandler 必须 `sealed` + 归属 BC

连同 3 个源生成器的 23 条输入契约诊断（PALMSG001-007 / PALENUM001-009 / PALID001-007），全框架共 **38 条编译期诊断**。

**诊断覆盖门禁**：`test/PalDDD.Core.Tests/DiagnosticCoverageGateTests.cs` 扫描诊断定义源码，断言每条诊断 ID 都出现在某测试的断言表达式中（仅出现在注释里不算）——防止出现"实现了但无测试守护"的诊断。此门禁源于一次 mutation 实证：`PALENUM004`/`PALID003` 长期只有一行"镜像 `PALMSG006`"注释而无断言，破坏其检测实现后测试仍全绿。

**分析器 ↔ 生成器分层**（详见 ADR 022）：PDDD009/PALMSG004、PDDD010/PALMSG005、PDDD011/PALMSG002 三对诊断检查同一输入，但**不是冗余**——分析器只覆盖领域事件（生成器的范围是其超集），生成器在泛型/不可访问声明下提前返回时由分析器兜底，且分析器可单独引用（不装生成器时是唯一守护）。生成器侧统一 Error（阻断构建），分析器侧命名类为 Warning 且部分配 CodeFix（一键修复），构成「阻断 + 修复」反馈链。2026-10-22 R12 C-15 修订：PALMSG005 放宽为「带版本后缀时必须与 SchemaVersion 一致」，允许演化管线的相邻版本共享稳定 wire name；PDDD010 对领域事件仍强制 `.vN`。审计此类"重复"时应先实测覆盖范围与兜底关系再判定。

**跨包共享谓词**：`src/PalDDD.Shared/` 存放被多个分析器/生成器项目以链接源码方式共享的类型（当前仅 `StableNameValidation`）。分析器与生成器包必须相互独立（用户可各自单独引用），故共享走链接编译而非程序集引用或独立 NuGet 包。

### 8.4 「不做」清单

| 不做 | 原因 |
|------|------|
| `IRepository<T>` | DbContext 已实现 UoW+Repository |
| `IIntegrationEvent` | DomainEvent 就是事件，序列化由 MessageDescriptor 管理 |
| `[Transaction]` Attribute | 事务由 `IUnitOfWork.ExecuteInTransactionAsync` 显式管理 |
| Assembly Scanning | 零反射，Handler 显式注册 |
| Protobuf 工具链 | 代码优先 vs Schema 优先范式冲突（ADR-002） |

### 8.5 持久化栈策略（ADR-020，2026-09-13 修订：退役延后）

- **三栈平等共存**：PalORM（AOT 主线，库级源生成零反射，纯度最高）+ Dapper（手写 SQL，调用点级 AOT——34 调用点全量拦截器接管，三方言真库实测）+ EF Core（生态兼容线）
- **Dapper 功能冻结解除**：2026-09-13 Dapper.AOT 全量启用后 Dapper 栈恢复能力栈地位；新 Store 能力按三栈姊妹同步惯例落全
- **原退役节奏（v3.0 `[Obsolete]` → v4.0 移除五包）取消**——前提（调用点迁移成本/常量冲突）被实验实证推翻，见 ADR-020 状态更新
- 详见 `docs/decisions/020-persistence-stack-retirement-roadmap.md`

---

## 9. Git 提交规范

### 9.1 提交信息格式

```
类型：描述
```

### 9.2 类型清单

| 类型 | 用途 |
|------|------|
| 功能 | 新增功能 |
| 修复 | 修复 Bug |
| 重构 | 代码重构（无行为变更） |
| 文档 | 文档更新 |
| 测试 | 新增/修改测试 |
| 性能 | 性能优化 |
| 构建 | 构建/CI 配置 |

### 9.3 长期任务

多 commit 任务（≥2 次提交）的最后一次提交在正文附累计进度：

```
重构：架构精炼 + P2/P3 改进

进度：P2(4/4) + P3(5/5) + 架构精炼(5/5)
```

### 9.4 暂存规则

- 提交前检查 `git status` 和 `git diff`，只暂存本次任务相关文件
- 提交前三方一致自检：公共 API/签名/行为变更时 `grep` 旧事实值确认零残留

### 9.5 提交粒度

| 场景 | 粒度规则 | 示例 |
|------|---------|------|
| 独立修复 | 一个 commit | `修复：OutboxProcessor 空指针异常` |
| 关联修复（同一文件·同一主题） | 合并为一个 commit | `修复：Saga 补偿顺序 + Outbox 提示 + 注释修正` |
| 关联修复（不同文件·不同主题） | 拆分为独立 commit | 先 `修复：Saga.When() 线程安全文档`，再 `修复：tutorial Outbox 类定义` |
| 新功能 | 一个 commit（含代码+测试+文档） | `功能：Outbox 批处理背压控制` |

**回滚策略**：每个 commit 必须可独立回滚。不将无关变更混入同一 commit。非破坏性变更优先 `git revert`，破坏性变更评估影响范围后决定。

---

## 10. AI Agent 编码约束

> 本章专为 AI 编码助手设计，归纳自本项目评审历史中 AI 最容易犯的错误。这些约束是对第 1-9 章的补充，聚焦「AI 生成代码时的常见退化模式」。

### 10.1 禁止退化反射

Pal.DDD 的 AOT 兼容性建立在 DIM 桥接 + 源码生成器之上。AI 生成代码时禁止以下退化：

| 禁止 | 应使用 | 原因 |
|------|--------|------|
| `MakeGenericType` | DIM 桥接（`IHandler.HandleAsync` 默认实现） | AOT 编译失败 |
| `Activator.CreateInstance` | DI 显式注册 `AddPalCommandHandler<T>()` | AOT 编译失败 |
| 开放泛型管道行为注册 `AddPalPipelineBehaviors()`（无类型参数，值类型响应） | 闭合注册 `AddPalPipelineBehaviors<TReq,TResp>()` 或 `AddPalCommandHandler<T...>()`（自动闭合） | 运行时 `AotCannotCreateGenericValueType`（`NotSupportedException`，无配置可关闭） |
| `Assembly.GetTypes()` | 源码生成器 `[ModuleInitializer]` | AOT 编译失败 |
| `Type.GetType(string)` | `typeof(T)` 编译时常量 | AOT 编译失败 |
| 反射式 JSON 序列化 | `[JsonSerializable]` 源生成 `JsonTypeInfo` | `JsonSerializerIsReflectionEnabledByDefault=false` |

> **机械覆盖核对（2026-12-12）**：前四类反射 API 由 `SourceCodeGuardTests` 守卫 1（G7+V1）全仓扫描，
> 含 `MakeGenericMethod`；`Expression.Compile` / `Expression.Invoke` / `dynamic` 由守卫 2（G8）覆盖。
> 两处仅部分覆盖：反射式 JSON 序列化只有 csproj 开关断言（`ArchitectureBoundaryTests`），
> 开放泛型管道注册只有运行时 `AotCannotCreateGenericValueType` 异常，均无静态源码扫描。

### 10.2 表达式树组合

组合规约（`ISpecification<T>.And/Or/Not`）的表达式树生成**禁止用 `Expression.Invoke`**——EF Core 的 LINQ 提供器无法将其翻译为 SQL。

**正确**（参数替换）：

```csharp
var leftBody = new ParameterReplacer(leftExpr.Parameters[0], parameter).Visit(leftExpr.Body);
var rightBody = new ParameterReplacer(rightExpr.Parameters[0], parameter).Visit(rightExpr.Body);
return Expression.Lambda<Func<T, bool>>(Expression.AndAlso(leftBody, rightBody), parameter);
```

**错误**（EF Core 不兼容）：

```csharp
// ❌ Expression.Invoke 无法被 EF Core 翻译为 SQL
var body = Expression.AndAlso(
    Expression.Invoke(leftExpr, parameter),
    Expression.Invoke(rightExpr, parameter));
```

### 10.3 异常过滤

- `catch (Exception)` 必须带 `when (ex is not OperationCanceledException)` 过滤取消异常
- 后台处理器（Outbox/Inbox/Saga）的 `catch (Exception)` 必须带 `[SuppressMessage("Design", "CA1031", Justification = "...")]` + 具体理由
- 事务回滚的 `catch (Exception rollbackEx)` 是唯一允许的裸 catch（回滚后重抛原始异常）

### 10.4 并发安全

- `Dispatcher` 的 `Dictionary` 在 `Freeze()` 后转为 `FrozenDictionary`，**禁止运行时 `Add`**
- `InMemory*Store` 实现必须用 `Lock` 保护共享状态（`InMemoryOutboxStore` 已遵循）
- `TimeProvider` 注入是测试确定性契约，**禁止硬编码 `DateTimeOffset.UtcNow`**（用构造函数注入的 `TimeProvider`；机械保证为 `SourceCodeGuardTests` 守卫 6——UtcNow 直调 + `TimeProvider.System` 内联均拦截，virtual `GetUtcNow` 时钟默认实现豁免，MIG-T2 下沉自原 G17）
- `SagaState.CurrentState` 不能包含 `|` 字符（key 分隔符，运行时校验已强制）

### 10.5 提交前验证（AI Agent 必跑）

```bash
# 1. 构建（零错误零警告）
dotnet build PalDDD.slnx

# 2. 测试（零失败）——slnx 批量可直接运行（2026-10-21 实测 exit 0；用例数以当次输出为准）
dotnet test PalDDD.slnx --no-build
# 需要单项目定位或 MTP treenode-filter 时，再逐项目循环：
# for p in $(find test -name '*.Tests.csproj' ! -path '*/obj/*' ! -path '*/bin/*' | sort); do dotnet test "$p" --no-restore; done

# 3. 公共 API 变更时更新快照（filter 需在 -- 之后传递给 MTP）
PALDDD_UPDATE_PUBLIC_API_SNAPSHOTS=1 dotnet test test/PalDDD.Integration.Tests -- --treenode-filter "/*/*/PublicApiSnapshotTests/*"

# 3.5 快照变更必须同提交带 CHANGELOG.md——G23（BINC-1 三真源：快照+CHANGELOG+二进制兼容评估）
# 判定口径（2026-09-25 修订为发布语义）：G23 的变更集按发布范围取——暂存集（pre-commit）
# > HEAD 可达的最近 v* tag 到 HEAD 的全部提交（git describe --tags --abbrev=0 --match v*）>
# HEAD~1..HEAD（取不到 tag 时回落）；且判定是**逐提交同集耦合**：窗口内任一提交改了快照
# 而未在同一提交改 CHANGELOG.md 即 FAIL。旧口径（只看最后一次提交的合计）下，快照提交未带
# CHANGELOG 触发的红可被随后一个只补 CHANGELOG 的提交洗白（本仓 v3.1.0 窗口实证）。
dotnet run scripts/gate.cs -- --allow-dirty

# 4. 规范验证脚本（秒级）
dotnet run scripts/verify-conventions.cs
```

### 10.6 测试框架规则（TUnit + MTP · 强制）

> **背景**：本框架统一使用 **TUnit 1.95.2**（源生成器测试框架），运行于 **Microsoft.Testing.Platform (MTP) 2.5.3**（TUnit 传递解析，2026-12-18 实测；TUnit 1.87.12 时代同为 2.5.3，1.76.28 时代为 2.5.1、1.73.5 时代为 2.5.0、1.71.0 时代为 2.4.1）。不使用 VSTest。

**硬性规则**（违反导致 `dotnet test` 发现零测试或构建冲突）：

1. **禁止引用 `Microsoft.NET.Test.Sdk`** — VSTest 的入口包，与 TUnit 自带的 MTP 冲突。测试项目只引用 `TUnit`（+ 可选 `TUnit.FsCheck`）。覆盖率走 MTP 原生 `--coverage`（见 ci-coverage.cs），不得再引用 coverlet.collector（`--collect` 触发 VSTest 握手 exit 5，已实测弃用）。MTP 运行器 + MSBuild 集成由 TUnit 传递依赖自动引入，无需显式引用。
2. **`global.json` 必须配 `test.runner=Microsoft.Testing.Platform`** — 这是 .NET 10+ SDK 启用 MTP 原生 `dotnet test` 的官方开关。配好后 `dotnet test` **无需任何额外参数**即可发现并运行测试。该节点由 `scripts/test-gate.cs` 的 T-DEF-6 机械守卫（2026-12-12 增），删除或改值即红。
3. **MTP 参数在 `--` 之后** — `dotnet test` 的 `--filter`、`--treenode-filter` 等 MTP 参数需放在 `--` 分隔符后，构建参数在前。
4. **测试项目属性**（`test/Directory.Build.props` 已条件化设置，勿在单项目重复）：`IsTestProject=true` 时自动启用 `IsTestingPlatformApplication` / `TestingPlatformDotnetTestSupport` / `UseTestingPlatformProtocol`。共享工具库（如 `PalDDD.Testing`，`IsTestProject` 未设）不受影响。

**替代运行方式**（不经 SDK 桥接）：
- 直接执行：`./test/{Project}/bin/Debug/net11.0/{Project}.exe`
- 单项目：`dotnet run --project test/{Project}`

**验证 `Microsoft.NET.Test.Sdk` 零残留**：由 `scripts/test-gate.cs` 的 T-DEF-5 机械强制
（2026-12-12 增；扫 `test/**/*.csproj|*.props` 与根 `Directory.Packages.props`），无需手工 grep。

> ⚠️ **历史教训**：曾误判 `dotnet test` 需要 `-e "TESTINGPLATFORM_COMMANDLINE_VERSION=2"` 环境变量，实为 `global.json` runner 未生效时的表象。诊断时若同时改动多个变量（csproj + MSBuild 属性 + 环境变量），无法归因真正的修复因子。任何"修复"采纳前必须做反向验证（见 §14 诊断三步骤）。

---

## 11. 依赖注入规范

### 11.1 注册模式

- `TryAddSingleton` / `TryAddScoped` 优先（避免覆盖用户已有注册）
- Handler 通过 `HandlerMarker` + `HandlerRegistrar`（`IHostedService`）在启动时注册到 `Dispatcher`，然后 `Freeze()`
- **禁止 Assembly Scanning**（零反射，AOT 兼容）

### 11.2 生命周期

| 组件 | 生命周期 | 原因 |
|------|:--------:|------|
| `Dispatcher` | Singleton | `FrozenDictionary` 不可变 |
| `ICommandHandler` / `IQueryHandler` | Scoped | 通过 `IServiceScopeFactory` 创建 scope |
| `IUnitOfWork` | Scoped | `DbContext` 生命周期 |
| `OutboxDomainEventInterceptor` | Scoped | `_pending` 是实例状态 |
| `OutboxProcessor` / `InboxProcessor` / `SagaProcessor` | Singleton / HostedService | 后台轮询 |
| `IMessageSerializer` | Singleton | 无状态 |
| `IMessageCatalog` | Singleton | `FrozenDictionary` 不可变 |

### 11.3 命名约定

- 入口聚合：`AddPalDDD()` / `AddPalCoreStack()` / `AddPalFullStack()`
- Handler 显式注册：`AddPalCommandHandler<TCmd,TResp,THandler>()`
- 能力注册：`AddPalOutbox()` / `AddPalInbox()` / `AddPalSaga<TState,TOrchestrator>()`
- 数据源：`AddPalNpgsqlDataSource()` / `AddPalMySqlDataSource()` / `AddPalSqlite()`

### 11.4 违反后果

| 违规 | 后果 | 守护方式 |
|------|------|---------|
| Singleton 持有 Scoped 依赖 | 容器 Dispose 时 Scoped 已释放 → `ObjectDisposedException` | ArchitectureBoundaryTests 扫描 |
| Scoped 注册为 Singleton（如 `OutboxDomainEventInterceptor`） | 实例字段 `_pending` 被并发请求交叉写入 → 事件丢失或重复 | ArchitectureBoundaryTests 守护 |
| 使用 `IServiceScopeFactory.CreateScope` 后未释放 scope | scope 内 Scoped 服务泄漏 | 代码审查 |
| Assembly Scanning 注册 Handler | 反射破坏 AOT 兼容性 | ArchitectureBoundaryTests + verify-conventions 双重守护 |

---

## 12. 性能契约

> 以下设计决策是性能契约，修改前必须评估对热路径分配的影响。BenchmarkDotNet 基线见 `docs/performance.md`。

### 12.1 零分配快速路径

| 契约 | 不可改为 | 原因 |
|------|---------|------|
| `ValueTask` + `IsCompletedSuccessfully` | `Task` | 同步完成零分配 |
| `PipelineStateMachine`（每请求 ~40B，Dispatcher 为 Singleton 故不可跨请求重用） | 闭包链（N×72B） | 每请求消除闭包分配 |
| `FrozenDictionary` | `Dictionary` / `ConcurrentDictionary` | O(1) 查找 + 零 GC |
| `ref struct` 枚举器（`DomainEventEnumerable`） | `IEnumerable<T>` | 栈分配，零装箱 |
| 单链表事件存储（`_head`/`_tail`） | `List<DomainEvent>` | 无事件时零分配 |

### 12.2 ThreadStatic 池化

`JsonMessageSerializer` 的 `_tlsWriter` / `_tlsBufferWriter` 是零分配热路径契约：

- **禁止改为实例字段**（会破坏线程安全）
- **禁止改为 `AsyncLocal<T>`**（会有执行上下文开销）
- 使用 `ThreadStatic` + `Reset()` 复用 `Utf8JsonWriter` + `ArrayBufferWriter<byte>`

### 12.3 零拷贝读取路径

`RecordedEvent.RehydrateFromBytes`（`internal`）是零拷贝契约：

- 写入路径（`EventData` 构造）：`ToArray()` 防御性拷贝（安全优先）
- 读取路径（`RehydrateFromBytes`）：引用赋值（性能优先）
- **禁止在读取路径调用 `ToArray()`**（会破坏零拷贝契约）
- Dapper/PalORM 栈的 EventLog 批量追加复用 `EventData` 构造期已拷贝的 internal 数组（3.1.0 起，不再对每事件 payload/metadata 各做一次防御性拷贝——每事件省 2 次数组分配，行为不变；`EventData` 构造后不可变是公开 API 契约）

### 12.4 SQL 模板编译时常量

`SqlTemplates.cs` 的所有 SQL 是 `public const string`：

- **禁止改为 `string` + 运行时拼接**（会从编译时常量退化为运行时分配）
- **禁止用 `$"..."` 插值拼接 SQL**（SQL 注入风险 + 运行时分配）
- 数据库方言切换通过 `DapperSqlDialect` record struct，不通过字符串拼接

### 12.5 采样档与 profile（2026-10-23）

车道、profile、超时与每类采样档的单一真源是 `bench/bench-registry.json`。禁止在 `Program.cs` 与 `scripts/eps-run.cs` 里恢复第二份硬编码车道表。

| 档 | 语义 | 引用边界 |
| --- | --- | --- |
| alloc | 2 预热 / 3 迭代 / 1 launch / InvocationCount 1 | 只做分配判定；计时不进入账本 |
| fixed / fixed-short / auto / medium-lite / tiny | 趋势档 | 引用前过 Error/Mean 自评；不跨档比较绝对值 |
| medium | 原 MediumRun（10/15/2） | 参考趋势 |
| strict | 40/20/3 | 参考数字 |

- `alloc` 不是 `[ShortRunJob]` 回归：它不承担计时基线；参考数字仍走 `medium`/`strict`。
- 新增或修改基准类必须同步注册表的 `classes/mode/overrides`，并跑 `dotnet run scripts/perf-registry-check.cs`；漏注册、重复跑类、profile 预算超限、过滤器方法不存在均退出 1。
- profile 预算：gate ≤10 秒、standard ≤600 秒、full ≤2700 秒、remote-smoke ≤300 秒、remote-full ≤5400 秒。改预算须同步 `perf-budgets.md` §2.1。
- `--skip-build` 先过 `eps-run` 的二进制新鲜度检查（程序集须晚于 `bench/`、`src/` 与注册表的最新输入）。

---

## 13. 评审纪律（基于专业审计的最优实践）

> 来源：`docs/review/` 审计报告。
> 目标：消除评审中的误判（历史误判率 38%）、遗漏（20%）、优先级错配。

### 13.1 评审基线强制规则

评审报告首行必须粘贴 `dotnet run scripts/review-snapshot.cs` 的输出。所有断言锚定该快照。禁止采信工具记忆或过期数据。未粘贴 snapshot 的评审视为草稿。

### 13.2 九条评审纪律（R1~R8 + 新增 R0）

| 编号 | 纪律 | 针对根因 | 执行方式 |
|------|------|----------|----------|
| **R0** | **可信度标注原则** | 片段信息→确定性结论 | 每个发现标注 ✅完整审计 / ⚠基于抽样 / ❓待验证；基于 ⚠/❓ 禁止给出确定结论 |
| R1 | 完整读取原则 | 不完整读取 | 引用代码块时必须读完整方法/块体 |
| R2 | 语义场景区分原则 | 未区分语义场景 | 涉及异常/取消/并发时必须列举所有语义子场景 |
| R3 | 当前 commit 锚定原则 | 过期快照 | 评审基线标注 commit hash |
| R4 | grep 语义核查原则 | grep 计数→语义判断 | grep 差异必须逐项读上下文，数字差异不能直接当语义结论 |
| R5 | 分析器行为核实原则 | 错误心智模型 | 声称分析器触发时必须先 `dotnet build` 验证 |
| R6 | 外部输入交叉验证原则 | 未交叉验证 | 外部任务的方法名/类名/路径必须 grep/`ls` 验证 |
| R7 | 架构测试覆盖度审计原则 | 覆盖度未审计 | 评审架构测试时必须核查断言数据覆盖全部应覆盖项 |
| R8 | 实测优先原则 | 采信记忆 | 数字声明必须运行命令获取 |

### 13.3 优先级体系（危害 × 复杂度）

替代旧 P1/P2/P3（仅基于时间紧迫度），采用双维度判定：

| | 高危害 | 中危害 | 低危害 |
|------|:------:|:------:|:------:|
| **易修复**（< 1h） | P0 紧急 | P1 近期 | P2 |
| **中等**（1-4h） | P1 近期 | P2 | P3 |
| **难修复**（> 4h） | P2 | P3 | 评估（产出 ADR） |

**危害定义**：
- **高危害**：数据损失 / 安全漏洞 / 资源泄漏 / 运行时崩溃 / 编译失败
- **中危害**：不一致 / 潜在并发风险 / 架构退化 / 文档命令不可执行
- **低危害**：注释缺失 / IDE 噪音 / 装饰性不一致 / 纯计数漂移

### 13.4 任务清单验证

任务清单生成后：标识符存在性验证 → `dotnet run scripts/verify-action-items.cs -- <file>`；涉及分析器 → 须附 `dotnet build` 命令；外部合并任务 → 逐项 grep 方法名/类名/路径（见 `ACTION_ITEMS_TEMPLATE.md`）。

### 13.5 评审模板与报告格式

评审报告必须使用 `docs/review/REVIEW_TEMPLATE.md`（v2 8 段结构）。任务清单必须使用 `docs/review/ACTION_ITEMS_TEMPLATE.md`（危害 × 复杂度双维度格式）。

---

## 14. 诊断三步骤（排查配置/环境类问题 · 强制）

> **来源**：TUnit/MTP `-e` 误判案例（详见 §10.6 历史教训）。三次检查都未发现"多余的环境变量被当作必要修复"，根因是缺少可操作的验证检查点。以下三步是**排查配置、环境、构建、测试运行器类问题时的强制流程**，任何"修复"在采纳前必须走完 S1→S2→S3。

### 14.1 S1 — 基线快照

任何修改**之前**，先记录当前状态的可验证数据（不凭记忆，不只看日志）：

```bash
# 排查前记录：exit code + 通过/失败数 + 耗时
dotnet test <target> 2>&1 | tail -5 > /tmp/baseline.txt; echo "exit=$?" >> /tmp/baseline.txt
```

没有基线，就无法区分"本来就坏的"与"我改坏的"。

### 14.2 S2 — 单变量隔离

一次只改一个变量，改完立即测试并记录。**禁止 2+ 变量同时改动后直接测试**——多变量修改后通过，无法归因真正的修复因子。

```
✅ 改 A → 测试 → 记录 → 改 B → 测试 → 记录
❌ 改 A + B + C → 一次测试通过 → 归因模糊（TUnit 案例正是此错）
```

### 14.3 S3 — 反向验证（最关键）

任何疑似修复因子在最终采纳前，**必须做一次反转**：移除该因子，确认结果退化回基线。若移除后不退化，该因子**不是必要的**，必须丢弃，不得写入文档/规则。

```
✅ 加 X → 通过 → 移除 X → 退化到基线 → X 必要 → 采纳
✅ 加 X → 通过 → 移除 X → 仍然通过 → X 多余 → 丢弃
❌ 加 X → 通过 → 直接采纳（TUnit 案例：-e 被当作必要，实为多余）
```

### 14.4 结论标注

写入文档/记忆前，对每个因子标注归因结论：

| 因子 | 反向验证结果 | 结论 |
|------|------|------|
| `global.json test.runner=MTP` | 移除后退化 | ✅ 必要 |
| `-e TESTINGPLATFORM_COMMANDLINE_VERSION` | 移除后仍通过 | ❌ 多余，丢弃 |

**违反后果**：把"恰好在工作"的因子当成"必要修复"写入规范，误导后续所有排查。三方一致（代码-文档-注释）的前提是结论本身正确。

---

## 附录：规范执行矩阵

| 规范 | 执行手段 | 强制级别 |
|------|---------|:--------:|
| 零反射 | `SourceCodeGuardTests` 守卫 1/2（Roslyn 判定，MIG-007 下沉自 bash G7/G8） | CI |
| 异常类型 sealed | `SourceCodeGuardTests` 守卫 5（MIG-T1 下沉自 bash G1；Middleware/Extensions/CodeFix 豁免） | CI |
| async void / TransactionScope 禁令 | `SourceCodeGuardTests` 守卫 3/6（MIG-T2 下沉自 bash G9/G10） | CI |
| 时钟注入（TimeProvider） | `SourceCodeGuardTests` 守卫 6（MIG-T2 下沉自 bash G17，含 G17b 内联禁令升格） | CI |
| AOT 核心层基线（7 项目不显式 false + 全局 props true） | `ArchitectureBoundaryTests.CoreProjects_EnableAotReferenceVerification`（MIG-T3 下沉自 bash G14） | CI |
| 技术债守卫（SuppressMessage Justification / 方言 SQL 守卫对称 / 姊妹乐观锁对称） | `TechDebtGuardTests`（MIG-010 下沉自 tech-debt-scan #8/#13/#14） | CI |
| AOT 兼容 | `Directory.Build.props` + `dotnet publish -p:PublishAot=true`（Git Bash 下**必须用 `-p:`**——`/p:` 会被 MSYS 路径转换成 `p:` → MSB1008 只能指定一个项目） | 编译期 + CI |
| 依赖方向 | ArchitectureBoundaryTests 项目引用矩阵 | CI |
| DDD 命名 | StrategicDddAnalyzer PDDD001-015 | 编译期 |
| 零警告 | TreatWarningsAsErrors | 编译期 |
| 测试覆盖 | MTP 原生 `--coverage`（Cobertura 合并；CI 阈值 0.70 + 单模块降幅 ±5pp；无 Docker 本机自动 LOCAL 口径 0.65、跳过降幅门禁，`--local`/`--ci` 可显式指定，见 ci-coverage.cs；状态与前置见 docs/test-coverage-baseline.md §门禁阈值） | CI（2026-09-14 接线；本地口径 2026-10-19 增） |
| 断言强度 | `AssertionStrengthGateTests` 棘轮（MIG-003 下沉自 assertion-strength-check.sh） | CI（PR 时） |
| 公共 API 快照 | PublicApiSnapshotTests | CI |
| AI 模板约束 | `.pal/prompts/` 结构——**段数并非统一的「六段」**（2026-09-13 实测：9 个模板段数 5/6/7 不等；7 个为「角色/框架约束/必须遵守/禁止/输出格式」，其中 5 个追加「示例」段；`bounded-context` 以「项目引用指南」替代「输出格式」；`task-intake` 为验收断言门专用结构 7 段。README 自述「v54 勘正：各模板段数不一」） | 人工（机械化候选：按模板分组断言必填段存在） |
| AI 编码约束 | Trellis spec 注入 + `scripts/verify-conventions.cs` | 会话 + pre-commit |
| 配置文件策略 | `scripts/config-policy.cs`（A：dependabot `groups`/`ignore` 双词表与 `versions`/`labels`/`prefix`/`interval` 必填项，行式校验非完整 YAML 解析——dependabot.yml 已于 2026-10-26 移除（单一版权裁决），A 项为再引入防线，文件缺失即 SKIP；B：根 `Directory.Build.*` 每处 `<Exec>` 须 `IgnoreExitCode` 或 Target 带 `GITHUB_ACTIONS` 跳过，防构建期副作用经 `-warnaserror` 打断发布链；C：`.github/workflows/*.yml` 的 `uses:` 须钉 40 位 commit SHA 且带 `# vX.Y.Z` 版本注释，防可变标签供应链风险——2026-09-25 / 2026-10-18 增） | pre-commit（文件入暂存时）+ CI |
| 依赖许可 | `scripts/license-policy.cs`（deny-by-default 白名单 = OSI/FSF 认可的 SPDX 表达式 + 包级禁令 `Verify`/`Verify.TUnit` ≥ 33 + 有期限的 gap 台账；证据取自本机 NuGet 缓存 nuspec，取不到即 fail-closed——裁决 2026-09-25「所有引用的库必须是开源的许可，不使用商业许可」） | pre-commit（`Directory.Packages.props`/`*.csproj` 入暂存时）+ CI |
| 文档计数一致性 | `scripts/count-audit.cs`（16 项推导真值——可打包包数/项目数/prompt/遥测计数器/诊断 ID/ADR/踩坑条目/断言点/源文件数等，推导表在脚本内=单一真源不建台账；扫描面 README*/AGENTS.md/docs 排除 `review`/`decisions`/`migration`/`design` 历史目录，声明写了必须与推导一致、缺失不算错（PD34），失实报 `文件:行号：声明 X vs 推导 Y`；推导 0 值/异常/依赖文件缺失 fail-closed。退出码 0/1/2（2=自测失败）；`--selftest` 47 例正负例（2026-10-18 增 AGENTS.md 扫描面与两条正则假阳性负例）；2026-09-25 变异记录（当时 41 例）：翻转声明判定后 26/41 红、恢复 41/41；gate-audit 2 条隔离探针——2026-09-25 增） | pre-commit（`README*.md`/`docs/**` 入暂存时）+ CI |
| 性能契约 | BenchmarkDotNet `--smoke` 烟测（6 项分配预算，退出码 1 即红；预算单一真源 `perf-budgets.md` §2） | CI `build-and-test` 的 `perf-smoke` 步骤 + 本地（2026-10-18 从人工 TOOL 转每提交门禁） |
| DI 生命周期 | ArchitectureBoundaryTests 配置守护 | CI |
| 评审纪律 | `scripts/review-snapshot.cs` + `REVIEW_TEMPLATE.md` R0 可信度标注 | 评审时 |
| 任务清单验证 | `scripts/verify-action-items.cs` 标识符 + build 命令 + 外部合并 grep | 任务清单生成后 |
| AOT 断言动态扫描 | `ArchitectureBoundaryTests.InfrastructureAdapters_AreExplicitlyNonAot` 动态扫描 | CI |
| AOT 运行时验证 | CI `aot-verify`：PalOrmSample + AotSample **双 sample** publish + 实跑（2026-09-13 补后者——PalOrmSample 只覆盖 PalORM 栈，AotSample 覆盖 Core/Serialization/Transactions/CQRS/DI 五个主干，二者引用图不重叠） | CI |
