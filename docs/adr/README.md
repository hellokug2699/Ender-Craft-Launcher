# 架构决策记录（ADR）

本目录记录 ECL 的正式架构决策。ADR 文件标题使用英文；背景、决策说明、备选方案、后果、验收标准和修订记录使用中文。代码标识、协议字段和状态值可保留 English。

ADR 不是功能愿望清单，也不是实施任务列表。它记录需要长期保留的架构选择、选择理由、替代方案、约束、代价及验证方式。纯产品构想优先写 Proposal；具体功能行为和验收细节优先写 Feature Spec；实施任务进入 Roadmap / Issue。

## 生命周期模型

ADR 将**决策生命周期**与**实施生命周期**分开记录。批准一项决策不代表已经实现，更不代表已经验证或投入生产。

### Decision Status（决策状态）

| Status | 中文含义 | 使用条件 |
|---|---|---|
| `Proposed` | 提案 / 待评审 | 方案正在讨论，尚未成为 ECL 的正式架构约束。不得据此宣称实现必须遵循该方案。 |
| `Accepted` | 决策已批准 | 已完成评审并决定采用；从此成为架构约束。**不表示已经开始实施、已经实现或已经投入使用。** |
| `Rejected` | 已拒绝 | 经评审决定不采用。保留记录及拒绝理由，避免重复讨论。 |
| `Superseded` | 已被取代 | 后续决策替代了本 ADR 的全部或明确范围。必须链接替代 ADR，并说明取代范围。 |
| `Deprecated` | 已废弃 | 不再推荐采用，但没有单一 ADR 完全取代；说明废弃原因及迁移方向。 |

### Implementation Status（实施状态）

| Status | 中文含义 | 使用条件 |
|---|---|---|
| `Not Started` | 尚未实施 | 决策已批准，但尚无实质实现工作。 |
| `In Progress` | 实施中 | 已开始实现，但范围尚未完成。 |
| `Implemented` | 已实现 | 约定范围已有实现，但验收或验证仍未全部完成。 |
| `Blocked` | 已阻塞 | 实施因外部依赖、政策/合规限制或其他当前无法由项目团队消除的因素而暂停；须记录阻塞原因、解除条件及计划复审时间。复审日期不代表自动解除阻塞。不得将其解释为实现失败或验收通过。 |
| `Verified` | 已验证 | 已完成约定验收，并有测试、构建、实机验证或其他可复核证据。 |
| `N/A` | 不适用 | 例如纯治理规则、已拒绝提案或不要求代码实施的决策。 |

### 两个状态如何组合

- `Proposed + Not Started`：正在讨论的方案，不构成正式约束。
- `Accepted + Not Started`：已经批准，但尚未开始实施。
- `Accepted + In Progress`：已经批准，正在实施。
- `Accepted + Implemented`：实现已完成，验证尚未全部完成。
- `Accepted + Blocked`：决策仍然有效，但实施被外部或暂不可控因素阻塞；解除阻塞后恢复相应实施状态。
- `Accepted + Verified`：实现及约定验收均已完成。
- `Rejected + N/A`：已拒绝，不应实施。
- `Superseded + N/A`：已被后续决策取代，保留历史记录。

`Accepted` 是决策状态，不是发布状态；`Verified` 也不自动代表已经进入 stable 发布频道。是否发布、发布到哪个频道，由发布流程单独决定。

## 状态变更规则

1. 新 ADR 默认从 `Proposed + Not Started` 开始。
2. 只有完成评审并明确批准后，才将 Decision Status 改为 `Accepted`。
3. 开始实质实现时，将 Implementation Status 改为 `In Progress`。
4. 实现代码完成但测试/验收未完成时，使用 `Implemented`，不得提前标为 `Verified`。
5. 只有验收标准全部满足，且存在可复核证据时，才使用 `Verified`。证据应链接到测试、PR、构建、实机验证记录或相关文档。
6. 若实现偏离已批准决策，应先记录偏差和原因；若架构选择本身改变，应创建新 ADR，并明确取代范围。
7. 被部分取代的 ADR 不得整份标记为 `Superseded`；应在正文明确哪些决策仍然有效、哪些被替代。
8. 不删除已拒绝、废弃或被取代的 ADR。它们是决策历史，后续文档应保留可追溯链接。
9. 不因 PR 合并、代码文件存在、界面已出现或开发者口头确认，就自动认定验收完成。
10. 状态变更应同步更新目录索引和修订记录。

## 评审最低要求

将 Proposed 改为 Accepted 前，ADR 至少应回答：

1. **问题与动机：** 现有架构的具体不足是什么？为什么现在需要决策？
2. **备选方案：** 至少考虑不改变现状及一个可行替代方案；说明选择与放弃的理由。
3. **边界与约束：** 决策适用于什么范围？明确不解决什么问题。
4. **代价与风险：** 长期维护成本、兼容性、安全性、迁移和回滚影响是什么？
5. **事实与假设：** 哪些已经通过代码、实验或文档验证？哪些仍是待验证假设？
6. **验收方式：** 如何判断决策被正确实现？需要哪些测试或实机验证？

若关键事实尚未验证，应保持 Proposed，或在 Accepted 决策中明确列出验证前置条件和禁止越过的安全边界。不要为了让文档看起来完整而编造确定性。

## 文档类型边界

| 文档类型 | 主要回答的问题 | 典型内容 |
|---|---|---|
| ADR | 我们为什么选择这种长期架构？ | 技术选型、模块边界、数据模型、安全边界、兼容性策略 |
| Proposal | 我们是否应该做这件事？ | 用户价值、目标、范围、竞品/替代方案、可行性 |
| Feature Spec | 功能具体应该如何表现？ | 用户流程、交互、状态、异常行为、验收条件；具体 UI 页面行为以已确认的页面规划为准 |
| Roadmap / Issue | 接下来由谁做什么？ | 任务拆分、优先级、依赖、进度 |

一份 ADR 可以引用 Feature Spec 或 Proposal，但不应把尚未批准的功能构想写成已确定的架构约束。Feature Spec 可以细化产品行为；对于 UI，已确认的页面规划是具体页面布局、交互与用户可见状态的基准，可以取代 ADR 中过时的局部 UI 假设，但不得改变其中仍然有效的领域架构决策。若页面规划要求改变安全、数据完整性、权限、模块边界、事务、兼容性或其他领域架构决策，必须修订或新增对应 ADR。

## 统一文件头

新 ADR 使用以下字段与顺序：

```markdown
# ADR NNNN: English Title

- Decision: Proposed
- Implementation: Not Started
- Date: YYYY-MM-DD
- Scope: 适用范围
- Related: [ADR NNNN](NNNN-example.md)（按需）
- Supersedes: [ADR NNNN](NNNN-example.md)（按需）
- Superseded by: [ADR NNNN](NNNN-example.md)（按需）

## 背景

## 决策

## 备选方案

## 后果

## 验收标准

## 修订记录
```

规则：

1. 编号使用四位数字，按创建顺序递增，不重复、不回收。
2. `Date` 是首次形成该决策的日期；后续修订写入“修订记录”，不修改首次日期。
3. ADR 文件标题使用英文；背景、决策和说明性正文使用中文；技术名词、代码、命令、协议字段和状态值保留原文。
4. `Related`、`Supersedes` 和 `Superseded by` 仅在存在关系时添加，使用相对 Markdown 链接。
5. 已批准 ADR 必须包含可验证的验收标准；纯探索保持 Proposed。
6. 旧 ADR 可以暂时保留旧版 `Status` 字段。迁移时必须依据实际实现证据映射，不得仅凭原状态名称推断已验证。
7. 任何状态不确定时采用更保守的值，并在修订记录说明判断依据。
8. ADR 正文记录架构决策；详细实现方案、私有实现位置和逐项开发任务放在相应文档中。

## 旧状态迁移参考

旧状态映射必须尊重项目维护者确认的实际进展，不得为了满足新字段而回退已经完成的实现或验证。

| 旧写法 | 本次迁移规则 |
|---|---|
| `Proposed` | `Decision: Proposed` + `Implementation: Not Started` |
| `Accepted` | `Decision: Accepted` + 按实际进度填写 Implementation |
| `Accepted (implementation pending)` | `Accepted + Not Started` |
| `In Progress` | `Accepted + In Progress` |
| `Completed` | 本项目既有 Completed 工作已由维护者确认经过实机检测，迁移为 `Accepted + Verified` |
| `Superseded` | `Decision: Superseded` + `Implementation: N/A` |

本次迁移中，原 `Completed` 状态保留为 `Verified`，没有要求重复进行实机检测；这次格式调整不改变技术决策、不撤销已完成工作，也不代表重新启动验收。今后新增或变更状态时，仍需按验收标准记录可复核证据。

## 最高优先级 UI 架构约束

[ADR 0050: ECL UI Architecture and Design System Overhaul](0050-ecl-ui-architecture-and-design-system-overhaul.md) 是 ECL **UI 全局架构与设计系统的最高优先级约束**，负责共享 Design System、Application Shell、全局导航职责、统一排版及 DPI/分辨率适配；其中固定深色模式的历史约束已由 [ADR 0073: Adaptive Light and Dark Theme Architecture](0073-adaptive-light-and-dark-theme-architecture.md) 局部取代。ADR 0073 专门规定 Light/Dark/System 模式、语义色板、主题资源切换与主题适配验收，不取代 ADR 0050 的其他全局 UI 决策。[ADR 0056: Right Auxiliary Rail and Inspector Integration](0056-right-auxiliary-rail-and-inspector-integration.md) 是右侧辅助区域的专门协调决策，具体规定 Rail 的组成、Inspector/Tools 模式职责与交互；三者按此分工共同生效，不存在 0056 或 0073 取代 0050 全文的关系。

具体页面的布局、信息组织、功能入口、页面内导航、交互流程、用户可见状态、文案和页面级验收，以已确认的 UI 页面规划（Feature Spec）为准。页面规划可以取代其他 ADR 中过时的局部 UI 假设，但不得改变该 ADR 中仍然有效的领域架构决策。

其他 Accepted ADR 继续约束各自领域的安全、隐私、权限、数据完整性、业务规则、模块边界、事务、并发、兼容性及持久化语义。发生跨领域或边界不清的冲突时，必须评审后再继续。ADR 0050 不会自动取代其他 ADR；需要正式取代领域决策时，仍须按生命周期规则记录范围与关系。

## 当前 ADR 索引

以下状态来自各 ADR 当前文件头。Implementation 的 `Verified` 表示既有工作已按项目实际验证状态确认；它不等同于 stable 发布状态。

| ADR | Decision | Implementation | 范围 |
|---|---|---|---|
| [0001 WPF + .NET 10 + 模块化单体](0001-wpf-dotnet10-modular-monolith.md) | Accepted | Verified | 应用基础架构 |
| [0002 元数据驱动的配置系统](0002-metadata-driven-configuration.md) | Accepted | Verified | 配置模型 |
| [0003 public 与 private 仓库分离](0003-public-private-repository-split.md) | Accepted | Verified | 仓库边界 |
| [0004 分阶段启动流水线与 Dry Run](0004-staged-launch-pipeline.md) | Accepted | Verified | 游戏启动流程 |
| [0005 四档下载源策略](0005-download-source-strategy.md) | Accepted | Verified | 下载源策略 |
| [0006 Java 选择、兼容性检查与自动下载](0006-java-management.md) | Accepted | Verified | Java 管理（部分规则由 0014 取代） |
| [0007 加载器安装与组件分发](0007-loaders-and-components.md) | Accepted | Verified | 加载器与组件 |
| [0008 Forge 与 NeoForge 安装器 processors](0008-forge-neoforge-installers.md) | Accepted | Verified | 加载器安装 |
| [0009 CurseForge API 集成与凭据注入](0009-curseforge-integration.md) | Superseded | N/A | CurseForge 客户端集成 |
| [0010 CurseForge 改由私有代理转发](0010-curseforge-private-proxy.md) | Superseded | Verified | 历史决策（由 0069 取代；原实施已验证） |
| [0011 全局下载任务与页面解耦](0011-download-task-boundary.md) | Superseded | N/A | 下载任务模型 |
| [0012 整合包归档提取安全边界](0012-modpack-archive-extraction-boundary.md) | Accepted | Implemented | 归档安全 |
| [0013 分支驱动的版本与发布频道](0013-branch-based-versioning-and-release-channels.md) | Accepted | Implemented | 版本与发布 |
| [0014 Java 运行时优先级与兼容性策略](0014-java-runtime-priority-and-compatibility-policy.md) | Accepted | Verified | Java 选择与兼容性 |
| [0015 按进程隔离的游戏日志会话与诊断证据](0015-process-scoped-game-log-sessions-and-diagnostics.md) | Accepted | Verified | 日志与诊断 |
| [0016 独立 Bootstrapper 与安全部署边界](0016-independent-bootstrapper-and-safe-deployment-boundaries.md) | Superseded | N/A | 历史决策（由 0051 统一取代） |
| [0017 图形化首次安装程序](0017-graphical-first-run-installer.md) | Superseded | N/A | 历史决策（由 0051 统一取代） |
| [0018 Minecraft 工作区与实例存储位置](0018-minecraft-workspace-and-instance-storage.md) | Accepted | Verified | 工作区与实例存储 |
| [0019 内存压力下的进程保活与诊断连续性](0019-memory-pressure-process-survival-and-diagnostic-continuity.md) | Accepted | Verified | 进程生存与诊断 |
| [0020 下载临时产物生命周期与失败清理](0020-download-artifact-lifecycle-and-cleanup.md) | Accepted | Implemented | 下载临时文件 |
| [0021 WPF 交互反馈与轻量动效系统](0021-wpf-interaction-and-motion-system.md) | Accepted | Implemented | WPF 交互、统一操作确认与影响说明 |
| [0022 存储空间分析与安全清理中心](0022-storage-analysis-and-safe-cleanup-center.md) | Accepted | Implemented | ECL/Minecraft 资源清理、跨卷空间健康、系统盘告警与受控系统临时数据清理 |
| [0023 多实例来源目录登记与统一扫描](0023-multi-root-instance-discovery.md) | Accepted | Implemented | 多实例发现 |
| [0024 用户授权的自签名代码证书信任](0024-user-authorized-self-signed-code-signing.md) | Accepted | Implemented | 代码签名信任 |
| [0025 Installer 首次启动完整性确认向导](0025-installer-first-launch-integrity-confirmation.md) | Accepted | Implemented | 安装前完整性确认 |
| [0026 实例工作台的存档、多人游戏与最近访问](0026-instance-workbench-worlds-servers-and-recent-access.md) | Accepted | Implemented | 实例工作台 |
| [0027 原生 C# 世界分析与编辑引擎](0027-native-world-engine.md) | Accepted | Implemented | 世界引擎、NBT 编辑器、语义本地化与编辑校验 |
| [0028 世界种子与生成规则分析功能提议](0028-world-generation-analysis.md) | Accepted | Implemented | 世界生成分析 Addition |
| [0029 Installer、Bootstrapper 与 Uninstaller 的生命周期边界](0029-installer-bootstrapper-uninstaller-lifecycle.md) | Accepted | Implemented | 安装、离线 Bootstrapper 引导、清洁重装与卸载边界 |
| [0030 世界诊断与区块异常定位联动](0030-world-diagnostics-and-chunk-fault-workflow.md) | Accepted | Implemented | 世界诊断 |
| [0031 多维度世界架构与存储解析](0031-multi-dimension-world-architecture.md) | Accepted | Implemented | 多维度架构 |
| [0032 原生功能入口与按需 Additions 扩展体系](0032-native-feature-interfaces-and-optional-additions.md) | Accepted | Implemented | 功能扩展与数据分发 |
| [0033 本地 Minecraft 全面诊断与知识引擎](0033-local-minecraft-diagnostic-and-knowledge-engine.md) | Accepted | Implemented | 本地诊断与知识库 |
| [0034 ECL 自身完整性与可恢复安装架构](0034-ecl-self-integrity-and-recovery.md) | Superseded | N/A | 历史决策（由 0051 统一取代） |
| [0035 Offline Minecraft Knowledge Library as an Optional Addition](0035-offline-minecraft-knowledge-library.md) | Superseded | N/A | 离线知识库方向（由 0036 取代主要交付方式） |
| [0036 Embedded Browser for Minecraft Knowledge Access](0036-embedded-browser-for-minecraft-knowledge.md) | Superseded | N/A | 历史受限知识浏览器决策（由 0074 全面取代） |
| [0037 Account Appearance and Local Wardrobe Architecture](0037-account-appearance-and-local-wardrobe.md) | Superseded | N/A | 历史决策（由 0070 取代） |
| [0038 Authlib-Injector Texture Upload Protocol Support](0038-authlib-injector-texture-upload-protocol.md) | Superseded | N/A | 历史协议决策（由 0070 取代；技术记录保留） |
| [0039 Application Runtime Lifecycle and Graceful Shutdown](0039-application-runtime-lifecycle-and-graceful-shutdown.md) | Accepted | Implemented | 应用运行时生命周期与优雅关闭 |
| [0040 原版工具集作为独立官方 Addition](0040-vanilla-toolkit-addition.md) | Accepted | Implemented | 原版查询、模拟、计算与本地资源解析 |
| [0041 Minecraft 性能监控与性能分析架构](0041-minecraft-performance-monitoring-and-profiling-architecture.md) | Accepted | Implemented | 性能监控、卡死检测、Profiler 与诊断联动 |
| [0042 Instance File Explorer and Crash Report Workflow](0042-instance-file-explorer-and-crash-report-workflow.md) | Accepted | Implemented | 原生实例文件管理、Instance Inventory、资源扫描、模组图标提取、统一确认与安全删除及崩溃诊断 |
| [0043 Minecraft 威胁防护与安全分析架构](0043-minecraft-threat-protection-and-security-analysis.md) | Accepted | Implemented | Minecraft 安全引擎、Provider/Worker、文件情报、风险评估、启动前安全检查、签名更新与用户自主决策 |
| [0044 本地优先网络诊断 Addition 与数据主权](0044-local-first-network-diagnostics-and-data-sovereignty.md) | Accepted | Implemented | 网络连通性与延迟诊断、Addition 边界及本地数据主权 |
| [0045 原生 Instance Engine 架构与能力边界](0045-native-instance-engine-architecture.md) | Accepted | Implemented | 原生实例引擎、Core/Addition 边界与实施优先级 |
| [0046 实例稳定身份与元数据模型](0046-instance-identity-and-metadata.md) | Accepted | Implemented | InstanceId、迁移/克隆身份语义与元数据 |
| [0047 实例变更事务与并发控制](0047-instance-transactions-and-concurrency-control.md) | Accepted | Implemented | 实例级写入协调、事务、冲突检测与恢复 |
| [0048 实例快照与恢复架构](0048-instance-snapshots-and-recovery.md) | Accepted | Implemented | 用户快照、事务恢复材料、差异比较与恢复 |
| [0049：原生 GitHub 项目中心与仓库资源边界](0049-native-github-integration-and-repository-bounded-navigation.md) | Accepted | Implemented | GitHub 项目中心 Addition、ECL 原生渲染、GitHub App 最小权限与仓库内资源解析 |
| [0050 ECL UI Architecture and Design System Overhaul](0050-ecl-ui-architecture-and-design-system-overhaul.md) | Accepted | Implemented | UI 设计系统、Application Shell、全局导航、Right Auxiliary Rail 全局视觉、排版与 DPI 适配（UI 领域最高优先级；Rail 具体职责由 0056 细化） |
| [0051 统一安装、更新与恢复架构](0051-unified-installation-update-and-recovery-architecture.md) | Accepted | Implemented | Installer 离线释放 Bootstrapper Bootstrap Payload、受控清洁重装、更新源容灾、发布验证、部署、Repair Mode 与离线恢复 |
| [0052 Unified Dialog Engine and Incremental Migration](0052-unified-dialog-engine-and-incremental-migration.md) | Accepted | Implemented | 统一弹窗引擎、应用内背景暗化、模态交互与旧弹窗渐进迁移 |
| [0053 Additions 能力权限模型与用户授权流程](0053-addition-capability-permission-and-user-consent.md) | Accepted | Implemented | 扩展权限声明、安装前知情授权、宿主能力执行控制与撤销 |
| [0054 Addition 注册表、清单与生命周期治理](0054-addition-registry-and-manifest-governance.md) | Accepted | Implemented | 官方 Addition 统一目录、Manifest、登记审核、生命周期与既有扩展 ADR 迁移 |
| [0055 ECL 混合工作区与原生工具平台架构](0055-ecl-hybrid-workspace-and-native-tool-platform-architecture.md) | Accepted | Implemented | Workspace Core、Native UI SDK、独立进程 Addition Runtime、IPC、Event Bus、资源边界与会话启动恢复 |
| [0056 Right Auxiliary Rail and Inspector Integration](0056-right-auxiliary-rail-and-inspector-integration.md) | Accepted | Implemented | Right Auxiliary Rail：协调右侧 Tools 与 Inspector 两种模式 |
| [0057 ECL Multiplayer Session Architecture](0057-ecl-multiplayer-session-architecture.md) | Accepted | Implemented | ECL Multiplayer Addition、私人会话、网络传输适配、环境兼容检查与模组安全边界 |
| [0058 Resource Pack Studio Architecture](0058-resource-pack-studio-architecture.md) | Accepted | Implemented | Resource Pack Studio Addition、资源发现、状态变体预览、按需渲染与安全能力复用 |
| [0059 Shader Studio and Standard Scene Environment Architecture](0059-shader-studio-and-standard-scene-environment-architecture.md) | Accepted | Implemented | Shader Studio Addition、光影包分析与预览、固定标准场景、时间段取景及官方场景库治理 |
| [0060 Multi-Addition Visual Preview Composition Architecture](0060-multi-addition-visual-preview-composition.md) | Accepted | Implemented | Schematic Preview、Resource Pack Studio、Shader Studio 的独立与组合预览模式、统一会话及跨 Addition 协作规范 |
| [0061 ECL AI Conversation and Capability Architecture](0061-ecl-ai-conversation-and-capability-architecture.md) | Accepted | Implemented | ECL AI：Chat、Knowledge、Diagnostic、推理后端、受控搜索、对话/上下文、数据隐私与安全边界（Harness 执行层由 0062 细化） |
| [0062 ECL AI Agent Runtime and Orchestration Architecture](0062-ecl-ai-agent-runtime-and-orchestration-architecture.md) | Accepted | Implemented | 独立 Agent Runtime Addition、Target/Plan/Task Scheduler、受控执行、Changes 审查、验证与恢复 |
| [0063 ECL Player Workspace Architecture](0063-ecl-player-workspace-architecture.md) | Accepted | Implemented | 不限定用途的通用玩家工作空间：表格、目标与任务、项目资料、数据导入导出及玩家数据自主权 |
| [0064 Map Art Studio Architecture](0064-map-art-studio-architecture.md) | Accepted | Implemented | Map Art Studio Addition、单张/多地图画布、图片与地图数据导入、颜色映射、材料优化及可选投影预览组合 |
| [0065 OAuth Login Session Termination and Authentication Safety](0065-oauth-login-session-termination-and-authentication-safety.md) | Accepted | Implemented | Microsoft OAuth 会话终止、回调隔离和并发提交门已实现；真实端到端验证尚未完成 |
| [0066 Non-Elevated Execution Requirement and Bootstrap Enforcement](0066-non-elevated-execution-requirement-and-bootstrap-enforcement.md) | Accepted | Verified | ECL 非提权运行原则、Bootstrapper 最早期权限检查、管理员账户与提升令牌区分及拒绝启动 |
| [0067 ECL Music Player and Minecraft Audio Bridge Architecture](0067-ecl-music-player-and-minecraft-audio-bridge-architecture.md) | Accepted | Implemented | ECL Music Player、Core 托管音频播放、Java Agent 游戏内音量桥接、跨版本/Loader 兼容性与进程修改授权 |
| [0068 ECL Media Processing and Editing Architecture](0068-ecl-media-engine-and-format-conversion-architecture.md) | Accepted | Implemented | 独立媒体处理 Addition、图片/音频/视频识别转换与基础编辑、预览可视化、临时工作区与源文件安全提交、可替换后端及平台保护措施边界 |
| [0069 Server-Side CurseForge Credential Proxy and Adaptive Download Architecture](0069-client-side-curseforge-auth-and-adaptive-download-architecture.md) | Accepted | Blocked | ECL 云端服务端持有 CurseForge API Key 并代理 API 请求、客户端直连 CDN、统一下载协调、全局资源预算、自适应 Range、多源回退及既有 Artifact Lifecycle 保留 |
| [0070 Account Appearance and Appearance Enhance Addition Architecture](0070-account-appearance-and-appearance-enhance-addition-architecture.md) | Accepted | Implemented | Core 基础外观读取与 2D 展示、Appearance Enhance Addition、衣柜及账户类型能力边界 |
| [0071 Self-Contained Installer Executable and Embedded Deployment Media](0071-self-contained-installer-and-embedded-deployment-media.md) | Accepted | Implemented | Installer 单文件分发、嵌入完整介质、自包含 Bootstrapper 与无运行时安装 |
| [0072 Separation of Human-Facing Releases and Channel Update Feeds](0072-separation-of-human-facing-releases-and-channel-update-feeds.md) | Accepted | Implemented | 人工 Release 仅两个 EXE、Cloudflare Pages 静态频道 Feed、三个机器专用 GitHub Package Releases、三频道隔离发布、首次迁移及不可变 Package URL 安全校验 |
| [0073 Adaptive Light and Dark Theme Architecture](0073-adaptive-light-and-dark-theme-architecture.md) | Accepted | Verified | ECL Light/Dark/System 主题模式、语义色板、运行时资源切换、窗口与控件主题适配及可访问性验收 |
| [0074 ECL Browser Platform and Protection Architecture](0074-ecl-browser-platform-and-protection-architecture.md) | Accepted | Implemented | 通用浏览器、Chromium 宿主隔离、Profile、内容过滤、威胁情报与下载安全 |
| [0075 GPL-3.0-only and Third-Party License Governance](0075-gpl-3-only-and-third-party-license-governance.md) | Accepted | Verified | GPL 的用户自由与 copyleft 目的、下游商业/竞争自由、ECL 原创贡献独立授权、第三方原始许可义务及禁止闭源/ARR 依赖 |
| [0076 Separate Licensing for Visual Assets and Brand Identity](0076-separate-licensing-for-visual-assets-and-brand-identity.md) | Accepted | Verified | ECL 原创视觉作品采用 CC BY-SA 4.0、允许商业复用、署名与相同方式共享，并区分第三方素材及品牌身份 |
| [0077 Recipe Explorer and L3 Hybrid Modpack Indexing Architecture](0077-recipe-explorer-and-hybrid-modpack-indexing-architecture.md) | Accepted | Implemented | JEI/EMI 风格独立配方图鉴 Addition、L1 离线原版/模组/数据包静态索引、L3 运行时快照桥接与递归合成树原料计算 |
