# T2-10 Core 边角批次查证记录（2026-12-13）

> 范围：`docs/review/optimization-plan-2026-12-12.md` T2-10 的 6 项关键词。
> 方法：逐项在 `src/` 定位实现形态与既有决策注释，判定「已实现 / 无缺陷 / 定义缺失」。
> 本轮结论：5 项未定位到缺陷，1 项（Sqlite 边角）条目定义缺失无法定位。不改代码。
> 边界：实现形态核对，非独立故障注入。

| 关键词 | 结论 | 证据位置 |
|---|---|---|
| PipelineStateMachine 游标 | 无缺陷 | `src/PalDDD.CQRS/PipelineStateMachine.cs:33`：`_index` 游标由实例字段持有，`_next` 委托构造期缓存（R1 优化），类注释明确「同一实例不得并发交错复用」的调用约束；每次请求在 `Dispatcher.cs:208,349` 新建实例，无跨请求共享 |
| IPalLogger 槽位 | 无缺陷 | `src/PalDDD.Core/Logging/PalLoggerRegistration.cs:22`：`TryAddSingleton(typeof(IPalLogger<>), typeof(PalLogger<>))` 开放泛型单例，每 `T` 一个实例槽，注册幂等（TryAdd）；`PalLogger<T>` 仅包装宿主 `ILogger<T>`，无自建槽位状态 |
| SmartEnum 双注册 | 已实现 | `src/PalDDD.Core/SmartEnum.cs:137` `RegisterValues` 用 `Interlocked.CompareExchange` 整批注册（后到整批丢弃），`:36` `s_registrationConflictCount` 暴露冲突计数（M3-8 诊断信号）；重复值在注册时抛异常（`:167`） |
| Validator Equals | 已裁决 | `src/PalDDD.Core/IPalValidator.cs:53-55`：`PalValidationResult.Equals` 仅按 `IsValid` 判等、不比较 `Errors` 集合，注释标注「八轮评审声明：避免逐元素比较错误集合的分配与语义歧义」 |
| ValueObject 二义 | 无缺陷 | `src/PalDDD.Core/ValueObject.cs`：`ValueObject<T>` 为 `readonly record struct`（编译器生成值相等性），非数值类型直接声明 `readonly record struct : IValueObject`；`SmartEnum<TSelf,TValue>` 为 `abstract class` + `IEquatable<TSelf>` + `==` 运算符（`SmartEnum.cs:201,214`），两者无继承交叉，不存在运算符二义 |
| Sqlite 边角 | 定义缺失 | 条目只有关键词，无法从方案定位具体缺陷。候选面已核：SQLite 批量形态（T2-05 探针证伪多行 VALUES/Prepare，不落地）、`DateTimeOffset` 写入口 UTC 归一（T0-09 `SqliteDateTimeOffsetTypeHandler`）、批量标记参数上限 400（`SqliteBatchRowLimit` 等）、单语句租约（`UsesSingleStatementSqliteLease`）。如审计原文另有指向需补充条目定义 |

## 备注

- `ValueObject<T>` 与 `SmartEnum` 的相等性路径由不同语言机制生成（record struct 编译器生成 / 手写 IEquatable），两者的 `==` 运算符不在同一类型层次，`二义` 场景在本仓不存在。
- `Sqlite 边角` 与 T2-13 的「catalog 缺失」同型：关键词条目缺少可定位的缺陷描述。按项目纪律不猜改。
