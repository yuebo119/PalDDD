# T2-11 投影与序列化批次查证记录（2026-12-13）

> 范围：`docs/review/optimization-plan-2026-12-12.md` T2-11 的 9 项关键词。
> 方法：逐项在 `src/` 定位实现形态与既有决策注释，判定「已实现 / 无缺陷 / 已知限制」。
> 本轮结论：9 项均未定位到缺陷，不改代码。
> 边界：实现形态核对，非独立故障注入。

| 关键词 | 结论 | 证据位置 |
|---|---|---|
| 尾批假追平 | 已处理 | `src/PalDDD.Projections/ProjectionRebuilder.cs:322-328`：回放循环结束后显式提交未满的尾批（`if (!stoppedForLease && batch.Count > 0)` 调用 `ProcessBatchWithEdgeTrimAsync`），尾批不会因「未攒满」被误判追平丢弃；`advanced > 0` 时正常累计 |
| MemoryPack ClrType | 已知限制（T3-05 承接） | `src/PalDDD.Serialization.MemoryPack/MemoryPackMessageSerializer.cs:126`：非泛型路径按 `descriptor.ClrType` 反序列化（ITM-167 声明），泛型路径已补 ClrType 守卫（`:59-61`）；非泛型路径的 AOT 泛型化属 T3-05 |
| SchemaVersion 演化 | 已实现 | `src/PalDDD.Serialization.Evolution/`：`MessageEvolutionBuilder`（升级链注册，重复版本注册抛异常）、`MessageEvolutionPipeline`（源/目标版本单调性校验）、`MessageContractManifest`（按 SchemaVersion 排序的契约清单） |
| ActivityEvent | 已实现 | `src/PalDDD.Hosting.AspNetCore/AspNetCore/EndpointExtensions.cs:402` 与 `StreamRunRegistry.cs:358`：流式首帧发送 `ActivityEvent("first-item")`，客户端可据首个 `event` 帧感知流开始 |
| 心跳顺序 | 已实现 | `src/PalDDD.Projections/ProjectionLeaseRenewalScheduler.cs`：T2-12 修复后，`Unregister` 先置 `Stopped` 标志再锁清理，续期循环逐检查点检查该标志并改用调度器令牌续期，关停后的在飞续期不再写租约 |
| InMemory 清理 | 语义已定 | `src/PalDDD.Transactions/Outbox/InMemoryOutboxStore.cs:37`：InMemory 栈不保留 Retention 语义（Processed 记录不清除，语义为测试替身/原型形态）；`InMemoryProjectionCheckpointStore` 提供 `ResetAsync` 显式清理边界 |
| BOM | 已实现 | `src/PalDDD.Serialization/JsonLinesEventStream.cs:148-150`：v53 P2 剥离 UTF-8 BOM（`EF BB BF`），修复 Windows 编辑器/PowerShell 导出首行 BOM 残留导致的 Deserialize 失败 |
| 解压上限 | 已实现 | `src/PalDDD.Compression.Native/NativeCompressors.cs:10`：`DecompressionGuard` 的 `MaxOutputBytes/MaxDecompressedOutputBytes` 双副本已收口为单一常量出处（注释记录此前的双副本缺陷） |
| Rehydrate | 已实现 | `src/PalDDD.Dapper/DapperEventLog.cs` 读路径：`DbDataReader` 逐行取值后调用 `RecordedEvent.RehydrateFromBytes`，无 DTO 反射物化（AOT 路径） |

## 备注

- `MemoryPack ClrType` 的非泛型路径是 AOT 硬约束下的已知缺口，T2-11 不做（其泛型化前置为 T3-05），与 T2-03（序列化所有权转移）相互独立。
- `尾批假追平` 在批模式（`CheckpointBatchSize > 1`）下有显式尾批提交；批模式还要求检查点 store 实现 `IResumableProjectionCheckpointStore`（非续读 store 在入口 fail-fast，注释 R14）。
