# 架构总览

## 1. 目标

ECL 是一个 Windows 优先的 Minecraft 启动器，目标能力对齐 HMCL / PCL2：

- 原版与多加载器安装、实例隔离、Java 管理。
- 微软登录、离线账户、第三方认证。
- Mod / 整合包 / 资源包 / 光影管理。
- 稳定、可诊断、可扩展的启动与更新链路。

同时保留自己的设计空间：配置项由元数据驱动、启动流程分阶段可观测、模块边界清晰、UI 只是薄壳。

当前版本（v0.8）已完成原版安装、Java 管理与加载器安装：版本/资源/库/日志下载、natives 解压、EULA、逐实例 Java 选择、兼容性检查、Mojang/Adoptium/Zulu/Liberica Java 运行时下载、Fabric（含 Fabric API）、Forge/NeoForge（含安装器 processors）与 Cleanroom 安装、OptiFine 显式安装；Mod/整合包/资源包管理、CurseForge 与 Modrinth 搜索/远程下载、崩溃分析、脱敏诊断包、下载暂停/速度与自定义 JVM 预设也已接入。UI 在 v0.8 完成 launcher-first 重构：主页只负责启动与版本情报，所有下载集中到「下载」页。Microsoft 与 Authlib-Injector/Yggdrasil 账户认证已实现；账户中心的注销、凭据清理与失效重认证体验仍待完善。首次启动向导本阶段暂缓。

## 2. 设计原则

1. **模块化单体**：一个进程、一个发布物，但按职责拆项目；避免过早微服务化。
2. **UI 薄、逻辑厚**：业务逻辑不依赖 WPF，可在 CLI 和单元测试中复用。
3. **元数据优先**：配置项、可见性、校验、作用域都声明在定义里，UI 与 CLI 从定义生成。
4. **显式失败**：可预期失败用 `Result` / `LaunchReport` 表达，错误带稳定 Code；异常只用于意外情况。
5. **可观测**：每个启动步骤都有状态、耗时和消息，日志同时写文件与调试输出。
6. **公开仓库不依赖私有仓库**：源码、文档、构建全部在 public；私有仓库只放签名证书与凭据。
7. **先正确再完整**：当前未实现的链路明确返回“未实现”，不伪装成功。

## 3. 模块与依赖

```mermaid
flowchart TD
    Core[ECL.Core<br/>路径/结果/日志/本地化]
    Config[ECL.Configuration<br/>元数据配置]
    Ops[ECL.Operations<br/>任务/进度/诊断]
    Download[ECL.Download<br/>下载源/HTTP/校验]
    Auth[ECL.Auth<br/>账户与离线 UUID]
    Java[ECL.Java<br/>Java 探测/要求/选择]
    MC[ECL.Minecraft<br/>实例/版本/安装/启动]
    App[ECL.App<br/>WPF + MVVM]
    Cli[ECL.Cli<br/>命令行]
    Tests[ECL.Tests]

    Config --> Core
    Download --> Core
    Download --> Config
    Download --> Ops
    Auth --> Core
    Java --> Core
    Java --> Download
    Java --> Ops
    MC --> Core
    MC --> Config
    MC --> Download
    MC --> Ops
    MC --> Auth
    MC --> Java
    App --> MC
    App --> Config
    App --> Auth
    App --> Java
    App --> Download
    App --> Ops
    App --> Core
    Cli --> MC
    Cli --> Config
    Cli --> Auth
    Cli --> Java
    Cli --> Download
    Cli --> Ops
    Cli --> Core
    Tests --> MC
    Tests --> Config
    Tests --> Download
    Tests --> Ops
    Tests --> Auth
    Tests --> Java
    Tests --> Core
```

依赖方向始终从“外壳”指向“能力”，模块之间不允许反向依赖 UI。

## 4. 项目职责

| 项目 | 职责 | 关键类型 |
| --- | --- | --- |
| `ECL.Core` | 应用路径、`Result`、JSON 约定、Serilog 配置、JSON 本地化 | `IAppPaths`, `Result<T>`, `EclJson`, `JsonLocalizer` |
| `ECL.Configuration` | 配置定义、注册表、全局/实例作用域、持久化、可见性 | `OptionDefinition<T>`, `OptionRegistry`, `ISettingsService` |
| `ECL.Operations` | 统一任务模型、状态/阶段、字节与项目进度、速度/ETA、停滞检测、失败归因、内存任务快照、嵌套任务作用域与业务进度桥接 | `OperationSnapshot`, `OperationState`, `IOperationService`, `IOperationStore`, `IOperationControl`, `OperationProgressBridge<T>`, `OperationScope`, `SpeedMeter`, `OperationErrors`, `OperationFormat` |
| `ECL.Download` | 下载源策略、官方↔BMCLAPI 映射、并发/重试/续传、哈希校验、流式进度与任务发布（存在上层业务任务时只转发进度） | `DownloadSourceResolver`, `IDownloadService`, `DownloadRequest`, `DownloadProgress` |
| `ECL.Auth` | 账户模型、离线 UUID、账户文件 | `Account`, `IAccountService`, `OfflineUuid` |
| `ECL.Java` | Java 版本解析、运行时探测、有效要求/证据合并、优先级选择、风险身份、32-64 位与内存校验、JVM 预设、Mojang/Adoptium/Zulu/Liberica 下载与解压（下载登记 `Java` 任务） | `JavaVersion`, `IJavaLocator`, `JavaRequirement`, `EffectiveJavaRequirements`, `JavaSelectionPlanner`, `JavaRiskIdentity`, `JvmPresets`, `IJavaInstallService` |
| `ECL.Minecraft` | 实例存储、版本 JSON/继承、版本清单分类、原版/加载器安装、加载器目录、Java 要求聚合与选择、启动计划、启动上下文与步骤、进程启动、Mod/整合包/资源包管理、缺失依赖解析、CurseForge/Modrinth API、统一搜索与下载、版本情报；安装、整合包导入、内容安装与依赖下载登记 Operation | `GameInstance`, `VanillaInstallService`, `IVersionCatalog`, `ILoaderCatalog`, `IJavaSelectionService`, `IJavaRequirementProvider`, `IModService`, `IModDependencyInstaller`, `IModpackService`, `ICurseForgeClient`, `ICurseForgeService`, `IModrinthClient`, `IContentSearchService`, `IContentInstallService`, `IVersionNewsService`, `ILaunchStep` |
| `ECL.Deployment` | 更新 Manifest schema/校验、RSA-PSS 签名验证、HTTPS 更新客户端、安全解包、staging、版本指针、切换与回滚；ADR 0034 自身完整性、Repair Mode 与本地恢复缓存 | `UpdateManifest`, `UpdateManifestParser`, `UpdateTrustStore`, `UpdateSignatureVerifier`, `SafeZipExtractor`, `UpdateLayout`, `UpdateInstaller`, `UpdateClient`, `SelfIntegrityVerifier`, `RecoveryCache`, `SelfRepairService` |
| `ECL.World` | 维度发现与存储解析、Region/Chunk/NBT、只读地图渲染、世界诊断与服务列表 | `DimensionDiscoveryService`, `DimensionId`, `WorldDimensionKey`, `WorldChunkReader`, `WorldDiagnosticsParser` |
| `ECL.Additions` | 官方扩展目录/签名、依赖规划、安装事务、按需能力加载 | `AdditionCatalogParser`, `AdditionPlanner`, `AdditionInstaller`, `AdditionRuntime` |
| `ECL.Knowledge` | 受限知识浏览器站点白名单、逐跳重定向、子资源策略与本地错误页 | `KnowledgeSitePolicy`, `KnowledgeErrorPage`, `KnowledgeAddressBarState` |
| `ECL.Wardrobe` | 本地衣柜、PNG 校验、账户外观 Provider 与 Authlib 材质上传协议 | `WardrobeStore`, `PngValidator`, `AuthlibTextureUploadClient` |
| `ECL.Diagnostics` | 本地日志/崩溃解析、知识库规则、证据链与诊断历史 | `DiagnosticEngine`, `KnowledgeBaseLoader`, `DiagnosticHistoryStore` |
| `ECL.VanillaToolkit` | 原版数据包校验、版本选择与 Registry 查询（官方 Addition 项目，位于 `additions/`） | `VanillaDataPackLoader`, `RegistryQueryService`, `InstalledVersionResources` |
| `ECL.Bootstrapper` | 读取当前版本指针、启动已安装版本、应用签名更新与回滚；ADR 0034 `--verify`/`--repair`；不覆盖运行中的主程序 | `ECL.Bootstrapper.exe` |
| `ECL.App` | WPF 外壳、MVVM、主题、页面、对话框、任务中心 | `ShellViewModel`, `IWorkspaceHost`, `DialogEngine`, `OutputPanelViewModel`, `InspectorViewModel`, `HomeViewModel`, `DownloadViewModel`, `InstancesViewModel`, `ModsViewModel`, `SettingsViewModel`, `OperationCenterViewModel` |
| `ECL.Cli` | 无 GUI 管理、调试启动链路、长任务进度输出 | `CliApplication`, `ParsedCommandLine`, `CliOperationReporter` |
| `ECL.Tests` | 单元测试与临时数据目录 | `TestEnvironment`, `FakeProcessLauncher` |

## 5. 组合根与生命周期

App 与 CLI 各自在入口建立 DI 容器，但使用同一组模块扩展方法：

```csharp
services.AddEclLogging(paths, console: false);
services.AddEclCore(paths, culture);
services.AddEclConfiguration();
services.AddEclDownload();
services.AddEclAuth();
services.AddEclJava();
services.AddEclMinecraft();
```

- 配置注册表在首次解析时聚合所有 `IOptionProvider`，因此新模块可以在自己的 `Add...` 中追加选项。
- 启动步骤通过 `IEnumerable<ILaunchStep>` 注入并按 `Order` 排序，新增步骤不需要改启动器。
- App 启动顺序：创建 `AppPaths` → 读取语言与实例下载位置 → 建立本地化器 → 构建容器 → 显示主窗口 → 异步加载实例、设置与版本情报。
- Shell 组合根额外注册：`IWorkspaceHost`（UI 无关的工作区登记与生命周期）、`DialogLayerViewModel` / `IDialogEngine`
  （统一弹窗）、`InspectorViewModel`、`OutputPanelViewModel`（复用 `OperationCenterViewModel`）与 `ShellViewModel`。
  `AppLogBuffer` 作为有界日志提供程序接入 `ILoggingBuilder`，只服务 Output 面板。详见 [ui-shell.md](ui-shell.md)。
- ADR 0039：`AddEclCore` 注册应用级生命周期协调器；`BeginStart`/`MarkRunning` 表达启动阶段，WPF `Closing` 与 CLI 退出都会等待受管理后台工作、停止步骤和登记资源完成。游戏进程与日志会话仍遵循 ADR 0015/0019 的独立生命周期。
- ADR 0032/0033/0036/0037/0040 的可选能力模块（Additions、Knowledge、Wardrobe、Diagnostics、Vanilla Toolkit）不进入普通启动链；目录、扩展与知识库只在用户进入对应功能时按需读取或加载。
- 语言切换标记为“需要重启”，XAML 中的静态文本由 `LocExtension` 在加载时解析。
- 页面根 `ScrollViewer` 启用 `behaviors:WheelScroll.IsEnabled`：指针位于嵌套 `ListBox`/内层滚动区时，先滚动最内层可滚动区域；到边界或不可滚动后把滚轮转交页面根滚动区，避免列表吞掉滚轮导致整页无法滚动。

## 6. 数据目录

数据目录默认 `%LOCALAPPDATA%\EnderCraftLauncher`，可通过以下优先级覆盖：显式 `--data-dir`（CLI）→ 环境变量 `ECL_DATA_DIR` → 可执行文件旁存在 `portable.flag`（`<程序目录>/data`）→ 用户本地数据目录。

“实例下载位置（.minecraft 目录）”是独立的 `<game>` 根目录，由全局设置 `launcher.minecraftDirectory` 控制（环境变量 `ECL_GAME_DIR` 可覆盖），默认等于数据目录。修改后需要重启；版本隔离始终开启，每个实例在 `<game>/instances/<id>/minecraft` 拥有独立游戏目录。

```text
<data>/                            # 启动器数据（配置、账户、日志、下载缓存）
├─ config/
│  ├─ global.json                  # 全局配置
│  └─ eula.json                    # EULA 同意记录
├─ accounts/
│  ├─ accounts.json                # 账户元数据与默认账户（不保存令牌）
│  └─ credentials.dat.<account-id> # Windows DPAPI 加密的账户凭据
├─ downloads/                      # 无实例时的文件下载目录
│  ├─ mods/  resourcepacks/  shaderpacks/  datapacks/  modpacks/
├─ java/                           # 启动器托管的 Java 运行时
├─ cache/                          # Cleanroom/Java/Forge 安装缓存
└─ logs/                           # ecl-YYYYMMDD.log 与 install/ 安装失败诊断

<game>/                            # 实例下载位置（.minecraft 目录）
├─ instances/
│  └─ <instance-id>/
│     ├─ instance.json             # 实例元数据（含加载器、组件版本、versionIsolation=true）
│     ├─ settings.json             # 实例作用域配置（按需创建）
│     ├─ logs/
│     └─ minecraft/                # 版本隔离后的游戏工作目录
│        ├─ mods/                  # *.jar 启用，*.jar.disabled 禁用
│        ├─ config/
│        ├─ saves/
│        ├─ resourcepacks/
│        ├─ shaderpacks/
│        ├─ datapacks/
│        ├─ logs/
│        ├─ natives/
│        └─ .ecl-modpack.json      # 整合包导入标记（按需创建）
├─ versions/<version-id>/          # 共享版本 JSON 与 jar
├─ libraries/                      # 共享 Maven 库
└─ assets/                         # 共享资源
```

实例 ID 采用 `slug-6位十六进制` 形式（例如 `survival-a1b2c3`），只允许小写字母、数字、点、下划线、连字符，避免路径穿越；显示名称与目录名解耦。

自建实例的 `minecraft/` 固定在 `instances/<id>/minecraft`；导入实例的 `instance.json` 可带一个外部 `gameDirectory`（共享 `.minecraft` 根或版本隔离目录），此时 ECL 只引用、不复制，也不会在删除实例时递归删除该目录。详见 7.9 与 [instance-import.md](instance-import.md)。

## 7. 核心流程

### 7.1 创建实例

1. UI/CLI 校验名称与版本格式。
2. UI 从 `IVersionCatalog` 读取 Mojang 版本清单，按正式版 / 快照版 / 愚人节版过滤后让用户选择；愚人节版本使用固定 ID 列表识别，因为正常快照也可能在 4 月 1 日发布。
3. `InstanceService` 生成唯一 ID 与 `VersionId`（加载器会追加后缀）。
4. `FileSystemInstanceStore` 创建目录、游戏子目录并原子写入 `instance.json`。
5. 实例作用域配置通过 `settings.json` 按需写入，未设置时继承全局。

### 7.2 安装原版版本

1. 按下载源策略获取版本清单（官方 / BMCLAPI 镜像候选）。
2. 找到实例对应的版本条目，下载版本 JSON；若存在 `inheritsFrom`，递归下载父版本并合并。
3. 下载 client jar、按当前 OS/架构与 rules 过滤后的依赖库（含 natives classifier）、资源索引、资源对象、日志配置。
4. SHA-1 校验；已存在且校验通过的文件直接跳过；失败文件自动尝试下一候选源。
5. natives 不在安装阶段解压，而是每次启动前解压到实例的 `minecraft/natives`，保证实例隔离。
6. 整个安装登记一个 `Install` 任务（阶段 + 项目/字节进度 + 取消/重试）；内部下载批次复用该任务，不再单独登记。

### 7.3 启动实例

详见 [launch-pipeline.md](launch-pipeline.md)。概要：

```text
Validate(100) → ResolveVersion(150) → ResolveJava(200) → CheckFiles(350)
→ ExtractNatives(360) → EnsureEula(370) → BuildCommand(400) → Start(500)
```

- Dry Run 只生成命令，不启动进程；缺少版本文件时降级为警告。
- 真实启动缺少 Java、关键文件或 EULA 同意时直接失败，并停在对应步骤。
- 每个步骤返回 `Success / Warning / Skipped / Failed`，UI 与 CLI 展示同一份报告。

### 7.4 Java 管理

1. 读取版本 JSON 的 `javaVersion`（权威来源）；缺失时按游戏版本推断最低主版本（1.16 及以下建议 Java 8，26.x 建议 Java 25）。
2. 按“实例指定 → 全局指定 → 自动选择 → 最高版本兜底”的顺序解析 Java。
3. `JavaCompatibility` 只判断“低于最低版本 / 未知 / 兼容”，不限制最高版本；UI 弹窗提示，实例可关闭检查。
4. 没有可用 Java 时，`IJavaInstallService` 从 Mojang Java 运行时索引下载对应 component 到 `<data>/java/<component>`，校验 SHA-1，处理目录、符号链接与执行位；下载过程登记 `Java` 任务（索引、清单、下载、解压、完成），可取消与重试。

详见 [java.md](java.md)。

### 7.5 加载器与组件

1. `ILoaderCatalog` 统一读取 Fabric Loader、Forge、NeoForge、Cleanroom、Fabric API、OptiFine 的可用版本，并附带能获取到的更新时间。
2. Fabric 使用 Meta 的 profile JSON 生成版本 JSON；Cleanroom 从官方安装器 zip 提取 `version.json` 并补全仓库 URL，不执行安装器进程。
3. Forge/NeoForge 从官方安装器读取 `install_profile.json` 与 `version.json`；spec 0 直接使用版本 JSON，spec 1+ 在下载原版/加载器文件后由 `ForgeProcessorRunner` 运行安装器 processors，产出打补丁的客户端 jar。
4. Fabric 实例强制安装 Fabric API；OptiFine 仅在用户显式选择且加载器为 Forge 或 Cleanroom 时下载到实例 `mods/`。
5. 启动时补充 Fabric 的 `arguments.jvm`、Forge/NeoForge 的 `${library_directory}`/`--launchTarget` 与 Cleanroom 旧式 `--tweakClass`；版本 ID 形如 `<游戏版本>-<加载器>-<加载器版本>`。

详见 [loaders.md](loaders.md)、[ADR 0007](adr/0007-loaders-and-components.md) 与 [ADR 0008](adr/0008-forge-neoforge-installers.md)。

### 7.6 配置解析

详见 [configuration.md](configuration.md)。概要：

- 全局选项只看 `config/global.json`。
- 实例选项只看 `instances/<id>/settings.json`；未设置时是否回退全局值由具体业务读取方显式决定，SettingsService 不自动合并两份配置。
- `Get` 与 `GetSource` 分别读取值和来源；UI 可用来源标记帮助用户理解设置来自默认值、全局文件还是实例文件。

### 7.7 CurseForge

详见 [curseforge.md](curseforge.md)。概要：

1. 所有 CurseForge API 请求都发往 ECL 自建代理，客户端使用官方 API 路径（`/v1/...`），代理注入 `x-api-key` 后转发到 CurseForge。代理服务端源码、内部路由与部署材料不在本仓库；客户端必须公开 endpoint 常量，状态命令也会显示 endpoint。ECL 不读取、不发送也不嵌入 key，构建过程不注入凭据。
2. 代理只转发 API；`edge.forgecdn.net` 等实际文件下载仍由 ECL 直接访问。
3. `CurseForgeClient` 负责搜索、项目/文件解析、批量文件查询、下载 URL、限流重试；不做磁盘缓存；只接受 CurseForge CDN 下载地址。
4. `CurseForgeService` 按实例游戏版本/加载器选择文件，递归安装必需依赖，写入 `minecraft/.ecl-curseforge.json`；安装过程登记 `Install` 任务，可取消与重试。
5. `ModpackService` 对 CurseForge `.zip` 批量解析 `manifest.json` 的 `files[]`，下载、校验、解压 overrides，并写入 `.ecl-modpack.json`；导入过程登记 `Import` 任务。
6. WPF 与 CLI 只调用 `ICurseForgeService` / `ICurseForgeClient`，不直接拼 HTTP。

### 7.8 Modrinth 与统一下载

1. `ModrinthClient` 访问 `https://api.modrinth.com/v2`，只负责搜索、项目/版本、依赖与文件 URL；只接受 `modrinth.com` / `*.modrinth.com` 的 HTTPS 文件地址。
2. `ContentSearchService` 把 CurseForge 与 Modrinth 的结果映射为统一的 `ContentHit`；来源过滤支持「全部 / 仅 CurseForge / 仅 Modrinth」，「全部」下两个平台并行请求并交错排列，不跨平台去重。
3. `ContentInstallService` 统一执行安装/下载：资源包、光影包、数据包按类型落入实例或 `<data>/downloads`；Modrinth Mod 递归补齐必需依赖；CurseForge Mod 复用 `CurseForgeService` 的依赖逻辑；每个入口只登记一个任务，内部导入与下载复用该任务。
4. 整合包无论来源先下载为归档（`.mrpack` / CurseForge `.zip`），再交给 `IModpackService` 导入；没有实例时可仅下载，或由 `ModpackArchiveInspector` 读取包内 `dependencies`/`manifest.json` 自动创建实例后导入。
5. `IDependencyResolver` 把缺失的强制依赖解析为 `ResolvedDependencyGraph`：Modrinth 优先，CurseForge 按精确 slug 回退；结果区分 `Resolved` / `NotFound` / `Ambiguous` / `Incompatible` / `Failed`。`ResolvedDependency` 携带来源、项目、版本、文件、URL、SHA-1 与大小，`IContentInstallService.InstallResolvedAsync` 直接安装该文件，安装阶段不再按 mod id 二次解析。
6. WPF 的内容管理集中在实例工作区（不再有独立“内容”页面）；下载页仍负责搜索、远程下载与整合包下载。
7. `MojangVersionNewsService` 读取 Mojang 版本清单，为「主页 → 新版本情报」提供数据；主页不承载任何下载动作。

### 7.9 删除实例与目录所有权

删除实例不是“删除一个目录”，而是按所有权逐项处理：

| 路径 | 所有权 | 仅移除记录 | 删除 ECL 托管数据 |
| --- | --- | --- | --- |
| `instances/<id>/instance.json`、`settings.json`、`logs/` | ECL | 删除 | 删除 |
| `instances/<id>/minecraft/`（自建实例） | ECL | 保留 | 删除 |
| 导入实例的 `GameDirectory` | 外部 | 保留 | 保留 |
| 被多个实例引用的 `GameDirectory` | 共享/外部 | 保留 | 保留 |

1. `InstanceService.GetDeletionPlanAsync` 生成 `InstanceDeletionPlan`：记录文件、日志、托管游戏目录和外部游戏目录分开列出，并标记 `CanDelete`、`Exists` 与共享引用。
2. `InstanceDeleteOptions` 只表达“仅移除记录”或“删除 ECL 托管数据”，不让 UI/CLI 自行拼接删除语义。
3. `FileSystemInstanceStore.DeleteAsync` 只删除计划中 `CanDelete = true` 的项；外部/共享目录即使调用方要求删除托管数据也会被强制降级为仅移除记录。
4. 游戏数据先删、元数据最后删；删除失败时实例仍然可见，并返回 `instance.delete_failed` 以便重试。仅移除记录后，只有记录目录为空时才移除该目录。
5. WPF 删除对话框展示路径、托管数据与共享引用，并让用户选择“同时删除托管数据 / 仅移除记录 / 取消”；CLI 使用 `instance delete --dry-run` 预览，`--force` 执行，`--keep-data` 只移除记录。

> 目录共享、删除保护与迁移的边界说明见 [instance-import.md](instance-import.md)；迁移（P1 1.3）仍未实现。

### 7.10 部署与更新

1. `ECL.Deployment` 定义版本化 Manifest schema、严格路径校验、RSA-PSS-SHA256 detached signature 与受信任公钥集合；未知公钥 / 签名错误 / 产品、平台、架构、版本不匹配全部 fail-closed。
2. `UpdateClient` 只接受 HTTPS，先验证签名再解析 Manifest；发布包下载后校验大小与 SHA-256。
3. `SafeZipExtractor` 拒绝绝对路径、盘符、父目录、符号链接、重复条目和超限大小，并确认每个目标仍位于 staging 根目录。
4. `UpdateInstaller` 先解包到 staging、逐文件校验，再移动到 `versions/<version>`；最后用临时文件 + 原子替换写入 `current.json`。失败时旧版本与指针保持不变；自动更新拒绝降级，显式回滚通过 `RollbackAsync`。
5. `ECL.Bootstrapper` 是独立进程：启动 `current.json` 指向的版本，或在主程序退出后应用已签名更新；不在运行中的 ECL 内覆盖自身 DLL。
6. 发布由 `.github/workflows/release.yml` 完成：从受控 Secret/Core 读取私钥，校验其与 public 仓库 `build/update-trust.json` 一致后签名，创建版本 tag 与通道 tag 的 GitHub Release，并在 `always()` 中删除临时私钥。
7. 程序安装目录与用户数据目录分离；更新、回滚与未来的卸载不触碰实例、账户、配置和用户导入目录。详见 [deployment.md](deployment.md)。

## 8. 横切关注点

### 错误模型

- 可预期失败：`Result` / `Result<T>`，带稳定 `Code`（如 `instance.duplicate_name`）。
- 启动失败：`LaunchReport.Success = false`，失败步骤带用户可读消息。
- 意外异常：记录日志；UI 线程异常由 `DispatcherUnhandledException` 兜底。

### 任务进度与诊断

- 长时间任务通过 `IOperationService.Begin` 登记快照；业务服务用 `OperationProgressBridge<T>` 把已有 `IProgress<T>` 桥接到任务中心。
- 嵌套任务复用上层任务（`OperationScope`），一次安装只产生一个任务条目；任务生命周期由最外层业务服务决定。
- 失败使用 `OperationErrorKind` 归因（异常类型或稳定错误码），UI 与 CLI 都不解析异常文本。
- 当前接入范围、状态语义与已知限制见 [operations.md](operations.md)。

### 日志

- Serilog：文件按天滚动，保留 14 天；Debug 级别。
- CLI 控制台只显示 Warning 及以上；UI 不输出控制台。
- 日志中不写入访问令牌、刷新令牌、证书密码。

### 本地化

- 语言文件为嵌入式 JSON：`src/ECL.Core/Localization/Locales/*.json`。
- 支持 `zh-CN`、`en-US`；未知语言回退 `en-US`，缺失键回退键名。
- UI 动态文本通过 `ILocalizer`；XAML 静态文本通过 `LocExtension`。
- 语言选项需要重启生效，避免运行时重建整棵可视树。

### 线程与取消

- 业务方法尽量异步并支持 `CancellationToken`。
- 库代码使用 `ConfigureAwait(false)`；UI 层回到 UI 线程更新集合。
- 设置写入是小文件同步原子写，当前不引入异步队列。

### 安全

- 更新 Manifest 使用 RSA-PSS-SHA256 detached signature，客户端按 `keyId` 从 `update-trust.json` 选择公钥；未知公钥或签名错误 fail-closed。Windows Authenticode 代码签名仍待证书接入。
- Microsoft 与第三方账户凭据在 Windows 上使用 DPAPI 加密存储；非 Windows 平台暂不支持该安全凭据存储。离线账户不需要远程令牌。
- 签名证书、私钥与发布凭据只存在于 private Core 仓库；Microsoft 桌面 OAuth 使用 public client + PKCE，不需要 Client Secret。public 仓库构建不读取私有材料。
- CurseForge API key 只保存在私有代理服务端；ECL 客户端、构建产物、日志与诊断包都不含 key。代理实现与部署材料只在 private Core 仓库。
- CurseForge 下载只接受官方 CDN（`*.forgecdn.net` / `*.curseforge.com`）；Modrinth 只接受 `modrinth.com` / `*.modrinth.com` 的 HTTPS 地址，避免 API 响应被滥用为任意 URL。

### 测试

- `TestEnvironment` 为每个测试创建独立临时数据目录。
- `FakeProcessLauncher` 验证启动命令而不真的拉起 Java。
- WPF 项目可在 Linux 上交叉编译（`EnableWindowsTargeting`），但 UI 行为需在 Windows 验证。
- `tests/ECL.App.Tests` 使用独立 STA Dispatcher 验证弹窗线程契约与有界输出管线，仅在 Windows CI job 运行；
  跨平台逻辑仍集中在 `ECL.Tests`。

## 9. 扩展点

### 新增配置项

1. 在 `LauncherOptionsProvider` 或模块自己的 `IOptionProvider` 中声明 `OptionDefinition<T>`。
2. 补充本地化键（名称、描述、选项值、单位）。
3. UI 自动生成控件；CLI 自动出现在 `settings list`。
4. 若需要校验，使用 `Min/Max/Choices/Validate`；若需要联动，使用 `VisibleWhenKey/Value`。

### 新增启动步骤

1. 实现 `ILaunchStep`，设置 `Id` 与 `Order`。
2. 在 `AddEclMinecraft` 中注册。
3. 在步骤内读写 `LaunchContext`，返回 `LaunchStepResult`。
4. 补充本地化键 `launch.step.<id>` 与该步骤的消息。

### 新增模块

1. 新建 `src/ECL.Xxx`，目标 `net10.0`，依赖 `ECL.Core`。
2. 提供 `AddEclXxx` 扩展方法与公开服务接口。
3. 在 App/CLI 组合根注册；测试中按需注册。
4. 在 `docs/architecture.md` 更新依赖图与职责表。

### 新增 UI 页面

1. 新建 ViewModel（继承 `ObservableObject`）。
2. 新建 UserControl，并在 `App.xaml` 添加 `DataTemplate` 映射。
3. 在 `ShellViewModel` 的 `NavigationItems` 中添加入口（`Key`、`ToolId`、分组与页面 ViewModel）；
   页面会作为工作区标签打开，导航本身不直接承载内容。
4. 新弹窗必须通过 `IDialogEngine` 呈现，不创建独立窗口或自行叠加遮罩。详见 [ui-shell.md](ui-shell.md)。

## 10. 当前边界与已知缺口

- 已实现原版安装、资源/库补全、natives 解压、EULA、Java 选择/兼容性检查/Mojang 运行时下载；Fabric/Forge/NeoForge/Cleanroom 安装已完成。
- Fabric/Forge/NeoForge 生成的继承链已按 `inheritsFrom` 合并；Forge/NeoForge 的 processors 产物（client jar）位于共享 `libraries/`。
- 已处理 library `rules`、natives classifier、日志配置路径；已使用版本 JSON 的 `arguments.jvm` 与加载器专属 `arguments.game` 参数（标准游戏参数仍由启动器生成）。
- Java 自动下载支持 Mojang、Adoptium、Zulu 与 Liberica；32/64 位与内存提示、JVM 预设已接入。
- Microsoft OAuth / Xbox / XSTS / Minecraft Services 与 Authlib-Injector/Yggdrasil 均已实现；Windows DPAPI 凭据保护已实现，跨平台安全凭据存储仍是缺口。账户管理 UI 的注销、凭据清理与失效重认证体验仍待完善。
- 已实现更新协议核心、独立 Bootstrapper、staging/版本指针/回滚与签名 Release workflow；安装器 UI、卸载、主程序内自动检查/下载与 Authenticode 代码签名仍待后续。详见 [deployment.md](deployment.md)。
- 未实现下载限速；并发、重试、续传、暂停/恢复已生效。
- 界面支持 ECL Dark、ECL Light 与跟随 Windows 应用主题（ADR 0073），主题模式写入 `launcher.themeMode`；`Themes/ThemeColors.Dark.xaml` / `ThemeColors.Light.xaml` 提供键名一致的语义颜色，`Themes/Theme.xaml` 保留共享画刷与控件样式，画刷与阴影绑定到 `ThemePalette` 以支持运行时切换。内嵌 HarmonyOS Sans SC 的 Regular / Medium / Bold 三个静态字面；正文、强调与标题通过共享排版 token 区分。字体与许可细节见 [typography.md](typography.md)。已实机验证 Dark/Light 切换、统一弹窗、Rail Tools、100%/125%/150% 界面缩放，并完成文本/图标 4.5:1 与控制边界/滚动条 3:1 校准；系统 DPI、跨屏与屏幕阅读器仍待验收。托盘、完整 i18n 热切换与更细的无障碍仍在路线图中。
- Application Shell / Workspace Host / Inspector / Output / Dialog Engine 第一批基础设施已落地（见 [ui-shell.md](ui-shell.md)）：导航目的地以工作区标签承载，模态弹窗统一暗化并锁定背景。Split 布局、Detached Window、Session Snapshot 恢复和 Addition Runtime 仍未实现；现有页面内部布局尚未按 ADR 0050 逐页重构。
- 崩溃分析基于日志/崩溃报告文本与 Mod 元数据排序，不是完整的符号化解析；诊断包导出已做脱敏，详见 [diagnostics.md](diagnostics.md)。
- CurseForge 与 Modrinth 的搜索、一键安装、整合包远程下载与 `.mrpack` 自动建实例导入已完成；不做 Mod 更新检查、可选依赖选择，作者禁止第三方分发或无 CDN 地址的文件无法下载。实例工作区可按 Mod 元数据精确匹配并下载缺失的强制依赖；无法匹配时只提示手动搜索。
- 实例创建页从 Mojang 版本清单选择正式版 / 快照版 / 愚人节版；愚人节版本依赖固定 ID 列表识别，新版本出现时需要更新列表。旧版 alpha/beta 不参与实例创建。
- 内容管理已从独立页面合并到实例工作区（账户、Java/JVM、内存覆盖、模组与内容、整合包、文件与诊断）；应用不再提供独立的“内容”导航项。
- 实例下载位置（.minecraft 目录）修改后需要重启，已有实例不会自动迁移。
- 导入实例回归（P1 1.1）已覆盖扫描有效性、导入只读性、共享/隔离启动、缺失文件诊断与内容路径；详见 [instance-import.md](instance-import.md)。删除实例已按目录所有权生成计划并保护外部/共享目录（P1 1.2 的删除部分，见 7.9）；内容删除/禁用只接受实例游戏目录内的合法文件名。实例迁移（P1 1.3）尚未实现。
- 统一任务中心（Operation）已接入下载批次、Minecraft 安装、整合包导入、内容安装/下载、CurseForge Mod 安装与 Java 运行时下载：阶段、字节/项目进度、速度/ETA、停滞/重试/失败归因、当前/最近任务条、取消与失败重试、诊断详情；CLI 的安装、Java、整合包与 CurseForge 命令也已消费任务快照。备份/恢复、整合包导出、启动与实例迁移/删除尚未接入，详见 [operations.md](operations.md)。
- 下载页当前为单页结果（PageSize=40），分页与无限滚动仍在路线图中。
- 资源包/光影包以 `options.txt` 为启用状态唯一事实来源，支持启用/禁用、缺失/重复/未识别条目提示与原子写入；独立配置文件的 shader 实现不会被同步。
- 首次启动向导本阶段暂缓。

## 11. 下一步

按 [roadmap.md](roadmap.md) 推进：P1 1.1 导入实例回归已完成（回归测试与样本见 [instance-import.md](instance-import.md)）；P1 1.2 的删除数据安全边界与内容操作路径约束已落地（见 7.9），真实共享目录与 WPF 删除对话框待实机验收；随后是实例迁移与原地配置变更。
