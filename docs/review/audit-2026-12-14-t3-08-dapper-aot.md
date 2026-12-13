# T3-08 Dapper 方言 AOT 接线盘点（2026-12-14）

> 范围：`docs/review/optimization-plan-2026-12-12.md` T3-08。
> 验收：三方言 AOT 直跑。

## 盘点结论

三方言包（`PalDDD.Dapper.PostgreSql` / `MySql` / `Sqlite`）**无需新增 `[module: DapperAot]`**：

1. `[module: DapperAot]` 是**程序集级拦截器开关**，位于母包 `PalDDD.Dapper` 的 `DapperAotInitializer.cs:34`。Dapper.AOT 拦截器只拦截**同一程序集内**的直接重载调用点；方言包是独立程序集，往方言包加 `[module: DapperAot]` 只会对该包自身的调用点生成拦截器。
2. 方言包内**没有本程序集的 Dapper 直接重载调用点**：`PostgreSqlPipeline`/`PostgreSqlOutboxNotifier`/`MySqlPerformanceOptimizer`/`SqliteServiceCollectionExtensions` 均走 ADO.NET 原生命令（`CreateCommand`/`CreateBatch`），不经 `SqlMapper`。仅有的 `QueryAsync`/`Execute` 命中均为文档注释中的示例代码，不是编译单元。
3. 三方言包的 csproj 均已声明 `IsAotCompatible=true` / `IsTrimmable=true`，`NoWarn` 含 `IL3058`（方言扩展随母包声明、避免上游驱动程序集的库级噪声，与母包口径一致）。无 `Dapper.AOT` 包引用，因为没有本程序集拦截点需要生成。

## CommandDefinition 盘点

全仓 `src/` 内 `CommandDefinition` 的命中全部是注释（口径说明：2026-09-13 裁决推翻「以 CommandDefinition 传 ct」，改直接重载），**零实际构造点**。母包 34 调用点已全部为直接重载形态（拦截器生成代码），与 `[module: DapperAot]` 启用状态一致。

## 三方言 AOT 直跑

由既有 CI `dapper-aot-probe` job 覆盖（`dotnet publish samples/PalDDD.DapperAotProbe -r linux-x64 -p:PublishAot=true` 后以 SQLite / PG / MySQL 三方言实跑 37 断言）。本机 JIT 直跑 37/37 三方言全绿（T2-04/T2-06 轮实测）；本机 win-x64 原生链接受 VS C++ 工具链缺失限制，按 T3-06 记录的工具链边界处理，原生结论以 CI 为准。

## 处置

不改代码，仅本记录入库。若将来方言包新增本程序集的 `SqlMapper` 直接重载调用点，须同步：给该包加 `Dapper.AOT` 包引用 + `[module: DapperAot]`，并扩 `dapper-aot-probe` 覆盖面。
