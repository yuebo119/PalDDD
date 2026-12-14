# T3-09/T3-10 路线 A 元包与 aot-matrix 门禁验收记录（2026-12-14）

> 范围：`docs/review/optimization-plan-2026-12-12.md` 阶段 3 可选里程碑 T3-09（`PalDDD.Aot` 元包）与 T3-10（`aot-matrix` 门禁）。
> 结论：矩阵、元包、门禁、样本与 CI 接线全部落地；本地 JIT 样本全绿，PublishAot 的 native 链接受本机 VS C++ 工具链缺失阻断，原生发布结论以 CI `aot-verify` 为准。

## 1. 交付物

| 项 | 位置 | 说明 |
|---|---|---|
| 组件矩阵单一事实源 | `docs/aot-matrix.json` | 38 个 src 项目逐项分类（supported/conditional/unsupported/tooling/metapackage），含 routeA/aggregate/declaration 与理由 |
| 路线 A 元包 | `src/PalDDD.Aot/PalDDD.Aot.csproj` | 聚合 15 个核心项目（含 PalORM/Dapper 核心）；排除 EF 五包、Kafka/RabbitMQ、Compression.Native、Extension/Base/Prompts 与编译期组件；OutboxHealth 因 `IsPackable=false` 停发不入依赖 |
| 矩阵门禁 | `scripts/aot-matrix.cs` | 分类完备性、declaration 与 csproj 实际值对账、元包 ProjectReference == aggregate 集、引用非 aggregate 即红；`--selftest` 6 例 |
| PublishAot 样本 | `samples/PalDDD.AotMetapackageSample/` | 只引用 `PalDDD.Aot`；序列化往返 + Outbox 租约终态 + Inbox 幂等 + PalORM/Dapper 程序集可达 7 项断言 |
| CI 接线 | `.github/workflows/ci.yml` `aot-verify` | `aot-matrix gate` → Restore → PublishAot（linux-x64）→ 实跑样本 |
| 门禁矩阵登记 | `scripts/gate-audit.cs`、`scripts/README.md` | WIRED/SELFTEST/PROBED/退出码四列全 yes；两条隔离探针（注入 Kafka 引用必红 / 干净夹具放行） |

## 2. 验证证据

- `dotnet run scripts/aot-matrix.cs -- --selftest`：6/6 通过（正例、注入不支持包、未归类项目、死条目、declaration 不一致、aggregate 未引用）。
- `dotnet run scripts/gate-audit.cs`：50 个脚本，探针 58 项全部通过（含 aot-matrix 两极）。
- 真实仓库变异：向 `PalDDD.Aot.csproj` 临时注入 `PalDDD.Messaging.Kafka` 引用 → 门禁退出 1，报「元包引用了非 aggregate 项目：PalDDD.Messaging.Kafka（status=unsupported, aggregate=False）」；恢复后退出 0。
- 样本 JIT 实跑：7 项 OK（serialize round-trip / outbox lease / outbox marked processed / inbox first attempt / inbox deduplication / PalORM core assembly reachable / Dapper core assembly reachable）。
- 本地 `dotnet publish -r win-x64 -p:PublishAot=true`：全依赖编译与 ILCompiler AOT 分析通过，最终 native 链接报 `vswhere.exe failed to locate Visual Studio with Microsoft.VisualStudio.Component.VC.Tools.x86.x64`——与 T3-06 同一本机环境边界；CI linux-x64 无此依赖。

## 3. 顺带修复（verify-conventions 暴露的既有缺陷）

- `EventLogDbContext.AdvanceWatermarkAsync/TryReadWatermarkAsync` 补非关系型提供方（InMemory 等）守卫：跳过水位推进/读取并计入 `paldd.eventlog.watermark_skipped`，修复 14 个 EventLog 用例红。
- `EventLogStatementCountTests` 的 MAX 计数器排除 `event_log_watermark` 语句，保持 NoStream=0 / Exact=1 的原判别口径。
- `CrossStackContractMatrixTests` 与 `OutboxBatchMarkSqliteTests` 按 T1-10 现行契约分族更新：Dapper/PalORM 部分命中返回 0 并整批回滚，InMemory/EF 保持返回命中数。
- 公共 API 快照补 T4-07 新增的 `ProjectionLeaseRenewalFailed`/`ProjectionLeaseStolen` 两个计数器字段（快照 2 行新增）。

## 4. 未覆盖项

- 元包聚合的外部包版本面（PalORM.Core/Dapper.AOT/Confluent 等）不在本矩阵门禁范围；由 `Directory.Packages.props` 与 `nuget-freshness` 承担。
- 非关系型 EF 提供方的行为修复未新增专项测试；由 InMemory 契约测试与 EventLog 50/50 全绿间接覆盖（回归锁定测试为 `EventLogStatementCountTests` 与既有 EventLog 测试集合）。
