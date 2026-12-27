# 阶段 1 后续完善：受控 NBT 编辑、跨扩展数据读取、网络阶段展示与 GitHub Pull Requests

- 日期：2026-12-27
- 依据：`Ender-Craft-Launcher-Core/local/develop.md` §2–§4、ADR 0032 / 0033 / 0041 / 0044 / 0049 / 0053 / 0055；`docs/result/phase1-priority-2-5-additions-20261226.md` 与 `docs/result/phase1-priority-6-9-additions-20261227.md` 的「未完成与边界」
- 约束：按用户要求，本轮**不上传 Release Asset、不写入签名目录、不做实机/真实桌面测试**；全部验证为本地构建、自动化测试、本地打包与校验

## 交付内容

### 1. 平台能力：Data Addition 只读数据访问（`ecl.additions.data.read`）

- 能力目录（`src/ECL.Additions/AdditionCapabilities.cs`）新增 `ecl.additions.data.read`：
  - 仅包含 `Read` 操作，`RequiresTargets = true`，targets 语义为 **Data Addition ID** 白名单；
  - 新增 `AdditionCapabilityTargetKind`（`HttpsOrigin` / `AdditionId`），`ResolveDeclaration`、`EffectiveScope`、`ComputePermissionsDigest` 按目标类型校验与规范化，未知/非法 ID、缺失目标、重复目标均拒绝。
- IPC / 宿主 / Broker 链路：
  - `IAdditionHostOperations` / `AdditionHostContext` 新增 `ReadAdditionDataAsync(additionId, relativePath)`；
  - `AdditionDataArgument` 与运行时 `additions.data.read` 宿主请求动作；
  - `AdditionResourceBroker.ReadAdditionDataAsync` 每次调用重新检查调用者安装、能力声明、授权记录、目标白名单，并经 `IAdditionDataGateway`（`AdditionDataStore` 实现）读取；数据包必须已安装、启用、声明有效 schema，且逐文件按安装清单复核大小与 SHA-256，路径规范化与越界拒绝；
  - 单次读取上限沿用宿主 512 KiB 数据响应边界。
- Manifest Schema（`docs/additions/schema/manifest.schema.json`）的 `targets` 校验更新为允许 HTTPS 来源或扩展 ID，说明按宿主能力目录校验。
- 打包脚本 `scripts/pack-additions.ps1` 对 `ecl.diagnostic-engine` 追加可选 `ecl.additions.data.read` 能力声明（targets 仅 `ecl.diagnostic-knowledge-base`）。

### 2. Diagnostic Engine 自动加载已安装知库（无需 App 代替读取）

- `additions/diagnostic-engine/src/ECL.DiagnosticEngine/DiagnosticEngineModule.cs`：
  - 调用方传入 `knowledgeBaseJson` 时行为不变；
  - 未传入时，若目标权限允许，模块经 `context.ReadAdditionDataAsync("ecl.diagnostic-knowledge-base", "data/knowledge.json")` 读取已安装知识库，校验后参与规则分析；
  - 未授权、目标被拒、未安装/禁用或知识库校验失败时不绕过宿主，分析仍完成并写入明确警告（例如 `未获读取已安装诊断知识库的授权…`、`没有可用的已安装知识库…`）；
  - 保持只通过宿主受控 API 访问，不扫描文件系统。
- App 接线（`DiagnosticEnginePageViewModel`）：当扩展状态显示已授予 `ecl.additions.data.read` 时，页面不再读取并传递 `knowledgeBaseJson`，交由隔离模块自行读取；未授权时保留原路径（页面读取已校验数据文件作为命令输入传入），保证未授予可选能力时功能不退化。
- `IAdditionFeatureService` 向隔离运行时传入 `AdditionDataStore` 作为数据读取网关；`AdditionFeatureState` 新增 `GrantedCapabilities` 与 `IsCapabilityGranted`，用于页面判断可选能力是否已授权。

### 3. NBT Explorer 受控编辑（经实例事务与哈希防并发覆盖）

- `additions/nbt-explorer/src/ECL.NbtExplorer/NbtExplorerModule.cs`：
  - `status` 更新为支持浏览与受控编辑；
  - `inspect` 新增返回 `input.sha256`；
  - 新增 `edit` 命令：
    - 必须提供 `expectedSha256`（读取时返回的 64 位十六进制 SHA-256），与当前文件不一致返回 `nbt_explorer.conflict`，不写入；
    - 单次 1–16 项 `set` / `remove` 操作；路径形如 `LevelName`、`Items[0]/Count`、`Stats/Mode`；
    - `set` 仅支持 Byte/Short/Int/Long/Float/Double/String（含范围、有限值与字符串 65535 字节校验）；支持仪表标量与字符串，不创建中间节点、不修改根节点、不追加/重排列表，列表元素类型不匹配返回 `nbt_explorer.type_mismatch`；
    - 修改后按输入压缩方式（GZip/Zlib/无压缩）重新序列化；输出超过 512 KiB 上限返回 `nbt_explorer.output_too_large`；内容无变化时不写入并返回 `unchanged = true`；
    - 实际写入调用 `context.WriteInstanceFileAsync`（`instance.files.write`），经 `AdditionResourceBroker` 授权与 `HostManagedInstanceGateway` → `IInstanceTransactionService` 事务（并发锁、快照、恢复由实例事务边界负责）；响应返回前后字节数、压缩方式、`applied`、新旧 SHA-256 与边界说明。
- 能力声明与打包：`docs/additions/ecl.nbt-explorer/manifest.json` 与打包脚本将 `ecl.instance.files.write` 声明为**可选**能力（未授予时只读浏览仍可用，编辑请求被 Broker 拒绝）。
- 原生页面 `NbtExplorerPageViewModel` + `ToolsView.xaml`：
  - 显示写入能力授权状态（已授权/未获授权提示）；
  - 提供受控编辑面板：路径、类型、值、确认勾选框、「写入/新增值」「删除节点」；
  - 未勾选确认、未先读取哈希、未授权时在界面前置拒绝且不发送命令；
  - 写入成功后自动重新读取并展示新节点；使用中英文文案（`additions.nbt.edit.*` 等）。

### 4. Network Diagnostics 原生阶段展示

- `NetworkDiagnosticsPageViewModel` 引入可选的 Core `INetworkDiagnosticsService`（DI 自动注入；测试可注入替身）：
  - Addition `probe`（经宿主 HTTPS 网关）完成后，另行调用一次 Core 原生直连分阶段探测，单独呈现 DNS/TCP/TLS/HTTP 阶段、耗时与路径（直连/代理）；
  - 两组结果来自不同路径，界面分别标注来源与路径，明确互不替代、不混淆；
  - 原生探测失败只影响原生阶段区域，不影响 Addition 网关结果；不新增任何后台轮询或上传。
- `ToolsView.xaml` 增加独立的原生阶段卡片。

### 5. GitHub Project Center 只读 Pull Requests

- 模块新增 `pulls` 命令（仅经宿主 HTTPS 网关访问固定仓库 `/pulls`，状态 `open`/`closed`/`all`，仅匿名只读）：返回编号、标题、状态、草稿、是否已合并、作者、源/目标分支、时间与正文预览；
- 原生页面新增「加载 Pull Requests」按钮与列表呈现（草稿/已合并标注、分支方向），并在 `status` 资源列表与 README 中同步；
- 不引入令牌、不执行写入、不加载远程 HTML/图片。

### 6. 文档与清单

- 更新 `docs/additions/ecl.diagnostic-engine/README.md`、`docs/additions/ecl.nbt-explorer/README.md`、`docs/additions/ecl.network-diagnostics/README.md`、`docs/additions/ecl.github-project-center/README.md`、`docs/additions/schema/manifest.schema.json` 与服务/项目版本修订记录；本记录补充跟进说明。
- `docs/adr/0053-addition-capability-permission-and-user-consent.md` 修订记录追加本轮能力目录变化。

## 验证

- `dotnet build ECL.sln -c Release`：0 警告 / 0 错误。
- `dotnet test tests/ECL.Tests/ECL.Tests.csproj -c Release --no-build`：1,538 项全部通过（含新增 NBT 受控编辑测试与数据读取能力测试）。
- `dotnet test tests/ECL.App.Tests/ECL.App.Tests.csproj -c Release --no-build`：792 项全部通过（含 NBT 编辑面板、数据读取能力委派、网络原生阶段、GitHub Pull Requests 页面测试；全量运行时曾出现一次既有 `LogSessionsPageTests.PollingSwitchesFromSharedLatestLogToTheLiveSessionLog` 时序偶发失败，单独复跑通过，与本次改动无关）。
- `ECL.AdditionValidator`：`Additions registry is valid.`
- `scripts/check-ecl-license-markers.ps1`：通过（GPL-3.0-only 标识完整）。
- `python scripts/check_docs.py`：本次修改的文档无链接/一致性报错；其余输出为仓库既有 `artifacts/` 构建产物链接提示。
- 本地重新打包（`scripts/pack-additions.ps1 -OutputDirectory D:/temp/addition-release-followup`）产物：
  - `ecl.vanilla-toolkit-data-1.0.0.zip`：2,444 字节，`6b3f3e881b95e643a74ab5614ea59d14a93d40119549448d2c0b59f5aa189fe8`（未变）
  - `ecl.diagnostic-engine-0.1.0.zip`：55,590 字节，`d3ed00d846e16b34a5c2de4a693a6b5f993d86cd5c35a64c3ef7296b1d5cbf31`
  - `ecl.diagnostic-knowledge-base-1.0.0.zip`：2,899 字节，`67d7a6055fcefcc277bccb7ea09f0e4a470ed8bb5418bf0921762bda9835fa0c`（未变）
  - `ecl.performance-monitor-0.1.0.zip`：27,229 字节，`7f9ddca5c63325769e3d08ae1274a014cd0778a28ff3e857130623e91caaee79b`
  - `ecl.performance-profiler-0.1.0.zip`：27,832 字节，`dc6f3e514854ce0dd868b9beffa69caf9e554f13f42b4955ba38defc540ffdfd1`
  - `ecl.network-diagnostics-0.1.0.zip`：19,807 字节，`b40d6239a27c5b1a128d4fe78d2951d4d5899d9c0bf97f5dba180c64b9278d485`
  - `ecl.nbt-explorer-0.1.0.zip`：28,862 字节，`6f4a8fbb0164d78a14e40fc683d12fbfc60385726633c165ffc2a9843ec66992d`
  - `ecl.github-project-center-0.1.0.zip`：32,341 字节，`0c985f1803cf8dc563489a294edf4904ccc9a8d6990cdec4374e2c44fae7c4d95`

## 仍未完成与边界

- **未上传 Release Asset / 未签名登记**：按用户要求不执行上传；各扩展保持 `In Development`，`additions/catalog.json` 未写入，客户端目录中不可下载。
- **未做实机测试/真实桌面走查**：按用户要求跳过；所有页面行为由 ViewModel/源码接线自动化测试覆盖，未进行真实桌面截图与真实安装包端到端交互。
- **Performance Profiler**：仍无真实 Spark/JVM 实时采样 backend；只支持本地 ECL Profile Evidence JSON 导入分析，未用真实 Spark 导出文件验证；不改写为已完成。
- **NBT Explorer**：仍受宿主单文件 512 KiB 读写上限约束，未提供 Region 文件级浏览；`edit` 仅支持标量/字符串 `set`/`remove`，不支持数组/容器赋值、列表追加或自动创建中间 Compound；并发保护为读取后哈希校验 + 实例事务边界，不提供跨多次编辑的锁会话。
- **GitHub Project Center**：仍为匿名只读；未实现 GitHub App 授权、安全令牌存储、Issue/评论写入与 Discussions（GraphQL 需授权）；未对真实 GitHub 网络做端到端请求验证（测试使用受控网关替身）。
- **Network Diagnostics**：Core 原生直连阶段与 Addition 网关阶段分别展示；尚未实现代理/直连并列对比与每条路径的等价切换；原生探测会写入 Core 原生诊断历史（沿用 Core 服务行为）。
- **跨扩展数据读取**：`ecl.additions.data.read` 目标仅支持 Data Addition ID 白名单且单次响应 512 KiB；不开放 Feature 扩展私有数据读取；未设计任意跨扩展交换协议。
- **隔离边界**：独立宿主进程与 IPC 仍是故障隔离与 API 调用边界，不是 OS 级沙箱。
