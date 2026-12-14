# T2-13 分析器批次查证记录（2026-12-14）

> 范围：`docs/review/optimization-plan-2026-12-12.md` §12 关键词映射的 T2-13 六项（字面量副本、Location、命名空间、Guid 前缀、catalog 缺失、CodeFix 过滤）。
> 方法：逐项在 `src/PalDDD.Analyzers`、`src/PalDDD.Analyzers.CodeFixes`、`src/PalDDD.Core.SourceGen` 定位实现形态与既有决策注释，判定「已实现 / 无缺陷 / 定义缺失」。
> 本轮结论：5 项未定位到缺陷，1 项（catalog 缺失）条目定义缺失；不改代码。
> 边界：本记录是实现形态核对，不是独立故障注入。

| 关键词 | 结论 | 证据位置 |
|---|---|---|
| 字面量副本 | 无缺陷 | `StrategicDddAnalyzer.SymbolHelpers.TryGetLiteralFromTypeMembers` 四形态（表达式体/初始化器/getter 表达式体/getter return）统一读取，无逐调用副本；`MatchEventNameCodeFix.TryGetEventNameLiteral` v28 与 analyzer 优先级逐字镜像；`CodeFixHelpers.StartsWithPrefix` 为零分配前缀判定（EPSL 2026-10-16 A 批 #18） |
| Location | 无缺陷 | `StrategicDddAnalyzer.Handlers.cs`、`MessageContracts.cs`、`BoundedContext.cs` 的 `type.Locations[0]` / `GetLocation()` 仅在构造 `Diagnostic.Create` 时取值，不进入每类型分析的循环内重复路径 |
| 命名空间 | 已优化 | `SymbolHelpers.MetadataNameEquals`（R10 D-F5）：按符号结构逐段匹配 metadataName，零字符串构造；对照矩阵由 `AnalyzerAllocationTests` 锁定 |
| Guid 前缀 | 无缺陷 | `IdentityGenerator.IsSystemGuid` 用 `Name == "Guid"` + 命名空间链逐级比对（v25 P3），不做 `ToDisplayString` 全名拼接；Guid 文本解析走 `Utf8Parser` 的 'D' 格式直解（:761 注释） |
| catalog 缺失 | 定义缺失 | 条目只有关键词，无法定位具体缺陷；候选面已核 `MessageRegistryGenerator` 的 catalog 生成/可访问性链，未发现与「缺失」描述可对应的实现缺口。按项目纪律不猜改，需审计原文补充 |
| CodeFix 过滤 | 已实现 | `MatchEventNameCodeFix` v28（仅接受 EventName 属性声明内的 StringLiteralExpression）与 v36（`AddProjectionContextPrefixCodeFix` 补 `StringLiteralExpression` kind 过滤，避免 bool/char/数值字面量误注册）；`AddVersionSuffixCodeFix` 同形态 |

## 备注

- 「catalog 缺失」与 T2-10 的「Sqlite 边角」同型：关键词条目缺少可定位的缺陷描述。若审计原文另有指向，补充后按实际形态另立任务，不在本记录内猜改。
- 本批无需新增测试：五项证据均由既有分析器单测/分配测试覆盖（`test/PalDDD.Analyzers.Tests`），本轮不重复添加同义用例。
