# 阶段 1（优先级 6–9）：性能分析、网络诊断、NBT 浏览器与 GitHub 项目中心

- 日期：2026-12-27
- 依据：`Ender-Craft-Launcher-Core/local/develop.md` §2 优先级 6–9；ADR 0041 / 0044 / 0027 / 0049 / 0032 / 0053 / 0054 / 0055
- 范围：四项官方 Addition 的隔离模块、能力声明、打包脚本扩展、Manifest/README 契约、原生页面与自动化测试
- 发布状态：四项均保持 `In Development` 且未写入 `additions/catalog.json`；本地已生成可校验扩展包，因 GitHub 连接问题未上传 Release Asset，不宣称 `Available`

## 交付内容

### 优先级 6：Performance Profiler（`ecl.performance-profiler`）

- 新增隔离模块 `additions/performance-profiler/src/ECL.PerformanceProfiler/`，链接复用 `ECL.Minecraft.Performance` 契约（`IProfilerBackend` / `ProfilerSession` / 预算模型）与最小 Core/JSON 兼容源，包内仅交付单个模块程序集。
- 能力声明：
  - 必需：`ecl.instance.files.read`（读取导入的 Profile 证据文件）；
  - 可选：`ecl.instance.metadata.read`。
- 命令：
  - `status`：返回可替换 backend 列表（`ecl.profile-import` 可用且非实时采样；`spark` 明确 `available = false`）、证据格式与资源上限；
  - `analyze`：读取实例内 ECL Profile Evidence JSON（schema 1），校验样本数/栈深度/数值，聚合 MSPT 统计、热点方法、线程分布与有界调用树（最多 200 节点），输出不把导入证据冒充实时健康或确定因果。
- 不常驻、不注入游戏进程、不联网；未捆绑真实 Spark 实时 backend 时如实报告不可用。
- 打包产物（本地暂存）：`ecl.performance-profiler-0.1.0.zip`，27,829 字节，SHA-256 `fdbe8ad022603da9ae293257927218c5880f9345194c22e6f73d81ed30e67b98`。

### 优先级 7：Network Diagnostics（`ecl.network-diagnostics`）

- 新增隔离模块 `additions/network-diagnostics/src/ECL.NetworkDiagnostics/`。
- 能力声明：
  - 必需：`ecl.network.http.request`，目标来源限定 6 个 HTTPS 来源（`launchermeta.mojang.com`、`api.modrinth.com`、`api.curseforge.com`、`zh.minecraft.wiki`、`www.mcmod.cn`、`api.github.com`）；
  - 可选：`ecl.additions.self-data.read` / `.write`（本地诊断历史）。
- 命令：
  - `targets`：返回固定目标清单；
  - `probe`：经宿主受控 HTTPS 网关并发发送轻量 `HEAD` 请求，测量延迟与 HTTP 状态码，保留 403 等应用层响应并说明“不代表网络不可达”；结果标注路径为宿主 HTTPS 网关（沿用当前代理配置）；不附加任何凭据头、不下载测速文件、不持续轮询；
  - `history` / `clear-history`：在扩展自有数据目录保存最近 20 次本地历史并允许清除。
- 边界：隔离模块无法独立执行 DNS/TCP/TLS 阶段探测，这些阶段明确标记 `notApplicable` 并说明由宿主网关执行；结果默认本地保存、不上传。
- 打包产物（本地暂存）：`ecl.network-diagnostics-0.1.0.zip`，19,807 字节，SHA-256 `07f480e1d1325a9ff711916df75afd9f11ecbb3fec43ae6228fb832952e3b6f6`。

### 优先级 8：NBT Explorer（`ecl.nbt-explorer`）

- 新增隔离模块 `additions/nbt-explorer/src/ECL.NbtExplorer/`，链接复用 Native World Engine 的 `NbtTag` / `NbtFile` 解析实现（GZip/Zlib/无压缩）。
- 能力声明：必需 `ecl.instance.files.read`；可选 `ecl.instance.metadata.read`。
- 命令：
  - `status`：声明只读、读取上限与编辑边界；
  - `inspect`：经宿主读取实例 NBT 文件（512 KiB 上限），解析并输出有界扁平节点（路径/名称/类型/值/深度，默认 500 / 最大 2000），支持路径/名称/类型/值检索与截断提示；损坏输入返回 `nbt_explorer.invalid_nbt`。
- 边界：当前版本只读，不写入实例文件；受控编辑需 Instance Engine 事务/快照边界，尚未开放。
- 打包产物（本地暂存）：`ecl.nbt-explorer-0.1.0.zip`，21,646 字节，SHA-256 `3298f9de2790fdd261be3d937b305dc42999cb57edaf83feb9e7b22414591f9b`。

### 优先级 9：GitHub Project Center（`ecl.github-project-center`）

- 新增隔离模块 `additions/github-project-center/src/ECL.GitHubProjectCenter/`，链接复用 `GitHubModels` 与 `GitHubRepositoryPolicy`，所有请求仅经宿主 HTTPS 网关发往 `https://api.github.com`。
- 能力声明：必需 `ecl.network.http.request`，目标来源仅 `https://api.github.com`。
- 命令：
  - `status`：声明固定仓库、匿名只读模式与禁用写入；
  - `releases` / `issues` / `comments`：按固定仓库路径有界读取并解析公开数据，正文仅返回截断预览；保留 403/429 速率限制与 401 错误语义；
  - `resolve`：将固定仓库内 GitHub 引用解析为原生路由（如 `github://repository/issues/42`），拒绝其他仓库、外部站点与编码歧义引用。
- 边界：当前仅匿名公开只读，不持有用户令牌、不执行写入、不加载网页或远程图片；GitHub App 授权与安全令牌存储仍属后续阶段。
- 打包产物（本地暂存）：`ecl.github-project-center-0.1.0.zip`，29,549 字节，SHA-256 `37bd57b5e8e794a21ab5776956e2642d057da3ba4e5285b20b126c63e62c5ab5`。

### 原生页面与 App 接线

- 拓展 `AdditionFeatureService` 既有受控入口，新增四个原生页面对象与 `ToolsView.xaml` 数据模板，工具中心登记四个入口（页面入口始终存在）：
  - `PerformanceProfilerPageViewModel`：选择实例与 Profile 证据路径，调用隔离模块 `analyze`，展示 backend 不可用说明、样本/MSPT 摘要、热点方法、线程与调用树。
  - `NetworkDiagnosticsPageViewModel`：勾选目标并调用 `probe`，展示路径说明、到达应用层/延迟/阶段结果；支持刷新与清除本地历史。
  - `NbtExplorerPageViewModel`：选择实例与 NBT 相对路径，调用 `inspect`，展示只读提示、节点列表并本地检索。
  - `GitHubProjectCenterPageViewModel`：加载 Releases/Issues、展示摘要与解析仓库引用；明确匿名只读边界。
- 未安装、禁用、缺少必需授权或状态损坏时展示真实状态与「前往扩展管理」入口；不直接访问安装目录或绕过受控服务。

### 打包、Manifest 与文档

- 扩展 `scripts/pack-additions.ps1` 覆盖四项新包（含网络能力 `targets` 声明）。
- 更新四项 `docs/additions/<id>/{manifest.json,README.md}`：契约字段补齐为 `defined` / `validated` / `reviewed`，状态统一为 `In Development`（NBT Explorer 由 `Planned` 更新），`currentVersion` 与 `releaseAssets` 保持为空，未进入签名目录。
- 更新 `docs/additions/README.md` 总目录状态与 `additions/README.md` 目录结构说明。

## 验证

- `dotnet build ECL.sln -c Release`：通过（0 警告 / 0 错误）。
- `dotnet run --project tools/ECL.AdditionValidator --configuration Release --no-build -- D:/Ender-Craft-Launcher`：`Additions registry is valid.`
- `dotnet test tests/ECL.Tests/ECL.Tests.csproj -c Release --no-build`：通过 1,536 项（新增 `AdditionPrioritySixToNineTests` 4 项：Profile 聚合/边界、网络探测/403 语义/历史/撤销、NBT 解析检索/损坏输入/撤销、GitHub 固定仓库读取/引用拒绝/速率限制）。
- `dotnet test tests/ECL.App.Tests/ECL.App.Tests.csproj -c Release --no-build`：通过 791 项（新增 `AdditionPagesSixToNineTests` 5 项：四个页面激活/命令参数/结果渲染/失败路径与工具中心/XAML/DI 接线）。
- `pwsh -NoProfile -File scripts/pack-additions.ps1 -RepositoryRoot D:/Ender-Craft-Launcher -OutputDirectory D:/temp/addition-release-6-9`：生成 8 个包（含本批 4 个，大小与 SHA-256 如文中）。

## 未完成与边界

- **未上传 Release Asset / 未签名登记**：GitHub 连接受限，四项仍未写入 `additions/catalog.json`，不声明 `Available`，客户端目录中不可下载安装。
- **Performance Profiler**：未捆绑真实 Spark/JVM 实时采样 backend；当前只分析导入的本地证据文件，且未经真实 Spark 导出实机验证。
- **Network Diagnostics**：隔离模块受宿主 API 边界约束，只提供宿主 HTTPS 网关探测；DNS/TCP/TLS 独立阶段耗时仍由 Core 原生 `INetworkDiagnosticsService` 提供，Addition 页面未重复实现代理/直连对比。
- **NBT Explorer**：仅只读浏览/检索，未实现事务化受控写入；大文件受 512 KiB 读取上限约束（Region 文件级别浏览需后续专用接口）。
- **GitHub Project Center**：未实现 GitHub App 授权、安全令牌存储、Issue/评论写入与 Discussions（写入需要用户授权）；当前未对真实 GitHub 网络进行端到端请求验证（测试使用受控网关替身）。
- **实机 UI 走查**：自动化页面测试通过，但未在真实桌面会话截图走查四项页面（虚拟桌面授权受无密码账号限制）。
