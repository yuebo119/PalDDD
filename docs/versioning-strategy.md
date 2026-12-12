# Pal.DDD 版本策略与迁移指南（T1-20）

> 状态：**已采纳（2026-12-12）**
> 日期：2026-12-12
> 关联：`docs/review/optimization-plan-2026-12-12.md` T1-20/T1-21、`docs/release.md`、ADR-036（许可证）、ADR-041/042（本轮新增决策）

## 消费状态

| 项 | 值 |
|------|-----|
| 落盘日期 | 2026-12-12 |
| 评审状态 | 已采纳：补齐「消费者可见变更如何分级、发布说明怎么写迁移步骤」的空白；本轮审计的 5 项行为变更按本文登记 |
| 兼容性 | 纯文档；不影响运行时 |
| 触发原因 | 2026-12-12 优化轮引入多项行为变更（Kafka 交付语义、UoW 提交异常、Saga 补偿终态、Outbox 批量标记、EF 跨栈组合禁止），需要统一的升级判定与迁移说明入口（方案 M-9） |

## 背景

现状：SemVer 与发布说明格式见 `docs/release.md` §十一/§十二；公共 API 快照与 CHANGELOG 的
同步由 `gate.cs` G23 守卫。缺口是**行为变更**（无签名变化但改变既有调用方可观察行为）
缺少统一登记与迁移步骤模板——本轮审计的 5 项变更全部属于该类。

## 决策

### 1 版本号判定（对齐 release.md，补充行为变更口径）

| 变更类型 | 判定 | 示例 |
|---------|------|------|
| 签名删除/修改、返回语义反转 | **Major** | `ExecutedStepKeys` `Collection`→`List`（ADR-035） |
| 交付语义收紧或放宽（at-most-once→at-least-once）、异常类型替换 | **Minor**（放宽）/ **Major**（收紧且无开关） | Kafka auto store 强制关闭（at-least-once）；`CommitOutcomeUnknownException` 替换 |
| 新增可选参数/重载、新增能力接口、新增异常 | **Minor** | `PublishTimeout`、`ISagaSingleLeaseStore`、`scopedHandlerDependencies` |
| 内部修复（无消费者可见行为） | **Patch** | 日志级别、指标计数口径修正除外（后者按 Minor） |

判定规则：**行为变更以「调用方是否需要改代码或调整部署」为界**；需要改代码且无兼容开关 →
Major；需要调整部署/运维理解但代码可不动 → Minor；两者皆无 → Patch。

### 2 行为变更登记要求（T1-21 的输入）

每项行为变更在合并前必须落 `docs/review/decision-*.md`（V11 结构：消费状态/背景/决策/证据锚点表），
内容包括：变更前后行为、影响面（哪些调用方会观察到差异）、迁移步骤（可执行的改法）、
回滚方式（若提供开关）、证据锚点（代码位置与锁定测试）。

### 3 迁移步骤模板

1. **识别**：升级后检查 CHANGELOG「行为变更」段（每条以「升级后请注意」开头）。
2. **评估**：对照本文 §1 判定表确认是否需要改代码；需要时按下条执行。
3. **改法**：每项变更的决策文档给出迁移代码示例（如 `ProcessEventAsync` → `ExecuteLeasedAsync`、
   `ProcessEventAsync` 的「调用方保证串行」声明、`MarkProcessedBatchAsync` 返回值 0/批大小二值判断）。
4. **验证**：升级后跑本仓同名锁定测试（决策文档的证据锚点表列出测试类）。
5. **回滚**：有开关的变更（EF 物理名、PalORM 读主库、`PublishTimeout`）默认保持旧行为，
   回滚即移除开关配置。

### 4 双轨并行的版本口径

主发布（全功能）与 AOT 核心包集（ADR 系列，阶段 3 后）共用同一版本号前缀；AOT 包集以
独立元包（`PalDDD.Aot`）发布同版本，Release notes 分列两条路线的组件清单（方案 §11）。

## 证据锚点表

| 事实 | 位置 |
|------|------|
| SemVer 与发布说明格式 | `docs/release.md` §十一/§十二 |
| 公共 API 快照与 CHANGELOG 同提交守卫 | `scripts/gate.cs` G23 |
| 本轮行为变更登记 | `docs/review/decision-2026-12-12-behavior-changes.md` |
| 双轨路线 | `docs/review/optimization-plan-2026-12-12.md` §4/§11 |

## 开放决策点

1. **Major 切换时点**：EF 物理名默认值（`UseSqlSchemaNames`）与 Kafka 强制手动存储在下一个
   Major 是否作为唯一形态——按方案 D-3/D-6 在 Major 评审时裁决，本文不预设。
2. **行为变更的自动化检查**：当前靠 CHANGELOG「行为变更」段 + 人审；后续可在 G24 增加
   「行为变更条目必须引用 decision 文档」的 WARN 级校验（未立项）。
