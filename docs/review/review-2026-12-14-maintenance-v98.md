# 2026-12-14 质量系统运行轮（优化方案收尾，非全量地毯）

> 类型：维护轮。范围限于本轮优化方案收尾的变更面与机械门禁实跑；不宣称全量代码评审覆盖。
> 目的：为 71 个积压提交的推送提供 review 新鲜度记录，并固化本会话验证证据。

## 1. 范围

- 优化方案阶段 3/4：T3-09/T3-10（`PalDDD.Aot` 元包、`aot-matrix` 门禁、PublishAot 样本）与 T4-07 指标补项。
- T2-13 分析器批次查证记录。
- 验证面：全量测试、gate-audit 全探针、count-audit、encoding-gate、xml-guard、verify-conventions。
- 不包含：2026-11-09 之后全部功能提交的逐行独立评审；全量评审时钟仍以 v96（2026-11-06）为准。

## 2. 机械结果

| 项 | 结果 |
| --- | --- |
| `dotnet run scripts/verify-conventions.cs` | 全部测试项目零失败，规范验证通过 |
| `dotnet run scripts/gate-audit.cs` | 50 个脚本，58 项探针全部通过 |
| `dotnet run scripts/aot-matrix.cs -- --selftest` | 6/6 通过 |
| aot-matrix 真实仓库变异 | 注入 Kafka 引用退出 1 并点名包；恢复后退出 0 |
| `dotnet run scripts/count-audit.cs` | 16 项推导、33 文件、84 处声明一致 |
| `dotnet run scripts/encoding-gate.cs -- --all` | E1-E5 零失败 |
| `dotnet run scripts/xml-guard.cs -- --all` | 91 个 XML 良构 |
| `dotnet run scripts/eps-perf-check.mjs --project .` | 36 类接入一致，开局五件就位 |

## 3. 本轮修复

- 非关系型 EF 提供方（InMemory）跳过 EventLog 水位推进与读取，修复 14 个 EventLog 用例红。
- EventLog 语句计数器排除 `event_log_watermark` 语句，保持 NoStream=0 / Exact=1 判别口径。
- 跨栈批标记测试按 T1-10 现行契约分族：Dapper/PalORM 整批回滚返回 0，InMemory/EF 返回命中数。
- 公共 API 快照补 T4-07 两个计数器字段。
- `perf-budgets.md` 基准类数 38→36，补齐 `perf-thresholds.md`、`microform-checklist.md`、`perf-falsified-index.json`。

## 4. 未验证项

- AOT 原生发布与实跑：本机缺 VS C++ 工具链，结论以推送后的 CI `aot-verify` 为准。
- 全量 bench 基线：本轮启动 `eps-run --full`，结果以 `bench/logs/` 汇总为准，基线数字未回填前不作优化收益声明。
- T2-13「catalog 缺失」条目定义缺失，待审计原文补充。

## 5. 结论

维护轮范围与证据如上。无 P0/P1 未处置；剩余风险已在第 4 节列明。全量评审债仍按 v96 起的 90 天时钟管理，本记录不重置该时钟。
