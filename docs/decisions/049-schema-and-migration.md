# ADR 049：PalORM Schema 分发与迁移策略

> 状态：**已采纳（2026-12-18，按 6.x 路线方案完整实施批准）**
> 日期：2026-12-18
> 关联：[方案 §6 S1](../design/palddd-6x-roadmap-2026-12-18.md)、任务 M0-07、ADR-043/044/046/047

## 消费状态

| 项 | 值 |
|------|-----|
| 落盘日期 | 2026-12-18 |
| 评审状态 | 已采纳：2026-12-18 用户批准按 6.x 路线方案完整实施；M0 探针结果已归档 |
| 兼容性 | 新增表/迁移脚本采用 expand/contract；不删除既有表/列；不引入 EF Core 迁移框架 |
| 触发原因 | Ops/消息/投影新能力将新增多张 PalORM 表，但当前 DDL 仅在 `docs/sql/` 手工文档中，PalORM 无迁移引擎；生产升级缺少可重复执行的引导/校验手段 |

## 背景

1. 当前三方言 schema 真源为 `docs/sql/{sqlite,postgresql,mysql}/000_schema.sql`，并有多份手工 `docs/sql/migration-*.md`；应用需要自己复制/执行 DDL。
2. PalORM 适配层没有迁移框架；EF Core 栈（含 EF Migration）将在 6.0.0 删除（ADR-043），删除后不能把迁移能力继续寄望于 EF。
3. 本方案将新增：`saga_decisions`（ADR-044）、消息重试/DLQ 表（ADR-046）、`projection_read_models`/`projection_generations`/`projection_generation_checkpoints`（ADR-047）以及可能的索引/列扩展。
4. 仓库已有 `docs/release.md` 发布与 changelog 流程、以及“新表/行为变更三方一致”的门禁纪律；需要把 schema 变更纳入同提交验证，而不是散落在文档。
5. SQLite 时间列在 PalORM 与 Dapper 栈的文本编码不兼容（`SqlitePalOrmExtensions` 注释已声明）；从 Dapper/EF 迁移到 PalORM 需要明确数据迁移边界。

## 方案

| 方案 | 做法 | 优点 | 缺点 | 结论 |
|---|---|---|---|---|
| A 维持现状：仅 docs/sql + 手写迁移说明 | 不新增分发/API | 零实现 | 新表增多后升级易漏/不可重入；PalORM 用户无标准引导 | 否决长期维持 |
| **B DDL 真源 + 可发包资源 + 轻量迁移 API（推荐）** | 保持 `docs/sql/*/000_schema.sql` 真源；同提交校验/生成资源；新增版本表 `paldd_schema_migrations` + 幂等脚本执行 API（三方言，AOT 安全）；expand/contract | 升级可重复、可检查；不引入 EF；可与测试/工具共享真源 | 需维护迁移列表与三方言脚本；SQLite/PG/MySQL DDL 语法差异测试 | **采纳（轻量版）** |
| C 引入 EF Core Migration 引擎 | 保留 EF 迁移能力 | 生态成熟 | 已决定删 EF 栈，引入重心与依赖冲突 | 否决 |
| D 引入第三方迁移库（Flyway/Liquibase 等） | 外部工具管理 | 成熟 | 增加外部工具/许可/多语言栈，且与内嵌资源/AOT 集成弱 | 否决 |

### 建议的新增表清单（初始，最终以各 ADR 与 DDL 实现为准）

- `saga_decisions`（ADR-044，持久化人工决策/租约/审计）
- `message_delivery_failures`（ADR-046，重试/延迟/DLQ）
- `projection_read_models`、`projection_generations`、`projection_generation_checkpoints`（ADR-047）
- 必要时现有表的索引/列扩展（expand 先加、contract 延后）

## 决策

**采纳方案 B 的轻量版：`docs/sql` 为单一真源，DDL 随包分发；提供最小、可重复、AOT 安全的迁移引导 API；不引入 EF Migration 或第三方迁移引擎。**

1. **DDL 真源与校验**：`docs/sql/{sqlite,postgresql,mysql}/000_schema.sql` 为新库全量真源；新增/变更表同提交更新；建立机械校验（如测试/脚本）防止代码模型与 DDL 漂移；DDL 随 NuGet 包资源分发（或经 DRY 源嵌入），避免用户手工复制仓库文件。
2. **轻量迁移 API**：新增（如 `PalDDD.PalORM` 内）`IMigrationRunner`/扩展方法，读取内嵌迁移脚本、校验/创建 `paldd_schema_migrations(version, name, applied_at)`、按版本幂等执行；三方言分别提供脚本；只向前迁移（不提供自动回滚），回滚边界由文档说明；AOT 安全、无反射。
3. **演进策略**：采用 expand/contract：新列/新表先行，旧列/旧约束在下一 Major 才清理；每个迁移脚本带前置检查与失败中止，不在事务外留下半状态（依方言事务能力处理并在文档声明）。
4. **数据迁移与 5.x 升级**：提供 5.x→6.x 与 Dapper/EF→PalORM 的迁移指南（表映射、SQLite 时间编码、枚举 int、Saga 快照 JSON、只读/双写过渡与校验 SQL）；首版不承诺自动数据迁移器，明确人工/脚本步骤与回滚限制。
5. **与运维/健康集成**：启动时可可选校验 schema 版本（缺失/落后给出明确错误/Degraded），不强制自动迁移；运维入口提供版本查询；新表的保留/清理由 ADR-044/046/047 与 S1-04 协调。
6. **验收**：三方言真库新建/升级/重复执行/失败恢复测试；AOT 样本实跑迁移/校验；DDL 与模型一致；不引入 EF 依赖。

## 后果

### 正面
- PalORM 单栈用户获得统一、可重复的建表与升级方式，减少手工 DDL 漏表风险。
- 新功能所需的表结构有可追踪的版本与校验，与发布/测试同链路。
- 不引入 EF/外部迁移工具，保持依赖与 AOT 边界干净。

### 负面
- 需要维护三方言迁移脚本与版本逻辑，增加测试与文档量。
- 只向前迁移意味着回滚需要手工脚本/备份恢复，运维复杂度在文档与流程侧增加。
- Dapper/EF 到 PalORM 的数据迁移首版仍需人工/脚本配合，不是一键切换。

### 风险
- 三方言 DDL 事务/索引/类型差异导致迁移半失败：各脚本需方言级真库测试、失败中止策略与明确错误。
- 用户绕过迁移直接运行导致表缺失：启动校验/错误信息需清晰可操作；健康检查可标 Degraded。
- 旧 Dapper/EF SQLite 时间编码差异导致混库错乱：迁移指南必须禁止混用并给转换步骤。

## 替代方案（已评估并拒绝）

- **仅依赖 `docs/sql` 手工执行**：新表增多后不可持续、易漏，拒绝作为唯一方案（仍作为真源保留）。
- **引入 EF Core Migration/第三方迁移引擎**：与单栈收敛方向冲突、增加依赖与许可/运维面，拒绝。
- **自动数据迁移 Dapper/EF→PalORM**：首版范围与风险不可控，先提供可执行指南与校验 SQL，后续按需立项。
