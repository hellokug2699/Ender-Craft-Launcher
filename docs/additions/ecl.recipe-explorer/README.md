# ECL Recipe Explorer

- Addition ID: `ecl.recipe-explorer`
- Type: `Feature`
- Category: Gameplay & Modpack Tools
- Registry Status: `In Development`
- Current Version: 尚未发布

## 概述

ECL Recipe Explorer 是独立于 `ecl.vanilla-toolkit` 的 JEI/EMI 风格全面配方图鉴 Feature Addition。它采用 **L3 混合索引架构**：离线状态下可直接扫描所选实例的原版 JAR、模组 JAR 与数据包配方；若实例存在运行时导出的 `.ecl/recipe-snapshot.json`（或通过手动导入），则自动覆盖合并 KubeJS / CraftTweaker 等魔改后的最终配方。

## 功能范围

- **L1 离线静态扫描（`index.build`）**：有界解析 `client.jar`、`mods/*.jar`、`saves/*/datapacks/*.zip` 内的配方 JSON（兼容 1.13–1.20.6 `recipes/` 与 1.21+ `recipe/`）、物品 Tag 递归展开与 `zh_cn`/`en_us` 双语译名，并检测 KubeJS / CraftTweaker 脚本。
- **L3 运行时快照桥接（`snapshot.import` / `bridge.spec`）**：遵循 Schema v1 自动合并 `.ecl/recipe-snapshot.json`，支持 `removedRecipeIds` 覆盖与动态模组配方精准同步。
- **JEI 风格查询（`recipe.search` / `recipe.lookup` / `recipe.uses` / `recipe.categories`）**：支持中英文名/ID/命名空间/类型检索、催化器 PNG 图标提取、世界内流体交互布局（`in_world`）、源质/魔力/灵气/RF/流体扩展资源消耗条、合成查询（R）与含 `#tag` 匹配的用途反查（U）。
- **EMI 风格递归合成树（`recipe.tree`）**：带环保护与深度上限的多层合成展开与基础原材料组数统计。
- **村民交易、战利品表与矿物维度指引（`villager.trades` / `loot.search` / `ore.guide` / `dimension.guide`）**：支持版本化矿物 Y 层峰值、JER/CoFH 实测覆盖与维度 DIM 值速查。
- **模块化机械 3D 结构与投影联动（`machine.list` / `machine.preview` / `machine.export-nbt`）**：解析 `config/modularmachinery/machinery/*.json` 并提供 Native UI `voxel3d` 3D 预览、材料统计及原版 Structure `.nbt` 导出（可直接接入 `ecl.schematic-preview`）。

## 架构边界

- 与 `ecl.vanilla-toolkit` 职责和权限严格解耦，不扩大纯原版工具的权限面。
- 对受管理实例始终保持只读访问，不修改任何模组 JAR、数据包或存档文件。
- 业务代码运行在隔离 `AdditionRuntime` 进程中，经宿主受控文件与归档网关读取数据。

## 兼容性与发布

- Core API Compatibility：`1.0.0`–`1.0.0`（已在 `manifest.json` 定义）
- Release Assets：暂无（待正式发布资产上传与目录签名后升为 `Available`）
- License：`GPL-3.0-only`

## 相关文档

- [ADR 0077：Recipe Explorer and L3 Hybrid Modpack Indexing Architecture](../../adr/0077-recipe-explorer-and-hybrid-modpack-indexing-architecture.md)
- [ADR 0040：Vanilla Toolkit 扩展](../../adr/0040-vanilla-toolkit-addition.md)
- [ADR 0053：Additions 能力权限模型与用户授权流程](../../adr/0053-addition-capability-permission-and-user-consent.md)
- [ADR 0054：Addition 注册表、清单与生命周期治理](../../adr/0054-addition-registry-and-manifest-governance.md)

## 修订记录

- 2026-12-30：登记 `ecl.recipe-explorer` 并完成 L3 混合配方索引引擎、工具中心原生入口页、ADR 0077 与端到端测试；状态保持 `In Development`，待正式发布资产上传与目录签名后升为 `Available`。
