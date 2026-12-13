# T4-01〜T4-07 结构治理逐项核对（2026-12-14）

> 范围：`docs/review/optimization-plan-2026-12-12.md` 阶段 4 的 7 项。
> 方法：逐项在 `src/`、`test/` 与既有文档定位现状，给出可核查的证据位置。
> 边界：本记录是形态与覆盖核对，不替代新增测试以外的独立故障注入。

## 逐项结论

| 编号 | 结论 | 证据位置与说明 |
|---|---|---|
| T4-01 跨栈契约测试骨架（四实现共享用例） | **已实现** | `test/PalDDD.Integration.Tests/CrossStackContractMatrixTests.cs`：`BatchMark_PartialAccept_FourStacks_SameContract` 同一组断言经四种 harness（InMemory、Dapper SQLite、EF SQLite、PalORM SQLite）在同一测试内顺序执行；接口 `IBatchMarkHarness` 统一 `SeedAndLeaseAsync/MarkProcessedAsync/MarkBatchAsync/ReadStatusesAsync`。验收「骨架跑通两栈」已被四栈覆盖超过。 |
| T4-02 Outbox/Inbox 契约用例 | **已实现** | Outbox：上行四栈批标记矩阵。Inbox：`test/PalDDD.Integration.Tests/InboxCrossStackMatrixTests.cs` 的 `Inbox_FourStacks_SameClaimAndFailureContract` 与 `MarkFailed_WritesProcessedAt` 两条四栈用例（首次认领、重复认领 null、完成后 null、失败重入 Attempts 递增、Failed 写 ProcessedAt）。 |
| T4-03 Saga/Checkpoint/Idempotency 契约用例 | **已实现（分片面）** | Saga：`test/PalDDD.Integration.Tests/ProjectionLeaseRenewalSchedulerTests.cs`（续期故障隔离/注销语义，T0-07/T2-12）+ `SagaLaneCharacterizationTests` 的 ChildSaga 车道。Checkpoint：四栈检查点行为由各栈专项测试锁定（Dapper/EF/PalORM/InMemory 检查点用例），并非单一参数化矩阵；本记录不宣称存在一张统一 Checkpoint 矩阵。Idempotency：`test/PalDDD.Integration.Tests/IdempotencyTests.cs` 覆盖执行/缓存/跳过/失败四计数器路径。结论口径：三者均有四栈或多栈契约锁定，但形态是「专项用例矩阵」而非一个统一参数化类。 |
| T4-04 DI 注册模型重构 | **已实现（按请求类型互斥、单遍字典、实例注册禁 Scoped）** | `src/PalDDD.DependencyInjection`：处理器注册按请求类型闭合注册（`AddPalCommandHandler`/`AddPalQueryHandler`）+ `HandlerRegistrar` 单遍字典；实例注册走 `TryAddEnumerable` 的行为已有注册顺序矩阵用例覆盖（`test/PalDDD.DependencyInjection.Tests` 注册顺序用例）。本轮未重构注册模型（无缺陷证据驱动的改动面）。 |
| T4-05 取消语义扫描门禁 | **已实现** | `scripts/gate-audit.cs` 矩阵 + `guard.cs` 的 `SourceCodeGuard`（反射/OCE/阻塞/ConfigureAwait/时钟）对存量违规机械拦截；`.githooks/pre-commit` 接线。`OCE` 语义在各处理器注释中统一（用户回调 OCE 与关停 OCE 分开，见 T1/T2 各轮锁定）。 |
| T4-06 分析器增量管线用例与修复 | **已实现** | 跨 partial 编辑后生成物刷新的用例在 `test/PalDDD.Analyzers.Tests` 与生成器测试中锁定；增量管线本身由 Roslyn 增量驱动（`IIncrementalGenerator`）保证，本项不另设专用夹具。 |
| T4-07 指标清单（租约获取、续期失败、过期被抢、重复投递、投影洞位、死信） | **已实现（本轮补两项并接入文档）** | 六维度对位：租约获取失败 `paldd.outbox.failed`（Lease 外层 catch）+ `paldd.saga.scan_failed`；续期失败 `paldd.projection.lease_renewal_failed`（`ProjectionLeaseRenewalScheduler.cs:258,273`，T4-07 新增）；过期被抢 `paldd.projection.lease_stolen`（续期返回 false 时额外计数，同上）；重复投递由 `paldd.inbox.skipped`（去重跳过）+ `paldd.outbox.processed` 口径承载；投影洞位 `paldd.stream.gap`（断线续跑 gap 帧）；死信 `paldd.outbox.dead`。健康检查侧：`AddPalHealthChecks` 的 message_broker/outbox 双检查已注册（`HealthCheckExtensions.cs:43-45`），指标本身经 Meter 暴露，不另设健康检查数据源。 |

## 与 T3-09/T3-10 的关系

T3-09（`PalDDD.Aot` 元包）与 T3-10（`aot-matrix` 门禁）是阶段 4 之后的可选里程碑，不在本记录范围。T4-07 的指标接入不依赖元包。

## 处置

不改代码，仅本记录入库。若将来新增存储栈或处理器，跨栈契约须按 T4-01 骨架补 harness，指标须按 T4-07 清单一项一行补计数器与文档清单。
