# 阶段 1 收官：发布闭环、路径对比、GitHub 授权写入与游戏侧 Tick 遥测

- 日期：2026-12-28
- 依据：`Ender-Craft-Launcher-Core/local/develop.md` §2–§6（P1 排名 1–9）；ADR 0033 / 0040 / 0041 / 0044 / 0049 / 0053 / 0055
- 授权：维护者要求“不用最小收尾，尽量让阶段 1 完全完成”，并确认：全部 8 个新增 Addition 发布并推送；GitHub App 先实现代码与测试（提供 Client ID `Iv23liNYkfytw9kJmxuR`）；不做实机/真实桌面测试；游戏侧遥测采用自研方案（最终以宿主受管 JFR 桥接 Minecraft 内置 `minecraft.ServerTickTime` 事件实现，避免字节码注入 Mod/Agent 的兼容与安全风险）。

## 1. 发布闭环

- 本地打包全部 8 个新增扩展（`scripts/pack-additions.ps1`，输出到仓库外的临时打包目录），上传为 GitHub Release Asset，标签为 `additions-<id>-<version>`：

| Addition | 版本 | Release 标签 | 包大小 | SHA-256 |
|---|---|---|---|---|
| `ecl.vanilla-toolkit-data` | 1.0.0 | `additions-ecl.vanilla-toolkit-data-1.0.0` | 2,428 | `b45c97b73fc416568bcf410265578a8534deb695dafe82b8181ae0f241801c79` |
| `ecl.diagnostic-engine` | 0.1.0 | `additions-ecl.diagnostic-engine-0.1.0` | 55,584 | `341bc1a871dae25623b1605b3697bfbca8cc46cc6932c4421d20a4c376c49abc` |
| `ecl.diagnostic-knowledge-base` | 1.0.0 | `additions-ecl.diagnostic-knowledge-base-1.0.0` | 2,890 | `e06741b7918c5691a4d5806fea5aed88625f6dbf81c8ecbadca1cbc8c3682d74` |
| `ecl.performance-monitor` | 0.1.0 | `additions-ecl.performance-monitor-0.1.0` | 33,880 | `58df363b58a81c18071f97288ee80be1eca31bc5bd13b9650c2b57826dae4356` |
| `ecl.performance-profiler` | 0.1.0 | `additions-ecl.performance-profiler-0.1.0` | 40,652 | `c436d81efe87342dd42d14f8b4cc8559ea7a654e72edcfdfffad8aa508fe1a60` |
| `ecl.network-diagnostics` | 0.1.0 | `additions-ecl.network-diagnostics-0.1.0` | 19,805 | `e7aa6c5d5bfa1161c76a1e452c341e7c11b4c8cab59c5c9e920a2c9a2b9ce6b2` |
| `ecl.nbt-explorer` | 0.1.0 | `additions-ecl.nbt-explorer-0.1.0` | 28,860 | `eab88c8f5359681a808a339f8160dd083d856e02ce1ee4d44dc0ee6a5bf5ec4c` |
| `ecl.github-project-center` | 0.1.0 | `additions-ecl.github-project-center-0.1.0` | 33,977 | `051c92752b2ad945e4bf8ea7121e4ee2879a458780d2e01004480e9e3371598c` |

- 上述 8 项 Manifest 更新为 `Available`、补齐 `currentVersion` / `releaseAssets`，各 README 与总目录同步；`additions/catalog.json` 追加 8 条目录项（含能力 targets 与可选依赖），用私有 Core 仓库 `signing/additions-signing.key`（`ecl-additions`）重新生成 `additions/catalog.json.sig`。目录现共 9 条已签名可用条目。
- `scripts/validate-additions.ps1`（Manifest/README/能力/发布资产/签名目录交叉校验）通过。

## 2. Network Diagnostics：当前路径标注与用户发起的代理/直连对比

- `ECL.Minecraft.Network`：`NetworkPath` 支持 `direct` / `proxy` / `system` / `invalid`；新增 `INetworkPathProvider` 与 `SettingsNetworkPathProvider`（读取设置 → 网络：none→直连、system→系统代理、manual→代理端点、配置无效→显式 `invalid` 不静默回退）。
- `INetworkDiagnosticsService` 新增 `ResolveCurrentPath()` 与 `CompareAsync()`；`RunAsync` 未指定路径时使用当前业务路径；对比分别沿当前路径与直连执行并保存两次运行，按目标返回并列结果。
- 原生页显示当前业务路径；只有用户明确勾选“同时对比「当前路径」与「直连」”并执行探测时才发起对比，分别展示两条路径的原生分阶段结果与总耗时差；未勾选时不额外探测，任何情况都不修改网络配置。当前路径为直连时不可对比。
- 测试：`NetworkDiagnosticsTests` 新增路径解析、手动代理/系统代理/无效代理、对比与拒绝同路径对比用例；页面测试覆盖未勾选不探测、勾选后双路径与差值展示。

## 3. GitHub Project Center：GitHub App 授权、令牌保护与受控写入

- 授权：`GitHubAppAuthService` 实现 Device Flow（固定 `https://github.com/login/device/code` 与 `/login/oauth/access_token`；默认 Client ID `Iv23liNYkfytw9kJmxuR`；`scope=offline_access`）；内存保存 pending 设备码并按 interval 限制轮询；处理 `authorization_pending`、`slow_down`、`expired_token`、`access_denied`、`device_flow_disabled` 等错误；访问令牌临近过期（2 分钟）自动用刷新令牌续期，失效时清除凭据；任何返回给 UI 的结果/序列化内容均不含令牌。
- 存储：`WindowsDpapiGitHubCredentialStore` 使用 DPAPI CurrentUser（独立熵）加密 `config/github-app-credentials.dat`，原子写入、损坏显式报错、非 Windows 明确不支持；`GitHubAuthTokenStore` 作为宿主 `GitHubApiClient` 的令牌适配器。
- 宿主受控写入：新增能力 `ecl.github.authorized.read`（Read）与 `ecl.github.authorized.write`（Create + Write），不设额外 targets（宿主固定仓库）；IPC 动作 `github.project`；Broker 按操作映射能力/操作位；`HostManagedGitHubGateway` 只开放 `account` / `discussions` / `create-issue` / `create-comment` / `update-issue` / `close-issue`。
- 对象级权限：`GitHubApiClient` 新增 `GetViewerAsync`、`UpdateIssueAsync`、`CloseIssueAsync`；编辑/关闭前获取 Issue 与当前登录用户，只有作者本人或 `OWNER`/`MEMBER`/`COLLABORATOR` 才继续，Pull Request 拒绝；最终仍以 GitHub 服务端授权为准；正文/标题有长度限制，错误信息不含令牌。
- 隔离模块 `ecl.github-project-center` 新增对应命令并更新 `status`；Manifest 与打包声明新增两项可选能力；原生页新增 GitHub 连接（设备码/打开验证页/检查/断开）区域、Discussions 列表、创建 Issue、评论 Issue、编辑或关闭 Issue 表单；所有写操作必须勾选明确确认项，未授权/未连接/缺少能力时禁用或如实报错。
- 测试：设备流 pending/slow_down/成功/禁用、刷新令牌、DPAPI 往返且明文不落盘、作者/非作者/Pull Request 权限、关闭状态、宿主网关脱敏输出、能力声明确认；页面测试覆盖授权流程、Discussions、确认项拦截与成功写入。
- 未做：真实 GitHub App 在线联调（GitHub App 需启用 Device Flow）；未执行真实 Issue 创建/评论/关闭。

## 4. 游戏侧 Tick 遥测（无需 Spark 的受管游戏侧数据源）

- 设计：未采用自写 Java Agent/Mod 注入（需处理各 Loader/版本混淆映射与游戏崩溃风险）。改为宿主受管 `MinecraftJfrTickTelemetryCollector`：在运行中实例上启动短时 JFR 录制，通过自定义 JFC 只启用 Minecraft 内置 `minecraft.ServerTickTime` 周期事件（`@Period 1 s`，字段 `averageTickDurationNanos`）——该事件由 Minecraft 服务器每 tick 上报平均 Tick 耗时并由 JFR 每秒提交；宿主用 `jfr print --json` 解析后计算 MSPT 与估算 TPS（`min(20, 1000 / max(mspt, 50))`），追加到实例 `.ecl/telemetry/tick.jsonl`（最多保留 2000 行），供 Performance Monitor 与诊断引擎消费。
- 兼容性与边界：已核对本机 1.20.1 客户端 jar 中存在 `net/minecraft/util/profiling/jfr/event/ServerTickTimeEvent` 且 `bat.e` 在 `jdk.jfr` 模块存在时启用、`MinecraftServer` 每 tick 调用 `bat.a(float)`；需要运行中的实例已纳入性能监控（由 ECL 启动）且实例 JDK 含 `jcmd`/`jfr`（Java 11+ 完整 JDK）。若版本不提供该事件或实例未进入世界，返回 `telemetry.no_tick_samples` 等明确错误，不猜测数值。未做实机采样验证。
- Performance Monitor 原生页新增“采集 5 秒游戏 Tick（JFR）”按钮与结果状态；`PerformanceMonitorSnapshot` 增加 `GameDirectory`（末尾可选字段，保持兼容）。
- 测试：JFR Tick JSON 解析（MSPT/TPS 估算、无事件明确失败）、采集器启动参数与 JFC 内容、JSONL 写入与临时目录清理、未监控实例拒绝；页面采集成功/失败展示。

## 5. 构建、测试与校验

- `dotnet build ECL.sln -c Release`：0 警告 / 0 错误。
- `dotnet test tests/ECL.Tests/ECL.Tests.csproj -c Release --no-build`：1558 通过、0 失败。
- `dotnet test tests/ECL.App.Tests/ECL.App.Tests.csproj -c Release --no-build`：795 通过、0 失败。
- `scripts/validate-additions.ps1`：`Additions registry is valid.`
- 本次修改的 C# 文件 `dotnet format ... --verify-no-changes` 通过。
- 打包输出与已上传 Release Asset 的大小、SHA-256 逐项一致（见第 1 节表格）。

## 6. 仍未完成或明确保留的边界

- **未做实机/真实桌面走查**（按用户选择）：未在真实 Windows 桌面会话截图走查页面；未启动真实 Minecraft 实例执行 JFR Tick 采集；未在真实 Minecraft + JDK 上执行 `jcmd`/`jfr` 实时 Profiler 会话。
- **未做真实 GitHub 在线授权/写入**：Device Flow、刷新与写入均用受控替身测试；首次真实使用需确认 GitHub App 已启用 Device Flow 并具备 Issues（Read/Write）与 Discussions（Read）最小权限。
- **Spark 实时桥接未集成**：`spark` backend 仍明确不可用；实时 CPU 采样由 JFR 提供，游戏侧 MSPT/TPS 由上述 Minecraft 内置 JFR Tick 事件提供。
- **NBT Explorer 限制保留**：单文件受宿主协议/读取上限 512 KiB 约束，未提供 Region 文件级浏览；`edit` 仅标量/字符串 `set`/`remove`，不支持数组/容器赋值、列表追加或自动创建中间 Compound。
- **Vanilla Toolkit 工具面仍为 0.1.0 基础版**：本次发布 Data `1.0.0` 与查询页面，未扩展 ADR 0040 列出的全部工具模块。
- **平台长期项**（`develop.md` §8）：Native UI SDK/Host、Event Bus、Document Service、Shared/Service Runtime、完整凭据白名单、OS 级沙箱、审核/弃用/撤回自动化仍未实现；独立宿主进程与 IPC 仍是进程故障隔离与 API 边界，不是 OS 沙箱。
- **JFR Tick 采集的版本依赖**：依赖目标 Minecraft 版本提供内置 `minecraft.ServerTickTime` JFR 事件；不提供时明确失败，后续如需覆盖更旧/定制运行时需另做游戏侧组件与多版本矩阵验证。
