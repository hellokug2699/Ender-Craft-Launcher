# 阶段 1 后续：Performance Profiler 真实 JVM 实时采样（JFR backend 与宿主受控会话）

- 日期：2026-12-27
- 依据：`docs/adr/0041-minecraft-performance-monitoring-and-profiling-architecture.md`、ADR 0032 / 0033 / 0053 / 0055；`docs/result/phase1-priority-6-9-additions-20261227.md` 未完成项
- 范围：宿主受控实时 Profiler 会话能力与网关、真实 JVM 实时采样 JFR backend、隔离模块实时命令与归一化证据分析、原生页实时会话控制、文档/打包/自动化测试
- 约束：未进行真实 Minecraft 实例实机验证；未上传 Release Asset、未写入签名目录；以下验证全部为本地构建、自动化测试、本地打包与校验

## 交付内容

### 1. 平台能力：`ecl.instance.profiler.session`

- `src/ECL.Additions/AdditionCapabilities.cs`：
  - 新增能力 `ecl.instance.profiler.session`（操作 `Execute | Read`），`RequiresTargets = true`，目标类型为新增的 `AdditionCapabilityTargetKind.ProfilerBackend`（Profiler backend ID 白名单，当前工具包声明 `jfr`）；
  - 校验目标 ID 形状、去重、缺失目标拒绝；`EffectiveScope` 与 `PermissionsDigest` 纳入 backend ID；新增 `IsProfilerBackendAllowed`。
- 宿主 IPC / Broker / 网关：
  - `IAdditionHostOperations` / `AdditionHostContext` 新增 `ExecuteProfilerOperationAsync(operation, payloadJson)` 与 `ReadProfilerOutputAsync(sessionId, offset, length)`；
  - 新增运行时消息 `AdditionProfilerArgument`、`AdditionProfilerReadArgument` 与宿主动作 `profiler.control`（`backends` / `start` / `stop` / `get`）和 `profiler.read`；
  - `AdditionResourceBroker.ExecuteProfilerOperationAsync` 每次调用重新检查安装/授权/能力操作/目标 backend 白名单/参数上限（16 KiB）；`ReadProfilerOutputAsync` 检查会话 ID 与分块范围（每块最多 256 KiB）；
  - 新增 `IAdditionProfilerGateway` 与 `HostManagedProfilerGateway`：把会话操作委托给 `ProfilerSessionCoordinator`，按 `IPerformanceMonitorService` 报告的运行中实例进程定位目标；按调用扩展记录会话归属，拒绝其它扩展停止/查询/读取；只返回会话元数据与分块证据，不暴露宿主路径；
  - `AdditionRuntimeGateways` 新增 `Profiler` 网关；`AdditionFeatureService` 与 App DI 接入 `IAdditionProfilerGateway`。
- Manifest Schema（`docs/additions/schema/manifest.schema.json`）targets 说明纳入 Profiler backend ID；`ecl.performance-profiler` Manifest 与打包脚本新增可选能力声明（targets：`jfr`）。

### 2. 真实 JVM 实时采样 backend：`JfrProfilerBackend`

- 新增 `src/ECL.Minecraft/Performance/JfrProfilerBackend.cs`：
  - 实现 `IProfilerBackend` 与 `IProfilerSessionController`，通过宿主管理会话生命周期；
  - 使用目标实例运行所用 JDK 的 `jcmd` / `jfr`（优先目标进程可执行文件同目录，其次 `JAVA_HOME`、`PATH`），不要求用户安装 Spark、不捆绑第三方采样器；要求 Java 11+ 且包含 `jcmd`/`jfr` 的完整 JDK；
  - `StartAsync`：校验实例 ID、运行中进程、工具可用性与时长（15–300 秒，默认 60 秒），执行 `jcmd <pid> JFR.start name=... settings=profile duration=...s disk=true filename=...`，录制文件与归一化证据保存在 ECL 数据目录 `profiler/sessions/<sessionId>/`（不写入实例目录）；
  - `StopAsync`：执行 `JFR.stop`（必要时回退 `JFR.dump`），等待录制文件后执行 `jfr print --json --events jdk.ExecutionSample,jdk.NativeMethodSample --stack-depth 64`；解析事件为 ECL Profile Evidence schema 1（`backend = jfr`、线程名、栈帧 `class.method`、采样元数据 `sampling{source,totalEvents,retainedSamples,truncated}`），保留最多 5,000 条样本（超出等距降采样并标注截断）、每样本最多 64 帧，输出上限 16 MiB（超限自动降采样，仍超限明确失败）；无样本、工具缺失、进程未运行、录制文件缺失等均明确失败；
  - `ReadOutputAsync`：仅对已完成会话按偏移/长度分块读取归一化证据；`GetSessionAsync` 返回不含宿主路径的状态快照（含 `durationSeconds`、输出字节数与 SHA-256）。
- 新增 `ProfilerSessionCoordinator`（`PerformanceModels.cs`）：统一管理 backend 发现/列表、同一实例仅允许一个进行中会话、超过会话时长 + 30 秒的旧会话在下次开始前尝试自动清理、停止与状态查询、分块读取；`ProfilerSessionSnapshot` 新增 `DurationSeconds`。
- DI：`MinecraftServiceCollectionExtensions` 注册 `IJfrProcessInspector` / `IJfrToolLocator` / `IJfrCommandRunner` / `IProfilerBackend : JfrProfilerBackend` / `ProfilerSessionCoordinator`。

### 3. 隔离模块：`additions/performance-profiler/src/ECL.PerformanceProfiler/`

- `status`：保留离线导入与 Spark 如实不可用条目；在已授予实时能力时追加宿主声明的实时 backend（当前 `jfr`），并返回 `liveBackendNote` 与 `maxLiveEvidenceBytes`。
- 新增命令：
  - `live-backends`：代理宿主 backend 列表；
  - `live-start`：校验输入与时长后经宿主启动会话；
  - `live-stop` / `live-status`：代理停止/状态查询；
  - `live-analyze`：读取宿主状态（必须为 `completed`），按 256 KiB 分块读取归一化证据（总上限 16 MiB）、校验总字节数与 SHA-256，再复用统一分析逻辑输出热点、线程、调用树与 `sampling` 元数据；`backend = jfr` 时注明 JFR 仅代表会话窗口 CPU 样本、不证明长期健康。
- 离线 `analyze` 保持兼容；分析聚合逻辑抽取为共享 `AnalyzeEvidence`，既有错误码与输出结构保持不变。

### 4. 原生页面与文档

- `PerformanceProfilerPageViewModel` + `ToolsView.xaml`：
  - 新增实时采样卡片：backend 下拉、时长输入、开始/停止并分析/刷新按钮、实时状态与宿主/backend 说明；
  - 仅当扩展已授予 `ecl.instance.profiler.session` 时启用；未授权时显示明确提示并保留离线导入；
  - `StartLiveAsync` 校验就绪/授权/实例/backend/时长，`StopLiveAsync` 停止后自动调用 `live-analyze` 渲染分析，`RefreshLiveAsync` 查询状态。
- 更新中英文文案（`additions.profiler.live.*`、`additions.profiler.backendNote`、`tools.entry.performance-profiler.*`）、`docs/additions/ecl.performance-profiler/{manifest.json,README.md}`、ADR 0041 与 ADR 0053 修订记录。

## 验证

- `dotnet build ECL.sln -c Release`：0 警告 / 0 错误。
- `dotnet test tests/ECL.Tests/ECL.Tests.csproj -c Release --no-build`：1,541 项全部通过（新增 `PerformanceProfilerLiveSessionTests` 3 项：JFR backend 启动/停止/归一化/分块读取与错误分支、无样本明确失败、隔离开关+宿主网关+实时分析端到端与撤销；既有导入分析测试保持通过）。
- `dotnet test tests/ECL.App.Tests/ECL.App.Tests.csproj -c Release --no-build`：793 项全部通过（新增实时会话页面流程测试，覆盖未授权禁用、backend 选择、开始/停止/分析渲染与命令参数）。
- `ECL.AdditionValidator`：`Additions registry is valid.`
- 本地打包（`D:/temp/addition-release-profiler`）：
  - `ecl.performance-profiler-0.1.0.zip`：40,561 字节，SHA-256 `fb3edf1e92d12e061333047f24adfcf714ddc9614f5cff107a65951596b7d5d17`
  - 其余包也随构建更新（例如 `ecl.performance-monitor-0.1.0.zip` 33,780 字节，SHA-256 `db91a94b0ecd1b73928d84998101e5bc78fddbb58b8ed542aa32cfafe98507a5f`）。

## 未完成与边界

- **Spark 实时桥接未实现**：`spark` 仍标记为不可用；本轮真实实时采样由 JFR backend 提供（不要求安装 Spark，但缺少 Spark 的 Tick/Slow Tick/模组级归因）。如后续接入 Spark，需要项目已讨论的受管游戏侧组件/桥接（或用户自备 Spark 的受控连接），并完成许可证与版本兼容确认。
- **未实机验证**：未在真实 Minecraft + JDK 上实际执行 `jcmd`/`jfr` 会话；JFR 命令与 JSON 解析通过可替换运行器与夹具测试验证。首次实机验收仍需运行中的实例、Java 11+ 完整 JDK 与真实 `jfr print --json` 输出核对。
- **JFR 限制**：无 MSPT/Tick；只采集 `jdk.ExecutionSample`/`jdk.NativeMethodSample`；原始 `.jfr` 与归一化证据保留在 ECL 数据目录（不会自动清理，需后续保留策略）；进程退出且未生成录制文件时无法恢复采样。
- **跨进程/重启持久化**：会话表保存在进程内存，启动器重启后旧会话不可继续停止或读取；过期会话仅在下次开始时尝试清理。
- **发布**：未上传 Release Asset、未写入签名 `additions/catalog.json`；扩展仍为 `In Development`。
