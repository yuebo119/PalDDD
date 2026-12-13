# T3-07 Kafka、RabbitMQ、PalORM 引用链 AOT 实测记录（2026-12-14）

> 范围：`docs/review/optimization-plan-2026-12-12.md` T3-07。
> 验收：结论入矩阵；Kafka/RabbitMQ 不声明。

## 结论矩阵

| 引用链 | 库级声明 | 证据 | 结论 |
|---|---|---|---|
| `PalDDD.Messaging.Kafka` | `IsAotCompatible=false` / `IsTrimmable=false` / `VerifyReferenceAotCompatibility=false`（已核 csproj:6-8） | `dotnet build -c Release --no-restore` 0 警告 0 错误；应用级真实 broker 链路需 Confluent.Kafka 原生库，库级不声明 | **不声明 AOT 兼容** |
| `PalDDD.Messaging.RabbitMQ` | `IsAotCompatible=false` / `IsTrimmable=false` / `VerifyReferenceAotCompatibility=false`（已核 csproj:6-8） | `dotnet build -c Release --no-restore` 0 警告 0 错误；RabbitMQ.Client 托管程序集未标记 AOT 兼容 | **不声明 AOT 兼容** |
| `PalDDD.PalORM` | `IsAotCompatible=true` / `IsTrimmable=true`；`VerifyReferenceAotCompatibility=false`（PalORM 上游注释带噪抑制，见 csproj:18-21） | `PalDDD.PalORM.Sqlite` 构建 0 警告 0 错误；`samples/PalDDD.PalOrmSample` 在 CI `aot-verify` 以 `PublishAot=true` 发布并实跑 | **可声明**（核心包 PublishAot 实测背书，VerifyReference 层保留上游噪声抑制） |

## 边界说明

- 本记录核的是**声明现状 + 构建绿 + 既有 PalOrmSample 的 CI PublishAot 链路**，不等于在本机新跑了一遍 PalORM PublishAot：本机 win-x64 原生链接缺 VS C++ 工具链（见 T3-06 记录），真实原生发布结论以 CI `aot-verify` 为准。
- Kafka/RabbitMQ 的不声明不是缺陷，是方案预期的结论（「Kafka、RabbitMQ 不声明」）。两个包的托管依赖（Confluent.Kafka / RabbitMQ.Client）均未标记 AOT 兼容，强行翻 true 只会把 IL3058 变成构建失败。
- PalORM 三方言包（PostgreSql/MySql/Sqlite）的声明与核心包同口径，此前各轮已逐个核对（见 csproj 内注释），本轮不重复翻动。

## 与 T3-08 的关系

T3-08（Dapper 方言 `[module: DapperAot]` 盘点）独立于本项：Dapper 栈的 AOT 接线由 `dapper-aot-probe` CI job 覆盖，结论另记。
