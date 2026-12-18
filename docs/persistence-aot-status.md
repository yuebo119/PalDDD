# 持久化栈 NativeAOT 支持状态（6.0.0 单栈）

> 文档定位：持久化 AOT 能力的权威口径（对外文档/选型决策引用本文）。
> 更新：2026-12-18（6.0.0 M1 单栈收敛；Dapper/EF Core 9 包已按 ADR-043 删除，旧版本实测记录保留在 tag `v5.0.0` 与 Git 历史）。

## 当前状态总览

| 栈 | 状态 | 证据 |
|---|---|---|
| **PalDDD.PalORM**（核心 + 方言包） | ✅ **真 AOT（三方言）** | 源生成 RowFactory/CommandFactory + 编译期 SQL，零运行时反射。CI `aot-verify` 以 `PalOrmSample` 覆盖 SQLite；CI `palorm-aot-probe` 在真实 PostgreSQL 18.6 / MySQL 8.4.11 上 `PublishAot=true` 六组件 + UnitOfWork 并实跑；M0-08 win-x64 本地探针三方言 7/7 通过 |
| **PalDDD.PalORM.Sqlite** | ✅ supported | `PalOrmSample`（aot-verify）与 `PalOrmAotProbe` SQLite 模式 CI 实跑 |
| **PalDDD.PalORM.PostgreSql** | ✅ supported | `PalOrmAotProbe` 真实 PG 18.6 PublishAot + 实跑（`palorm-aot-probe`） |
| **PalDDD.PalORM.MySql** | ✅ supported | `PalOrmAotProbe` 真实 MySQL 8.4.11 PublishAot + 实跑（`palorm-aot-probe`） |
| ~~PalDDD.Dapper + 方言~~（5.x） | 已删除（6.0.0） | ADR-043；旧包保留在 NuGet/Git 历史并标 Deprecated |
| ~~PalDDD.*.EFCore（5 项目）~~（5.x） | 已删除（6.0.0） | ADR-043；EF Core 客户端 AOT 限制不再由本仓承载 |

## 关键约束

- AOT 宣称只基于 `PublishAot=true` 发布并实跑；`IsAotCompatible=true` + 0 警告不等于运行时安全。
- 详细组件矩阵与状态定义见 [`docs/aot-matrix.json`](aot-matrix.json)（`scripts/aot-matrix.cs` 门禁维护）；矩阵摘要见 [aot.md](aot.md)。
- 迁移到 PalORM 单栈的列名/时间编码/状态枚举/DDL 与移除能力处置见 [6.0.0 迁移指南](migration/6.0.0-single-stack-palorm.md) 与 [ADR-043](decisions/043-persistence-single-stack.md)。
