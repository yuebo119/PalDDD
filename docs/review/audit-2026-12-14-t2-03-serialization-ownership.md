# T2-03 序列化所有权转移形态核对（2026-12-14）

> 范围：`docs/review/optimization-plan-2026-12-12.md` T2-03。
> 定义：每消息分配下降 ≥20%；下降 <10% 则回滚。
> 依赖：T3-05 已完成（`8b798c4`）。

## 核对结论：所有权转移已由 ADR-029 落地，不再重复改造

`docs/decisions/029-serializer-direct-write.md`（已采纳）已确立当前契约，本轮逐项核对均成立：

| 面 | 当前形态 | 证据 |
|---|---|---|
| 接口 | `IMessageSerializer.Serialize(object, descriptor, IBufferWriter<byte>)` 为 DIM 默认（内存形态 + 单次拷贝），自定义序列化器零迁移 | `src/PalDDD.Serialization/IMessageSerializer.cs:47-55` |
| JSON | `Utf8JsonWriter.Reset(destination)` 真直写调用方缓冲，零 `ToArray` | `JsonMessageSerializer.cs:204-232` |
| MemoryPack | 经 T3-05 注册表委托的泛型 `Serialize<TMessage, TBufferWriter>` 直写；未注册描述符显式失败 | `MemoryPackMessageCodecRegistry.cs:42-55`、`MemoryPackMessageSerializer.cs:92-100` |
| Rabbit 发布 | TLS `ArrayBufferWriter` + `WrittenMemory` 直传 `BasicPublishAsync`，buffer 生命周期归调用方且入口 Clear 复用 | `RabbitMqBroker.cs:253` 一带 |
| Kafka 发布 | `byte[]` 契约不可避免拷贝（Confluent API），注释已声明不适用此优化 | `IMessageSerializer.cs:39-40` |
| Outbox 持久化 | `SerializeToArray` 要求独立精确数组；JSON 经 `WrittenSpan.ToArray()` 产出后直接交还，MemoryPack 命中整段数组时直接交还自身产出 | `JsonMessageSerializer.cs:278-287`、`MemoryPackMessageSerializer.cs:152-161`；唯一调用方 `DomainEventOutboxBridge.cs:55` 在构造 `OutboxMessage.Payload` 时需要该所有权 |

## 分配证据

- ADR-029 记录直写零拷贝已变异红证明（`SerializerDirectWriteTests`：复用缓冲直写每调用 0 分配，DIM 回退形态 ≥100B/op）。
- 本轮复跑 `SerializerDirectWriteTests` 3/3 通过；MemoryPack 直写复用缓冲测试（`MemoryPackDirectWriteTests`）每 op <1 B 通过。
- T3-05 后非泛型直写的适配层为单个 `Require<TMessage>` 类型检查；MemoryPack 泛型直写本身保持 0 B/op。

## 处置

T2-03 定义的“统一 IBufferWriter 所有权”本仓已完成，不另做一轮结构改造。若未来新增自定义 `IMessageSerializer`，按 ADR-029 的 DIM 契约实现即可（默认回退内存形态，性能敏感时覆写直写）。
