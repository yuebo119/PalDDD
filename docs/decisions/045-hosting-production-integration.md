# ADR 045：Hosting 生产化（OpenAPI、验证、幂等与授权边界）

> 状态：**已采纳（2026-12-18，按 6.x 路线方案完整实施批准）**
> 日期：2026-12-18
> 关联：[方案 §5.4](../design/palddd-6x-roadmap-2026-12-18.md)、任务 M0-03/M2、ADR-044
> M0 探针（2026-12-18）：[m0-probe-results](../design/m0-probe-results-2026-12-18.md) M0-09 在 win-x64 NativeAOT 下通过 OpenAPI 文档、Minimal API 验证与手动绑定验证；实测约束：`Microsoft.Extensions.Validation` 为共享框架自动提供（显式包引用触发 NU1510）、需 `AddProblemDetails()`、需 `PublishAot=true` 启用源生成、手动绑定需 `[ValidatableType]`/元数据桥接、源生成 JSON 选项须对齐 HTTP 默认线格式。

## 消费状态

| 项 | 值 |
|------|-----|
| 落盘日期 | 2026-12-18 |
| 评审状态 | 已采纳：2026-12-18 用户批准按 6.x 路线方案完整实施；M0 探针结果已归档 |
| 兼容性 | 仅新增能力/重载与元数据；不改变既有 `MapCommand`/`MapQuery`/`MapStreamQuery` 基本行为；验证/幂等默认值需在 6.1 变更记录中明确 |
| 触发原因 | Hosting 集成偏原语：无 OpenAPI 元数据、验证需手工接线、幂等无端点集成、授权策略组合不便，生产需重复封装 |

## 背景

1. `PalDDD.Hosting.AspNetCore` 提供 `MapCommand`/`MapQuery`/`MapStreamQuery`/断线续跑端点、异常中间件与健康检查，但端点上没有显式 OpenAPI 元数据；JSON 绑定由调用方提供 `JsonTypeInfo`（AOT 友好）。
2. 目前 `IPalValidator<T>` 仅由应用显式注册并通过 CQRS `ValidationBehavior` 执行；HTTP 形状（DataAnnotations）验证未自动接入，`MapCommand` 手动反序列化绕过 Minimal API 的自动参数验证。
3. `PalDDD.Idempotency` 提供 `IdempotencyProcessor`，但没有与 `MapCommand` 等端点组合的内置过滤器/约定。
4. 仓库立场是库不内置认证/授权提供方，端点返回 `IEndpointConventionBuilder` 供链 `.RequireAuthorization()`；但缺少可测试的“默认保护写端点/Ops 端点”的模式。
5. Microsoft .NET 11 官方文档声明 `Microsoft.AspNetCore.OpenApi` 兼容 Native AOT（.NET 11 默认 OpenAPI 3.2）；`Microsoft.Extensions.Validation` 使用源生成校验元数据（支持 DataAnnotations 与 record/class）。具体 API 在本仓 AOT 样本中的可用性仍需 M0-09 探针确认。

## 方案

| 子项 | 主要候选 | 推荐结论 |
|---|---|---|
| OpenAPI | A 只写文档让用户自己加；B 在 `PalDDD.Hosting.AspNetCore` 端点自动附显式元数据 + 轻量 helper，应用按官方 `AddOpenApi()/MapOpenApi()` 启用 | **B**：不把 `Microsoft.OpenApi` 类型强加给所有宿主；元数据可被官方 OpenAPI 包消费 |
| HTTP 验证 | A 继续只靠 `IPalValidator`；B 接入 `Microsoft.Extensions.Validation` 源生成 + 保留/增强 `IPalValidator`；C 反射 `Validator.TryValidateObject` | **B**：AOT 安全；拒绝 C（违反零反射红线） |
| 幂等 | A 继续由应用自行包；B 新增端点约定/过滤器调用 `IdempotencyProcessor` + 源生成序列化响应缓存 | **B**；仅支持非流式端点，SSE/断流续跑显式拒绝 |
| 授权 | A 完全留给宿主；B 提供可选授权策略参数/选项与 Ops 强制策略；C 内置 IdP/默认认证方案 | **B**：不实现 IdP；Ops fail-closed；公共端点仍可组合 `.RequireAuthorization()` |

### 幂等端点语义（B 方案要点）

- 输入：`Idempotency-Key` 头（可配置 selector）；`OperationName` 由显式端点元数据派生（无反射类型名）。
- 首次执行成功返回并缓存响应（`JsonTypeInfo` 源生成序列化）；重放返回缓存响应并附 `Idempotent-Replayed: true`。
- 并发进行中按现有 `IdempotencyProcessor` 状态返回冲突（409/425 需测试锁定）；失败不污染缓存；缺 key 默认 400（可选项跳过）。
- 缺 `IIdempotencyStore`/`IdempotencyProcessor` 时启动或映射 fail-fast；SSE/断线续跑端点配置即 fail-fast。

## 决策

**采纳子项 B 组合：显式 OpenAPI 元数据 + `Microsoft.Extensions.Validation` 源生成校验（配合 `IPalValidator<T>`）+ 幂等端点过滤器 + 授权策略模式。**

1. 在 `PalDDD.Hosting.AspNetCore` 为 `MapCommand`/`MapQuery`/`MapStreamQuery`/detached 端点补充显式 OpenAPI 元数据（操作名/tags/summary、请求响应 schema 通过已有 `JsonTypeInfo`、状态码、SSE `text/event-stream`、Run 响应头）；提供不依赖 `Microsoft.OpenApi` 类型的轻量辅助 API；模板启用官方 `AddOpenApi()/MapOpenApi()`。
2. HTTP 形状校验用 `Microsoft.Extensions.Validation` 源生成元数据；`MapCommand`/`MapQuery` 反序列化后、分发前执行校验并映射 400 ProblemDetails；领域校验继续走 CQRS `ValidationBehavior`，新增 `AddPalValidator<TRequest, TValidator>()` 显式注册助手；禁止反射回退。
3. 幂等端点以 `.WithPalIdempotency(...)` / `MapCommand` 选项提供，语义按上节；不适用于 SSE/断线续跑。
4. 授权边界：不内置认证提供方；为 Map* 端点提供可选策略参数/选项；Ops 端点强制策略（fail-closed）；模板默认把写端点与 Ops 链到命名策略，`/health` 暴露面按文档保护。
5. 统一 ProblemDetails 错误契约（400/404/415/422/504/500），不泄漏内部类型/堆栈；取消语义与响应已开始分支保持现有规则。
6. 所有新能力需经 M0-09 探针与 JIT/AOT 样本实测后才标 AOT 支持；若官方 Validation API 无法覆盖手动反序列化模型，则在 Hosting 内加 AOT-safe 适配器，不退回反射验证。

## 后果

### 正面
- 端点具备机器可读 OpenAPI 元数据与一致错误契约，减少生产侧重复封装。
- DataAnnotations 与领域验证职责清晰，AOT 下可静态生成校验元数据。
- 幂等通过声明式端点约定直接接入现有 `IdempotencyProcessor`，降低重复实现。

### 负面
- `PalDDD.Hosting.AspNetCore` 依赖 `Microsoft.Extensions.Validation`（或适配层），增加一个 Microsoft 包依赖；需过许可/漏洞与 AOT 矩阵。
- 验证/幂等默认开关引入行为变化，需在 CHANGELOG/迁移指南与测试中明确。
- OpenAPI 元数据需要端点调用方提供/传递 `JsonTypeInfo` 或元数据选项，API 面略增大。

### 风险
- .NET 11 OpenAPI/Validation 在 NativeAOT 下存在未预见限制：M0-09 探针先行，失败走受控备选或降级声明。
- 幂等语义（失败缓存、并发状态码）若与现有 `IdempotencyProcessor` 不一致：以锁定测试与文档为准，必要时回退为显式 opt-in 选项。
- Ops 端点暴露风险由 ADR-044 的 fail-closed 约束与 S2 测试兜底。

## 替代方案（已评估并拒绝）

- **反射式 OpenAPI/验证（scan assemblies + Validator.TryValidateObject）**：违反零反射与 AOT 硬约束，拒绝。
- **在框架内实现认证/授权提供方或默认认证方案**：超出库边界，增加依赖与安全责任，拒绝。
- **把 OpenAPI/Validation 强依赖加入 `PalDDD.Aot` 元包**：未验证前不污染 AOT 聚合，按探针结果另行决定。
- **仅文档化手写幂等端点包装**：重复实现且状态码/重放语义易漂移，拒绝。
