# Application Shell、Workspace 与 Dialog Engine

本文记录第一批 UI 基础设施的实现契约、迁移状态与后续扩展点。架构约束仍以
[ADR 0050](adr/0050-ecl-ui-architecture-and-design-system-overhaul.md)、
[ADR 0052](adr/0052-unified-dialog-engine-and-incremental-migration.md) 和
[ADR 0055](adr/0055-ecl-hybrid-workspace-and-native-tool-platform-architecture.md) 为准；
本文只说明当前代码做到了什么、没有做什么。

## 1. Shell 分区

主窗口（`src/ECL.App/Shell/MainWindow.xaml`）固定分为五个职责区域：

| 区域 | 内容 | 实现 |
| --- | --- | --- |
| 顶部栏 | 品牌、导航开关、当前工作区标题、辅助面板开关 | `MainWindow.xaml` |
| 左侧导航 | 分组的高层目的地，可折叠 | `ShellViewModel` + `NavigationView` |
| 中央 Workspace Host | 工作区标签与页面内容，占据主要空间 | `ShellViewModel` + `PageHost` |
| 右侧 Inspector | 当前工作区上下文，可隐藏 | `Shell/Inspector` |
| 底部 Output / Task | 任务进度与应用输出，可收起 | `Shell/Output` |

顶部栏与辅助面板开关都支持键盘：`Ctrl+B` 折叠导航、`Ctrl+Shift+I` 切换 Inspector、
`Ctrl+Shift+O` 切换 Output、`Ctrl+Tab` / `Ctrl+Shift+Tab` 切换工作区、`Ctrl+1…9` 激活第 N 个导航目的地。

修饰性视觉全部来自 `Themes/Theme.xaml` 的语义令牌（含 `ScrimBrush`、Shell 图标 PathGeometry、
`PanelToggleButton`、`DialogCard`）；页面没有新增局部颜色、字号或圆角。

布局尺寸同样来自令牌：`PageInset`（页面外围内边距，只由 `PageHost` 使用）、`SidebarWidth`、
`InspectorWidth`、`PageMaxContentWidth`、`SectionSpacing`。Shell 不再直接写死 248 / 296 / `28,22,28,18`。

### 1.1 运行中的游戏（全局，维护者显式需求）

- 侧边栏底部、版本信息**上方**展示「运行中的游戏」；有游戏进程运行时才出现，所有页面可见
  （导航折叠时随之隐藏，展开后恢复）。
- 每条显示：实例名（以用户设定的实例名为准，实例记录缺失时回退会话快照）、已运行时长（由游戏进程启动
  时间推导）、PID，以及来源「本次启动 / ECL 重启前已运行」。
- 「强制终止」必须二次确认；只结束游戏进程，不结束独立日志宿主，也不在 UI 中伪造业务结果；
  会话由采集宿主收尾（通常 `CaptureCompleted` 且退出码非 0）或标记为 `Interrupted`。
- ECL 启动时执行会话恢复扫描，把仍存活且身份匹配的游戏进程重新列出来（PID 复用通过进程启动时间排除）；
  ECL 中途退出不会结束游戏，重启后会继续显示并可终止。
- 多个实例同时运行时逐条列出；监视器每 3 秒扫描一次会话 manifest，运行时长每秒刷新。

## 2. 导航与工作区

- 全局导航只选择高层目的地，不再承担标签或布局职责。
- 每个目的地对应一个工具标识（`ShellNavigationItem.ToolId`），点击后在中央 Workspace Host 打开或复用该工作区。
- 页面 ViewModel 仍由 `App.xaml` 的 `DataTemplate` 映射为视图；工作区只切换内容，不直接构造视图。
- 实例工作区的页面对象持有 `InstanceWorkspaceState`（打开时捕获的实例快照）；工作区关闭时由 Shell 释放。
- 切换标签只改变活动工作区，不销毁页面 ViewModel；关闭标签才会移除工作区。
- 导航高亮跟随活动工作区；实例工作区没有独立导航项，因此导航不显示选中态。
- 当前导航顺序（`Ctrl+1…9` 同序）：主页、实例、下载、设置、工具中心、存储与清理、日志、**安全**、关于。
  `Ctrl+8` 打开安全中心，`Ctrl+9` 打开关于；安全目的地由维护者 D4-1 批准新增。

### 2.1 工作区身份与去重（B0）

工作区身份固定为 `(ToolId, TargetResource)`，并且只有一个实现：

| 类型 | 职责 |
| --- | --- |
| `WorkspaceTarget` | 强类型目标：`Kind`（`Destination` / `Instance`）、`SchemaVersion`、稳定实例标识 |
| `WorkspaceTargetSerializer` | 唯一的版本化序列化器：语法校验、规范化、旧值兼容；**不做**文件授权与路径边界校验 |
| `WorkspaceTargetCompatibility` | 裸实例 ID 与 `instance:<id>` 的一次性规范化与等价判断 |
| `WorkspaceToolId` | ToolId 语法：全小写 ASCII，`tool.<name>` 只允许一段 |
| `WorkspaceDedupKey` | 去重键 `(ToolId, 规范化 TargetResource)`，Ordinal 比较 |

- 目的地目标序列化为 `null`；实例目标序列化为 `instance:v1:<stableInstanceId>`。
- 裸实例 ID 与旧 `instance:<id>` 在解析时一次性规范化，同一会话不会同时存在两种等价标签。
- `file:` / `world:` 目标在其消费者批次引入；当前构建遇到这些前缀会显式拒绝，而不是退化成任意字符串。
- 版本号高于当前构建的实例目标（如 `instance:v2:`）被显式拒绝，不会退化为任意路径访问。
- 路径越界、符号链接与重解析点校验属于受控资源访问服务（ADR 0018/0022/0042/0045），不进入通用 serializer。

三个统一入口（页面不得直接操作 `Workspaces` 集合）：

| 入口 | 语义 |
| --- | --- |
| `ActivateDestination(key)` | 解析导航 Key / ToolId / 旧别名后选中导航项，并打开或复用目的地工作区 |
| `OpenWorkspace(toolId, targetResource, title)` | 任意工作区；`(ToolId, TargetResource)` 相同则复用 |
| `OpenInstanceWorkspace(instanceId)` | `instance` + 规范化实例身份的便捷入口 |

失败处理：ToolId 非法、目标无法解析或没有页面工厂时返回 `false` 并记录日志，不创建空壳工作区。

### 2.2 旧 Key 与深链接兼容

- `java` 的旧 Key 通过 `NavigationAliases` 重定向到 `settings`；**别名只在同名导航 Key 不存在时生效**，
  因此在 B3 真正移除 `java` 目的地之前，行为与旧版完全一致。
- `ECL_START_PAGE` 接受导航 Key、ToolId 与旧别名，大小写不敏感；无法解析时回退第一个目的地并记录警告，不出现白屏。
- `Ctrl+1…9` 仍按当前导航顺序绑定；导航项变化时序号随之变化。

工作区身份、生命周期与关闭判定位于 UI 无关的 `ECL.Core.Workspace`：

| 类型 | 职责 |
| --- | --- |
| `WorkspaceId` / `WorkspaceDescriptor` | 稳定标识、工具标识与目标资源引用 |
| `WorkspaceLifecycleState` / `WorkspaceEntry` | `Created → Opening → Ready → Suspended → Closing → Disposed` 及 `Crashed` / `Unavailable` |
| `WorkspaceLayout` / `WorkspaceLayoutNode` | 不可变 Split Tree：分割深度 ≤ 2、同时可见 ≤ 4、比例限定在 0.2–0.8、关闭后折叠空节点 |
| `WorkspaceHost` | 登记、激活、挂起、异常状态、关闭与可见布局；`FindByTarget` 复用同一去重语义 |
| `IWorkspaceCloseGuard` / `DefaultWorkspaceCloseGuard` | 未保存状态需要用户确认；已关闭状态拒绝重复关闭 |

对应测试位于 `tests/ECL.Tests/Workspace/`，覆盖目标序列化与规范化、旧值兼容、畸形输入、去重键、深度与数量上限、
非法节点、关闭折叠、脏状态关闭确认、生命周期迁移与布局引用校验。

### 尚未实现（有明确扩展点）

- **Split 交互**：布局模型与约束已经实现并测试，但 Shell 目前只以单工作区（标签）方式呈现；
  分割按钮、拖拽比例和失败提示尚未提供，因此 UI 不展示任何“分割”控件。
- **Detached Window**：没有独立窗口生命周期。
- **Session Snapshot / 启动恢复询问**：尚未持久化布局或工作区状态；启动仍进入默认目的地。
- **Addition Runtime / Native UI Host / IPC / Event Bus / Resource Broker / Document Service**：不属于本批范围。

### 2.3 实例工作区二级导航（B2 步骤 2）

- 唯一权威清单是 `hints/ui/pages/instance-workspace.md` §10。代码中的分组、顺序与默认页只有一个构造点
  （`InstanceWorkspaceNavigationFactory`），测试 `tests/ECL.App.Tests/Workspace/InstanceWorkspaceNavigationTests.cs`
  逐项核对条目 Key、分组顺序、每组条目数与默认页，防止实现自行增删导航。
- `InstanceDetailPageViewModel` 现在是实例工作区壳：左侧纵向二级导航 + 右侧当前二级页。切换二级页只改变
  `Navigation.CurrentPage`，不新开工作区、不改变工作区标题（迁移规划 §5.1）。已实现页面为
  「基本信息」（`InstanceBasicInfoViewModel`，默认页）、「配置 · 修改」
  （`InstanceModifyViewModel`，B2 步骤 3b-4a 计划 + 3b-4b 受控执行）、「内容 · 模组」（`ModsViewModel`）、
  「内容 · 资源包」与「内容 · 光影包」（B2b，共用 `ContentPackPageViewModel`）、
  「内容 · 数据包」（`InstanceDataPacksViewModel`，B2 收尾，见 §2.10）、
  「世界与文件」下的「截图」「投影」「导出」（B2c，见 §2.5），
  各自拥有唯一的滚动容器，由 `App.xaml` 的 DataTemplate 映射到视图。
- 实例二级导航中的「日志」按 `instance-workspace.md` §10 是**打开全局 Logs Workspace 的快捷入口**，
  不是实例私有页面：B6 后以 `IsShortcut` 可用项呈现，激活后打开全局日志工作区并传递 InstanceId 筛选，
  不改变实例工作区当前二级页（`InstanceWorkspaceNavigationViewModel.OpenLogs`）。
  其它尚未实现的页面仍只保留不可用导航项（`IsEnabled=false`、UIA `HelpText` 与可见徽标），
  不创建空页、不提供可点击入口；不可用项不会被代码或键盘路径激活（`TryActivate` 与选中 setter 双重拒绝）。
- 窄窗口收缩（ADR 0050）：工作区页面可用宽度小于 640 时，左侧二级导航折叠为内容区顶部的页面选择器；
  1080×720 且全局导航与 Inspector 同时展开时，内容区仍保持可用宽度，恢复宽度后回到纵向导航。
- 打开工作区时初始化实例运行设置、模组、资源包/光影、数据包世界清单、截图与投影页面；导出页只在首次显示时扫描
  （避免打开工作区就遍历整个实例目录）。初始化失败由 Shell 记录警告，不产生未观察的后台任务；
  模组扫描、Java 状态与各页面扫描在页面释放后不再回写已释放状态。
- 基本信息顶部已按 `instance-workspace.md` §2 改为 2:1 布局（B2 步骤 3a）：左侧实例信息与操作，
  右侧 Java 方块。方块标题/发行版/完整版本来自真实运行时，背景与右下角标识映射领域兼容性结论：
  紫色/✓ 兼容、红色/X 不兼容（含 32 位拒绝）、黄色/⚠ 仅在实例偏好抑制常规警告时为黄色
  （该偏好属 B2 步骤 4）、未知为中性色与 ?，不得伪装成兼容。方块内可选择实例 Java，
  「选择 Java… / 下载 Java / 刷新」保留原有能力；任务栏等无障碍名称已补齐。
- 基本信息「高级选项」已重写（B2 步骤 3b-1）：三段式内存条（蓝=系统已用、绿/红=游戏预计占用、
  灰=剩余）与「最大/已用/分配」文本；超出最大内存时游戏段转红并显示独立提示。系统内存与压力分级
  共用 `IMemoryPressureMonitor` 的一次采样；读取不到时显示「不可用」而不是 0。
- JVM 参数恢复可编辑（`MonoInputTextBox`；`MonoTextBox` 仍只用于只读命令预览），默认显示
  「遵循全局设置」水印；新增「还原」仅清理本实例 `extraArguments/jvmPreset/customJvmPreset`。
  逐参数黄/红标记与内存过少/过大阈值仍缺产品定义，本批未自行设定。
- 基本信息「存储空间」卡片已接入（B2 步骤 3b-2）：`StorageAnalysisService.MeasureInstanceAsync`
  按实例游戏目录测量，复用存储中心的 `StorageUsageStatus`（已扫描/估算/不可用）与文件数口径；
  未知或不可访问不显示为 0。「管理存储空间」跳到存储中心并定位当前实例
  （`StorageViewModel.FocusInstance`；存储页首次进入才扫描）；大小文本由 `StorageSizeFormatter` 统一格式。
- 关闭标签时依次释放导航、实例操作、模组、运行设置、存储卡状态与实例快照；每个工作区的导航选中项与页面对象互不共享。
- 模组页表格已按 `mods.md` §5–§7 重写（B2 步骤 3b-3a）：固定五列（启用/状态/文件名/适用版本/工具），
  `ModItemViewModel` 只投影 `ModEntry`；「适用版本」只从 `minecraft` 依赖的版本范围派生，缺失时显示
  「未知」而不是猜测。七种状态由 `ModStatusPresentation` 映射（危险状态保留枚举与渲染，但 ADR 0043 的
  判定尚未接入、当前不产生命中）；多状态全部展示、最多四个，`ModStatusBadgePanel` 按 1/2/3/4 排列，
  `ModStatusGlyph` 绘制矢量图标（冲突/缺少依赖/禁用用禁止与禁行符号，不使用 emoji 字形）。
  四种排序（默认字母正序）、五种单选筛选（危险/可更新在选中时如实说明能力缺口并显示 0 结果）、
  仅英文搜索与「总计 xxx 个模组 / 共 xxx 个结果」计数、批量选择与启用/禁用所选。
  「更新」与「更新所选」因缺少逐模组检查更新 API 保持不可用并在 Tooltip 说明原因。
  表格高度受限、只在表格内部滚动；窄窗口保持最小可读列宽并在表格内部横向滚动。
- 模组页顶部操作与下载上下文已接入（B2 步骤 3b-3b）：第一行「刷新 / 添加模组 / 下载模组」，
  第二行「全选/反选 / 启用所选 / 禁用所选 / 更新所选」（更新所选保持不可用）。
  「下载模组」通过 `ModsPageFactory.OpenModBrowser` → `ShellViewModel` → `DownloadViewModel.OpenModBrowserAsync`
  带入稳定 InstanceId 与当前搜索词，下载页按已有实例模式选中目标实例并自动填充/锁定版本与加载器；
  实例失效时显示 `downloads.instanceMissing` 并要求重新选择，不静默退回自定义筛选。
  「添加模组」的文件选择器只接受 `.jar`；`ModService.ImportAsync` 先确认文件含可识别模组信息、
  再按实例加载器检查适用性，未通过的文件不复制且逐条返回原因。ADR 0043 的逐文件威胁扫描尚无单文件入口，
  本批不做安全判定、也不显示“已检查”；导入后的模组仍受实例级启动安全门控覆盖。
- 模组页旧区块已整理（B2 步骤 3b-3c）：依赖与修复、整合包导入/导出、资源包与光影移入表格下方的
  「高级与依赖」卡片并默认折叠，命令与能力保持不变；B2b 独立页落地后，资源包/光影区块已从模组页移除，
  避免第二套入口（其余依赖与整合包区块保留）。
- 「修改」页已按 `instance-modify.md` 落地只读变更计划（B2 步骤 3b-4a）：导航项从不可用改为可用，
  页面顶部固定显示当前实例与目录，中部逐行对照「当前配置 / 拟变更值」，底部提供「生成变更计划」。
  - 目标实例由工作区打开时的稳定 InstanceId 固定绑定；页面不提供目录或实例切换入口，也不创建新实例。
  - 目标版本只来自 `IVersionCatalog`（外部实例版本不在目录中时单独标注，不伪造日期）；加载器按目标版本
    过滤（Cleanroom 仅 1.12.2，选择其它版本时从选项排除并说明）；加载器版本、Fabric API 与 OptiFine
    由 `ILoaderCatalog` 提供。Fabric API 默认目标组合最新兼容版本并明确展示；OptiFine 只在用户显式选择时
    安装，当前版本在目标版本下没有文件时不自动替换，只提示手动选择或移除。
  - 计划条目只来自可证明的领域结论：身份/目录、当前→目标版本与加载器、组件、当前 Java
    （`IJavaSelectionService` + `JavaStatusPresentation`/`JavaSelectionPresentation`）、目标 Java 要求
    （目标版本文件尚未安装时只使用 `JavaRequirements.TryInferMinimumMajor` 的推断值并标注「推断」）、
    模组影响（`ModService.ScanAsync` 的元数据 + `ModVersionRange`/`ModCompatibility`，三档：确定不兼容、
    未知、元数据声明兼容；禁用模组不计）、资源包/光影与数据包（无可靠兼容声明时显示「未知」）、
    需要下载的产物与实际来源（大小一律显示「大小未知」，不猜测字节数）、运行中的游戏进程
    （`IGameSessionService` 会话 + 进程存活校验，过期会话不阻塞）、进行中的写入任务
    （`IOperationService`，任务记录没有 InstanceId，因此明确写「无法证明属于哪个实例」）、
    快照要求与范围、需要手动处理项（遗留 OptiFine / Fabric API 文件、确定不可用的模组）。
  - 仅在目标版本或加载器真正变化时才扫描内容影响；只调整加载器小版本或 OptiFine 时，模组/资源包
    显示「目标版本与加载器未变，兼容性不受本次变更影响」，不把当前已知问题包装成这次变更的影响。
  - 状态机按 §7 实现未检查/检查中/可执行/需要处理/不可执行五种。可执行只在全部强制检查通过时出现；
    失败读取、目标组合缺少加载器版本、缺少 Fabric API、目标加载器需要 processors 但没有可用 Java、
    实例目录不存在时进入不可执行并逐条列出原因；游戏进程或写入任务存在、目标与当前一致时进入需要处理。
  - 生命周期：每工作区一个页面对象，由 `InstanceModifyPageFactory` 创建、`InstanceDetailPageViewModel`
    持有并在关闭标签时释放；目标目录在首次显示页面时读取，选择变化会取消上一次读取，释放后不再回写。
- 「修改」页已按 `instance-modify.md` 落地受控执行（B2 步骤 3b-4b）：在 3b-4a 的只读计划与目标值之上
  追加确认 → 快照 → 安装 → 结果四段，不另建第二套选择器或第二套计划。
  - 提交入口只在「计划可执行 + 当前目标与生成计划时完全一致 + 不在执行/恢复中」时可用
    （`ModifyExecutionTarget` 记录生成计划时的目标组合；任何选择变化都会把计划重置为未检查）。
  - 确认走 Dialog Engine（`ModifyConfirmDialogViewModel`）：列出目标版本/加载器/组件、影响四档计数、
    完整实例快照范围与「关闭页面不会取消任务、不提供强制取消」的说明；初始焦点在取消按钮，
    取消不写入任何内容。无法显示确认时不执行，绝不在未确认的情况下写实例。
  - 执行前重新核对运行中的游戏进程与写入任务（计划可能已过期），状态变化则回到「需要处理」。
  - 变更前通过 `IInstanceSnapshotService.CreateAsync(instanceId, Full)` 创建完整快照，再用 `VerifyAsync`
    校验；快照失败/不完整立即停止（「执行前中止」），不开始安装。快照进度通过
    `OperationProgressBridge` 登记为统一 Operation（Kind=Backup），不建第二套任务列表。
  - 安装走 `IVersionInstallService.ReconfigureAsync`（安装服务自己登记 `OperationKind.Install`），
    页面只转发真实阶段文本与结果，不重复登记任务。页面不提供强制取消；关闭页面不会取消任务
    （页面只停止回写自己的状态），是否可取消由统一 Operation 与事务阶段决定。
  - 领域侧新增可验证的回滚信号：`InstallTransaction.Rollback()` 返回 `InstallRollbackResult`
    （`Actions` + `Failures`），`ReconfigureAsync` 返回 `InstallOutcome`，失败时携带
    `InstallFailure(Error, Rollback, MetadataRestored, DiagnosticPath)`。`RecoveryRequired` 只在
    回滚有失败项或实例元数据未还原时为真；UI 只据此显示「失败且已回滚」或「失败且需要恢复」，
    没有信号时按「无法确认」处理，不得宣称已回滚。
  - `ReconfigureAsync` 失败时用 `IInstanceService.RestoreConfigurationAsync(original)` 原样写回变更前的
    实例记录（含 `VersionId` 与时间戳），不再重新推导版本 ID——外部导入实例的 `VersionId` 不是
    `BuildVersionId` 派生值，旧实现会把回滚后的记录改成不存在的版本目录。
  - 状态机在 3b-4a 的五态之外补齐执行中/成功/失败且已回滚/失败且需要恢复，并增加「执行前中止」
    （快照失败、校验不通过等尚未写入的情形）。成功状态显示实际提交的目标组合与已校验快照 ID；
    失败且需要恢复时显示问题项数、快照 ID 与受控恢复入口（`RestoreAsync` 会先创建安全快照），
    诊断入口只在诊断文件真实存在时出现，且页面不显示本地路径。
  - 成功后刷新工作区（`InstancesViewModel.ReloadInstanceAsync` → `InstanceWorkspaceState.ReplaceItem`
    → 基本信息身份文本 + `InstanceRuntimeSettingsViewModel.RebindInstance` 重新评估 Java + 存储卡片重测），
    InstanceId 不变；`InstancesViewModel` 只替换目标实例的列表项，不清空其它卡片或当前选择。
  - 测试：`tests/ECL.App.Tests/Workspace/InstanceModifyPageTests.cs` 覆盖确认前不写入、快照先于安装、
    `Full` 范围与 `Verify` 调用、成功刷新、回滚完整/需要恢复两种失败、快照失败与不完整快照拒绝、
    晚出现的游戏进程阻止执行、目标变化使提交失效、执行中拒绝重复提交、真实安装阶段转发、
    关闭页面不取消任务与不回写；`InstanceWorkspaceStateTests` 覆盖同一实例换快照、拒绝换实例/已释放状态。
    领域侧 `tests/ECL.Tests/Install/InstallServiceTests.cs` 覆盖回滚失败项、失败后实例记录（含 VersionId）
    原样恢复、成功提交保持 InstanceId，以及 `InstallTransaction.Rollback()` 在文件被占用时报告失败项。
  - 实机（1500×950/1080×720、zh-CN/en-US）：临时实例原版 1.20.1 → Fabric，真实创建并校验快照、
    真实安装、成功后工作区身份刷新；取消确认不产生快照；仅加载器版本变化时内容影响显示「不受本次
    变更影响」。失败/恢复路径只由自动化测试覆盖（未能可靠制造一次真实的后写入失败），实机标记 NOT RUN。
- 「修改」页附加组件行已按 3b-4c 收窄（`InstanceModifyViewModel.ShowComponentsSection` /
  `ShowFabricApiRow` / `ShowOptiFineRow` / `ShowOptiFineControl`）：只有目标组合实际支持且 ECL 识别的
  组件才显示。Fabric 目标只读展示默认最新兼容的 Fabric API 版本（保留当前兼容版本），不提供无依据的
  版本输入；Forge/Cleanroom 才显示 OptiFine 选择器，目标版本没有可选文件时改为只读结论 + 真实原因；
  原版/NeoForge 等不支持组合隐藏整个组件区域。已有组件的影响仍由变更计划的「需要处理」项列出，
  不会因隐藏控件而静默丢弃。
- 仍待 B2：实例级 Java 警告抑制（步骤 4，受 ADR 0014 门禁）；
  概览「应用」与实例改名仍为 BLOCKED（见交接文档 §6.1）。

### 2.4 资源包与光影包页（B2b）

页面规格：`hints/ui/pages/resource-library-template.md`（模板）与 `hints/ui/pages/shaders.md`（光影补充）。
资源包与光影包共用一个页面对象与视图（`ContentPackPageViewModel` / `InstanceContentPacksView`），
按资源类型替换标题、数据与配置目标；不复制领域规则。

- 顶部操作：刷新 / 添加 xxx / 下载 xxx。「添加」走文件选择器（`*.zip`）与 `IContentPackService.ImportAsync`；
  「下载」经 `ContentPackPageFactory.OpenPackBrowser` → `ShellViewModel` → `DownloadViewModel.OpenContentBrowserAsync`
  切到下载中心的资源包/光影包页签并带入稳定 InstanceId（下载页的“已有实例模式”可见开关仍属 B4）。
- 双表与计数：已启用 / 未启用两张表格，各自在表格内部左下角显示「共 x 个」，
  不合并为总数；空表显示各自的空状态，不显示 0 条占位。
- 行字段固定为状态、名称及简介、版本范围、功能：名称取文件名（包内没有独立名称字段），
  简介只显示 `pack.mcmeta` 的真实描述（缺失时不显示占位）；版本范围只显示包内声明的
  `supported_formats` 或 `ResourcePackFormats` 官方对照表中的事实，未知时显示「未知」，不按经验外推。
- 状态语义（图标 + 颜色，沿用模组页的矢量图标风格，`ContentPackStatusGlyph`）：绿色=正常/已启用、
  黄色=游戏记录为不兼容（`incompatibleResourcePacks`）、红色=压缩包损坏、
  灰色=未识别（资源包缺 `pack.mcmeta`，光影包缺 `shaders/`）。
- 拖动与启用：同表拖动调整顺序，跨表拖动启用/禁用；拖动只修改页面工作副本，不写盘。
  每行另有「启用/禁用」按钮作为等价的键盘可达操作；光影包一次只能启用一个，
  启用新条目时原条目自动退回未启用表。
- 「应用」位于已启用表格右上、表格外：无待应用更改时为灰色，有待应用更改时为绿色；
  点击后调用 `IContentPackService.ApplyAsync` 一次写入启用状态与已启用顺序
  （资源包重写 `resourcePacks` 的受管条目，保留 `vanilla` 与其它启动器写入的裸值位置；
  光影包写入单个 `shaderPack`）。应用失败时保留用户的待应用更改，不静默丢弃。
- 删除按自身流程执行（确认后立即删除并同步清理选项引用），不进入待应用状态。
- 未启用条目的顺序在 Minecraft 配置中没有表示，因此只作为本页面的整理顺序，
  页面在表格下方明确说明「不写入游戏配置」；只有已启用条目的顺序会被应用。
- 光影支持检测（`ShaderSupportDetector`）只依据实例的 Minecraft 版本/加载器、已启用模组的真实元数据
  （平台、`minecraft` 版本范围、必需依赖）与实例记录的 OptiFine 构建，按
  `docs/shader-support/rules.json` 返回支持/缺失/不完整/不兼容/冲突/未知；Iris 在 Forge 上判为不兼容、
  Oculus 只接受其离散版本集合、Iris 自带 Sodium 时不额外要求 Sodium、无法证明时返回未知。
  检测失败显示失败说明，不降级为「支持」。
- 无支持组件时的提示（`shaders.md` §3–§5）：首次进入显示非模态页面横幅（标题/说明/具体原因/
  「仍可导入或下载光影包」），用户收起后按实例保存（`config/shader-hints.json`），
  后续进入显示一行灰色弱提示；删除全部光影包后重置该实例状态，下一次进入且仍不支持时重新显示横幅；
  检测恢复为支持时两种提示立即隐藏。提示状态不写入实例目录。
- 测试：`tests/ECL.Tests/Minecraft/ContentPackServiceTests.cs` 覆盖 `ApplyAsync` 的顺序重写、
  保留未受管条目、光影单选、缺失文件/不可解析 options 拒绝、损坏/未识别状态与声明式格式范围；
  `tests/ECL.Tests/Minecraft/ShaderSupportDetectorTests.cs` 覆盖六种检测状态与「未知不算支持」；
  `tests/ECL.App.Tests/Workspace/ContentPacksPageTests.cs` 覆盖双表与计数、拖动后的待应用状态、
  按钮等价操作、光影单选、删除确认、状态映射、版本范围文案、不可读配置、释放后停止扫描，
  以及光影横幅/灰色提示/清空重置/检测失败。
- 实机（1500×950、1080×720，zh-CN/en-US）：临时实例（`instance create` 新建、验收后删除）上
  拖动/按钮启用 → 应用写入 `resourcePacks:["vanilla","file/B2b Demo Pack.zip"]` 且 `.bak` 保留旧文件；
  光影包启用/切换后 `shaderPack` 始终只有一个；收起横幅后跨页切换显示灰色提示；
  清空全部光影包并刷新后横幅重新出现；「下载光影包」打开下载中心光影包页签并带入实例目标。

### 2.5 截图、投影与导出页（B2c）

页面规格：`hints/ui/pages/screenshots.md`、`schematics.md`、`export.md`。三个页面分别拥有页面对象与视图
（`ScreenshotPageViewModel` / `InstanceScreenshotsView`、`SchematicPageViewModel` / `InstanceSchematicsView`、
`InstanceExportViewModel` / `InstanceExportView`），由 `InstanceDetailPageViewModel` 持有并在关闭标签时释放；
导航项在页面对象存在时可用，不创建空页。

- 截图（`IScreenshotService`）：只读取实例游戏目录 `screenshots/` 下的直接图片文件，扩展名之外还按 PNG/JPEG
  签名确认；读取有字节上限，路径固定为 `screenshots/<文件名>`，UI 不拼接文件路径。
  - 三种展示形式共享同一组条目与选择：列表（每行一张，缩略图/文件名/时间/大小/复选框）、
    方格（每行五张，图片下方信息，右下角复选框）、极简（每行八张，无信息与复选框）。
    切换形式不改变文件，也不丢失已选条目；支持时间正序/倒序。
  - 缩略图在行真正显示时才按需读取并解码（`IScreenshotImageLoader`，320px 宽），同一行只请求一次；
    文件签名不是图片时显示几何占位图，不伪造截图。解码失败显示失败状态而非空白成功图。
  - 点击图片在当前页面内打开覆盖层预览，支持上一张/下一张、Esc 关闭与左右方向键，不新建工作区或独立页面。
  - 删除按钮位于图片区域之外的标题行右侧：确认框显示张数与总大小，删除经
    `InstanceTransactionCoordinator` 在一个实例事务中执行；失败时保留列表与选择，不显示部分成功。
  - 1080×720 下工具条自动换行，列表在表格内部横向滚动（最小可读宽度 520），页面本身不横向溢出。
- 投影（`ISchematicService` / `ISchematicSupportService`）：列表式管理 `schematics/`（Litematica/Create/MCEdit）、
  `config/worldedit/schematics/` 与 `config/axiom/blueprints/` 中的已知格式；
  `.litematic/.schem/.schematic/.nbt` 需匹配 gzip 或未压缩 NBT 容器签名，`.bp` 只按扩展名识别并标记
  「格式未验证」，不解析或伪造内容。每行显示类型徽标、文件名、格式、时间、大小与选择；无三维缩略图。
  - 支持检测按 `docs/schematic-support/`（`README.md` + `rules.json`）只用实例版本/加载器、已启用组件的真实
    元数据与必需依赖判定，返回支持/缺失/不完整/不兼容/冲突/未知，并逐格式展示；多个兼容组件声称同一格式时
    显示冲突，元数据不足显示未知，不猜测支持。检测不阻断文件管理。
  - 「查看工具」明确显示不可用：NBT Explorer 需要独立 Addition（G-03 未提供安装/文件处理器入口），
    三维预览需要投影渲染 Addition；不放置假按钮或伪造预览。
  - 删除按钮在列表区域外，确认框显示文件数与总大小；删除经实例事务执行。1080×720 下列表内部横向滚动。
- 导出（`IInstanceExportService`）：完整导出 / 自定义导出 / 诊断包三种方式共用页面。导出包固定写入实例
  游戏目录的 `exports/`，不提供自定义保存位置；页面不直接写文件。
  - 首次显示页面时才扫描实例内容（`PlanAsync`），按世界存档、截图、投影、日志与崩溃报告、配置、模组、
    资源包、光影包、其他实例文件分类，显示真实文件数与未压缩体积估算；未知体积显示未知，不写 0。
  - 自定义导出可勾选类别；风险提示跟随类别显示（截图、投影、日志、配置、世界存档），完整导出的确认框
    汇总所选类别的风险。开始前通过 Dialog Engine 确认模式、文件数与估算大小。
  - 永久排除登录状态、账号认证信息、访问/刷新令牌、API Key、私钥及等价凭据；排除项属于引擎硬边界，
    不受类别勾选影响，并写入 `manifest.json` 的 `permanentExclusions`。ECL 身份标记 `.ecl/` 与 `exports/`
    自身不进入包内（实例元数据以 `instance/instance.json`、`instance/settings.json` 单独携带）。
  - 进度复用 `IOperationService`（Kind=Export）与统一进度条：扫描/打包/完成阶段，字节与文件数分开；
    成功绿色、失败红色、部分跳过黄色。任务关闭页面后继续，页面只停止回写自身状态。
  - 导出结果为 zip：`manifest.json` + `instance/` + `minecraft/`；逐文件报告跳过原因（不可读、读取期间变化、
    元数据不可读），任何跳过都会使结果标记为不完整并在页面列出，不伪装成完整成功。成功后显示路径、
    最终大小与「打开所在位置」；诊断包复用 `IDiagnosticPackageService`，默认排除存档、截图、投影与凭据。
  - 测试：`tests/ECL.Tests/Minecraft/ScreenshotServiceTests.cs`、`SchematicServiceTests.cs`、
    `SchematicSupportDetectorTests.cs`、`InstanceExportServiceTests.cs`；应用侧
    `ScreenshotPageTests.cs`、`SchematicPageTests.cs`、`ExportPageTests.cs` 覆盖列表/选择/删除/预览/支持状态/
    导出模式/风险确认/估算/跳过与释放。实机见交接文档 §4（1500×950、1080×720、zh-CN/en-US）。

### 2.6 下载中心与实例版本页（B4a-1）

页面规格：`hints/ui/pages/download-instance-versions.md`。下载中心仍是主导航的 `download` 目的地，
横向二级目录的唯一构造点是 `DownloadCategories.Create`（`DownloadViewModel` 同一文件），顺序固定为
**实例版本、模组、整合包、资源包、光影包、数据包**；「游戏实例」更名为「实例版本」。
二级页切换只清空内容发现区的结果，不重置实例版本页已配置的选择。

- **实例版本页**（`InstanceVersionPageViewModel` + `Views/InstanceVersionPageView.xaml`，
  经 `App.xaml` 的 DataTemplate 嵌在 `DownloadView` 内）：
  - 第一行：游戏版本（只能从版本清单选择，不提供手输）、类型（正式版/快照版/愚人节版）、
    实例名称、安装位置。第二行为加载器（原版/Forge/NeoForge/Fabric；仅当前游戏版本为 `1.12.2`
    时提供 Cleanroom，名称为「Cleanroom」，不显示「仅支持 1.12.2」标签或禁用提示；选择其它版本时
    从选项移除，原选中 Cleanroom 时回到原版。选择项显示当前加载器版本号）与加载器版本
    （版本 · 发布日期，来自 `ILoaderCatalog`）。切换版本或加载器会取消上一轮目录请求，旧请求的结果
    不得恢复选项、改写提示或关闭新请求的加载进度。
  - Fabric 目标显示必装的 Fabric API 行（版本来自目录，可展开选择历史版本）与灰色背景提示
    “安装Fabric必须同时安装Fabric api才能正常加载模组”；Forge/Cleanroom 目标显示 OptiFine 行，
    默认「不安装」，只有用户显式选择才安装；其他组合不显示这两行，不渲染空控件。
  - 每个下载项（Minecraft 游戏文件 / 加载器 / Fabric API / OptiFine）在卡片下方有一条状态线：
    已完成绿、正在下载白、正在排队灰、下载失败红；未开始不画线，未参与本次部署的项显示「未选择」
    并灰化。状态只来自安装服务真实上报的 `InstallStage`（Manifest/Version → Loader/Processors →
    Client/Libraries/Assets/Logging → FabricApi → OptiFine），不虚构阶段。
  - 总进度使用线性进度条与阶段文本；安装阶段有可靠字节总量时按字节计算百分比，否则退回文件计数，
    再没有计数时只显示阶段文本（不伪造百分比）。文件大小来自真实元数据：Minecraft 游戏文件由
    `IVersionDownloadSizeEstimator` 汇总官方版本 JSON，Fabric API 用目录字节数，整合包归档用来源/
    实际归档大小；缺少可靠来源的加载器仍显示「大小未知」，不估算、不写 0。详见 §2.8。
  - 「开始下载」调用 `IInstanceService.CreateAsync` 后立即用 `IVersionInstallService.InstallAsync`
    部署同一个新实例；创建失败不进入安装，失败时保留已创建的实例并显示红色「查看错误信息」
    与「重试失败的下载项」（重试只重跑安装，靠领域哈希校验续传/重下，不重新创建实例）。
  - 实例名称重复时输入框出现红色边框并在下方显示「实例已存在，请换一个名字或换一个目录」，
    重复名称不可提交；名称留空时沿用既有行为，用游戏版本作为默认名称。
  - 全部下载完成后页面只保留「重新布置」：保留安装位置，其余选项（版本、类型、名称、加载器、
    组件与下载项状态）清空，回到可配置新实例的状态。部署中与成功后所有配置控件禁用，
    因此不可能同时下载两个实例。
  - 页面不因切换二级页或关闭工作区而刷新；`ShellViewModel` 在进入 `download` 目的地时调用
    `DownloadViewModel.ActivateAsync`（迁移规划 C-03 的首次激活），只刷新目标实例与位置登记，
    不重置已配置的选择。
  - UIA/无障碍名称只使用本地化标题（`DownloadTabViewModel`、`LoaderKindOption`、
    `VersionChoiceViewModel` 等改写了 `ToString()`），不暴露记录类型的默认字符串。
- **安装位置**：新建实例固定创建在主工作区（`IAppPaths.GameRoot`）。展开区列出 `IWorkspaceService`
  已登记的所有根目录，主工作区标「当前安装位置」，外部目录标「只读来源」，并明确说明外部 Minecraft
  目录不会接收新实例（ADR 0018 / 0046）；「添加目录」复用实例页面的目录登记弹窗
  （`InstanceDirectoryDialogViewModel`），不另写一套选择逻辑。
- **过渡区已移除（B4b）**：`DownloadView` 不再保留「安装 / 补全已有实例」卡片；既有实例的补全/修复
  由实例工作区基本信息页的「补全/修复」入口承担（`RepairForAsync` → `InstallForAsync`），
  下载页只负责新建实例。对应 `downloads.game.existing*` 键已删除。
- 测试：`tests/ECL.App.Tests/Download/InstanceVersionPageTests.cs`（分类顺序、默认选择、类型过滤、
  Fabric/Forge/NeoForge 条件组件、Cleanroom 按版本显示与名称、切换时取消挂起查询及忽略迟到结果、
  同名提交拦截、创建+安装顺序、真实阶段映射、
  失败重试不重复创建、创建失败不安装、成功后必须重新布置、Fabric API 参数、版本目录失败、
  安装位置只读来源、真实产物大小、部署自身新建实例不算重名、字节百分比）。实机见交接文档 §4
  （1500×950、1080×720、zh-CN/en-US）。

### 2.7 下载中心内容发现页（B4a-2）

页面规格：`download-mods.md`、`download-modpacks.md`、`download-resource-template.md`。
模组、整合包、资源包、光影包与数据包共用页面对象 `ContentDiscoveryViewModel`
（`ViewModels/ContentDiscoveryViewModel.cs`）与视图 `Views/ContentDiscoveryView.xaml`；
`ContentDiscoveryPageFactory` 为每个分类创建独立页面对象，`DownloadViewModel` 以 `ContentPages`
持有并按二级页切换。数据包分类当时只显示准确的能力阻断说明，后由 §2.9 接通世界目标。

- **第一行**：英文搜索与来源（全部 / CurseForge / Modrinth）。非 ASCII 输入立即标红并显示
  “搜索只支持英文输入”，且不提交；来源切换立即按新来源重新检索，不合并跨来源条目。
- **第二行**：模组页提供“为已有实例下载模组”复选框。勾选后只显示已登记实例选择框，实例的
  Minecraft 版本与加载器成为锁定筛选条件；未勾选时显示 Minecraft 版本与加载器筛选
  （无 / Forge·Cleanroom / Fabric / NeoForge，“无”表示不限制加载器）。整合包页只有版本与
  加载器筛选，并明确说明整合包始终创建新实例；资源包 / 光影包固定要求目标实例。光影页显示
  实例当前光影组件检测结果，并说明单个光影包能否渲染无法从来源元数据确认。
- **列表一行**：图标、名称（3 号文字）、简介（2 号文字）、版本范围、加载器或分类适用信息、
  来源徽标与文件大小；整行是可键盘聚焦的按钮，点击打开该来源的详情弹窗。
- **详情弹窗**（`ContentDetailDialogViewModel` + `ContentDetailDialogView`）：名称、作者、来源链接、
  简介（高度固定、内部滚动）、下载次数与更新时间。有筛选项时上表“筛选的版本”、下表“全部版本”，
  同一版本允许同时出现；无筛选时只显示全部版本。每个版本行显示版本号、文件名、Minecraft 版本
  范围、加载器/适用信息、真实文件大小、发布时间与浅紫色圆形下载按钮；进度在行内以线性进度条
  呈现（白=进行中、绿=完成、红=失败），不使用圆周按钮或卡片边缘动画。来源只返回部分版本时
  （CurseForge 分页上限）明确标注列表不完整。
- **文件大小**：CurseForge / Modrinth 的搜索响应本身不带文件大小。ECL 在搜索后额外做一次批量
  查询（CurseForge `mods/files`、Modrinth `versions?ids=[...]`）取回主要文件真实字节数；查询失败、
  来源未声明或文件被作者禁止分发时保持“大小未知”，不以 0 或估值代替。CurseForge 的
  `Client` / `Server` 环境标签不是 Minecraft 版本，展示适用版本时排除。
- **安装流程**：已有实例目标 → 三按钮确认弹窗（安装 / 安装到其他位置 / 取消）；未选择实例的
  模组 → 先调用 ECL 已有的目录选择能力，再按“即将安装到位置 xxx”确认；“安装到其他位置”打开
  目标选择弹窗（已登记实例；只有模组可再选目录），不会静默改变本次安装目标。所有确认都经
  Dialog Engine，宿主不可用时拒绝开始。
- **领域**：新增 `IContentVersionCatalog`（版本清单）与 `IContentInstallService.InstallVersionAsync` /
  `DownloadVersionAsync`。页面只传来源与版本 ID，文件由来源 API 重新解析（Modrinth 校验
  ProjectId、CurseForge 校验 ModId 与官方 CDN），不接受 UI 拼接的 URL；整合包与数据包在领域
  直接被拒绝并给出准确原因。
- **条级进度**：页面只有版本行内进度，全局任务状态仍由 `IOperationService` 进入 Output / Task
  面板。多个版本行可同时下载，页面按 `network.maxConcurrentDownloads` 排队并显示“正在排队”。
- **能力边界（B4b 更新）**：整合包版本行已接通实例版本页的整合包模式（见 §2.8），本页仍不建立
  第二套安装表单；数据包需要世界目标（ADR 0026 / 0031），该分类当时只显示阻断说明（后由 §2.9 接通）；CurseForge 作者禁止
  第三方分发时下载失败会显示领域原因，不伪造成功。
- 测试：核心 `ContentVersionCatalogTests`（7）与 `ContentSearchTests`（作者、文件大小补全）；
  应用 `ContentDiscoveryPageTests`（目标模式与锁定、英文输入、来源切换、列表字段、详情两表、
  确认 / 取消 / 改目标、目录下载、资源包与光影包目标、失效实例、整合包跳转与数据包边界）。
  实机结果见交接文档 §4。

### 2.8 实例安装归属、结构化依赖搜索与整合包模式（B4b）

页面规格：`download-instance-versions.md` §5、`download-modpacks.md` §8、`instances.md` §5。

- **过渡卡片清理**：删除 `DownloadView` 的「安装 / 补全已有实例」卡片与
  `downloads.game.existing*` 键；删除 `InstancesViewModel` 的页面级 `InstallCommand` 与
  `EnsureJavaForInstanceAsync`。既有实例安装的正式归属是实例工作区的「补全/修复」入口，
  它仍调用同一个 `InstallForAsync`（领域安装服务只有一份）。
- **结构化依赖搜索上下文**：新增 `ContentSearchContext(Kind, InstanceId, GameVersion, Loader,
  Query, ExistingInstance)`。Shell 从已加载实例记录构造上下文（稳定 InstanceId + 版本 + 加载器 +
  搜索词），`DownloadViewModel.OpenContentBrowserAsync(context)` 传到
  `ContentDiscoveryViewModel.ActivateAsync(context)`；已有实例模式的版本/加载器锁定值优先取上下文，
  目标实例仍会重新读取验证，失效时明确要求重新选择，不静默退回自定义筛选。
- **整合包模式入口**：
  - 下载中心整合包分类的版本行下载按钮调用 `OpenModpackDeployment` → `DownloadViewModel` 切到
    「实例版本」并进入整合包模式；详情弹窗在导航开始时立即关闭（关闭弹窗不取消部署）。
  - 本地导入（实例页「导入整合包」与全局拖拽）解析成功后经 Shell 进入同一个整合包模式；
    主动选择与拖拽共用 `InstancesViewModel.ImportModpackFileAsync`，不建立第二套部署流程。
- **清单装填与锁定**：在线来源按选定版本重新解析并下载归档（`IContentInstallService.PrepareModpackAsync`，
  归档落在启动器下载目录），随后 `ModpackArchiveInspector.Read` 解析清单；本地来源直接读取归档。
  页面沿用实例版本页布局：整合包版本、归档大小、游戏版本、类型、加载器与加载器版本整体灰化只读，
  实例名称自动填充为整合包名称（可改），安装位置沿用既有规则。缺失 Minecraft 版本、缺失加载器版本、
  Quilt、未知加载器、Cleanroom 非 1.12.2 都显示准确原因且不允许部署；页面不补任何清单未声明的组件。
- **模组数量与预览**（`download-modpacks.md` §8.1）：`ModpackArchiveInspector` 新增
  `ModFiles`（Modrinth 只统计 `mods/` 下非客户端不支持的文件；CurseForge 统计 required 条目），
  清单没有文件列表时数量显示「未知」而不是 0。选项不可编辑但保持正常视觉样式，点击打开只读预览弹窗
  （`ModpackModListDialogViewModel`）；CurseForge 清单不含文件名，预览显示项目/文件 ID，不猜文件名。
  部署期间显示「正在安装 已完成/总数」，完成计数来自领域真实下载计数，成功后才切换为「已安装」。
- **统一部署**：`IContentInstallService.DeployModpackAsync` 在同一个 Import 任务中创建新实例并导入，
  导入失败删除本次新建实例（无法删除时失败详情写明）；成功后页面再用
  `IVersionInstallService.InstallAsync` 安装游戏文件与加载器。安装失败保留实例，重试只重跑安装；
  导入失败重试从头部署。任务中心只有一条当前任务，不建立第二套任务列表。
- **产物大小**（`download-instance-versions.md` §9）：新增 `IVersionDownloadSizeEstimator`：
  - Minecraft 游戏文件 = 官方版本 JSON 的 `downloads.client.size` + 当前平台实际选择的
    library/natives 大小 + `assetIndex.totalSize` + `logging.client.file.size`；缺少任一项时整体
    「大小未知」，不显示 0；版本 JSON 地址来自版本清单（`MinecraftGameVersion.Url`），
    失败时退回本机版本文件。该数字是产物总大小，可能包含本机已有、安装时会被哈希跳过的文件。
  - 整合包归档大小来自来源声明的字节数或实际归档文件长度。
  - Fabric 加载器仍保持「大小未知」：Fabric Meta 的 profile 不声明 fabric-loader 自身 jar 的大小，
    只汇总其余库会漏项，因此不显示不完整数字；Forge/NeoForge/Cleanroom/OptiFine 目录同样没有
    声明安装包/库大小。模组数量与归档大小是真实值。
- **进度百分比**：安装阶段同时有可靠字节总量时按字节计算百分比（避免单个大客户端文件下载中一直显示
  0%），否则退回文件计数百分比；总进度仍只用线性进度条与阶段文本。
- **重名与自身实例**：部署刚创建的实例不参与后续同名校验（按稳定 InstanceId 排除），
  避免成功或安装中页面把本次创建的实例显示成“实例已存在”。
- 测试：核心 `ModpackDeploymentTests`（7：清单模组计数与只读 ID、缺失文件列表为未知、按版本准备、
  部署创建+导入+回滚、归档缺失拒绝）与 `VersionDownloadSizeEstimatorTests`（5：客户端/库/资源/日志求和、
  资源总大小缺失为未知、日志大小缺失为未知、Fabric profile 求和与缺失大小保持未知）；
  应用新增 16 项（整合包锁定/名称装填、部署顺序、安装失败只重试安装、准备失败不创建实例、
  本地归档同模式、Quilt 拒绝、成功后必须重新布置、重新布置退出模式、预览列表、退出模式清名、
  真实大小、大小未知不阻塞、整合包大小来自清单、非 Fabric 大小未知、自身实例不算重名、字节百分比）。

### 2.9 下载中心数据包世界目标（B4a 收尾）

页面规格：`download-resource-template.md` §5.3、§8.3；领域边界：ADR 0026/0027/0047。

- **领域（新增）**：`IDatapackService` / `DatapackService`（`src/ECL.Minecraft/World/DatapackService.cs`）：
  - `DatapackTarget(InstanceId, FolderName)` 是由世界发现结果构造的不透明目标；每次读写前重新扫描该实例的
    `saves` 并验证目标仍属于同一 InstanceId、位于 `saves` 内且不是重解析点，否则拒绝写入。
  - `ListWorldsAsync` 只返回 `level.dat` 可读的世界（不可读的世界以扫描警告说明被排除）；同名世界靠存档目录区分。
  - `ListAsync` 读取世界 `datapacks/*.zip` 与 `level.dat` 的 `DataPacks.Enabled/Disabled`，返回
    未知/缺失/重复/未受管条目；不猜测数据包内容或版本兼容性。
  - `ApplyAsync` 按目标顺序重写受管的 `file/<文件名>.zip` 条目，保留 `vanilla` 与加载器内置条目的原位置；
    旧世界没有 `DataPacks` 时按游戏默认值 `vanilla` 起头；没有变化时不写盘。
  - `ImportAsync` / `DeleteAsync` 经 ADR 0047 的 `InstanceTransactionCoordinator` 写入/删除该世界
    `datapacks`；删除在同一次事务中清理 `level.dat` 引用，`level.dat` 无法解析时拒绝删除。
  - `WorldLevelInfo` 新增 `DataPacksEnabled` / `DataPacksDisabled` / `HasDataPacks`，数据包状态与资源包的
    `options.txt` 完全分离。
- **受控安装**：`IContentInstallService.InstallVersionToWorldAsync` 按来源重新解析版本文件，先下载到启动器
  缓存暂存目录，再经 `IDatapackService.ImportAsync` 事务写入所选世界；整合包与其它内容类型仍走原路径。
  已存在同名文件时返回真实原因（`datapack.target_exists`），页面显示红色失败而不是覆盖。
- **页面**：数据包分类不再是“能力未接入”的阻断页：
  - 第一行英文搜索与来源切换保持不变；第二行固定要求实例与具体世界，未选世界时不提交搜索。
  - 世界选择器只列出该实例的真实世界（显示世界名 + 存档目录名），切换实例会清空并重新加载世界；
    扫描警告（例如被排除的不可读世界）在页面下方以弱提示显示。
  - 目标确认弹窗同时写出实例名与世界名；「安装到其他位置」打开 `DatapackTargetDialogViewModel`：
    先选已登记实例，再从该实例的世界清单选具体世界，不提供任意目录。
  - 行内进度沿用统一状态线；成功文案为“已安装到实例「…」的世界「…」”。数据包安装**不会**自动启用数据包，
    启用状态与顺序只由世界级配置决定。
- **无障碍**：`ContentTargetInstanceRow.ToString()` 改为实例名称（此前 UIA 暴露记录类型的默认字符串）；
  世界条目只暴露世界名与存档目录名。
- 测试：核心 `DatapackServiceTests`（9：列表与启用状态、顺序重写与内置条目保留、旧世界默认 vanilla、
  导入/删除与引用清理、重复导入拒绝、缺失/重复/未受管报告、跨实例/目标消失拒绝、level.dat 不可读拒写、
  损坏压缩包只标记损坏）+ `ContentInstallTests`（2：按世界安装并落盘、目标实例不匹配拒绝）；
  应用 `ContentDiscoveryPageTests` 新增 4 项（世界选择门槛、实例+世界确认与安装目标、更换目标走世界选择、
  世界选择弹窗加载与返回目标），并移除旧的“阻断状态”断言。

### 2.10 实例工作区数据包页（B2 收尾）

页面规格：`resource-library-template.md` §5/§5.1；领域边界：ADR 0026/0027/0047。
页面对象 `InstanceDataPacksViewModel` + 视图 `InstanceDataPacksView`（`App.xaml` DataTemplate），
由 `InstanceDetailPageViewModel` 持有并在关闭标签时释放；导航项 `content.dataPacks` 在页面对象存在时可用。
所有世界解析、`level.dat` 读写与文件操作只经 `IDatapackService`，页面不拼接世界路径、不写 NBT。

- **世界上下文（§5.1）**：进入页面先读取该实例的真实世界清单（`ListWorldsAsync`，只含 `level.dat` 可读的世界），
  未选择世界时不读取数据包、不提交搜索式的任何写入；世界条目显示世界名与「存档目录」，
  同名世界靠存档目录区分。世界下拉为**单向绑定**：`SelectionChanged` 经 `TrySelectWorld` 决定是否接受，
  存在待应用更改时必须确认丢弃；拒绝时把下拉恢复到当前世界，保证控件显示与实际写入目标一致。
  切换世界立即清空旧工作副本并重新读取新世界，不把旧世界的启用/顺序待应用更改带入。
- **双表与计数**：已启用 / 未启用两张表格，各自在表格内部左下角显示「共 x 个」；行字段为状态、
  名称及简介、版本范围、功能。名称取文件名，简介只显示 `pack.mcmeta` 的真实 `description`（缺失不占位）。
  版本范围只显示包内 `supported_formats` / `pack_format`（「格式 N」），
  **不套用资源包格式对照表**（两者编号体系不同），缺失显示「未知」。
- **状态**：绿色=正常/已启用、红色=压缩包损坏、灰色=无 `pack.mcmeta`（未识别）；
  数据包没有“游戏记录为不兼容”的世界级数据源，因此不产生黄色异常态。
- **拖动与启用**：同表拖动调整加载顺序，跨表拖动启用/禁用；拖动只改工作副本，不写盘。
  每行「启用/禁用」按钮是等价的键盘可达操作。
- **应用**：位于已启用表格右上、表格外，无更改灰色、有待应用更改绿色；调用
  `IDatapackService.ApplyAsync` 一次写入该世界 `level.dat` 的 `DataPacks/Enabled`（保留 `vanilla` 与
  加载器条目的相对位置），失败时保留待应用更改。未启用顺序只在本页整理，不写入世界配置。
- **添加 / 删除**：添加走文件选择器（`*.zip`）与 `IDatapackService.ImportAsync`，不自动启用；
  删除确认框同时写明世界名与文件名，领域在同一次事务中删除文件并清理 `level.dat` 引用。
- **下载数据包**：`DataPackPageFactory.OpenDatapackBrowser` → `ShellViewModel` →
  `DownloadViewModel.OpenContentBrowserAsync(ContentKind.DataPack)`，切到下载中心「数据包」页签并带入实例；
  下载页自身仍要求再选具体世界（§2.9），本页不伪造世界目标。
- **表格宽度**：窄窗口（1080×720）下两张表格在表格内部横向滚动（最小可读宽度 520），
  世界选择器与提示上下排列，页面只在自身滚动容器内滚动，不横向溢出。
- 测试：`tests/ECL.App.Tests/Workspace/DataPacksPageTests.cs`（16 项：世界门槛与空状态、双表独立计数、
  拖动/按钮的待应用状态、应用目标与顺序、切换世界确认/拒绝/重新加载、格式编号不套用资源包表、
  删除确认、应用失败保留更改、刷新确认、缺失/未受管/重复警告、无世界/世界读取失败、添加与下载入口、
  释放后停止扫描）；`InstanceWorkspaceNavigationTests` 新增「提供页面后数据包项可用」。
- 实机（1500×950、1080×720，zh-CN/en-US）：临时实例（`instance create` 新建、验收后删除）上
  真实选择世界、禁用/启用 → 应用写入 `level.dat`（`Enabled` 由
  `[vanilla, file/enabled-one.zip, file/enabled-two.zip]` 变为 `[vanilla, file/enabled-one.zip]`）；
  删除损坏包同时移除文件且不误删其它条目；取消切换世界保持原世界与待应用更改、确认后加载另一世界且
  两个世界的 `level.dat` 均未被越界写入；「下载数据包」切到下载中心数据包页签并带入实例目标。

### 2.11 设置中心与常规页（B3 步骤 1）

页面规格：`settings.md` §3/§4、`settings-general.md` §3–§8；配置契约：ADR 0002。
设置中心改为与实例工作区一致的纵向二级导航：8 个固定分类（常规 / 界面偏好 / Java 管理 /
游戏与启动 / 下载 / 网络 / 存储与路径 / 扩展管理），首次进入与重新进入都以“常规”为默认落点，
页面内切换分类保留当前会话选择。窄窗口（<640）下导航折叠为顶部分类选择器。

- **页面目录只做呈现映射**：现有元数据以 `CategoryKey` 表达区块，不是二级页；
  `SettingsPageCatalog` 用静态表决定“哪个键显示在哪一页/哪一组”，不复制默认值、校验或持久化语义。
  设置项仍全部来自 `ISettingsService.GetDefinitions`，zh-CN/en-US 文案走 Loc Key。
- **本轮可用页面**：常规、界面偏好、Java 管理（迁移中的过渡页：只保留仍在使用的
  `java.defaultPath` 与 `java.runtimeProvider`，运行时清单/优先级/验证/卸载列在能力缺口）、
  游戏与启动、下载、网络；**存储与路径已由 §2.16 完成**，扩展管理保留导航项与准确的不可用原因，
  不构造空页。Java 一级导航暂时保留，直到设置内的完整 Java 管理页通过验收。
  **该过渡页与一级导航已在 §2.12（B3 步骤 3）完成迁移并移除。**
- **保存策略**（`settings.md` §4.1）：Boolean/Select 在值变化后即时校验并保存；
  Text/Number/Path 提供显式「应用/还原」，非法值不写入配置并在该项下显示真实原因。
  每项显示当前值、默认值、来源与“需要重启”标记。
- **Select 别名**：D-01 的 `stable/beta` 旧值按 `main/dev` 的同一展示项解析（显示 Stable/Beta），
  只有用户重新选择后才写入规范值；不新增配置键、不改默认值。
- **恢复默认值**：只清除当前分类的设置项，执行前经 Dialog Engine 确认；
  不删除 Java、实例或文件，不影响其它分类。取消时不产生任何写入。
- **设置搜索**：搜索已实现页面的设置名称与说明，结果显示所属分类并可定位。
  目标项被 `VisibleWhen` 隐藏时，定位到控制它的选项并说明解锁条件，不报告“已定位”指向看不见的行。
- **代码签名信任卡**：常规页展示 ECL Authenticode 证书的真实状态、Subject、SHA-256 指纹与有效期；
  导入/撤销走 `CodeSigningTrustService` 与确认弹窗，拒绝或 UAC 取消不影响 ECL 与更新 Manifest 验签。
  读取失败时只显示真实原因，不显示空指纹或可执行的假按钮。
- **能力缺口如实呈现**：规格要求但当前版本没有底层能力的项（Windows 登录启动、系统托盘与关闭行为、
  更新周期/自动下载、通知、普通操作确认、字体/缩放/动效、内存自动策略/全屏、下载重试/限速、
  新安装代理默认值迁移）集中在「尚未接入的能力」分组说明原因，不放置不生效的控件。
  **网络结构化端点/凭据/测试连接已由 §2.15 完成；D-02 仍受安装代际信号阻断。**
- 设置中心不再提供“全局/实例”作用域切换，也不再编辑 `instance.*`（实例专属配置归实例工作区，C-13）。
- 测试：`tests/ECL.App.Tests/Settings/SettingsPageTests.cs`（14 项：分类顺序与默认页、不可用分类不可选、
  会话保留与重新进入、全局元数据与无实例作用域、D-01 别名显示/写回、即时保存与非法输入拒绝、
  `VisibleWhen` 联动、按分类恢复默认值与取消、名称/说明搜索与定位、隐藏目标的解锁说明、
  能力缺口分组、Java 过渡页保留现有选项、代码签名卡归属）。

**B3 尚未完成的子步**（不冒充已实现）：General 的启动/窗口/通知/更新周期能力（需要启动注册、
系统托盘、通知渠道与更新调度接线）、扩展管理的权限执行与生命周期。
界面偏好的字体/字号/缩放/动效、游戏与启动的内存自动策略与全屏、下载的自动重试/限速、
网络的结构化代理端点与受保护凭据（D-04）已完成；新安装代理默认值迁移（D-02）仍需可靠的安装代际信号。
Java 管理的运行时清单/优先级/验证/卸载已由 §2.12 完成。
存储与路径（工作区迁移、路径总览与存储中心入口）已由 §2.16 完成；ECL 数据目录、缓存、
日志与 Java 运行时目录仍只读显示，不提供迁移入口。

### 2.12 Java 管理页（B3 步骤 3）

页面规格：`java-management.md` §3–§8；ADR 0002（配置）、ADR 0014（运行时优先级与生命周期）、ADR 0050（设计系统）。
设置中心「Java 管理」从过渡页替换为真实页面，同时移除一级导航的 Java 入口（旧 `java` 深链接与
`ECL_START_PAGE=java` 经 `NavigationAliases` 重定向到设置）。

- **清单来源与页面对象**：`SettingsJavaPageViewModel` 实现 `ISettingsPage`，视图为
  `Views/SettingsJavaPageView.xaml`（`App.xaml` DataTemplate 注册）；构造函数不再让设置中心依赖
  `IInstanceService`，页面由 DI 单例持有，切换分类再返回不重复扫描。
- **懒发现**：构造设置中心、打开 ECL 或默认导航都不扫描 Java；首次进入 Java 页才执行一次有界发现
  （`IJavaLocator.RefreshAsync`，仍使用 JAVA_HOME/PATH/已知系统目录/搜索路径的有界范围），
  同一运行周期内再次进入复用结果，只有「重新扫描」显式重扫。
- **紧凑单行表格**：列顺序固定为拖动标志 / 主版本 / 名称 / 路径 / 操作，状态以颜色 + 文字在行内呈现
  （可用、验证中、异常、信息未知、32 位不支持），不新增列；名称优先使用真实验证输出（发行版 + 完整版本），
  未验证时回退 release 元数据并保持未验证状态，不把目录名推断当结论。
- **领域能力（`src/ECL.Java/`）**：
  - `JavaRuntimeRegistry`（`config/java-runtimes.json`）：用户登记的导入项与「从 ECL 列表移除」的规范化可执行文件路径，
    原子写入、损坏时按空状态处理；扫描遗漏不会删除登记，已移除项不会被扫描自动带回。
  - `ProcessJavaVersionProbe` + `JavaRuntimeValidator`：执行 `java -XshowSettings:properties -version`（有界超时、可取消），
    从真实输出解析版本/发行版/架构；无法启动、超时、非零退出码、输出不可读分别给出结果，32 位单独标记。
  - `JavaRuntimeCatalog`：发现 + 登记合并去重（同一规范化可执行文件路径只出现一次），排除已移除项，
    用户优先级在前、其余按发现顺序；`Runtimes` 目录的直接子目录标记为 ECL 托管。
  - `JavaRuntimeUninstallService` + `IJavaRuntimeUsageProvider`：所有权校验（必须是托管目录的直接子目录、
    不是链接、可执行文件在目录内）、实例固定引用与活动游戏会话探测；删除前再次复核并如实返回失败原因。
- **优先级与持久化**：新增隐藏键 `java.priority`（有序可执行文件路径，分号分隔），只有用户实际拖动排序后才写入；
  未配置时沿用 `java.defaultPath` 的旧顺序，升级前的候选顺序不变。`JavaSelectionService`、CLI `java list`
  与页面共用 `JavaPriorityOrdering.SelectSeed`；排序只改变候选偏好，兼容性判断仍由启动选择流程负责。
- **移除与卸载语义**：移除只写登记状态并调用确认弹窗，绝不删除文件，也不改写实例 `instance.java.executablePath`；
  外部 Java 的卸载按钮禁用并说明原因；托管运行时的卸载在确认弹窗中显示名称、版本与完整路径，
  失败或部分完成时保留该行、重新验证并显示真实原因，不伪装成功。
- **添加与验证**：添加通过文件选择器执行真实验证，32 位直接拒绝并说明原因，重复路径提示已存在；
  外部 Java 只登记引用（不复制/移动/接管）；「验证所选」只重新验证选中行，一项失败不影响其他候选。
- **窄窗口与搜索**：1080×720 下设置分类折叠为顶部选择器，表格与来源分组保持最小可读宽度并在内部横向滚动，
  页面只纵向滚动、不横向溢出；设置搜索可定位 `java.defaultPath` / `java.runtimeProvider`。
- 测试：`tests/ECL.Tests/Java/JavaRuntimeManagementTests.cs`（9 项：登记/移除持久化、损坏状态、
  版本输出解析、托管目录边界、托管卸载、外部拒绝、引用阻断与探测失败、清单合并/顺序/来源）；
  `tests/ECL.App.Tests/Settings/JavaManagementPageTests.cs`（14 项：首次扫描与复用、行字段、
  优先级与旧配置兼容、仅排序写优先级、移除语义、外部不可卸载、托管卸载与失败、阻断原因、添加拒绝与登记、
  重复提示、验证所选、扫描失败空状态、释放后停止、搜索定位）；
  `SettingsPageTests` 断言设置中心不再在构造时扫描 Java，且 Java 页不是元数据分组页。

### 2.13 界面偏好页（B3 步骤 2；2026-11-30 主题模式接入）

页面规格：`settings-interface-preferences.md` §2–§11；ADR 0002（元数据配置）、ADR 0021（动效）、
ADR 0050 §2/§5/§6（字体、排版与 DPI）、ADR 0073（Light/Dark/System 主题模式）。设置中心「界面偏好」
包含主题、字体与文字、界面缩放、语言、动效五组偏好；主题模式写入 `launcher.themeMode`，由应用级
`ThemeService` 应用，页面不直接替换资源字典。

- **页面对象**：`SettingsInterfacePageViewModel`（实现 `ISettingsPage`）+ `Views/SettingsInterfacePageView.xaml`
  （`App.xaml` DataTemplate 注册）。五组偏好：主题、字体与文字、界面缩放、语言、动效；另有一组
  「界面偏好的固定边界」如实列出不提供的能力（自定义主题色/主题包、逐控件字号与间距、字体导入、
  Windows 显示设置、游戏内语言、逐项动画参数）。
- **主题模式（ADR 0073）**：`launcher.themeMode` 支持 `system` / `light` / `dark`，默认跟随系统；
  系统偏好无法读取时回退 Dark。显式 Light/Dark 不跟随系统变化，切换立即生效，不重启、不导航、
  不重载数据；主题只改变颜色令牌，字体、缩放、语言与动效保持独立。
- **主题资源层**：`Themes/ThemeColors.Dark.xaml` 与 `Themes/ThemeColors.Light.xaml` 定义键名一致的
  语义颜色、阴影色与变体标记；`Themes/Theme.xaml` 只保留共享画刷与控件样式，画刷与阴影绑定到
  `ThemePalette` 的语义颜色索引器。样式密封不会冻结带 binding 的画刷，因此转换器、
  `StaticResource` 消费者与自绘控件都能随主题实时更新。交互控件使用独立的 `ControlBorder`
  令牌并达到 3:1；装饰性卡片/菜单边框保持弱化。
- **启动顺序**：`ThemeBootstrap` 在显示 Splash 前读取持久化模式与 Windows 应用主题并应用颜色字典，
  DI 容器建立后再由 `ThemeService` 接管设置变更与系统主题监听；Splash、独立窗口、弹窗与页面统一使用
  语义画刷，不再写死深色色值。
- **新增配置键（ADR 0002，默认与校验都在元数据里）**：
  - `launcher.themeMode`：主题模式 `system` / `light` / `dark`，默认 `system`；只持久化模式，
    不写回解析后的主题。
  - `launcher.interfaceFont`：字体族，默认 `harmonyos-sans-sc`；选项表只包含随包且已验证的字体族，
    当前版本只有 HarmonyOS Sans SC（`Fonts/` 下 Regular / Medium / Bold 三个静态字面）。
  - `launcher.fontSize`：字号档位 `standard` / `large` / `xlarge`（1.0 / 1.1 / 1.25）；
    **不提供“较小”**：继续缩小会跌破 ADR 0050 §5 的可读性底线。
  - `launcher.uiScale`：界面缩放 80–150%、步进 5%（`Validate` 同时拒绝非整档值，CLI 也写不进 83%）。
  - `launcher.animationsEnabled`：界面动效开关，默认开启。
  - `launcher.language` 默认值改为 `system`（跟随系统），保留 `zh-CN` / `en-US`；已保存的旧值不迁移。
- **字号档位（`UiTextScaler`）**：页面字号来自设计令牌与局部样式（数百处），因此不在每个 XAML 再引入第二套
  资源键，而是在界面树上按同一倍率换算“元素自己的”字号：只处理有局部值/样式值的元素，纯继承的元素跟随父元素、
  不重复乘算；记录原始字号，倍率变化时从原始值重算，恢复 1.0 时还原；后加载的元素（虚拟化列表、弹窗模板、
  页面切换）通过 `Loaded` 路由事件补做；数据绑定或动画驱动的字号不动。只改表现层字号，不触碰模板、图标尺寸
  与业务状态。
- **界面缩放（`UserInterfacePreferences.ApplyLayoutScale`）**：对窗口内容应用 `LayoutTransform`，
  WPF 按缩放后的可用尺寸重新测量，页面因此走既有的窄窗口响应式逻辑（折叠导航、表格内部横向滚动），
  而不是把内容裁掉。窗口尺寸与 `MinWidth`/`MinHeight` 同步按比例变化，保证任何档位下布局的可用逻辑尺寸
  都不低于设计系统的最小窗口（1080×720）；窗口最终受 `SystemParameters.WorkArea` 限制，被限制时页面
  仍只在自身滚动容器内收缩。用户手动改过窗口尺寸会按当前比例折算回 100% 的等效尺寸；被屏幕限制过的尺寸
  不会被当成新基准（否则“125% → 恢复默认”会把窗口越缩越小，实机复现后修复）。
  Windows 显示缩放、分辨率与系统字体不受影响。
- **语言**：下拉显示“跟随系统 / 简体中文 / English”，带「需要重启」徽标；页面另起一行显示
  **当前实际使用的界面语言**。启动时 `SettingsBootstrap.ResolveLanguage` 把未设置/空/`system` 解析为
  操作系统首选语言，不支持的语言仍由 `JsonLocalizer` 回退到 en-US；CLI 与 GUI 共用同一解析。
  语言不修改 Minecraft 实例语言、资源包或系统语言。
- **动效**：`MotionSettings` 从“只读 Windows 偏好”改为用户偏好 + 系统偏好的组合（`UserEnabled`），
  页面开关写入 `launcher.animationsEnabled`；关闭后页面转场、弹窗淡入与按钮按压时长为零，
  状态提示、进度、焦点与后台任务不受影响；Windows 已要求减少动画时页面显示真实原因且动效保持关闭。
- **字体族生效路径**：主题里的字体声明改为 `DynamicResource UiFontFamily` / `UiMediumFontFamily`，
  `UserInterfacePreferences` 在选择非默认字体族时覆盖应用级资源，默认字体族则移除覆盖；
  当前只有一个随包字体族，因此默认情况下资源保持主题原值，机制已为后续字体扩展就绪。
- **保存失败与恢复默认**：滑块类设置保存失败时回到最后一次有效值并显示真实原因；
  「恢复默认」只清除界面缩放键（默认值以后调整仍然生效），「恢复本分类默认值」只清本页六个键。
- 测试：`tests/ECL.App.Tests/Settings/InterfacePreferencesPageTests.cs`（五组与随包字体、
  主题模式与无自定义主题色、字体族与字号档位即时保存、缩放步进与恢复默认、保存失败回退、
  语言“跟随系统 + 需重启”与实际语言、动效开关驱动策略、按分类恢复默认、搜索定位与高亮）；
  `tests/ECL.App.Tests/Themes/ThemeServiceTests.cs`（模式解析与回退、系统跟随、显式模式忽略系统变化、
  解析结果不写回、两套字典键名一致、替换颜色字典后既有画刷同步更新、Splash/状态圆无硬编码颜色）；
  `tests/ECL.App.Tests/Shell/UserInterfacePreferencesTests.cs`（23 项：档位倍率与未知值回退、
  缩放松紧与边界、字号取整、界面树换算/还原/新增元素/数据绑定跳过、窗口与最小尺寸缩放、
  屏幕限制后的往返恢复、字体资源覆盖与移除）；核心 `SettingsServiceTests` 增加默认值、
  非法缩放/字体/档位拒绝与 `ResolveLanguage` 分支覆盖。

### 2.14 游戏与启动 / 下载页（B3 步骤 4）

页面规格：`settings-game-launch.md` §4–§8、`settings-downloads.md` §3–§7；ADR 0002（元数据配置）、
ADR 0005（下载源）、ADR 0020（下载产物生命周期）。本步把「游戏与启动」从通用元数据页替换为专用页面，
并接通下载重试/限速能力；不新增主题、通知或系统显示设置。

- **游戏与启动页（`SettingsGameLaunchPageViewModel` + `Views/SettingsGameLaunchPageView.xaml`，
  `App.xaml` DataTemplate 注册）**：四个分组（内存分配 / JVM 参数 / 游戏窗口 / 启动行为）+
  「启动行为的固定边界」。内存分配策略与手动值复用元数据行；下方「当前内存状态」只显示
  `IMemoryAllocationService` 的结果（物理总量、当前可用、自动/手动分配值），未知时显示「不可用」，
  不写 0；手动值超过当前可用内存或自动算法读取不到系统内存时显示真实原因警告。
- **内存策略（D-03）**：新增 `java.memoryPolicy`（`auto` 默认 / `manual`，Select 即时保存）；
  `java.defaultMemoryMb` 继续作为手动数值保存，策略为自动时数值保留、行隐藏且不生效。
  `JavaSelectionService`、实例工作区内存条与设置页共用 `MemoryAllocationService`：
  自动算法按**当前可用物理内存**分档（例如可用 7103 MB→3072 MB、16384 MB→8192 MB、
  32768 MB→16384 MB、49152 MB 及以上→24576 MB），为系统与 ECL 保留空间，
  不使用物理内存总量的固定比例；读取不到系统内存时回退 4096 MB 并标记不可靠，启动步骤给出明确警告。
  实例 `instance.java.memoryMb` 始终优先；全局 JVM 参数只在实例无专属参数时生效。
  `MemoryPolicyMigration` 在 App/CLI 启动时执行一次：只有显式保存过 `java.defaultMemoryMb` 时才写入
  `manual`（数值原样保留），否则保持默认 `auto`；策略键已存在时直接返回，可重复执行。
  **旧版本“整页保存”可能把默认 4096 也写进配置**，此时按持久化修改记录迁移为手动 4096（与升级前
  行为一致）；未写过内存键的用户保持自动。该兼容边界记录在交接文档 §6.7。
- **游戏窗口**：宽度与高度作为一组校验并共同提交（`ApplyWindowCommand` 先验证两者，任一失败不写盘；
  高度写入失败时恢复宽度），默认 1280×720；`game.fullscreen`（默认关闭）是独立即时保存的开关，
  开启后仍保留窗口尺寸。`CommandLineBuilder` 在全屏开启时向游戏主类追加 `--fullscreen`，
  不修改 Windows 分辨率/DPI/显示缩放。启动行为分组保留 `game.showConsole` / `game.extraArguments`；
  页面不提供跳过启动检查、忽略错误或启动后 ECL 窗口行为的开关（这些边界以文字说明）。
- **下载页（`SettingsPageCatalog` 映射，仍为通用元数据页）**：分组改为「下载来源 / 并发与限速 /
  重试与失败恢复」。新增 `network.autoRetry`（默认开启）与 `network.maxRetryAttempts`
  （1–10，默认 3，关闭自动重试时隐藏）；`network.speedLimitMbps` 从“仅展示”改为真实控件。
  能力缺口改为「关闭完整性校验 / 自定义镜像地址 / 下载缓存位置 / 下载后自动安装」，
  不再声称重试与限速未接入。
- **下载引擎**：`DownloadService` 按配置解析每个地址的最大尝试次数（自动重试关闭时为 1），
  只重试可恢复的网络/传输错误；大小/哈希校验失败不再重试，断点文件不可用（需丢弃重来）使用
  内部 `DownloadRestartRequiredException` 保留可重试语义。`DownloadRateLimiter` 是批次级共享令牌桶
  （256 KB 突发、按 `network.speedLimitMbps` 折算），在两次读取之间等待；限速时按已知大小延长本次
  尝试超时，避免低速被误判为网络超时。限速不中断正在传输的文件。
- **顺带修复**：`SettingsViewModel.ResetCurrentPage` 改为调用 `ISettingsPage.ResetToDefaults`，
  界面偏好与游戏与启动等专用页的「恢复本分类默认值」不再无效；`OptionChoiceItem.ToString()`
  返回本地化显示名，设置下拉的 UIA/读屏不再暴露 record 默认字符串。
- 测试：核心 +28（`MemoryAllocationTests` 18：自动分档/未知值/真实采样/手动/实例优先/旧配置兼容/
  未知回退/默认用户迁移/显式 4096 与 8192/幂等/损坏配置；`JavaSelectionServiceTests` +1 自动策略与实例优先；
  `LaunchPipelineTests` +2 自动内存命令与 `--fullscreen`；`DownloadServiceTests` +3 关闭重试/
  配置最大次数/限速；`DownloadRateLimiterTests` 4；其余为断言调整）。应用 +10
  （`GameLaunchAndDownloadsPageTests`：四组与真实内存结果、手动切换与保留、旧配置兼容、压力警告、
  系统内存不可用、窗口联合校验/全屏/还原、下载重试与限速控件、搜索定位、专用页恢复默认）+
  `SettingsPageTests` 适配专用页与下拉 `ToString` 断言。
- 实机：1500×950 / 1080×720、zh-CN / en-US；内存策略自动→手动切换、真实可用内存对应自动值、
  窗口非法宽度阻止保存、全屏开关即时写盘、下载自动重试关闭后最大次数隐藏；`ecl launch --dry-run`
  实际命令包含 `-Xmx3072M`（自动）与 `--fullscreen`，仍保留 `--width/--height`。
  窗口尺寸与设置已还原，实例元数据 SHA256 前后一致。

### 2.15 网络页（B3 步骤 5 / D-04）

页面规格：`settings-network.md` §3–§8；ADR 0002（元数据配置）、ADR 0005（下载源）、ADR 0050（设计系统）。
本步把「网络」从通用元数据页替换为专用页面，完成 D-04 的结构化代理端点、受保护凭据、测试连接与
旧 `network.proxyAddress` URI 迁移；**D-02 的新安装默认值迁移仍受可靠安装代际信号工程阻断**，
页面如实说明，不改变默认值、不伪造开关。

- **页面对象**：`SettingsNetworkPageViewModel`（实现 `ISettingsPage`）+
  `Views/SettingsNetworkPageView.xaml(.cs)`（`App.xaml` DataTemplate 注册）；
  `SettingsPageCatalog` 以专用页构造它，不再走通用元数据页。视图中的字段标签显式
  `BasedOn` 主题 `TextBlock`，避免局部样式丢失前景色（实机修复了“用户名/密码”标签呈黑色的对比度问题）。
- **结构化端点**：新增 `network.proxyProtocol`（Select，`http` / `socks5` / `socks4a`）、
  `network.proxyHost`（Text）、`network.proxyPort`（Integer，1–65535、`EmptyIsNull`）。
  旧 `network.proxyAddress` 改为 `IsHidden`，仅作迁移输入。协议集合来自本地代理服务对 .NET
  `WebProxy` 的实测：HTTP（含 Basic 认证）、SOCKS5（含用户名/密码认证）与 SOCKS4a；
  未提供未通过 TLS-to-proxy 端到端验证的 `https` 代理。
- **联合校验与回滚**：协议、主机、端口作为一组由 `ProxyEndpoint.TryCreate` 校验
  （主机非空、不得含协议/路径/空格、端口整数且在范围内）；点击「应用」才写入。
  任一项写入失败时清除本次已写入的键，保留最后一次有效配置；页面显示真实原因与「最后一次有效端点」。
- **受保护凭据（D-04）**：`WindowsDpapiProxyCredentialStore` 使用 DPAPI `CurrentUser` 加密，
  按规范化端点保存到 `config/proxy-credentials.dat`（二进制 blob，不是普通 JSON）；用户名和密码都在
  加密载荷内，不进入 `global.json`、日志、诊断包或可绑定 UI 状态。页面不显示密码；
  `PasswordBox.Password` 只作为参数交给保存方法，保存成功后清空输入；支持「保存凭据」「清除凭据」，
  清除经 Dialog Engine 确认。协议不支持认证（SOCKS4a）时隐藏凭据卡。
- **测试连接**：`ProxyConnectionTester` 与 `SettingsHttpClientProvider` 使用相同的模式/端点/凭据构造，
  对指定 `http`/`https` 目标发送请求；显示到达的 HTTP 状态与耗时、407 认证要求、超时或真实失败原因。
  页面明确说明测试只覆盖一个目标，不代表所有下载源/API 可达。
- **旧地址迁移**：`ProxySettingsMigration` 在 App/CLI 启动时执行（网络页也提供手动「迁移旧地址」）：
  可无歧义解析的 `scheme://host:port` 拆分为结构化键并清除旧值；用户信息迁移到受保护存储，
  不写入普通配置。缺少协议、未知协议（含 `https`）、带路径/查询、非法端口或无法解析时保留原值，
  页面显示修复提示；迁移可重复执行，结构化键写入失败时回滚已写项并保留旧值。
- **下载链路**：`SettingsHttpClientProvider` 仍是唯一代理执行入口。手动配置无效时返回一个
  总是显式失败的 `HttpClient`（错误信息说明去设置 → 网络修正），绝不静默回退系统代理；
  手动代理有效时从受保护存储读取该端点凭据并设置 `WebProxy.Credentials`。
- **D-02 的当前状态**：`network.proxyMode` 默认值仍为 `system`（保留旧安装行为），页面在模式分组下方
  说明“新安装默认不使用代理的迁移仍待可靠的安装代际信号（D-02）”。在信号成立前不得改成
  “数值/键存在即默认 none”，否则会静默改变旧安装的代理行为。
- **测试**：核心 +40 —— `ProxyConfigurationTests`（端点规范化/拒绝、旧 URI 解析与用户信息、
  解析器优先级/不回退、未知模式、迁移成功/幂等/不可解析/部分写失败/凭据保存失败、Windows DPAPI
  往返与密文检查）+ `ProxyExecutionTests`（本地 HTTP 代理 Basic 认证、SOCKS5 认证、none 模式直连、
  无效手动配置显式失败、测试连接 200/407/拒绝连接）；应用 +7
  `NetworkSettingsPageTests`（结构化字段与协议、联合校验、部分写回滚、凭据不会进入设置文本、
  测试连接使用已应用端点与凭据、旧地址迁移/修复提示、恢复默认不清凭据）。
  另更新 `SettingsPageTests` 的搜索定位与专用页断言。
- **实机**：1400×880 / 1080×720、zh-CN / en-US；真实 DPAPI 凭据保存/重启后读取/清除；
  手动端点 127.0.0.1:18081 应用、非法主机阻止保存并保留最后有效端点；
  通过本地代理服务完成测试连接（HTTP 200）；启动迁移把 `http://alice:secret@127.0.0.1:18082`
  拆分为结构化键并清除旧值、凭据从加密存储恢复；不可解析旧值保留并显示修复提示。
  **未使用 ECL 下载/安装流程**，未创建/删除实例，共享 `versions/`、`libraries/`、`assets/`
  在验证窗口内 0 个文件变更；验证后 `global.json` 与实例元数据 SHA256 已还原/一致，
  `proxy-credentials.dat` 已删除。

### 2.16 存储与路径页（B3 步骤 6 / 工作区迁移）

页面规格：`settings-storage-paths.md` §2–§10；ADR 0018（工作区存储与迁移）、ADR 0020
（下载产物生命周期）、ADR 0022（存储分析/安全清理）、ADR 0050（设计系统）。
本步把「存储与路径」从不可用分类替换为专用页面：只读路径总览 + Minecraft 工作区的正式迁移流程 +
存储中心入口。**页面不清理任何文件、不提供伪编辑控件**；ECL 数据目录、下载缓存/产物、日志与
Java 运行时目录当前架构没有独立迁移能力，因此只读显示并在「固定边界」中说明原因。

- **页面对象与接线**：`SettingsStoragePageViewModel`（实现 `ISettingsPage`）+ `SettingsStoragePathRowViewModel` +
  `Views/SettingsStoragePageView.xaml(.cs)`（`App.xaml` DataTemplate 注册）。`SettingsPageCatalog`
  以专用页构造它（依赖 `IAppPaths` / `IWorkspaceService` / `IWorkspaceMigrationService` /
  `IOperationStore`），`SettingsViewModel` 增加可选的同组依赖参数与 `StoragePage` 属性；
  `CanResetDefaults=false`（路径不是元数据默认值，恢复默认不会移动文件）。
- **路径总览**：按真实用途列出工作区、ECL 数据目录、下载缓存、下载产物、日志与诊断、
  Java 运行时、程序文件共 7 行；每行显示完整路径、用途、真实状态（工作区含可用空间/缺失/不可写/无效，
  其余显示目录是否存在）与「打开所在位置」（目录不存在时禁用）。打开失败显示真实原因。
  只读取路径与一次目录探测，**不做体积测量**（分类切换不触发有存储成本的后台任务）。
- **工作区状态**：未配置工作区时显示“尚未设置”与说明并隐藏迁移入口；主工作区为外部登记目录时
  显示“只登记引用、不由 ECL 迁移”，不提供会移动外部实例的入口；缺失/不可写/无效按领域校验结果展示。
- **迁移流程**（唯一入口，调用 `IWorkspaceMigrationService`）：目标位置文本 + 原生文件夹选择器 →
  「检查目标」调用 `PlanAsync` → 展示迁移计划（源、目标、实例数、文件数、数据体积、目标可用空间、
  逐条阻塞项与警告、源目录保留说明）→ 「开始迁移」经 Dialog Engine 确认（目标、实例/文件数、体积）→
  `StartAsync` 执行复制→校验→切换，页面只转发领域真实阶段与文件计数（`正在复制文件：x / y`、
  `正在校验复制结果：x / y`、`正在切换工作区`），不自行推算进度百分比。
- **失败与恢复**：分两个独立入口，不混淆：
  - 可继续状态（`PendingValidation/Validating/ReadyToCopy/Copying/Verifying/Switching/Interrupted`）→
    「继续迁移」（`ResumeAsync`，会重新复制并校验）与「放弃迁移」（`DiscardAsync`，只清理 staging 与记录）；
  - `RollbackRequired`（文件已复制、切换工作区配置失败）→ 只提供「重新切换工作区」
    （新增 `CompleteSwitchAsync`，只重试 `InitializeAsync`，不重新复制）与「放弃迁移」；
  - `Failed` → 只提供「放弃迁移」；已结束（`Completed/Discarded`）不显示恢复卡。
  存在可继续/可切换的未完成记录时，页面阻止生成新计划（必须先处理恢复卡）。
  失败结果使用本次迁移的真实阶段 + 领域错误码映射，**不得把上一次“已完成”记录当成本次失败阶段**
  （实机复现并修复）。
- **活动任务阻断**：`IOperationStore` 中存在未结束任务（Pending/Running/Retrying）时，页面显示
  真实任务标题并禁止检查/开始/继续/切换；生成计划后再次检查，避免复制到一半的工作区。
  取消确认不产生任何写入；没有计划时开始按钮不可用。
- **领域补充（最小、语义不变）**
  - `WorkspaceMigrationPlan.ProblemDetails`：`WorkspaceMigrationProblem(Code, Message)` + `Arguments`，
    与 `Problems`（原始文案，CLI/日志仍使用）逐项对应；页面按稳定代码本地化，
    未识别代码回退领域文案。判据仍只在领域服务里。
  - `IWorkspaceMigrationService.StartAsync/ResumeAsync` 增加可选 `IProgress<WorkspaceMigrationRecord>`：
    复制/校验/切换与文件计数来自 `Update()` 的真实记录；回调异常只记日志，不影响迁移。
  - 新增 `CompleteSwitchAsync()`：只处理 `RollbackRequired`，重试切换后把记录置为 `Completed`；
    其它状态返回 `workspace.migration.not_switchable`/`none`/`target_missing`，不复制、不删除。
- **存储管理入口**：由 Shell 注入回调，`管理存储空间` 进入既有存储中心（不指定实例）；
  设置页不重复实现清理、预览或删除（`settings.md` §5 边界、ADR 0022）。
- **Shell 页脚路径刷新**：工作区迁移在运行期改变主工作区；`ShellViewModel` 订阅
  `IWorkspaceService.Changed` 并刷新页脚的 `GameDirectory`。注意该事件在
  `WorkspaceService.InitializeAsync` 中先于 `IAppPaths.SetGameRoot` 触发，因此读取
  `workspace.Primary?.Path` 而不是当时的 `AppPaths.GameRoot`（实机发现并修复，否则页脚停在旧路径）。
- **本地化**：新增约 120 个 `settings.page.storage.*` 键（zh/en 成对），删除死键
  `settings.nav.unavailable.storage`；迁移警告沿用既有 `workspace.warning.*` 键。
- **测试**：核心 +4 —— `WorkspaceMigrationServiceTests`
  （结构化问题代码与 `Problems` 对齐、真实阶段/文件计数进度、`RollbackRequired` 只切不复制、
  其它状态拒绝切换）；应用 +18 —— `StoragePathsPageTests` 17 项（路径总览与唯一可迁移项、未配置工作区、
  真实计划影响与占用目标阻塞、目标变化使计划失效、空目标拒绝、确认后迁移并保留源、取消零写入、
  计划后条件变化报告失败且不复用旧阶段、完成迁移后失败阶段不复用“已完成”、中断恢复、
  放弃只清 staging、`RollbackRequired` 只切换、失败记录只能放弃、活动任务阻断、存储中心接线、
  搜索定位与行高亮、打开位置的注入与失败提示）+ `SettingsPageTests` 新增存储专用页断言，
  未实现分类只剩扩展管理。
- **实机（2026-11-14，见交接文档 §4.2）**：1400×880 / 1080×720、zh-CN / en-US；
  真实临时工作区（`ECL_DATA_DIR` 隔离）完成小工作区迁移（4 文件）、6004 文件迁移的真实阶段捕获
  （`正在校验复制结果：6004 / 6004`）、中断记录恢复卡 → 继续迁移完成、计划后目标被占用的失败结果、
  「管理存储空间」跳转与页脚路径刷新；源目录始终保留，`workspace.json` 主工作区与
  `workspace-migration.json` 状态一致；验证后临时数据目录已删除，未触碰真实用户配置。
  **未实机覆盖（自动化覆盖）**：`RollbackRequired` 真实切换失败、放弃迁移、外部工作区主目录
  （当前 API 无法构造外部主工作区）、文件选择器成功路径、多 DPI/缩放组合。
- **能力边界**：ECL 数据目录/缓存/下载产物/日志不是可迁移项（由便携模式、`ECL_DATA_DIR` 或安装位置决定）；
  下载缓存与临时产物是同一数据目录下的固定路径，不拆成两个虚构设置；本页不提供清理；
  「多安装位置/新建实例到外部目录」仍是既有领域缺口（ADR 0018/0046），不在本页提供假选择器。

### 2.17 扩展管理页（B3 步骤 7）

页面规格：`settings-additions.md` §3–§9；ADR 0032（Additions 生命周期与 Core API）、
ADR 0045（实例边界）、ADR 0050（设计系统）。本步把「扩展管理」从导航不可用分类替换为专用页面：
已安装扩展的真实状态、官方目录的可安装/更新条目、两阶段安装计划，以及**如实说明的权限与隔离缺口**。
`docs/additions` 目前只有文档登记（22 项 README + Manifest 占位），Manifest Schema、一致性校验器、
运行时消费与发布者身份验证（ADR 0054）以及逐项能力授权/运行时强制（ADR 0053）均未实现，
因此页面不显示权限清单、不提供「完全信任」开关、不宣称沙箱隔离。

- **页面对象与接线**：`SettingsAdditionsPageViewModel`（实现 `ISettingsPage`）+
  `SettingsAdditionsRows.cs`（行/计划/筛选的只读投影）+ `Views/SettingsAdditionsPageView.xaml(.cs)`
  （`App.xaml` DataTemplate 注册）。`SettingsPageCatalog` 在拿到 `IAdditionsService` 时以专用页构造它，
  `SettingsViewModel` 增加可选的 `IAdditionsService` 参数；`CanResetDefaults=false`
  （扩展列表与安装记录不是元数据默认值）。构造设置中心不读扩展状态、不访问网络。
- **领域入口 `IAdditionsService` / `AdditionsService`**（`src/ECL.App/Services/AdditionsService.cs`）：
  把已安装状态、目录获取、安装计划、启停、移除与回滚收敛到一处；页面不读写 `additions/`、
  不解析目录 JSON、不构造包地址。目录只来自 `ECL_ADDITIONS_CATALOG`（HTTPS 绝对地址），
  签名公钥来自随包 `additions-trust.json`，HTTP 客户端经 `IHttpClientProvider`（代理设置生效）。
- **已安装列表（真实记录）**：读取 `AdditionStateStore`；名称与用途只在官方目录提供条目时才有来源，
  没有目录时只显示扩展 ID。状态只用能准确判断的部分：已启用/已禁用（安装记录）+
  依赖缺失（安装记录之间的必需依赖）/ Core API 不兼容（记录里的 `coreApiMin/Max` 与
  `AdditionCoreApi.Version` 比较）。状态文件损坏时整页只读并显示真实原因。
- **操作边界**：禁用永远可用且不删除文件或用户数据；启用前检查必需依赖与 Core API 范围，
  不通过时按钮禁用并在 ToolTip/状态行给出真实原因（不写任何状态）；仍有其它已安装扩展依赖它时
  移除被阻止；移除/回滚经 Dialog Engine 确认（移除说明扩展数据目录保留，回滚说明替换版本目录）；
  回滚只在记录的 `PreviousVersion` 存在时提供。
- **官方目录**：只在用户点「检查目录更新」时读取（分类切换与启动不发起网络请求）。
  未配置、URL 非 HTTPS、缺少公钥、签名失败、无可用缓存分别显示稳定错误码对应的本地化原因，
  **不降级为“空目录”**；缓存命中时明确标注可能不是最新状态。可安装列表排除已安装与已撤回条目。
- **安装计划（两阶段）**：`CreatePlanAsync` 由 `AdditionPlanner` 生成计划（依赖、Core API、
  平台与冲突检查都在领域层）；页面展示条目、版本、包大小、必需依赖与 Core API 范围，
  再经 Dialog Engine 确认后 `ApplyPlanAsync` 按计划顺序安装。计划为空时提示“已安装且无需更新”。
- **布局（实机修正后）**：已安装表固定五列压缩为四列——状态 / 名称(含扩展 ID 与一行说明) /
  版本(含类型与安装日期) / 操作；每行固定高度，说明行最多两行且**完整显示**依赖缺失与 Core API
  不兼容原因（短句 + 换行，不靠省略号）；操作按钮在 92px 的两行两列 WrapPanel 中，
  1080×720 且 Inspector 打开时表格仍完整可见（不再需要横向滚动才能点到按钮）。
  列表高度随内容展开，由设置页自身滚动，不再用固定内层高度裁切行。
- **筛选与搜索**：名称/ID/说明搜索 + 只列可准确判断状态的筛选（全部/已启用/已禁用/依赖缺失/
  Core API 不兼容/可更新；“可更新”只在目录给出不同版本时命中）。筛选只作用于已安装表；
  有筛选时计数显示“已安装 N 个 · 当前显示 M 个”，避免与可见行数矛盾。
- **本地化**：新增约 110 个 `settings.page.additions.*` 键（zh/en 成对）；删除死键
  `settings.nav.unavailable.additions`。
- **清理重复入口**：工具箱移除「扩展」页签与 `AdditionsViewModel`/`AdditionRowViewModel`，
  扩展的安装/启停/移除只保留在设置 → 扩展管理（同一组领域服务，能力没有丢失）。
- **测试**：应用 +20 —— `AdditionsPageTests`（进入页面只读本地状态、空状态说明、目录名称回填、
  缺失依赖与 Core API 阻止启用且零写入、禁用/启用的真实调用、依赖阻塞移除、移除与回滚的确认、
  状态文件损坏只读、目录显式读取与可安装列表、目录失败保留真实原因、缓存标注、
  计划预览与二次确认、必须先读目录、无变更提示、可更新条目、搜索与状态筛选、
  领域失败不谎报成功、权限/沙箱边界说明、筛选条目 UIA 名称）+
  `SettingsPageTests` 更新（8 分类全部可用、扩展管理是专用页、缺少领域依赖时保持不可用）。
- **实机（2026-11-14，见交接文档 §4.3）**：`ECL_DATA_DIR` 隔离数据目录中先用真实
  `AdditionInstaller` 安装 5 个扩展（含上一个版本、缺失依赖、Core API 不兼容、数据扩展），
  再由页面读取：真实状态/依赖/兼容结论、禁用→启用写盘、回滚到上一版本、移除并保留数据目录、
  目录“未配置/缺少公钥”两条真实错误、搜索过滤与计数、1400×880 / 1080×720、zh-CN / en-US。
  **未实机覆盖（自动化覆盖）**：可安装列表与安装计划的实际执行（需要真实签名 HTTPS 目录）。

### 2.18 主页与启动卡（B5）

页面规格：`home.md` §2–§6；ADR 0050（设计系统）、ADR 0004（分阶段启动流水线）、ADR 0015（进程日志会话）、
ADR 0039（应用生命周期）、ADR 0041（性能监测）；日志入口契约见 `logs.md` §7.1。
主页从旧的「启动卡 + 运行环境 + 实例列表 + 快速入口 + 最近活动」重排为规格要求的三块，并删除重复入口。

- **页面结构**：① 启动卡片（左：实例信息、启动操作、总启动进度；右：普通/高级模式）；② 中央实例切换栏
  （折叠前四个 + 展开整理 + 编辑/删除模式）；③ 下方三个等高区域（账号切换 / 实例工作区与下载中心入口 /
  Multiplayer）。Java 版本区域、免责声明式小字、快速入口三卡与重复实例列表已按 `home.md` §6 删除。
- **启动卡（左）**：实例名称（3号）、Minecraft 版本 + 加载器 + 存在时的 OptiFine（2号）、实例路径、
  最后游玩时间与"启动游戏"。维护者已要求移除主页的"预览启动命令"按钮、命令行区域、失败说明及
  `HomeLaunchCardViewModel` 的预览命令；主页宿主接口不再暴露 Dry Run。CLI 与实例工作区的原有 Dry Run
  能力不属主页入口。总进度条进行中白色、成功绿色、失败红色并停在失败步骤对应的位置，不显示百分比数字。
- **启动卡（右）**：普通/高级两种模式展示同一次启动。普通模式按 **真实注册的启动流水线** 展示步骤
  （`ILaunchService.Steps`，不硬编码步骤表），每步一条进度条 + 状态文字；失败后的步骤显示"未执行"。
  高级模式显示启动期间 ECL 的轻量实时应用输出（有界 500 行），错误级别按语义色标注；它不取代完整日志阅读器。
- **启动状态按实例持久化**：新增领域存储 `ILaunchStatusStore` / `LaunchStatusStore`
  （`logs/launch-status/<instanceId>.json`）。`LaunchService` 在真实启动开始前写入 Running（立即清除上一次的
  会话与结果），结束时写入成功/失败、失败原因、步骤结果、耗时与本次游戏日志 SessionId；Dry Run 不写入。
  因此 ECL 关闭后再次打开仍能看到该实例上一次启动的结果，直到该实例下一次启动开始。上次尝试没有结束记录时
  显示"未记录结束状态"，不猜测结果；进度与步骤来自记录，不从耗时推断。
- **步骤进度与卡顿提示**：`HomeLaunchPresentation` 用各步骤的名义时长与渐近曲线给出"估量进度"
  （上限 92%，绝不显示为已完成，也不显示百分比）。卡顿提示必须同时满足"步骤运行超过 30 秒"与
  "最近 12 秒没有新的 ECL 输出"两个可观测条件，文案明确"耗时较长不等于失败"，**不**把单纯耗时长判定为卡死。
- **错误日志入口（`home.md` §3.3、`logs.md` §7.1）**：只在最近一次启动失败且存在游戏日志会话时显示
  "查看错误日志"；点击由 `ShellViewModel.OpenLogSession` 打开同一个 Logs Workspace 并传入该次失败的
  **准确 SessionId**。`LogSessionsViewModel.FocusSession` 优先定位目标会话；目标不存在时在页面顶部显示
  "目标会话不可用"，保持没有选中会话，**不静默改看最新会话**。失败但没有会话时显示原因说明，不放不可用按钮。
  新一次启动开始时按钮立即隐藏。
- **中央实例切换栏**：`HomeInstanceSwitcherViewModel` + 排列存储 `IHomeLayoutStore`
  （`config/home-layout.json`，只保存实例 ID 的排列顺序）。
  - **一格一实例**（2026-11-21 按维护者要求修正）：格子数量等于已识别实例数量，不补齐固定四个位置、
    不保留空位；折叠态显示排列中的前四个实例（不足四个按实际数量）。旧版本布局文件里的空位/重复项/
    非法 ID 在读取时被丢弃并立即回写，避免历史空洞重新变成格子。
  - 折叠态（3号名称、2号加载器信息、右上角加载器名称、底部加载器色条：Forge 红 / NeoForge 橙 /
    Fabric 蓝 / Cleanroom 绿 / 未知灰），展开按钮与实例项等高。
  - 展开态显示全部已识别实例形成的有序布局：拖动整理时拖到已有实例=位置互换；越界位置不产生新格子；
    键盘可用 Ctrl+←/Ctrl+→ 移动当前实例。编辑模式只改排列，不改变实例本身。
  - 排列**每次调整后立即保存**（`config/home-layout.json`），重新进入主页或重启 ECL 后保持；
    删除模式的红色圆形 X 按钮走与实例页完全相同的删除确认流程，删除后其余实例顺次补位、不留空位；
    新识别到的实例追加到排列末尾。
  - 本栏不提供实例创建、复制或导入入口（§4.5）；排列只是主页布局偏好，不写入实例记录。
  - 启动进行中禁止切换实例：同一时间只呈现一个实例的启动状态（§3.4）。
- **下方三个等高区域**：
  - 账号：整张账号卡可点击，打开统一 Dialog Engine 的 `AccountManagerDialogViewModel` 弹窗；原内联展开
    菜单已删除。弹窗直接绑定共享账户状态，保留已登记账户选择与默认账号、新增/编辑 Authlib、Microsoft
    登录/取消登录、移除账号等原有流程；这里仍是全局账户注册表与默认账号的**唯一** UI 入口。账号选择项
    采用 56 px 缩略图、三行信息、最小高度 78 px 与卡片间距，接近下载中心条目大小。
  - 添加方式统一为同规格按钮："添加离线账户…"打开 `OfflineAccountDialogViewModel` 子弹窗，只提交本地
    用户名；Microsoft 仍为浏览器 OAuth 与可取消会话；Authlib 仍打开既有 `AuthlibAccountDialogViewModel`。
    完成添加或切换后，弹窗和主页账号卡同步当前账号；移除仍保留确认并只影响账户注册表。
  - 皮肤遵循 ADR 0070：`IAccountAppearanceService` 复用现有账户凭据读取 Microsoft 官方 profile 或第三方
    Yggdrasil profile；第三方材质主机必须属于认证服务器元数据声明的 `skinDomains`，远程材质要求 HTTPS。
    `AccountSkinImageLoader` 从 64×64 或 64×32 PNG 裁出 8×8 面部并叠加帽子层，以最近邻放大显示。
    离线账户明确显示没有上游皮肤；读取中、无皮肤、无效资源或网络失败也显示对应状态，不伪造外观，
    且失败不影响登录、实例管理或启动。
  - 实例工作区与下载中心：两张卡片上下排列（3号标题、2号简介），作为对应工作区的入口。
  - Multiplayer：只服务 `ecl.multiplayer`。当前没有可验证的正式发布资产 → 显示"尚未发布，暂不可安装"，
    不提供安装操作；已安装的本地版本按"已停用 / Core API 不兼容 / 已安装但没有可打开的功能入口"如实呈现，
    并提供"管理扩展"入口（设置 → 扩展管理），不伪造目标 Workspace。
- **删除重复入口**：实例工作区的全局账号区块已删除（`home.md` §5.1、G-06），账号只在主页维护；
  实例页仍负责实例发现、目录登记、导入与删除。
- **响应式**：内容区宽度小于 700px（1080×720 且侧栏与 Inspector 同时展开）时切换紧凑布局：
  实例切换栏改为两列、下方三个区域纵向排列并保持等高，模式按钮移到列表下方，避免文字被裁切到不可读。
- **本地化**：新增 `home.launch.*` / `home.switcher.*` / `home.account.*` / `home.entry.*` /
  `home.multiplayer.*` / `accounts.remove.*` / `logs.targetUnavailable` 等键（zh/en 成对）；
  删除失效键 `home.news.*`、`home.footer`、`instances.accountTitle`、`instance.detail.accountDesc`、
  `instances.microsoftSignInHint`、`instances.addThirdParty`、`instances.accountSettings`。
- **测试**：核心 +12（`LaunchStatusTests`：状态持久化、按实例隔离、Dry Run 不写入、非法 ID、损坏记录、
  启动服务记录成功/失败、步骤进度事件顺序）；应用 +37（`HomeLaunchCardTests`：无记录/失败/成功/未结束快照、
  实时进度、错误入口生命周期、高级输出与错误级别；主页预览移除断言；`HomeAccountDialogTests` 与
  `AccountPresentationTests`：离线添加弹窗结果/忙碌关闭语义、2D 皮肤裁剪与占位状态；`HomeInstanceSwitcherTests`：
  一格一实例、
  折叠显示前四个、互换、越界不产生新格子、删除不留空位、排列跨实例恢复、旧版空位/重复项被丢弃、
  编辑/删除模式互斥、启动中禁止切换、无创建/复制命令、实例先加载后补齐不产生前置空位；
  `HomeLayoutStoreTests`：保存顺序、旧版空位丢弃并回写、重复项丢弃、文件缺失/损坏回退；
  `HomeLaunchPresentationTests`；`HomePageStructureTests`：页面区块存在、旧区域与实例账号区块不再出现）。
- **实机（2026-11-14，`ECL_DATA_DIR` 隔离数据目录）**：1500×950、1400×880、1080×720（紧凑布局）四个尺寸；
  zh-CN / en-US；展开/编辑/删除模式；通过账号菜单真实新增离线账户并移除（确认弹窗）；
  预置一条失败启动记录后重启验证"状态保留 + 红色失败进度 + 查看错误日志"，
  点击后 Logs Workspace 显示"目标会话不可用"且未切换会话。2026-12-26 的维护者指令随后移除了主页
  预览启动命令入口；同日实机验证了账号管理弹窗、离线账户按钮/子弹窗、列表选中切换与嵌套 Authlib 弹窗。
  真实数据目录未改动：`global.json` SHA256 仍为基线值，实例 `settings.json` 保持 `{"values":{}}`。

### 2.19 日志与诊断工作区（B6）

页面规格：`hints/ui/pages/logs.md`；ADR 0015（进程会话与证据）、0050（设计系统）、0052（Dialog Engine）、
0055（Workspace）、0056（Inspector）；入口契约见 `home.md` §3.3 与 `instance-workspace.md` §10。

- **领域读取**：新增 `ISessionLogReader` / `SessionLogReader`（`src/ECL.Sessions/SessionLogReader.cs`）。
  所有路径来自会话 manifest 与登记的 `SessionArtifact`，不扫描实例目录、不按文件名推断归属。
  - 来源：游戏日志、stdout、stderr、诊断证据；共享 latest.log 只以 `SharedOrAmbiguous` 呈现，
    隔离日志才可声明 `Direct`。来源状态区分可用/部分/未生成/未找到/不可读。
  - 运行期归属（2026-11-21 修正）：隔离处于 `pending`（配置已派生、退出后才复核）时，
    `<session>/game.log` 一旦存在就按 `Direct` 呈现——会话专属路径本身就是归属证据；
    共享 `latest.log` 只有在本会话创建之后被写入才作为歧义来源出现，上一次启动遗留的内容显示为“尚未生成”。
    已登记证据优先，避免登记后丢掉归属置信度与采集说明。
  - 读取：按字节偏移的尾窗/增量/更早窗口读取；文件被截断或轮转时从 0 重新读取并明确提示；
    跳过字节窗口中间的不完整首行；使用 `FileShare.ReadWrite|Delete`，不阻塞游戏进程写入。
  - 会话概览/证据清单由 manifest + 文件状态生成；不在页面内推断崩溃根因。
- **导出**：`ISessionExportService.ExportAsync` 新增 `SessionExportOptions`（默认脱敏）与
  `redact` 选项；manifest、事件、stdout/stderr、文本证据均在同一路径脱敏，`.gz` 轮转归档按二进制复制。
  页面通过 Dialog Engine 展示范围/目标位置/隐私提示/脱敏选项，执行结果进入统一 Task/Output。
- **页面结构**：左侧会话栏（运行中/未知、最近、更早分组；实例/状态/时间筛选与会话元数据搜索；
  右键复制会话 ID/打开目录/导出），中央阅读器（跟随/暂停、自动换行、搜索、清除过滤、复制当前行、
  打开目录），Inspector 选择层展示会话概览与证据置信度。中央正文是主体；窄窗口会话栏变为覆盖层，
  并用单行来源选择器替代页签。
- **正文优先的阅读区**（2026-11-21 按维护者反馈重构，当时未做真实窗口截图验收）：
  来源页签与阅读器操作**同一行**，跟随/换行/复制/筛选/更多按紧凑密度排版，复制可见行、
  失败时自动打开、打开目录收进“更多”；来源页签压成单行（标题 + 可用性 + 警告提示点，
  完整警告在 ToolTip 与选中后的提示条里）。`SetCompactSources`（`IsCompactSources`，阅读区宽度 < 880；会话栏展开/收起会重新判断）
  改用单行来源选择器，避免页签在窄阅读区里逐个折行堆高；`SetNarrow`（< 760）仍负责会话栏改为覆盖层。
  搜索与过滤从“占一行的折叠区”改为**浮层**（`IsFilterPanelOpen`）：展开时浮在正文右上角，
  关闭后不留空白行，垂直空间全部留给日志。诊断证据清单从正文上方的 180px 列表改为
  **正文右侧栏**（宽 248、窄窗口 196），条目按种类/归属/大小/预览按钮纵向排列。
  1400×860 下顶部固定开销约 143px（含页面标题），正文约 666px。
- **来源与阅读**：游戏日志/stdout/stderr/证据为独立来源，不拼接成伪统一时间线；未知格式保留原始行；
  级别/Trace–Fatal 过滤与线程/Logger 过滤只作用于视图；无法解析级别的行不被丢弃。
  搜索范围是当前已加载窗口（最多 2000 行），文件更大或内存压力降级时显示“至少 N 条”，不伪造精确总数；
  支持大小写敏感与正则，正则错误只显示错误、不清空正文。
- **证据按方向读取**（2026-11-21 修正）：崩溃报告（`client_crash_report` / `server_crash_report`）与
  JVM 致命错误日志（`jvm_fatal_error`，即 hs_err）默认 `SessionEvidenceAnchor.Head`，从文件开头显示；
  长调用栈不再让“Description / 异常类型 / 问题帧”被挤到不可见位置。游戏日志、轮转归档等证据仍按末尾读取。
  阅读器提供“跳到开头/跳到结尾”与“加载更早/加载更新”，三者都按真实字节偏移分页
  （`ReadEvidenceBeforeAsync` / `ReadEvidenceAfterAsync`），不会把同一段末尾重复追加。
  按开头阅读时显示上限的裁剪方向改为保留开头；`FollowsTail` 保证跟随滚动不会把开头视图拽到末尾。
  诊断分析（`DiagnosticAnalysisService`）对同类证据同样按开头读取。
- **生命周期与性能**：进入页面激活、离开页面停表；关闭工作区/切换会话不停止采集、不删除证据。
  阅读器按来源分段读取并限制为最近 N 行（内存压力下 400/800/1200），支持“加载更早”；
  不一次性加载整份历史日志。导出任务仍归 `IOperationService`。
- **运行期来源刷新**（2026-11-21 修正）：轮询时按文件状态重新描述来源（后台线程），
  来源栏按实际可用性逐步出现；只有“来源身份”（种类/路径/归属/可用性/说明）变化才替换条目，
  文件大小增长不算变化，因此不会每秒重建来源栏或重读正文。替换选中来源后本轮不追加偏移读取，
  避免把整份文件重复追加。停滞提示改用最近一次描述结果，UI 线程不再每秒做磁盘探测。
- **入口**：Home 错误日志入口继续传准确 SessionId并保留“目标会话不可用/不静默切换”；
  实例工作区导航的“日志”改为**快捷入口**（`InstanceNavigationItemViewModel.IsShortcut`），
  基本信息页“日志与诊断”卡片也新增“查看日志”按钮（`InstanceDetailPageViewModel.OpenLogsCommand`），
  两者都打开同一个全局 Logs Workspace 并按 InstanceId 筛选，不建立实例私有日志页面。
  卡片原有的实例级 latest.log 导出/崩溃分析/诊断包仍保留，它们是实例操作而不是会话阅读器。
- **本地化**：新增 `logs.workspace.*` / `logs.source.*` / `logs.search.*` / `logs.filter.*` /
  `logs.inspector.*` / `logs.export.*` / `logs.evidence.*` / `logs.ownership.*` 等键（zh/en 成对）；
  2026-11-21 补充 `logs.filter.short` / `logs.filter.close` / `logs.moreActions` /
  `logs.follow.hint` / `logs.wrap.hint` / `logs.loadNewer` / `logs.loadedNewer` / `logs.trimmedHead` /
  `logs.evidence.jumpHead` / `logs.evidence.jumpTail` / `logs.evidence.previewHead` /
  `logs.evidence.truncatedHead` / `logs.evidence.truncatedTail`，删除失效的 `logs.evidence.truncated`。
- **测试**：核心 +10（`SessionLogReaderTests`：来源身份、运行期 pending 归属、空会话日志、过期共享日志、
  登记证据保留说明、证据缺失回退、尾窗半行、增量偏移、截断重建、共享歧义；导出脱敏选项由原 `SessionTests` 覆盖）；
  应用 +8（`LogSessionsPageTests`：会话选择与来源分离、轮询切换共享→会话日志、来源不变时只追加、
  目标会话不可用、实例筛选、搜索与级别过滤、暂停跟随的新行、证据置信度本地化）；
  导航 +1（日志快捷入口不改变当前二级页）。
  2026-11-21 追加：核心 +2（`SessionLogReaderTests`：证据开头读取只返回完整行并标记后续内容、
  头部窗口的双向偏移分页）；应用 +5（`LogSessionsPageTests`：崩溃报告按开头打开并可跳到结尾、
  游戏日志证据仍按末尾打开、证据向更早分页不重复追加、开头窗口可继续向更新加载；
  `UiResourcesLoadTests`：浮层/侧栏重构后日志视图在真实主题下可加载、右键菜单使用深色主题样式）。
- **实机（2026-11-14，`ECL_DATA_DIR` 隔离数据目录 + 合成会话）**：1400×880 / 1500×950 / 1080×720，
  zh-CN / en-US；会话分组与来源页签、搜索命中高亮与计数、证据预览、导出确认 → 真实 ZIP 生成并进入
  Task/Output、窄窗口覆盖层会话栏。真实游戏失败启动产生的会话仍为 NOT RUN（见 §8.2）。
- **离屏渲染核对（2026-11-21，非实机窗口）**：用真实 `LogSessionsView` 与真实主题资源在
  `RenderTargetBitmap` 下渲染 1400×860 / 1000×720 / 820×720 / 760×720 / 700×720，确认：
  搜索浮层展开不改变正文高度；证据侧栏在正文右侧；来源页签单行；崩溃报告首屏就是
  `Description` / 异常行；`IsCompactSources` 在 980 以下生效且正文高度保持在 500px 以上。
  该检查是一次性手工脚本，未纳入自动化测试；真实窗口、DPI 缩放与多显示器仍未复核。

### 2.20 存储管理与清理（B7，2026-11-14 按维护者要求重写逻辑）

页面规格：`hints/ui/pages/storage-management.md`；ADR 0022（安全清理）、0018（工作区）、0045（实例引擎）。
维护者 2026-11-14 明确要求重写清理逻辑：只保留真正的可清理垃圾，用户内容与基础运行文件不再出现在本页；
因此本页与旧规格的“4 组 32 分类、崩溃报告/截图/存档不可清理”不同，以本节与 `StorageCategorySpec.All` 为准。

页面结构为 **分类 → 实例（或“全部”）→ 条目**：实例行的最右侧复选框全选该实例在此分类下的内容，
条目行最右侧是独立复选框；没有对应文件的实例不列出。分类顺序由 `StorageCategorySpec.All` 唯一维护：

- **Minecraft 实例**：游戏日志、崩溃报告、存档、截图、服务器资源包缓存、游戏运行缓存。
- **ECL 自身文件**：下载缓存、安装临时文件、更新残留、日志、崩溃报告、诊断数据、图片缓存、
  元数据缓存、临时文件。
- **扩展数据**：扩展缓存、扩展临时文件。

不在本页出现（仍按分组计入磁盘占用，但不进入清理列表）：模组、模组配置、资源包、光影包、数据包、
投影、版本文件、其他实例文件、ECL 基础运行文件（Java 运行时、配置、账户、注入器）、扩展数据库、备份。

- **领域清单**：`IStorageInventoryService` / `StorageInventoryService`
  （`src/ECL.Minecraft/Storage/StorageInventoryService.cs`）与 `StorageInventoryModels`。
  扫描 ECL 数据目录、主工作区共享目录与每个已登记实例的游戏目录；未列入清理列表的文件只统计磁盘字节，
  不生成条目。总量统计全部文件，UI 每个分类最多列出 200 项并在超出时标明；文件总数超过 250,000 时
  标记扫描不完整，不伪造“没有更多文件”。
- **存档按文件夹处理**：`saves/<世界>` 作为目录条目扫描（递归大小、最近修改时间、重解析点跳过），
  条目带“文件夹”标记；删除时整目录递归移除，执行前要求它是允许根的直接子目录。不把 `.mca` 等
  区域文件拆成独立条目。
- **白名单**（集中在 `StorageCleanupPolicy`，页面不能绕过）：崩溃报告（实例/ECL）、截图、
  服务器资源包缓存、游戏运行缓存、历史 ECL 日志、实例日志、下载缓存、安装临时、更新残留、
  ECL 临时文件、图片/元数据缓存、诊断导出（`logs/sessions/**` 会话证据仍受保护）、扩展缓存与临时文件。
  当日 `ecl-YYYYMMDD.log` 属于本次会话，受保护；其余 ECL 日志不设年龄限制即可删除。
  下载 `.part`、活动任务/下载/运行中游戏引用、越界路径、重解析点、不可读项在执行前再次校验。
  保留期：下载缓存/安装临时/更新残留/临时文件/诊断导出 7 天；图片缓存/元数据缓存/扩展缓存 14 天；
  崩溃报告、截图、日志与存档不设年龄限制。
- **磁盘**：Windows 驱动器 + 扫描中出现的其他根（UNC 等）生成磁盘条目；显示盘符/总容量/剩余空间，
  剩余 <10% 时圆环红色、否则蓝色、容量未知时灰色虚线；分布条按非 ECL/Minecraft/ECL/扩展/备份分段，
  图例与条段共用同一组主题画刷；磁盘多选，取消全部选择时所有分类仍显示但内容为空。
- **交互**：每个分类右上角独立删除按钮（未选择时灰色禁用；选中时红色并显示预计释放空间，
  未知大小以“已知部分大小”说明）；实例行复选框三态（全选/部分/未选），点击部分选中行会全选该实例；
  确认弹窗使用同一批行对象实现复选框双向同步，取消保留调整；确认后逐项执行，条目底边细进度条
  白色处理中/绿色成功/红色失败或跳过，失败行下方显示“错误：原因”；不阻断其他项目。
  删除完成后立即清空旧结果并重新扫描；页面切换不触发扫描，ECL 重启后重新扫描。
- **实例定位**：实例基本信息存储卡的“管理存储空间”仍打开本页，并以实例筛选定位当前实例（可清除）；
  这解决了 `instance-workspace.md` §5.2 的定位要求，但不改变固定分类结构。
- **测试**：核心 +5（`StorageInventoryTests`：清理分类范围与用户内容排除、当日日志保护、
  受保护/越界删除、文件消失跳过、存档直接子目录限制）；应用 +9（`StoragePageTests`：
  3 组 17 分类、实例分组与实例全选、三态复选框、无归属“全部”分组、磁盘全不选、实例定位、
  文件夹标记、删除弹窗逐项结果、低空间/未知磁盘圆环）。
- **实机（2026-11-14，`ECL_DATA_DIR` 隔离数据目录 + 合成实例）**：1500×950 / 1080×720，zh-CN / en-US；
  分类 → 实例 → 条目结构、实例全选与条目勾选、截图 2 项真实删除（成功 2 项、Task 2/2、文件从磁盘消失）、
  存档文件夹与“文件夹”标记、当日 ECL 日志显示“本次会话日志 · 不可清理”、没有可清理文件的实例不列出。
  活动任务/会话保护与路径越界由自动化覆盖（实机未制造可控占用/越界场景）。

### 2.21 工具中心（B8）

页面规格：迁移规划 §4.2 与 §6.2 #12（工具入口与工具内容分离）、ADR 0050 §3；
维护者 2026-11-15 指示：本批只完成工具中心的页面模板与布局占位，Extension 发布后由维护者新增。
G-02（世界工作台）、G-03（NBT Addition）、G-04（工具中心清单）、G-10（实例引擎独立工具工作区）
页面规格仍未补齐，因此本批不实现这些工具、也不为它们制造空入口。

- **页面结构**：`ToolsView` 不再是大型多 Tab 容器，而是入口清单——
  `PageHeader`（工具中心 / 说明 / 「扩展管理」）+「ECL 原生工具」入口卡 +「扩展工具」区域。
  每张工具卡只显示名称、用途、真实可用状态与「打开」；工具界面由该条目自己的 ViewModel 与
  既有视图标记承载，打开后在目的地内显示并提供「返回工具中心」，不新建通用工具工作区身份。
- **保留的原生工具**：实例引擎工具（Inventory / 用户快照 / 安全体检）与本地诊断。
  两者此前只存在于旧工具箱，删除会丢失快照恢复与安全扫描能力，因此本批保留为入口；
  `NativeToolsCenterCatalog` 是唯一登记点（`IToolsCenterCatalog`），页面不硬编码清单。
- **下线入口**：「知识浏览」（WebView2 宿主未实现）与「世界工具」两张“规划中”卡片按迁移规划
  §6.2 #12 下线；旧 Core 衣柜管理页签按 ADR 0070 / 维护者 D6-1 不再迁移（完整衣柜归
  `ecl.appearance-enhance` Addition，属功能轨道 F-05），Core 不再提供旧衣柜管理入口。
- **扩展区域**：只读取本机 `additions/installed.json` 的真实记录（ID、版本、类型、启用状态），
  不请求官方目录、不发起网络、不自动安装。没有安装记录时显示空态并说明扩展由官方目录提供；
  记录损坏时显示错误与「打开扩展管理」，不把损坏当成“没有扩展”。由于 Addition Runtime
  （F-09）尚未接入，条目明确说明“当前只有真实状态，没有可打开的功能工作区”。
  新增 Extension 发布并由扩展管理安装后自动出现在此区域，不需要改页面。
- **本地化**：新增 `tools.*` 键（zh/en 成对）；`nav.tools` 由「工具箱」改为「工具中心」。
- **测试**：应用 +6 —— `ToolsCenterPageTests`：进入只读本地状态且不请求目录、安装记录的真实
  状态与类型、损坏状态报错而不伪装空态、打开/返回的条目内容与激活、扩展管理入口由 Shell 注入、
  XAML 结构（入口卡/扩展行模板、无 `TabControl`、无旧“知识浏览/世界工具”）。
- **实机（2026-11-15，`ECL_DATA_DIR` 隔离数据目录）**：1400×880，zh-CN。空安装记录、
  预置 2 条已安装记录（启用/禁用各一）、打开实例引擎工具与返回、扩展空态与「打开扩展管理」入口
  均按预期显示；页面标题与导航均为「工具中心」。实机会话为锁屏状态，使用窗口 `PrintWindow`
  抓取画面核对布局，未做鼠标点击；按钮命令由 UIA `Invoke` 触发。

### 2.22 关于页面（B9）

页面规格：`hints/ui/pages/about.md`；ADR 0013（版本/频道）、0049（原生 GitHub 项目中心）、
0050（设计系统）、0051（统一更新架构）。

- **单列内容**：品牌与当前版本 → 项目与资源 / 项目协作 → 开源许可证 → 第三方组件与许可证 →
  Contributors → 版权与免责声明；不使用横向 Tab，不建立重复的“关于 ECL”子页面。
- **真实构建信息**：版本来自 `BuildInfo.Version`；更新频道读取 `launcher.updateChannel`
  （显示为 `Stable（main）` 形式的别名 + 原始值，只读）；构建时间来自程序集 `BuildTime`
  元数据（缺失时整行省略）；运行架构来自 `RuntimeInformation.ProcessArchitecture`。
  构建类型、Commit SHA、流水线编号没有可验证来源，因此不显示占位值。
- **只读更新检查**：新增 `IUpdateCheckService` / `UpdateCheckService`（`src/ECL.App/Services`），
  复用 ADR 0051 的 `UpdateClient` 与 CLI `update check` 的同一套规则：
  `launcher.checkUpdates` 关闭时不发请求；更新源只接受 HTTPS（环境变量 `ECL_UPDATE_FEED`）；
  公钥来自随包 `update-trust.json`；先验证 detached signature 再解析 Manifest；
  当前版本优先取安装布局 `current.json`，否则回退程序集版本；只比较版本，不下载更新包、
  不替换程序文件、不调用 Bootstrapper。结论映射为空闲 / 检查中 / 已是最新 / 发现新版本 /
  不可用（附配置提示）/ 失败（可重试）。发现新版本时明确说明应用内安装未接入、部署仍由
  Bootstrapper 负责。没有更新源时实机显示“无法检查更新：未配置更新源。”并给出配置提示。
- **项目资源与项目协作**：项目仓库、项目文档、许可证全文、贡献者页面通过
  `IExternalLinkService` 交给系统默认处理器；链接失败在页面内显示原因。项目协作保持 ADR 0049
  的原生项目中心语义：显示所需 Addition `ecl.github-project-center`、真实安装状态
  （未安装 / 已安装启用 / 已安装禁用 / 状态损坏）与「扩展管理」入口，不跳转 GitHub 网页替代。
- **许可证与第三方组件**：ECL 自身许可证展示 `GPL-3.0-or-later`（SPDX 同值）并链接公共仓库
  `LICENSE`；第三方清单只列实际随包分发且许可证文本可核对的组件——当前只有 HarmonyOS Sans SC：
  许可证名称、版权（© 2021 Huawei Device Co., Ltd.）、版本「未声明」、`查看许可证文本` 打开
  输出目录中的 `Fonts/HarmonyOS_Sans_LICENSE.txt`；缺失文本时按钮禁用并标注缺失。
  其余依赖的许可证文本尚未纳入随包清单，页面如实说明，不编造条目。
- **Contributors 与版权**：以「ECL Contributors」集体署名并提供公开仓库贡献者页面入口，
  不显示人数、头像或组织规模；版权文本取自程序集 `AssemblyCopyrightAttribute`。
- **本地化**：重建 `about.*` 键（zh/en 成对），覆盖版本、更新检查各状态、项目协作状态、
  许可证、第三方与 Contributors；移除只服务旧版关于页的死键。
- **测试**：应用 +22 —— `AboutPageTests`（真实版本/频道/架构、频道别名、关闭时零请求、
  发现新版本/最新/不可用/失败状态、项目协作四种扩展状态与入口、外部链接、失败提示、
  第三方许可证文本与缺失标注、集体署名、XAML 分区且不暴露私有 Core 仓库或数据目录）+
  `UpdateCheckServiceTests`（关闭不发请求、缺少更新源、非 HTTPS、缺少公钥、签名清单的新版本、
  同版本、错误密钥签名、HTTP 失败）。
- **实机（2026-11-15，`ECL_DATA_DIR` 隔离数据目录）**：zh-CN 1400×880（顶部、更新检查不可用结果、
  底部许可证/第三方/Contributors/版权）与 en-US 1080×720（文本扩张后可读、页面自身滚动）。
  更新检查通过 UIA `Invoke` 触发真实服务；窗口画面通过 `PrintWindow` 抓取（会话为锁屏状态）。
  Windows 125% / 150% 与多 DPI 移动仍为 NOT RUN。

### 2.23 旧弹窗迁移与首次启动向导 ViewModel（B10）

页面规格：无独立页面页；ADR 0052（Dialog Engine）、ADR 0018（首次启动工作区）、
ADR 0065（OAuth/凭据安全）；迁移规划 §6.2 #13。

- **首次启动向导**：`WorkspaceSetupWindow` 仍是 Shell 创建前的独立窗口（ADR 0052 §11），
  但业务状态全部迁入 `WorkspaceSetupViewModel`：推荐位置、旧版数据探测、路径校验（含 350ms 去抖与
  并发结果版本号）、“采用旧版”、接受与稍后配置。窗口只保留主题化显示、系统目录选择器与关闭结果；
  `App` 通过 DI 取得页面对象后构造窗口。语言/主题资源与主窗口相同，结果通过 `Completed` 事件回传。
- **版本导入**：`VersionImportDialog` 窗口已删除；`VersionImportDialogViewModel` + `VersionImportDialogView`
  通过 `App.xaml` 的 DataTemplate 进入 Dialog Engine。只建立版本引用、不复制文件；已导入/不可用版本
  不可勾选。批量导入登记统一 `Operation`（Kind=Import，可取消），逐版本报告进度，结果写入进度面板；
  部分失败保留对话框并列出失败项，成功才以 `Primary` + `VersionImportResult(ImportedCount)` 关闭。
- **Authlib 账户**：`AuthlibAccountDialog` 窗口已删除；`AuthlibAccountDialogViewModel` +
  `AuthlibAccountDialogView` 走同一个 Dialog Engine。新建与账户设置共用内容对象；密码只作为
  `SubmitAsync(string password)` 的局部参数从 `PasswordBox.Password` 传入，不进入绑定属性、日志或页面状态；
  修改服务器地址时先校验元数据、用密码完成重认证、再提交服务器与凭据，凭据提交失败时回滚地址。
  入口保持在 Home 账号菜单，不在实例工作区复制全局账号区。
- **结果契约**：取消、关闭、业务失败与成功可区分；忙碌状态由 `IDialogSession` 拒绝普通关闭；
  弹窗宿主不可用时命令写回页面状态，不静默失败。
- **本地化/主题**：新增 `workspace.setup.freeSpace`、`workspace.setup.legacySummary`、
  `instances.importWorking/Completed/Cancelled`、`instances.dialogUnavailable`、`authlib.openRegisterFailed`；
  弹窗内容不再自带窗口外壳，标题由 Dialog Engine 统一提供。

### 2.24 安全区域：安全中心与状态中心（B11）

页面规格：`hints/ui/pages/security-center.md`、`hints/ui/pages/runtime-status.md`；ADR 0043（威胁防护）、
ADR 0051（安装/更新/恢复）、维护者 D4-1…D4-4。

- **目的地与二级导航**：新增第 9 个一级目的地 `security`，区域采用横向二级导航「安全中心 / 状态中心」；
  切换二级页不新开工作区、不改变工作区标题。两页共用 `SecurityStatusCircle`：白色实心圆、
  仅描边的盾牌、圆边框与盾牌同色；状态中心在盾牌内显示 ✓ / ? / X。
- **安全中心（真实数据）**：手动「开始扫描」逐实例串行调用既有 `IThreatProtectionService.ScanAsync`
  （扫描根：mods / resourcepacks / shaderpacks / config / scripts），不读取历史扫描记录，因此重启后
  回到未扫描。结果按扫描根分区，固定顺序、分类独立计数；顶部按最高风险着色：红=HighRisk/ConfirmedThreat、
  黄=Notice/Suspicious/Unknown、绿=完整扫描且无活动发现、蓝=未扫描/检查中/未完成。扫描登记
  `Operation`（Kind=Verification，可取消），覆盖范围、失败实例与不完全结果如实显示；部分结果绝不显示为绿色。
  页面不显示文件路径。
- **忽略与删除**：忽略写入 ADR 0043 的现有风险接受记录（`AcceptRiskAsync`），按危险程度显示信息/警告/错误级
  确认；忽略不把检测结论改成 Clean，条目保留并灰显、不计入当前异常数量。删除复用现有类型化隔离操作
  （`QuarantineAsync`，经实例事务、可恢复），确认框明确说明“移入隔离区”；启动参数类发现没有文件目标，
  删除按钮不可用并说明原因。页面不新增任意路径删除 API。忽略的确认文案（2026-11-21 修正）如实说明它会记录
  风险接受：内容与检测规则不变时不再重复启动提示，文件变化或风险升级后重新提示。
- **启动前风险披露**（2026-11-21）：启动门控发现未接受风险时不再只留下一句 CLI 提示。启动管线通过
  `SecurityRiskConsentHandler` 把风险交回界面（`src/ECL.App/Services/SecurityRiskConsent.cs`），用统一 Dialog Engine
  呈现「无视风险，继续启动 / 先自行处理 / 取消」，列出风险等级与实例内相对路径（不含盘符或完整路径）、
  说明接受不会把结论改成 Clean，默认焦点在取消。选择继续后由门控写入风险接受记录再继续启动；选择先自行处理
  或取消则不写记录、不启动，失败步骤文案指向「安全中心」。CLI 没有交互通道，仍以
  `--accept-security-risk` 显式接受，失败文案同时给出安全中心入口。Dry Run 不弹窗。
  ADR 0043 §6 的三项选择与“不得静默放行”约束由此在 GUI 侧真正成立。
- **状态中心（真实数据）**：`RuntimeStatusService` 用 `SelfIntegrityVerifier` 核对安装布局的签名更新清单，
  读取扩展安装记录；组件健康（绿/黄/红）与运行状态（运行中/已停止）分开表达，未知原因明确写“未知原因”。
  不可用（开发构建没有 `current.json`、清单缺失/损坏等）显示真实原因与灰色未知状态，不列伪造组件。
  「进行修复」只在黄/红时出现，但因 Bootstrapper 修复交接协议（ADR 0051）尚未实现而禁用，并在页面说明；
  ECL 不会自行修复或在未确认接管时关闭。
- **旧入口收束**：工具中心的实例引擎工具保留 Inventory 与快照，安全扫描从工具中心移除，唯一入口是安全中心；
  `EngineToolsViewModel` 不再注入 `IThreatProtectionService`。
- **全局辅助区域命名**：进度面板页签由「任务」改为「进度」（en-US `Progress`），与「状态中心」区分；
  面板仍复用 `OperationCenterViewModel`，没有第二套任务列表。
- **本地化**：新增 `nav.security`、`security.*`、`runtime.*` 与启动前风险确认用的 `launch.security.prompt.*` 键
  （zh/en 成对）；顶部状态、分类、忽略/删除、覆盖范围、组件原因、修复不可用说明均本地化。
- **主题**：新增 `OnLightTextBrush`（白色实心圆上的深色文字），避免深色主题把按钮文字渲染成白色而不可读。

## 3. 共享页面控件（B0）
B0 只提供 B1 立即需要的三个共享件，其余控件（`DataTable`、`StatusBanner`、`InlineProgress`、
`SearchBox`、`FilterPill`、`SortSelector`、`SeverityBadge`、`MonoText`、扩展图标集）在第一个真实消费者批次实现，
避免建立只有单一消费者的抽象。

| 控件 | 位置 | 职责 |
| --- | --- | --- |
| `PageHeader` | `src/ECL.App/Controls/PageHeader.xaml` | 目的地页面的标题 + 副标题 + 标题行右侧操作槽；不可见项自动折叠 |
| `PageStateView` | `src/ECL.App/Controls/PageStateView.xaml` | 加载 / 空 / 错误 / 不可用四态；状态用文字标签 + 颜色双重表达 |
| `ToolbarButton` | `Themes/Theme.xaml` | 页面标题行与工具条的次级操作，紧凑但仍保留 32px 高度与焦点环 |
| `ContextMenu` / `MenuItem`（隐式样式） | `Themes/Theme.xaml` | 右键菜单与“更多”菜单的深色弹层：表面色 + 边框 + 圆角 + 阴影，悬停 `SurfaceHoverBrush`，禁用项降透明度 |
| `SecurityStatusCircle` | `src/ECL.App/Controls/SecurityStatusCircle.xaml` | 安全中心/状态中心共用的顶部圆形状态、盾牌描边、两枚圆内操作按钮（B11） |

- `PageHeader` 与 `PageStateView` 的默认文案走本地化键 `page.state.*`；页面覆盖说明时必须写清“为什么”和“怎样解除”。
- 四态视图只呈现状态，不自行发起命令；可执行入口通过 `ActionContent` 由页面提供。
- 两个控件都有 STA 冒烟测试（`tests/ECL.App.Tests/Controls/`），确保令牌与样式在页面接入前就能加载。
- 页面根元素不得再叠加外围外边距；外围边距由 `PageHost` 统一提供。
- `ResourceRowButton`（`Themes/Theme.xaml`）是下载中心内容发现列表的整行按钮样式：卡片外观、
  悬停高亮与键盘焦点环，替代默认 Button 外观，不引入第二套列表控件。
- `ContextMenu` / `MenuItem` 必须有隐式深色样式：WPF 默认菜单使用系统颜色，在深色主题里会显示成
  一块白色面板（2026-11-21 维护者反馈）。菜单分隔线使用带 key 的 `MenuSeparator`，
  不影响页面上其它 `Separator` 的默认外观；`UiResourcesLoadTests.ContextMenusUseTheDarkThemeChrome`
  断言这两个隐式样式存在且使用主题画刷。

## 4. Inspector

Inspector 只投影活动工作区的宿主元数据（标题、工具、生命周期、目标资源、打开时间、未保存标记），
并提供“关闭工作区”这一真实动作（仍走 Close Guard）。没有活动工作区时显示空状态。
它不复制页面内容，也不持有任何业务数据或独立导航能力。

B0 增加了**选择层**的最小契约（ADR 0056 §3）：

- `InspectorSelectionContext` / `InspectorSelectionField`：当前选中对象的只读摘要（标题、可选副标题、只读字段）。
- 选择层由 Shell 下发与清空；切换活动工作区或关闭工作区时自动清空，避免跨工作区残留选中对象。
- 选择层不承担编辑，也不会成为第二个编辑面板；关键操作必须留在中央页面。
- 当前消费者：实例列表页（B1）在选中实例时提供实例名、版本、加载器、创建日期与最后游玩摘要；
  日志工作区（B6）在选中会话时提供会话概览、隔离状态、Java/退出码与诊断证据清单（含归属置信度）。

## 5. Output / Task 面板

- 面板有两个页签：「进度」（`output.tab.tasks`，后台任务进度）与「输出」（应用日志）；进度页签不复用
  「状态中心」名称，避免与安全区域页面混淆。
- 任务视图直接复用既有 `OperationCenterViewModel`（`IOperationStore` 快照）；没有第二套任务登记。
- 输出视图读取 `AppLogBuffer`：固定容量 2000 行、UI 最多显示 500 行，按日志级别着色，支持清空。
  它只是应用级日志观察窗，不替代文件日志或游戏进程日志会话。
- 面板开合、切换标签、收起都不启动、暂停、取消或释放任何任务。

## 6. Dialog Engine

- 入口：`IDialogEngine.ShowAsync` / `Show`；宿主：`DialogLayerViewModel` + `Dialogs/Views/DialogHostView`。
- 模态弹窗打开时，`ShellRoot.IsEnabled` 由 `DialogLayerViewModel.IsShellInteractive` 绑定禁用，
  整窗遮罩（`ScrimBrush`）覆盖导航、主内容与 Inspector；弹窗本身位于遮罩之上的独立层。
- 禁用整个 Shell 时，主题内的 `ListBox` 使用 `Theme.xaml` 的自绘模板：WPF 默认模板会在
  `IsEnabled=false` 时把列表背景换成 `SystemColors.ControlBrush`（浅色），在深色主题下表现为
  「弹窗一出现主页面整块发白」。自绘模板只保留 ScrollViewer + ItemsPresenter，禁用仅影响交互、
  不改变配色；`tests/ECL.App.Tests/Controls/PageControlsTests.cs` 有对应回归测试（渲染禁用列表并断言深色背景）。
- 弹窗栈只显示最上层弹窗；父弹窗在下层保留，子弹窗关闭后恢复父弹窗与焦点。
- 尺寸受主窗口客户区约束（`DialogHostView` 动态计算），内容过多时在弹窗内部滚动。
- 关闭语义区分 `Primary` / `Secondary` / `Cancel` / `Closed` / `Failed`；忙碌状态拒绝普通关闭。
- 焦点：打开时记录原焦点，内容与宿主协作把焦点移入弹窗；`DialogRequest.InitialFocus` 会优先把焦点放到
  内容里同名的 `PrimaryButton` / `SecondaryButton` / `CancelButton`（不存在时退回首个可聚焦控件）。
  关闭后恢复原焦点（元素仍可用时）；恢复动作排队到 `Loaded` 优先级并校验弹窗代次，期间又打开新弹窗时
  不会把焦点抢回旧控件。Escape 仅在请求允许关闭时生效；单操作弹窗才设置默认按钮，破坏性操作初始焦点在取消按钮。
- 视觉与动效（统一由 `Themes/Theme.xaml` + `Dialogs/DialogMotion.cs` 提供，内容视图不得自写 Storyboard）：
  - 卡片使用 `DialogCard`（`SurfaceAltBrush` + `BorderStrongBrush` + 14 圆角 + 单层阴影）；标题栏使用
    `DialogHeaderPadding` / `DialogTitleText`，带 1px `BorderSoftBrush` 分隔线和按 `DialogSeverity` 着色的
    6px 级别圆点（Neutral 灰、Information 品牌紫、Warning 黄、Error 红）；正文与页脚使用
    `DialogBodyMargin` / `DialogFooterSpacing`，弹窗内容视图统一引用这些令牌，不再各自写外边距；
  - 打开：遮罩与卡片同时进入（卡片 160ms 淡入 + 12px 上移 + 0.975→1 缩放，两个方向都用 EaseOut）；
  - 关闭：卡片先完成 120ms 淡出/轻微上移收缩，**之后**才释放遮罩与宿主可见性，避免“遮罩先消失、内容悬空”；
  - 层叠切换（关闭顶层露出下一层）：旧卡片在 `ExitContent` 上做 140ms 交叉淡出，新卡片同时淡入；
  - 动画回调只做表现层清理，并通过代次校验丢弃过期回调；快速开关、嵌套切换、窗口提前关闭或宿主卸载时，
    `Unloaded` 会取消动画并清理遮罩/退出层/焦点记录，不会残留透明覆盖层或焦点锁定；
  - 业务结果、模态锁定、Esc 与焦点语义都在动画开始前由引擎/宿主提交，动画完成不是释放资源或决定结果的依据。
- 动效遵循 `MotionSettings`（减少动态效果时所有弹窗时长归零，直接进入终态但保留遮罩、焦点与关闭语义）。
  Windows“减少动画”与 ECL `launcher.animationsEnabled` 任一开启减少动效即生效。

### 迁移状态

已迁移到 Dialog Engine 的弹窗入口（`Services/DialogService.cs` 与页面命令）：

- `Confirm`（确认、破坏性操作确认）
- `ChooseInstanceDeletion`（三选一删除模式）
- `ShowInfo` / `ShowError`
- 版本导入（`VersionImportDialogViewModel`，B10）
- Authlib 账户新建/设置（`AuthlibAccountDialogViewModel`，B10）

暂时保留的兼容路径：

- 主窗口弹窗宿主尚未附加（首次启动向导、启动失败）时回退到系统 `MessageBox`，避免丢失用户操作。
- 文件选择继续使用 Windows 原生对话框。
- `WorkspaceSetupWindow` 仍是 Shell 创建前的独立窗口（B10 已抽离 ViewModel，窗口只承载视图）；
  `NbtExplorerWindow`、`WorldWorkbenchWindow` 仍是未迁移的旧窗口，分别受 G-03 / G-02 规格门槛约束。
  `WorldWorkbenchWindow` 顶部页签已于 2026-12-26 改用局部 Material 3 圆角选中态模板，修复深色界面下
  回退为白底系统 `TabItem` 的渲染异常；这不改变它尚未整体迁移到独立 Workspace 的状态。

## 7. 线程与状态通知契约

### 7.1 Dialog Engine

- `DialogLayerViewModel`、`DialogEntryViewModel` 与所有绑定属性只归创建它们的 WPF Dispatcher 所有；
  在错误线程上构造或修改会抛出 `DialogThreadAffinityException`，而不是静默跨线程写绑定状态。
- `ShowAsync` 可从任意线程调用：后台调用会被封送到 UI 线程创建弹窗，并返回同一个结果任务。
  `Show` 使用嵌套消息循环实现同步模态，只能在 UI 线程调用。
- CancellationToken 回调可能在线程池执行；引擎把关闭请求封送到 UI 线程，重复关闭/取消竞争由 UI 线程串行化，
  每个弹窗任务只完成一次。
- 关闭父弹窗时，仍打开的嵌套子弹窗先按 `Closed` 完成，再完成父弹窗；不会留下失去所有者的窗口或悬挂任务。
- 主窗口关闭或 Dispatcher 开始关停时，弹窗层 `Shutdown()` 以 `Closed` 完成所有打开中的弹窗；
  引擎内部等待不依赖 UI 同步上下文，避免关停期间续体被丢弃造成调用方永久等待。

### 7.2 Output 管线

- 三个内存阶段都有固定上限：日志观察缓冲 2000 条、待刷新队列 1000 条、UI 可见集合 500 条。
- 所有阶段都采用“丢弃最旧”策略；`AppLogBuffer.DroppedCount`、pending 丢弃数与可见截断数汇总为
  `DroppedEntries`，面板以“已丢弃较早的 N 行输出”提示，压力下不会静默丢日志。
- 清空语义按“输出代次”线性化：`AppLogBuffer.BeginOutputGeneration()` 在与日志提交相同的锁区间内推进代次并
  重置截断计数，每条 `AppLogNotification` 携带它提交时的代次。`ClearOutput` 在 UI 线程按
  “清空待刷新队列 → 推进代次 → 在队列锁内推进代次下限 → 发布下限 → 清空可见集合”执行。
- 待刷新队列（`OutputBuffer`）自己维护单调递增的代次下限，并与队列、丢弃计数共用一把锁：
  代次低于下限的条目在入队处直接拒绝，不占容量、不增加丢弃数；下限推进时清理旧代次条目；
  丢弃数按代次归属，旧代次的丢弃数随下限推进清除，新代次的真实丢弃数保留。
  ViewModel 的 Volatile 下限检查只是快速过滤，不是唯一防线。
- 事件准入、队列入队、刷新调度、跨线程清空调度与 `Dispose` 共用生命周期锁：`Dispose` 返回后不会再有
  新的有效入队或新的 Dispatcher 操作；跨线程 `ClearOutput` 的 `DispatcherOperation` 在锁内提交并保存句柄，
  尚未开始的刷新与清空操作都会被取消；已经在 UI 线程执行的回调由 Dispatcher 屏障等待完成。
  可见集合只在拥有该 Dispatcher 的 UI 线程上修改。
- 面板释放时退订日志事件、清空队列并停止刷新；日志缓冲释放后不再接收新行。

### 7.3 Workspace 状态通知

- `IWorkspaceHost` 继承 `IWorkspaceChangeSource`；`Subscribe` 返回可释放令牌，通知包含
  `WorkspaceId`、变化种类（生命周期 / 脏状态）与变化前后的值。
- 通知在状态提交之后、于引起变化的线程上同步发出，按订阅顺序调用；订阅者异常被记录并隔离，
  不会回滚状态迁移或阻止其他订阅者。Core 不依赖 WPF。
- Shell 通过订阅更新标签脏标记与活动工作区的 Inspector，不轮询，也不复制权威状态。

## 8. 已知限制

- 无活动工作区时中央区域显示空状态；关闭全部标签后需要从导航重新打开。
- 页面内部布局尚未按 ADR 0050 逐页重构；窄窗口下需要折叠导航或 Inspector 才能获得更宽内容区。
- B0 只提供 `PageHeader`、`PageStateView` 与 `ToolbarButton`；页面在 B1 起逐步接入，尚未接入的页面仍使用各自布局。
- 实例工作区二级导航已在 B2 步骤 2 接入（§2.3）：默认基本信息；概览、修改、模组、资源包、光影包、
  数据包、截图、投影、导出均已有页面；「日志」是 B6 接入的全局 Logs Workspace 快捷入口（§2.19），
  不是实例私有页面。基本信息顶部 2:1 与 Java 方块已在 B2 步骤 3a 重写。
- 实例工作区拥有自己的身份快照（`InstanceWorkspaceState`）：打开时捕获实例条目，标签标题、
  页面身份区块与 Inspector 目标都来自该快照，不再依赖全局 `SelectedInstance` 的更新顺序；
  关闭标签时释放该状态（`IDisposable`），释放后再参与页面状态。
- 实例编辑状态已按工作区作用域拆分（B2 步骤 1c）：`InstanceRuntimeSettingsViewModel` 持有 Java 覆盖、
  内存与 JVM 字段及保存命令，按稳定 InstanceId 读写 `instance.java.*`；`ModsViewModel` 构造时绑定
  唯一 InstanceId，模组、资源包与整合包命令不再读取“当前选中实例”。两者都由
  `InstanceDetailPageViewModel` 持有，关闭标签时释放。Java 选择结果的措辞只有一份实现
  （`JavaSelectionPresentation`），主页启动面板与实例页共用。
- 实例操作状态已按工作区作用域拆分（B2 步骤 1c）：`InstanceOperationsViewModel` 持有本工作区自有的
  `InstanceOperationState`（启动步骤/状态、命令预览、健康报告、崩溃分析、诊断导出、安装进度）与
  启动、健康检查、修复、崩溃分析、诊断/日志导出、打开目录、世界工作台、删除命令。这些命令通过
  `LaunchForAsync` / `CheckHealthForAsync` / `InstallForAsync` / `AnalyzeCrashForAsync` 等
  **以显式实例为参数**的内部方法执行，操作实现只有一份，状态每个工作区一份。
  主页启动面板使用 `InstancesViewModel.Operation`，与实例工作区各自独立。
- 因此 `ShellViewModel.OpenInstanceWorkspace` 不再把打开的实例写成全局 `SelectedInstance`；
  实例列表页与主页的选择同步只由它们自己维护。账户卡片仍是全局账户状态（按页面规划账户属于 Home），
  不属于实例作用域。
- C-01 出口验收（本批证据）：两个实例工作区同时打开时，身份、Java/内存/JVM 编辑状态、模组内容、
  健康检查与启动报告互不覆盖；分别执行健康检查后各自保留自己的报告；关闭其中一个不改变另一个；
  重开工作区得到新的身份与空的操作报告；实例页所有操作按钮保持可用。
- 右侧仍是单一 Inspector 面板；ADR 0056 的 Right Auxiliary Rail（Inspector / Tools 双模式）尚未实现。
- 工作区页面在切换标签时会重新创建视图（ViewModel 状态保留，滚动位置等视图状态不保留）。
- 「修改」页的失败/恢复入口只做了自动化验收：制造一次真实的后写入失败需要可控的网络/文件错误，
  本批实机验证未覆盖，因此「失败且已回滚」「失败且需要恢复」与受控恢复在实机上是 NOT RUN。
- 回滚完整性的口径：`InstallTransaction` 只记录本次新建/带备份覆盖的文件；共享 `libraries`/`assets` 中
  原本存在、被重新下载覆盖且没有备份的文件不会被还原（也不会被报告为回滚失败），因为它们不是数据丢失。
- **已按维护者决策修复（§6.4 决策 a，`ff2b622`）**：`EnsureTextFileAsync` 现在把被它替换或新建的
  `versions/<id>/<id>.json` 与 `assets/indexes/<id>.json` 纳入 `InstallTransaction.TrackFileWithBackup`。
  安装失败时写回原始字节（包括其它启动器写入的合并版本 JSON），成功时按安装结果保留；
  本次新建的基础版本 JSON 在失败回滚时会被删除。诊断文件与回滚信号因此覆盖这两个共享写入。
  「是否允许覆盖不属于 ECL 的基础版本文件」仍沿用决策 a 的选择（允许覆盖，但失败可恢复）；
  如需改为拒绝覆盖，属于后续独立决策，不在本批自行改变。
- Split、Detached、Snapshot 恢复与运行时隔离仍未实现，相关能力不会以按钮或菜单形式出现。
- 资源包与光影包的写入仍由 `IContentPackService` 直接保存 `options.txt`（临时文件 + `.bak` + 原子替换），
  尚未接入 ADR 0047 要求的 `InstanceTransactionCoordinator`；这是与模组/整合包写操作一致的既有实现，
  页面不复制该逻辑，迁移属于后续独立工作项。
- `ResourcePackFormats` 的 `pack_format → Minecraft 版本` 对照只收录已核实的 1.6.1–1.21.4；
  更新版本引入的新格式显示「格式 N」，不按经验外推。对照表随版本发布需要维护。
- 光影支持检测是**能力检测**，不是对单个光影包能否渲染的保证；OptiFine 缺少「构建 × Forge 兼容性」
  的可验证数据源，因此只判定为未知，不冒充支持；`docs/shader-support/` 规则更新时需同步检测实现。
- 截图页只读取 `screenshots/` 的直接子文件；缩略图按需读取整张原图（单张上限 64 MB）后在 UI 线程解码，
  没有持久化缩略图缓存。超大截图或大量截图时首次浏览会有 IO/解码开销。
- 投影页只扫描三个已知工具目录，不提供目录切换；`.bp` 没有公开稳定的可验证签名，因此始终显示
  「格式未验证」；NBT Explorer 与三维查看器依赖尚未实现的 Addition 能力，入口保持不可用。
  支持检测是能力检测，不保证单个投影文件能在游戏内加载或渲染；`docs/schematic-support/` 规则更新时
  需同步检测实现。
- 导出包目前只有 zip（`manifest.json` + `instance/` + `minecraft/`），没有对应的实例包导入流程
  （属 B10），也不包含共享 `libraries`/`assets`/版本目录；完整导出只覆盖实例游戏目录与实例元数据。
  体积是未压缩估算，不预测压缩后大小；导出结束后若文件被跳过，结果会标记为不完整并列出原因。
- 导出页首次打开会遍历实例游戏目录以计算分类与体积，没有增量缓存；大实例首次进入可能需要等待扫描。
  导出任务固定在实例目录 `exports/`，不提供用户选择保存位置（按页面规格避免写入受保护目录）。
- 数据包实例页（`content.dataPacks`）已在 B2 收尾落地（§2.10）：双表、拖动/按钮启停、应用写入该世界
  `level.dat`、受控删除与下载入口；世界目标仍由 `IDatapackService` 在每次写入前重新验证。
  添加数据包依赖系统文件选择器，实机只能覆盖到「取消不写入」；文件选择器/拖拽的成功路径由自动化测试覆盖。
  未启用顺序不写入世界配置；世界被删除/改名/`level.dat` 损坏时的真实时序仍只有领域自动化覆盖。
- 下载中心的实例版本页固定把新实例创建在主工作区：已登记的外部 Minecraft 目录只作为只读来源列出，
  不提供“安装到该目录”的选择。要支持多安装位置需要领域层面的新决策（新建实例目录与身份登记的边界），
  当前如实说明而不是放置会悄悄写到别处的选择器。
- 实例版本的安装项文件大小：Minecraft 游戏文件与整合包归档显示真实总大小（官方版本 JSON / 来源字节数）；
  Fabric API 显示目录字节数；Fabric 加载器、Forge/NeoForge/Cleanroom 加载器与 OptiFine 仍显示「大小未知」，
  因为各目录没有声明安装包或库文件大小，ECL 不用 HEAD 探测或经验估值补数字。
  “游戏文件”是产物总大小，可能包含本机已存在、安装时被哈希跳过的文件；不是本次实际要下载的字节数。
- 下载失败时只提供“重试失败的下载项”，它重跑同一实例的安装并依赖领域哈希校验续传；领域没有
  按单个产物重试的接口，因此不提供逐项重试的假按钮。关闭页面不会取消已开始的任务。
- 整合包模式（在线下载/本地导入共用）已在 B4b 接通；本地导入入口的实机验证只覆盖到解析与路由的
  自动化测试，文件选择器/拖拽没有走人工实机（见交接文档）。整合包清单未声明文件列表时模组数量显示
  「未知」，CurseForge 清单不含文件名时预览只显示项目/文件 ID。
- 整合包模式的加载器大小保持未知（Fabric Meta profile 缺少 fabric-loader jar 大小）；
  清单未声明的附加组件不会由页面补入，安装内容完全由清单与部署规则决定。
- WPF 线程/Dispatcher、共享控件与输出管线测试位于仅 Windows 可运行的 `tests/ECL.App.Tests`；CI 在 Windows job 执行，
  Linux job 不运行该测试项目。
- Java 管理页（§2.12）的排序只有拖动入口：本机键盘/鼠标注入被系统拒绝，实机验证用 UIA 选择/按钮完成，
  拖动排序的实机路径为 NOT RUN，顺序与 `java.priority` 写入由自动化覆盖（与内容页拖动的一致做法）。
  验证状态来自逐运行时执行 `java -version`（有界超时）；页面首次进入会有一次有界扫描 + 逐项验证开销。
  多安装位置、按单个产物重试、ECL 托管运行时的下载与安装记录展示不在本页范围内。
- Java 卸载的所有权边界是「`Runtimes` 的直接子目录」：外部安装、用户导入、旧 `java` 目录或任何链接
  都不可卸载；引用探测覆盖实例 `instance.java.executablePath` 固定引用与仍存活的活动游戏会话，
  探测失败按「无法确认」阻断。部分删除失败时保留该行并重新验证，不宣称已卸载。
- 移除 Java 只解除 ECL 登记/候选关系并写入 `config/java-runtimes.json`，不删除任何文件；
  实例显式固定的 Java 不受影响。已移除的候选不会因后续扫描自动回到列表，重新添加同一路径才恢复。
- 界面偏好页（§2.13）的字号档位用界面树换算实现：它只换算“元素自己的”字号，之后由代码在 `Loaded`
  之后新写入的字号（而不是通过样式/`DynamicResource`）不会被自动重新换算，需要重新应用档位；
  这是避免为 30 个页面逐处引入第二套字号资源键的取舍。当前主题与页面样式都是静态字号声明，未发现该情形。
- 界面缩放的窗口适配以 `SystemParameters.WorkArea` 为上限：在 1680×1050 实机屏幕上 150% 的逻辑高度约 668
  （低于设计最小高度 720），页面改为在自身滚动容器内滚动，仍无裁切或重叠；更高档位在更小屏幕上会被
  工作区限制，页面的可用逻辑宽度仍≥1080。125%/150% 等在**多 DPI 显示器间移动**时的组合行为仍为 NOT RUN
 （与本轮其它批次一致，只有 100% DPI 的实机证据）。
- 动效关闭后的“无动画转场”没有逐帧实机证据：开关写入、`MotionSettings.IsReducedMotion` 与
  `TryBeginPageTransition` 的零时长分支由自动化覆盖，实机只确认了开关状态与页面可用性（NOT RUN：帧级）。
- 界面字体当前只有一个随包且已验证的字体族（HarmonyOS Sans SC）；下拉是真实选项但暂无可切换值，
  新增字体必须先随包提供资源、许可证与字面验证，再登记到 `BundledFontFamilies`。
- 界面缩放的“最小可用档位”是以 ECL 自身最小窗口（1080×720）与当前屏幕工作区验证的：窗口小于该尺寸时
  由 `MinWidth`/`MinHeight` 阻止；若用户把系统 DPI 与 ECL 缩放叠加，可用逻辑尺寸仍按 DPI 归一，
  但 125/150/175% 系统 DPI 下的组合验证仍为 NOT RUN。
- 扩展管理页（§2.17）当前版本不内置官方扩展目录：只有显式配置 `ECL_ADDITIONS_CATALOG`（HTTPS）并随包提供
  `additions-trust.json` 公钥时才会出现“可安装/可更新”条目；未配置或缺少公钥时页面显示真实原因，
  不构造在线目录。目录与签名缓存沿用 ADR 0032 的既有实现；`docs/additions` 只有文档登记，
  Manifest Schema、一致性校验器与运行时消费（ADR 0054）尚未实现。
- 扩展的逐项能力授权、授权记录与运行时强制（ADR 0053, Implementation: Not Started）尚未实现：
  页面不显示“声明能力/授予能力/撤销”，不提供「完全信任」开关，也不宣称扩展被沙箱隔离；扩展与
  ECL 同进程加载（`AssemblyLoadContext`），没有操作系统级隔离或资源限制。安装/更新目前只有
  “查看计划 → 确认执行”两阶段，**不是** ADR 0053 的 5 秒阅读缓冲授权弹窗。
- 扩展“可更新”只在目录给出与安装记录不同的版本时成立；没有目录时不会有该状态，也不做本地猜测。
  只有目录签名与包内逐文件 SHA-256 校验，没有独立的发布者身份验证。
- 扩展管理页的目录成功路径（可安装列表与安装计划实际执行）在实机 NOT RUN：它需要真实的签名
  HTTPS 目录，当前版本不提供；该路径由 `AdditionsPageTests` 覆盖。


### 8.1 主页（B5）相关限制

- **启动卡失败路径的实机覆盖范围**：实机验证了"读取并恢复已记录的失败状态 + 查看错误日志入口 + 目标会话不可用"，
  但没有实机制造一次"能产生游戏会话的真实失败启动"（需要完整版本文件、可用 Java、已同意 EULA 与账户，
  再让进程启动失败）。真实失败记录由 `LaunchStatusTests` 与 `HomeLaunchCardTests` 覆盖，实机该子项为 NOT RUN。
- **玩家皮肤**：ADR 0070 的 Core 基础读取与 2D 当前皮肤展示已在 2026-12-26 接线；离线账户没有上游外观
  服务，Microsoft 无皮肤与任意读取失败也都显示明确的不可用或失败状态。完整衣柜、3D 查看器与账户外观写入仍属
  `ecl.appearance-enhance` Addition，本次没有把它们放入 Core 或主页。
- **Authlib 账户流程**：主页账号管理弹窗的新增/编辑 Authlib 入口继续使用既有
  `AuthlibAccountDialogViewModel`，它现已运行在 ADR 0052 的统一 Dialog Engine 中并可作为子弹窗返回。
  Microsoft 登录仍是浏览器 OAuth，不出现用户名/密码表单；取消与提交互斥（ADR 0065）。
- **Multiplayer**：`ecl.multiplayer` 目前是 Planned，没有可验证的正式发布资产，卡片只显示"尚未发布/暂不可安装"；
  Addition Runtime 未接入，因此即使已安装也没有可打开的功能 Workspace，卡片如实说明并只提供扩展管理入口。
- **卡顿提示的证据边界**：主页只有"步骤耗时 + ECL 输出间隔"两个可观测信号，没有逐步骤的领域心跳。
  步骤天然长时间静默（例如大文件校验）时会显示"耗时较长且没有新输出"的提示，但不会判定为卡死。
- **步骤进度是估量**：普通模式的运行中步骤进度来自名义时长曲线，不是真实测量，也不显示百分比或预计时间；
  只有完成/失败/跳过才是真实结果。历史批次（`f38daa5` 及之前）没有启动状态记录，升级后首次打开显示"还没有启动过"。
- **切换栏整理方式**：只有拖动与 Ctrl+←/Ctrl+→ 两种入口；紧凑布局下模式按钮位于列表下方而不是列表右侧
  （窄窗口的可读性优先）。一格一实例，不保留空位（2026-11-21 修订）；排列在每次调整后立即保存，
  旧版本布局文件中的空位/重复项在读取时丢弃并回写。
  本机无法注入鼠标/键盘拖动，实机只验证了模式切换、格子数量与红色 X 呈现；位置互换、删除后补位、
  跨会话恢复与新实例追加由 `HomeInstanceSwitcherTests` / `HomeLayoutStoreTests` 覆盖，真实拖动为实机 NOT RUN。
  删除模式的真实删除同样未在实机点击（避免删除真实实例），它走实例页的同一确认流程。
- **`home.md` §8 的“预留区域”条目**：已被同文档 §5.3 的 Multiplayer 区域取代；本期按 §5.3 实现真实状态，
  不再显示“正在更新中……”占位。
- **启动互斥**：主页在启动进行中禁用实例切换与再次启动；ECL 仍不支持一个实例的启动进程结束前启动另一个实例（§3.4）。

### 8.2 日志与诊断（B6）相关限制

- **搜索范围是已加载窗口**：阅读器按来源分段读取且最多保留 2000 行（内存压力下 400/800/1200）。
  搜索/过滤只作用于当前窗口，窗口被截断时计数显示“至少 N 条”，不提供全文件索引或精确总数。
  “加载更早”在当前窗口已满时禁用；更早内容仍可通过单会话导出获取。
- **UI 未使用 VirtualizingStackPanel**：条目数骤减（例如 10 行游戏日志 → 1 行证据）时，
  WPF 虚拟化会留下孤儿容器并把旧行画在新来源上；阅读器改用普通 `StackPanel` + 分段上限来保证
  正确性。性能边界是“每次最多 2000 行”，不是“整份历史日志一次性加载”。
- **日志解析是保守的**：只识别常见时间戳/级别/线程/Logger 形态；未知格式整行保留并参与搜索，
  但不拆字段、不猜测级别。无法解析级别的行不会被级别过滤丢弃。
- **崩溃判定**：领域没有 `Crashed` 枚举；本页不根据 ERROR 文本、PID、最新文件或崩溃报告存在与否
  推断崩溃或正常退出。证据只显示归属置信度与可读状态；“没有找到崩溃报告”不等于没有崩溃。
- **Inspector 仍是选择层**：会话概览与证据清单通过 ADR 0056 Inspector 的只读字段呈现，
  没有第二个右侧栏；字段较多时在 Inspector 内滚动。会话列表右侧的“更多”操作只在右键菜单中，
  不额外复制一套工具栏。
- **实机未覆盖**：真实游戏失败启动产生的会话、真实共享 latest.log 的轮转/截断时序、日志高速流下的
  背压表现均为 NOT RUN/自动化覆盖；实机使用合成会话验证了阅读、搜索、证据预览、导出与窄窗口。
  导出使用 `SessionExportService` 的真实 ZIP；脱敏只处理文本证据，`.gz` 轮转归档按二进制复制。

### 8.3 存储管理与清理相关限制（B7，2026-11-14 重写）

- **列表范围是清理白名单的子集**：模组、模组配置、资源包、光影包、数据包、投影、版本文件、
  其他实例文件、ECL 基础运行文件（Java 运行时、配置、账户、注入器）、扩展数据库与备份只计入
  磁盘占用，不生成条目、不提供删除入口。需要清理这些内容必须改领域白名单与测试，不能由页面勾选绕过。
- **保留期仍有最低年龄**：下载缓存/安装临时/更新残留/ECL 临时/诊断导出为 7 天，图片/元数据/扩展缓存
  为 14 天；崩溃报告、截图、日志与存档不设年龄限制。保留期内的项目仍会列出并注明“未到保留期”，
  复选框禁用。
- **列表上限**：每个分类在 UI 中最多列出 200 个条目（按已知大小降序，目录按递归大小），
  分类的已知大小/数量统计包含全部扫描到的文件；全局文件数超过 250,000 时扫描标记为不完整。
- **只覆盖 ECL 可识别的根**：扫描 ECL 数据目录、主工作区共享目录与已登记实例的游戏目录；
  不提供任意目录选择或递归清理入口。无法确认归属的文件不生成清理条目。
- **存档文件夹**：存档以世界文件夹为单位列出并整体删除；只允许 `<实例>/minecraft/saves` 的直接子目录，
  更深的路径、符号链接/重解析点与越界路径在执行前被拒绝。世界正在运行时由活动会话保护。
- **当日日志**：`logs/ecl-YYYYMMDD.log` 视为本次会话日志并禁止清理；跨过零点后旧文件可以删除。
  日志文件名不符合该模式时无法判定会话，按普通历史日志处理。
- **磁盘图与统计**：Windows 上按 `DriveInfo` 展示磁盘；UNC/其他根以未知容量条目呈现。
  非 ECL 占用 = 已用空间 − 已知 ECL 字节（下限 0）；硬链接/共享文件按逻辑大小统计，可能高估实际占用。
  “预计释放空间”是勾选条目的已知大小之和，不是磁盘空间的即时变化；删除后页面以重新扫描结果为准。
- **实例删除不在本页**：本页只做文件级白名单清理；实例删除仍走实例库/实例工作区的统一确认流程，
  不提供第二套更宽松的删除逻辑。
- **实例定位筛选**：为满足 `instance-workspace.md` §5.2，实例卡片进入本页时默认按该实例筛选，
  并提供“显示全部实例”；这是定位手段，不改变固定分类结构，也不新增清理类别。
- **实机未覆盖**：活动任务/活动会话/下载租约保护、路径越界、重解析点与文件被占用导致的失败路径
  由 `StorageInventoryTests` 覆盖；实机验证了截图删除与删除后重新扫描，未制造可控占用/越界场景。
  实例行三态复选框的鼠标点击只有自动化覆盖（UIA 只验证了文件行勾选），UNC 磁盘为 NOT RUN。

### 8.4 工具中心（B8）相关限制

- **本批只完成入口清单模板**：工具中心仍承载实例引擎工具与本地诊断的实际内容（打开/返回），
  迁移规划 §6.2 #12 的“工具内容进入独立工作区”依赖 G-04 / G-10 页面规格；规格补齐前不创建
  通用工具工作区身份，也不把内容复制到第二处。
- **未实现的工具不显示**：世界工作台（G-02）、NBT Explorer（G-03）、实例引擎独立工具工作区
  （G-10）与 Appearance Enhance（F-05）在本批没有入口；这些能力完成规格与领域实现后按各自轨道接入，
  不得用占位卡或“即将推出”按钮替代。
- **旧衣柜管理已下线**：按 ADR 0070 / 维护者 D6-1，Core 不再迁移旧本地衣柜；导入皮肤/披风、
  收藏与删除等管理能力在 `ecl.appearance-enhance` Addition（Planned）发布前不可用。
  Core 的基础外观读取与 2D 当前皮肤展示属于 F-05，同样尚未实现。
- **扩展区域只读本地状态**：不请求 `ECL_ADDITIONS_CATALOG`，因此不会有“可安装/可更新”列表；
  发现与安装仍在设置 → 扩展管理。安装记录损坏时只显示错误，不列部分记录。
- **扩展没有可打开入口**：Addition Runtime / IPC / 权限执行（ADR 0053/0055，F-04/F-09）未实现，
  已安装扩展只展示状态；不得把状态行当作可启动工具。
- **长列表只做自动化覆盖**：扩展区域使用默认虚拟化的 `ListBox`（限高滚动），未实机验证数百条
  安装记录下的滚动与键盘遍历（NOT RUN）。
- **实机范围**：zh-CN 1400×880；未覆盖 en-US 与 1080×720 的工具中心截图，也未做鼠标点击
  （按钮命令通过 UIA `Invoke` 触发）。

### 8.5 关于页面（B9）相关限制

- **更新检查需要真实更新源**：必须配置 HTTPS `ECL_UPDATE_FEED` 并随包提供 `update-trust.json`。
  当前开发构建没有这两项，因此实机检查结果为“无法检查更新：未配置更新源。”；这是准确的不可用状态，
  不是网络错误，也不代表“已是最新”。
- **应用内更新安装未接入**：发现新版本时只展示版本与频道并说明部署由 ADR 0051 的 Bootstrapper 负责；
  页面不下载更新包、不替换程序文件，也没有“立即安装”假按钮。更新频道切换仍只在设置 → 常规。
- **更新清单签名失败按失败处理**：签名、公钥、清单格式或 HTTP 错误都显示失败原因并可重试；
  页面不会回退到未验证的清单，也不会把 GitHub Releases 当作检查结果。
- **第三方许可证清单不完整**：当前只列随包字体（HarmonyOS Sans SC）。NuGet 依赖与
  .NET 运行时的许可证文本尚未由构建期汇总生成，因此页面不列这些条目，也不编造许可证；
  这属于后续独立工作（构建期许可证聚合），不是页面遗漏。
- **项目协作尚未可用**：`ecl.github-project-center` 仍为 In Development 且没有发布资产，
  Addition Runtime 也未接入；页面只显示所需扩展、真实安装状态与扩展管理入口，
  不提供 Issue 提交或外部网页替代入口。
- **Contributors 只有集体署名**：页面不抓取 GitHub API，也不缓存贡献者名单；人数、头像、
  团队规模不显示，避免把未确认数据写成事实。
- **DPI 与多显示器**：实机覆盖 100% 缩放下的 1400×880 与 1080×720；Windows 125% / 150%、
  多 DPI 显示器间移动的关于页组合行为为 NOT RUN（与其它批次一致）。

### 8.6 旧弹窗迁移（B10）相关限制

- **首次启动向导仍是独立窗口**：流程发生在 Shell / Dialog Engine 宿主创建之前，ADR 0052 §11 允许保留窗口；
  本批只抽取 ViewModel 与统一主题，不把它改造成弹窗。
- **版本导入不复制、不迁移文件**：只把游戏目录 `versions` 中已存在且结构完整的版本登记为实例；
  需要复制/迁移目录的导入属于独立能力。
- **导入取消是条间取消**：取消只阻止后续版本继续导入，已完成的版本保持已导入；部分失败时对话框保留，
  失败项可重试，成功项不会重复导入。
- **Authlib 实际登录未在实机执行**：实机只验证了弹窗结构、字段与本地校验；真实服务器登录、重认证与
  地址回滚由自动化测试替身覆盖，未连接外部认证服务器。
- **密码边界**：密码从 `PasswordBox.Password` 直接交给页面对象的方法参数，不进入绑定属性、日志或页面状态；
  凭据持久化仍由 `IAccountService` 与 DPAPI 凭据存储负责。

### 8.7 安全区域（B11）相关限制

- **安全中心扫描是逐实例串行**：扫描对象为 ECL 已加载实例的默认扫描根，不提供范围选择器（后续功能轨道）；
  外部不可访问实例与扫描上限会作为覆盖问题显示，结果不完整时不显示绿色。
- **忽略的跨重启显示不完整**：忽略写入 ADR 0043 风险接受记录；同一会话内重新扫描会沿用页面的忽略身份
  （实例 + 路径 + 哈希 + 规则 + 等级），但页面不读取历史接受记录（领域尚无读取 API），因此重启后重新扫描
  的条目不会自动显示为已忽略。持久忽略身份、接受记录读取与类型化删除仍属功能轨道 F-03。
- **删除实际是隔离**：页面按钮沿用已批准的「删除」交互，执行的是既有 `QuarantineAsync`（移入隔离区、可恢复、
  经实例事务）；不提供永久删除，也不新增任意路径删除 API。启动参数类发现没有文件目标，按钮保持不可用。
- **状态中心修复不可用**：Bootstrapper 修复 UI / 交接协议（ADR 0051）尚未实现，因此「进行修复」只在黄/红时
  出现且禁用，页面明确说明不会自行修复或提前关闭；组件健康与运行状态来自本机清单与已加载程序集，
  开发构建没有 `current.json` 时显示真实不可用原因，不伪造组件列表。
- **状态中心只检查一次**：每次启动器运行首次进入时检查一次，页面没有刷新、行级修复/启动/停止/删除入口；
  运行状态按需停止的健康组件显示绿色 + 已停止，不把停止当异常。
- **实机覆盖**：zh-CN 1400×880 与 1080×720、en-US 1080×720；覆盖蓝/黄/红状态、扫描、忽略确认与灰显、
  删除确认与隔离落盘、状态中心不可用状态；状态中心的绿/黄/红组件表只由自动化测试覆盖（未构造真实损坏安装），
  Windows 125% / 150% 与多 DPI 移动为 NOT RUN。
