# PalDDD.PalORM 适配层 — 设计与迁移指南

> **版本**：v5.2（2026-08-16，二十一轮评审勘正：EventLog 列名/乐观锁列描述、补方言包与 SagaSnapshot 章节）
> **状态**：核心层 + 三方言包（SQLite/PostgreSQL/MySQL）已落地，AOT 验证通过
> **定位**：吸取 Dapper + EFCore 双方经验的第三条 ORM 适配路

---

## 一、三轨并行定位

PalDDD 同时维护三套 ORM 适配层，按场景选择：

| 适配层 | 定位 | 何时选 | AOT |
|---|---|---|---|
| **PalDDD.Dapper** | 手写 SQL + Dapper.AOT 拦截器（`[module:DapperAot]` **已启用**，experiment/dapper-aot-full，34 调用点生成代码接管） | 手写 SQL / 极致性能与控制力 | ✅ 调用点级 NativeAOT（三方言实测；边界：绕过封装直用原生 API 不受支持） |
| ~~`PalDDD.EntityFrameworkCore`~~ | ~~全功能 + EF Core 11 + 反射重~~ | ~~需要 Migration / LINQ / ChangeTracker~~ | ~~❌ 全员 `IsAotCompatible=false`~~ |
| **PalDDD.PalORM** | PalORM 源生成 + 编译期 SQL + 真 AOT | AOT 发布 / 高性能 / 编译期类型安全 | ✅ **真 AOT**（`PublishAot=true` 验证） |

> **注**：`PalDDD.EntityFrameworkCore` 适配层源码未入库（`src/PalDDD.EntityFrameworkCore/` 空目录已删除，见 OBS-068），仅 `nupkgs/` 有旧版 preview.1 包。当前推荐使用 PalDDD.PalORM。

---

## 二、8 项核心设计决策

### 决策 1：命名约定 — 统一 snake_case

与 PalDDD.Dapper 兼容（迁移成本最低）。**不使用** `WithNamingConvention`（PalORM 该选项不参与列名生成，仅供手写 SQL 调用），每属性显式 `[Column("snake_case")]`。

**EventLog 亦无例外**：`EventLogRow` 全列 snake_case（`global_position`/`stream_name`/`stream_version` 等，逐属性 `[Column]` 固化）。旧文档声称"EventLog 保留 PascalCase 列名（Dapper + EFCore 双实现历史一致）"与实现不符（二十一轮勘正）。

### 决策 2：枚举存储 — 统一 int

替代 Dapper 的 string 字面量（Outbox/Inbox）和 EFCore 的默认 int。索引效率高，与 Saga 现状一致。

**破坏性变更**：需配套数据迁移脚本（见第六节）。

### 决策 3：Saga 模型 — 单 `saga_data` JSON 列

开放泛型 `TState` 在编译期未知，`[OwnedJson(typeof(Ctx))]` 无法静态绑定 —— 保留 Dapper 风格的手写 `JsonSerializer.Serialize(state, _jsonTypeInfo)` 序列化整 `TState` 到 `saga_data` 列。

### 决策 4：复合主键表 — 全程手写 SQL

`projection_checkpoints`（三列主键）和 `idempotency_records`（两列主键）被 PALORM019 拒绝实体注册 → 不定义 `[Table]` 实体，全部 `ExecuteAsync(FormattableString)` + `QueryFirstAsync<T>` 手动映射。

### 决策 5：方言分发 — `DataSession<TProvider>` 编译期特化

替代 Dapper 的 `DapperSqlDialect` 字符串 switch 和 EFCore 的 abstract base + virtual 方法。方言差异（如 `RETURNING` / `INSERT IGNORE`）通过 `TProvider.SupportsReturningClause` 静态属性分支。

### 决策 6：DI 模式 — 方言包中间类固化 TProvider

PalORM 的 `IDbProvider` 是纯 `static abstract` 接口（无实例成员），与 DI 容器"实例注入"语义不兼容 —— 必须由方言包提供具体中间类（如 `SqliteSagaStateStore<TState> : PalOrmSagaStateStore<SqliteProvider, TState>`）固化 TProvider。

### 决策 7：事务 — 单 Scoped DataSession + 自动传播

所有 Store 注入同一 Scoped `DataSession<TProvider>`。UnitOfWork 调 `BeginTransactionAsync` 后，Store 的每个 ExecuteAsync 自动附加 `GetActiveTransaction()`，无需显式传 transaction 参数。

### 决策 8：乐观锁 — `[ConcurrencyCheck]` 声明式（仅 int/long）

PALORM012 约束：`[ConcurrencyCheck]` 仅支持非 nullable int/long（源生成器 emit `++` 自增）。**推翻** v4 方案的 DateTimeOffset 时间戳乐观锁假设 —— Inbox 用 `Attempts` 计数器替代 EFCore 的 `ProcessingStartedAt`。

---

## 三、6 Store + UnitOfWork 实现分级

### A 级：QueryBuilder + 声明式特性（4 Store + UnitOfWork）

| Store | 主键 | PalORM 特性 | 手写 SQL 降级点 |
|---|---|---|---|
| **Outbox** | `id` (Ulid string) | `[ConcurrencyCheck]retry_count` | LeasePending 的 `UPDATE...WHERE id IN (SELECT...LIMIT n) RETURNING *` |
| **Inbox** | `id` (long 自增) | `[ConcurrencyCheck]attempts` | 三方言 INSERT 分叉（`ON CONFLICT` vs `INSERT IGNORE`） |
| **Saga** | `saga_id` (Ulid string) | 手写 `WHERE version=@expected` | 开放泛型 JSON 无法 `[OwnedJson]` |
| **EventLog** | `global_position` (long 自增) | `[ConcurrencyCheck]stream_version` | 循环 INSERT（事件溯源语义） |
| **UnitOfWork** | — | 包装 `BeginTransactionAsync` | — |

### B 级：纯手写 SQL（2 Store，复合主键）

| Store | 复合主键 | 实现 |
|---|---|---|
| **Projection** | `(projection_name, source_name, position)` | `ExecuteAsync` + 手动 `DbDataReader` 列序映射 |
| **Idempotency** | `(operation_name, key)` | 同上 |

---

## 四、消费方零改动

所有 8 个消费方（OutboxBatchProcessor / OutboxProcessor / SagaTimeoutProcessor / ProjectionProcessor / ProjectionRebuilder / EventLogReplaySource / IdempotencyProcessor / PostgreSqlOutboxNotifier）均接口注入，PalORM 替换后**零代码改动**。

DI 切换示例：

```csharp
// 原 Dapper
services.AddPalDapperTransactions(DapperDbType.Sqlite, connectionString);

// 切换为 PalORM（一行替换）
services.AddPalOrmSqlite(connectionString);
```

### 4.1 方言包矩阵（SQLite / PostgreSQL / MySQL）

三方言包同构（7 中间固化类 + DI 扩展），方言差异由 `TProvider.SupportsReturningClause` 等编译期属性分支（决策 5）：

| 方言包 | DI 入口 | 方言特性 |
|---|---|---|
| `PalDDD.PalORM.Sqlite` | `AddPalOrmSqlite(services, cs, options?, clock?)` | 嵌入式基准路径，AOT 验证载体；BulkInsert 6.8.0 起为行预编译形态（原 1000 行/批多值 INSERT 已换） |
| `PalDDD.PalORM.PostgreSql` | `AddPalOrmPostgreSql(services, cs, options?, clock?)` | 支持 RETURNING —— Outbox LeasePending / Inbox TryStart 单语句原子路径（无两步回读）；BulkInsert 走 Npgsql Binary COPY（6.6.0 单参重载整段单次 COPY） |
| `PalDDD.PalORM.MySql` | `AddPalOrmMySql(services, cs, options?, clock?)` | 不支持 RETURNING（两步 UPDATE+SELECT）；BulkInsert 默认走多值 INSERT，连接串显式 `AllowLocalInfile=true` 且服务端 `local_infile=ON` 才走 BulkCopy（7.7.0 起默认连接串不再自动开启本地文件，6.9.0 起 BulkCopy 默认整段单批） |

#### 4.1.1 会话池（PalORM 6.6.0 `IDataSessionFactory`，可选）

`AddPalOrm{Sqlite,PostgreSql,MySql}` 尾参 `useSessionPool: true` 时注册单例
`IDataSessionFactory<TProvider>`（默认实现 `DataSessionPool<TProvider>`，经
`DataSessionPool<TProvider>.Create(options)` 构造；PalORM 7.2.0 起 `DataSessionFactory<TProvider>` 已删除），Scoped
`DataSession<TProvider>` 改由 `RentAsync` 租出、作用域释放时归还。归还复位瞬态配置
（`WithTenant` / `IgnoreFilters` / `WithRetry` / `AddInterceptor` 的租期内覆写），
复用槽、读连接与构造税跨租期保留；空闲上限 16，超出部分归还时真实释放，不放大物理连接占用。
默认 `false` 保持每作用域 `CreateAsync` 新建。

- 适用形态：Web/API「一请求一会话」，即本适配器的默认 Scoped 生命周期。
- SQLite `Data Source=:memory:`：池化连接跨请求存活，内存库不再每请求独立；依赖独立内存库的测试/场景保持 `false`。
- 归还门禁：有未收口事务、在飞操作或未释放的并行读作用域时 `DisposeAsync` 抛出（上游契约），事务必须经 `IUnitOfWork` 收口。
- 池化工厂只实现 `IAsyncDisposable`，根容器应使用 `DisposeAsync` 释放（与 `DataSession` 同款约束）。

#### 4.1.2 PG LISTEN/NOTIFY Outbox 唤醒（可选，2026-11-23）

`AddPalOrmPostgreSqlOutboxNotifier(services, connectionString, channelName = "outbox_channel")` 在
PalORM 栈补齐 PG 跨进程唤醒（此前仅 Dapper 栈有）：NOTIFY 到达后立即**唤醒**
`OutboxProcessor` 的轮询循环（经 `AddPalOutbox()` 注册的 `IOutboxWakeUpSignal`），由其执行
`OutboxBatchProcessor.ProcessBatchAsync`——消除轮询周期延迟，且「租约 → 发布 → 标记」始终
只有一条循环在跑；默认 PeriodicTimer 轮询保留作兜底。未注册唤醒信号时（未调用
`AddPalOutbox()`）回退为通知器自己跑一批的原形态。监听载体是 PalORM 7.8.0 的
`PgNotificationListener`（30s 心跳保活 + 线性递增全量抖动重连；重连成功经 `Reconnected`
事件记 Information 日志、重连耗尽经 `OnError` 记 Error——两条路径均可观测），通道契约与 Dapper 版
`PostgreSqlOutboxNotifier` 完全一致（`outbox_channel` + 过渡表触发器，DDL 见其头注释）——
同一库两栈共用同一触发器面。
连接串必须与 `AddPalOrmPostgreSql` 一致（listener 持独立长连接，不走会话池）。

**重连上限差异（2026-11-24 勘正）**：上游 `PgNotificationListener` 的断线重连有**次数上限
（5 次）**，耗尽后或遇非瞬态故障时监听终止且不再自愈。终止原因经组件 OnError 接线记入
Error 日志（此前三通道全空、静默死亡零输出），Outbox 退回轮询兜底（消息不丢但延迟回升至
轮询节奏）。Dapper 版为无限重连（外层 while），同类长断线故障下自愈形态不同；恢复手段是
重启进程。

**启动与关停语义（2026-11-24，R16）**：`StartAsync` 首连失败不留半成品状态——失败路径退订并
释放局部 listener/CTS 后原样重抛，对象回到「未启动」可重入态（对齐上游「`StopAsync` 之后
可再次启动」契约；修前先赋值字段再 await，首连失败后重试会命中幂等守卫）。`StopAsync` 的
顺序是「取消在飞批处理 → 退订并停监听 → 等待在飞 fire 任务 → 释放 CTS」——**会等待**
在飞批处理真正收尾（修前只发取消信号即返回，宿主随后释放 gate，最后一批的终态标记可能
未落库）。`DisposeAsync` 同样等待在飞任务，覆盖宿主未调 `StopAsync` 的路径。

**批处理异常可观测（2026-11-24，R18）**：`FireBatchProcessAsync` 的三类出口与 Dapper 栈对齐——宿主关停期的协作取消记 Information、非关停 OCE（`ProcessBatchAsync` 内部超时转换等）记带异常对象的 Error、其它异常记 Error。修前仅两支且过滤器把 OCE 排除在通用 Error 之外，非关停 OCE 逃出 async Task 成未观察异常、零日志，关停期还会被上层当正常关停吞掉。

```csharp
services.AddPalOutbox();
services.AddPalOrmPostgreSql(connectionString);
services.AddPalOrmPostgreSqlOutboxNotifier(connectionString); // 默认通道 outbox_channel
```

### 4.2 Saga 快照持久化注册（saga_data 列）— 必读

三方言的一键注册中，`ISagaStateStore<>` 开放泛型（如 `PostgreSqlSagaStateStore<>`）无 `JsonTypeInfo` 传入通道——`jsonTypeInfo` 恒 null。

> ⚠️ **不调用 SagaSnapshot 便捷注册则 saga_data 不持久化（重启丢业务字段）**——TState 业务字段不落库，仅框架字段存活。须在对应 `AddPalOrmXxx` 之后调用（依赖其 DataSession 注册）：

```csharp
services.AddPalOrmPostgreSql(connectionString);
// 覆盖开放泛型（MS DI 具体泛型优先），闭包传入 JsonTypeInfo
services.AddPalOrmPostgreSqlSagaSnapshot<OrderSagaState>(
    OrderSagaStateContext.Default.OrderSagaState);
// MySQL: services.AddPalOrmMySqlSagaSnapshot<TState>(jsonTypeInfo)
// SQLite: services.AddPalOrmSqliteSagaSnapshot<TState>(jsonTypeInfo)
```

（Dapper 侧同款陷阱见 `MySqlServiceCollectionExtensions.AddPalMySqlSagaSnapshot` 与 `DapperServiceCollectionExtensions.AddPalDapperSagaSnapshot`。）

---

## 五、AOT 验证（核心卖点）

`samples/PalDDD.PalOrmSample` 用真实 `PublishAot=true` 验证：

```bash
dotnet publish samples/PalDDD.PalOrmSample/PalDDD.PalOrmSample.csproj \
  -c Release -r win-x64
# 编译期 0 警告（TreatWarningsAsErrors）
# 运行时 PASSED（6 Store + UnitOfWork 端到端 CRUD + 事务）
```

**填补的缺口**：PalDDD 此前从未做过真实 AOT publish（AotSample 是纯内存 + 未触发 PublishAot）。

### AOT 净收益

| 当前 Dapper/EFCore 风险 | PalORM 替换后 |
|---|---|
| Dapper `<NoWarn>IL3058;DAP005</NoWarn>` 假装 AOT | **消除**（真源生成） |
| EFCore 全员 `IsAotCompatible=false` | **消除** |
| `[ModuleInitializer]` 注册 TypeHandler（AppDomain 污染） | **消除** |
| `MatchNamesWithUnderscores=true`（AppDomain 全局） | **消除**（编译期 `[Column]`） |
| internal/private Row DTO 反射物化 | **消除**（public + 源生成） |
| `[module:DapperAot]` 注释禁用但文档说启用 | **消除** |

---

## 六、数据迁移脚本（Dapper → PalORM）

> **三十八轮统一（2026-08-21）**：Dapper 栈 outbox/inbox status 列已同步 int 化（对齐 PalORM/EFCore/Saga 系语义），docs/sql DDL 同步更新。本节脚本仅适用于**升级前旧版本（≤1.1.0 字符串状态）的存量数据库**——新部署直接使用现行 docs/sql DDL，无需本节。

### 6.1 Outbox（status: string → int，仅存量 ≤1.1.0 数据库需要）

```sql
-- PostgreSQL / MySQL / SQLite 通用
UPDATE outbox_messages SET status = CASE status
    WHEN 'Pending' THEN 0
    WHEN 'Processed' THEN 1
    WHEN 'Dead' THEN 2
    ELSE 0
END;
```

### 6.2 Inbox（status: string → int，仅存量 ≤1.1.0 数据库需要）

```sql
UPDATE inbox_messages SET status = CASE status
    WHEN 'Pending' THEN 0
    WHEN 'Processing' THEN 1
    WHEN 'Processed' THEN 2
    WHEN 'Failed' THEN 3
    ELSE 0
END;
```

### 6.3 Payload 列（Base64 TEXT → 原生二进制，仅存量 PalORM 库需要）

> **2026-08-22 反向迁移**：随 PalORM 5.3（ADR-G 原生 byte[] 支持）升级，PalORM 适配器已移除
> `ByteArrayBase64Converter`——payload 系列列与 Dapper/EFCore 栈及 docs/sql DDL 统一为原生
> 二进制列（PG `BYTEA` / MySQL `LONGBLOB` / SQLite `BLOB`）。本节原方向（BLOB → Base64 TEXT）
> 作废；**新部署直接使用现行 docs/sql DDL，无需任何转换**。

存量 PalORM 库（Base64 TEXT 列）按 [`docs/sql/migration-payload-to-blob.md`](sql/migration-payload-to-blob.md)
反向迁移（PG `decode` / MySQL `FROM_BASE64` 三步法 / SQLite 应用侧解码回填）：

```sql
-- PostgreSQL 示例（完整脚本见 migration-payload-to-blob.md）
ALTER TABLE outbox_messages ALTER COLUMN payload TYPE BYTEA USING decode(payload, 'base64');
```

---

## 七、已知限制与未启用特性

### 已知限制（PalORM 当前版本）

- **复合主键**：PALORM019 拒绝（Projection/Idempotency 走手写 SQL）
- **`byte[]` 白名单（≥5.3 已放行）**：一维 Byte 数组原生二进制列（ADR-G，DbType.Binary 显式绑定）；`int[]`/`string[]`/多维数组仍被 PALORM016 拒绝
- **`[ConcurrencyCheck]` 仅 int/long**：PALORM012，DateTimeOffset 时间戳乐观锁不可用
- **多映射 `Query<T1, T2>`**：不支持（用 QueryBuilder JOIN 或手写 DTO）
- **动态表名**：不支持（表名编译期固化）
- **raw command 事务挂接（ITM-243 后的残余限制）**：Saga/Checkpoint/Idempotency 三 Store 的手动 reader 命令经 `PalOrmAmbientTransaction`（Session 键控 ConditionalWeakTable 弱引用表——R40 修复轮由 AsyncLocal 改造，异步方法内赋值不外流探针实证）挂接 **IUnitOfWork 开启的**活动事务——MySQL 活动事务下未挂 `cmd.Transaction` 的命令会抛 InvalidOperationException（MySqlConnector 严格校验）。直接调 `session.BeginTransactionAsync` 绕过 IUnitOfWork 时 raw command 仍不挂接（PalORM 5.3 无公开活动事务访问器，待上游提供后迁移）
- **时间戳读取已统一 Utc（ITM-242，原漂移已修）**：三 Store 读回时间戳统一 `DateTime.SpecifyKind(..., Utc)`——MySQL DATETIME 回读 Kind=Unspecified，隐式 `DateTime→DateTimeOffset` 转换套本地偏移（探针实测 -8h 累积回拨）；Npgsql timestamptz 与 SQLite 带偏移文本返回 Kind=Utc，幂等无害

### 未启用特性（待后续增强）

- **`[TenantAware]` 多租户**：需建表 DDL 同步加 `tenant_id` 列（PALORM018 强制）
- **`WithRetry`**：替代 Polly（OutboxProcessor 应用层重试仍需手写）。v53 起已接入：`AddPalOrm{Sqlite,PostgreSql,MySql}` 的 `configureResilience` 尾参（PalORM 5.4 弹性层——作用域为连接建立+只读查询内置管线，写路径与事务内查询直连）；PalORM 7.8.0 移除熔断（`WithCircuitBreaker`）与查询结果缓存（`WithCache`/`QueryCache`），需要熔断/缓存的宿主在应用层使用 Polly / `IMemoryCache`
- **`ForRead()` 读写分离**：EventLog 回放场景适用（待补 sample）
- **`[SoftDelete]`**：列名硬编码 `deleted_at`，不适用于 Outbox 的 status='Dead' 过滤

---

## 八、相关文件索引

### 源码

- `src/PalDDD.PalORM/` — 核心层（6 Store + UnitOfWork + 3 Row DTO + 1 Converter：UlidStringConverter；ByteArrayBase64Converter 已随 PalORM 5.3 原生 byte[] 支持移除）
- `src/PalDDD.PalORM.Sqlite/` — SQLite 方言包（7 中间固化类 + DI 扩展）
- `src/PalDDD.PalORM.PostgreSql/` — PostgreSQL 方言包（同构，RETURNING + Binary COPY）
- `src/PalDDD.PalORM.MySql/` — MySQL 方言包（同构，无 RETURNING + 默认多值 INSERT / 显式 local_infile 时 BulkCopy）
- `samples/PalDDD.PalOrmSample/` — AOT 验证（真实 PublishAot + 运行时 CRUD）

### 关键类型

- `PalOrmOutboxStore<TProvider>` / `SqliteOutboxStore`
- `PalOrmInboxStore<TProvider>` / `SqliteInboxStore`
- `PalOrmSagaStateStore<TProvider, TState>` / `SqliteSagaStateStore<TState>`
- `PalOrmEventLog<TProvider>` / `SqliteEventLog`
- `PalOrmProjectionCheckpointStore<TProvider>` / `SqliteProjectionCheckpointStore`
- `PalOrmIdempotencyStore<TProvider>` / `SqliteIdempotencyStore`
- `PalOrmUnitOfWork<TProvider>` / `SqlitePalOrmUnitOfWork`

### DI 入口

- `SqlitePalOrmExtensions.AddPalOrmSqlite(services, connectionString, options?, clock?)`
- `PostgreSqlPalOrmExtensions.AddPalOrmPostgreSql(services, connectionString, options?, clock?)`
- `MySqlPalOrmExtensions.AddPalOrmMySql(services, connectionString, options?, clock?)`
- 三方言 `AddPalOrm*` 尾参：`configureResilience`（弹性层）、`prewarmConnectionCount`（启动预热）、`useSessionPool`（6.6.0 会话池，见 4.1.1）
- 各方言包的 Saga 快照注册：`AddPalOrmSqliteSagaSnapshot<TState>` / `AddPalOrmPostgreSqlSagaSnapshot<TState>` / `AddPalOrmMySqlSagaSnapshot<TState>`（不调用则 saga_data 不持久化，见 4.2）
