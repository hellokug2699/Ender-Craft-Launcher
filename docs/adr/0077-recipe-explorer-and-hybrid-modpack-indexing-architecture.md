# ADR 0077: Recipe Explorer and L3 Hybrid Modpack Indexing Architecture

- Decision: Accepted
- Implementation: Implemented
- Date: 2026-12-30
- Scope: JEI/EMI 风格全面配方图鉴 Addition 边界、与 Vanilla Toolkit 的权限解耦、L1 离线静态扫描与 L3 运行时配方快照混合索引、合成树原材料计算
- Related: [ADR 0032：原生功能入口与按需 Additions 扩展体系](0032-native-feature-interfaces-and-optional-additions.md)、[ADR 0040：Vanilla Toolkit 扩展](0040-vanilla-toolkit-addition.md)、[ADR 0053：Additions 能力权限模型与用户授权流程](0053-addition-capability-permission-and-user-consent.md)、[ADR 0054：Addition 注册表、清单与生命周期治理](0054-addition-registry-and-manifest-governance.md)、[ADR 0055：ECL 混合工作区与原生工具平台架构](0055-ecl-hybrid-workspace-and-native-tool-platform-architecture.md)、[ECL Recipe Explorer Addition 登记](../additions/ecl.recipe-explorer/README.md)

## 背景

玩家在游玩大型模组整合包（如 Fabric / NeoForge / Forge 整合包）时，常希望在启动游戏前或游戏外也能像 JEI / EMI 一样快速检索物品、查询合成配方（R）、反查物品用途（U）并规划多层合成树与原材料汇总。

现有官方扩展 `ecl.vanilla-toolkit`（ADR 0040）严格定位为纯原版离线计算与注册表工具，不接触实例文件或模组 JAR。若将整合包 JAR 扫描、数据包遍历和魔改配方同步塞入 `ecl.vanilla-toolkit`，会破坏 ADR 0053 最小权限原则，使仅使用原版坐标/附魔计算的用户被迫授予实例与归档读取权限。

同时，整合包常包含 KubeJS（`kubejs/server_scripts/*.js`）、CraftTweaker（`scripts/*.zs`）及 Java 动态注册配方；试图在启动器端静态执行任意 JS / ZenScript / 模组字节码不仅复杂度失控，也无法保证与游戏内最终 `RecipeManager` 一致。

## 决策

### 1. 独立设立 Feature Addition `ecl.recipe-explorer`

将全面配方图鉴独立登记为官方 Feature Addition `ecl.recipe-explorer`（**配方图鉴 / Recipe Explorer**），与 `ecl.vanilla-toolkit` 保持清晰边界：

- `ecl.vanilla-toolkit` 继续专注纯原版离线工具与静态 `ecl.vanilla-toolkit-data`，不申请实例文件与归档权限。
- `ecl.recipe-explorer` 仅申请只读实例元数据、目录列举、文件读取与归档读取权限，以及自有索引元数据存储权限，绝不修改游戏存档或模组 JAR。

### 2. 采用 L3 混合索引架构（L1 离线静态扫描 + L3 运行时配方快照桥接）

为兼顾“不开游戏立即可用”与“魔改整合包 100% 精准还原”，采用双层混合索引：

- **L1 离线静态索引（零 Java 进程依赖）**：
  - 通过宿主受控归档与实例文件网关扫描原版版本 JAR、启用中的 `mods/*.jar` 及指定存档 `saves/<world>/datapacks/*.zip`；
  - 提取 `data/<ns>/recipe(s)/*.json`（支持 1.13–1.20.6 与 1.21+ 双目录规范）、`data/<ns>/tags/item(s)/*.json`（支持 `#tag` 递归展开与 `replace: true`）以及 `assets/<ns>/lang/zh_cn.json` / `en_us.json` 双语译名；
  - 解析原版工作台有序/无序、熔炉/高炉/烟熏炉/营火、切石机、锻造台，以及通用数据驱动模组机器配方（如 Create、Mekanism、AE2、Thermal 等）；
  - 自动检测实例内是否存在 KubeJS / CraftTweaker 脚本，并在未加载 L3 快照时显式给出提示。
- **L3 运行时配方快照桥接（`.ecl/recipe-snapshot.json`，Schema v1）**：
  - 定义版本化只读快照协议（`schemaVersion: 1`），记录游戏内完整加载 KubeJS / CraftTweaker / 动态模组后的最终 `removedRecipeIds`、`recipes`、`tags` 与 `itemNames`；
  - 建立索引时自动检测并合并实例目录下的 `.ecl/recipe-snapshot.json`，也支持通过 `snapshot.import` 手动导入；
  - 合并后索引模式升级为 `Hybrid-L3-RuntimeVerified`，每条配方均保留来源标记（`runtime-snapshot` / `mod-jar` / `datapack` / `vanilla-jar`）。

### 3. 提供 JEI / EMI 风格查询与递归合成树

- `recipe.search`：按物品 ID、中文名、英文名、模组命名空间或配方类型检索；
- `recipe.lookup`（R）：查询产出目标物品的全部配方并附带 `#tag` 成员样本；
- `recipe.uses`（U）：反查直接消耗该物品或消耗包含该物品之任意 `#tag` 的全部配方；
- `recipe.tree`：带环检测与深度上限（8 层）的递归合成树与基础原材料汇总计算（含组/余数换算）。

## 备选方案

### 方案 A：将模组配方扫描合并进 `ecl.vanilla-toolkit`

不采用。会扩大原版工具的权限面，并混淆纯原版静态数据与实例级动态模组扫描的职责边界。

### 方案 B：在 C# 中静态解析执行 KubeJS / CraftTweaker 脚本

不采用。魔改脚本支持任意控制流、条件判断与模组运行时对象，纯静态解释永远无法做到 100% 准确且维护成本极高。

## 后果

- 用户无需启动游戏即可离线检索 70%–85%+ 的标准模组与原版配方；
- 魔改整合包接入轻量运行时快照协议后即可达到 100% 最终配方一致，且无需在 ECL 中嵌入任何 JS/Java 解释器；
- `ecl.vanilla-toolkit` 保持最小权限与轻量交付。

## 验收标准

- 在隔离 `AdditionRuntime` 中完成对原版/模组 JAR 与数据包的离线静态扫描，正确解析有序/无序、烧炼与自定义模组机器配方、递归 `#tag` 展开与中英文名称；
- 验证 KubeJS / CraftTweaker 目录检测与提示；
- 验证 L3 运行时快照自动合并与手动导入：正确移除 `removedRecipeIds` 并将魔改配方标记为 `runtime-snapshot`；
- 验证 `recipe.lookup`、`recipe.uses`（含通过 `#tag` 间接匹配）与 `recipe.tree` 递归原料计算（含环保护）；
- 通过 `ECL.AdditionValidator`、`check_docs.py` 及工具中心原生页面测试。

## 修订记录

- 2026-12-30：确立 `ecl.recipe-explorer` 独立 Feature Addition 定位与 L3 混合配方索引架构，并完成核心模块、工具中心入口、注册清单与端到端测试，状态标记为 `Accepted` / `Implemented`。
- 2026-12-30：补充全代际版本适配（1.7.10 Forge/NEI/MineTweaker3、1.12.2 Forge/Cleanroom/CraftTweaker/GroovyScript/JER/JED/CoFH/ModularMachinery、1.13–1.20.6 与 1.21+）、500+ 模组分批增量索引、JEI 3×3 图形化界面、村民交易与战利品表以及版本化矿物 Y 层峰值与维度（DIM 值）指引。
- 2026-12-30：补充 JEI 分类催化器 PNG 图标提取（L1 JAR 纹理缓存 + L3 覆盖）、世界内流体/交互配方卡片（`in_world`）、统一扩展资源消耗展示（源质/魔力/灵气/LP/RF/流体/气体）以及 ModularMachinery 3D 多方块蓝图预览与 `.nbt` 投影联动（兼容 `ecl.schematic-preview`）。
