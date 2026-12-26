# 阶段 1（优先级 2–5）：Vanilla Toolkit Data、诊断引擎、诊断知识库与性能监控

- 日期：2026-12-26
- 依据：`Ender-Craft-Launcher-Core/local/develop.md` §2 优先级 2–5；ADR 0040 / 0033 / 0041 / 0032 / 0053 / 0054 / 0055
- 范围：四项官方 Addition 的领域实现、Data Addition 受控读取基础、Manifest/README 契约、打包脚本与自动化验证
- 发布状态：四项均保持 `In Development` 且未写入 `additions/catalog.json`；本地已生成可校验扩展包，但因 GitHub 连接问题未上传 Release Asset，不宣称 `Available`

## 交付内容

### 平台：Data Addition 受控读取链路

- `AdditionPackageManifest` / `InstalledAddition` 的入口程序集改为可空：Feature 包必须包含入口程序集；Data 包省略 `entryAssembly`，但必须声明正整数 `dataSchemaVersion`。
- `AdditionPackageManifestParser` 与 `AdditionInstaller` 强制校验包类型与声明一致（Data 必须有 schema，Feature 不得带 Data schema 且必须有入口程序集）。
- `AdditionRuntime.ActivateAsync` 对 Data Addition 返回 `additions.data_not_executable`，不会尝试启动宿主进程；`RuntimeStatusService` 兼容无入口程序集记录。
- 新增 `AdditionDataStore`：
  - `ListInstalled()` 只返回已启用、已声明有效 schema 的 Data Addition；
  - `ReadFileAsync` 规范化相对路径并拒绝越界、未在安装清单登记的文件，按安装记录的大小/SHA-256 逐次复核；禁用、卸载或包文件被修改后立即失败；
  - 不向调用方暴露可绕过的安装目录路径。

### 优先级 2：Vanilla Toolkit Data（`ecl.vanilla-toolkit-data`）

- 新增正式数据骨架 `additions/vanilla-toolkit-data/data/`：
  - `manifest.json`（Schema 1、`dataVersion = 1.0.0`、Minecraft `1.20.1`、来源/许可/质量声明，数据域大小与 SHA-256）；
  - `registry/1.20.1/registry.json`：30 条原版注册表条目（10 方块、8 物品、6 群系、6 实体），标识符与英文名称对照本地 1.20.1 客户端语言文件核对，中文名称为通行译名，全部标记 `verified` 与来源 `official-registry-1.20.1`；
  - 不包含纹理、模型或其他 Mojang 游戏资产。
- 与 `VanillaDataPackLoader` / `RegistryQueryService` 联动验证：仓库数据经 Data Addition 打包、安装、哈希复核后再由工具加载并完成中文名查询与按类型查询。
- 打包产物（本地暂存）：`ecl.vanilla-toolkit-data-1.0.0.zip`，2,444 字节，SHA-256 `6b3f3e881b95e643a74ab5614ea59d14a93d40119549448d2c0b59f5aa189fe8`。

### 优先级 3：Minecraft Diagnostic Engine（`ecl.diagnostic-engine`）

- 新增隔离模块项目 `additions/diagnostic-engine/src/ECL.DiagnosticEngine/`，以源码链接复用 `ECL.Diagnostics` 的解析器、规则引擎与知识库加载器（以及最小的 Core Result/JSON 兼容源），包内只交付单个模块程序集，不携带 Core 程序集。
- 能力声明：
  - 必需：`ecl.instance.files.read`（读取用户选定实例的日志/崩溃报告）；
  - 可选：`ecl.instance.metadata.read`。
- 命令契约：
  - `status`：模块身份、Core API 与引擎/知识库 schema 版本；
  - `inspect-knowledge`：校验并返回知识库版本、规则数、启用规则数与警告；
  - `analyze`：支持内联文本或经宿主 `instance.files.read` 读取实例文件（自动区分 `logs/*` 与 `crash-reports/*`），解析日志/崩溃报告、绑定可选知识库与结构化事实，返回含证据行号、规则版本、知识库版本、置信度、候选原因与建议的诊断报告。
- 模块不直接访问文件系统、不联网、不保存原始日志副本；输入与 IPC 受现行上限约束。
- 打包产物（本地暂存）：`ecl.diagnostic-engine-0.1.0.zip`，55,095 字节，SHA-256 `f0e4c15dc739590dc59d78e8929c1326f13369637e7f3312c80c159acffabc88`。

### 优先级 4：Diagnostic Knowledge Base（`ecl.diagnostic-knowledge-base`）

- 新增正式知识库数据 `additions/diagnostic-knowledge-base/data/knowledge.json`：
  - `schemaVersion = 1`、`knowledgeVersion = 1.0.0`、`publishedAtUtc = 2026-12-26T00:00:00Z`；
  - 7 条原创基线规则：Java 类版本不兼容、JVM 内存不足、Mixin 应用失败、模组缺少必需依赖、Loader 不兼容组合、图形/OpenGL 不可用、世界区域/区块读取异常；
  - 每条规则包含严重度、分类、正则、上下文约束、候选原因、置信度、建议操作、解释与来源；来源为维护者依据常见 Java/Minecraft 错误消息整理的基线。
- 通过 `KnowledgeBaseLoader` 校验并由 `DiagnosticEngine` 命中，验证证据链包含文件名、行号、知识库版本与来源 ID。
- 打包产物（本地暂存）：`ecl.diagnostic-knowledge-base-1.0.0.zip`，2,899 字节，SHA-256 `67d7a6055fcefcc277bccb7ea09f0e4a470ed8bb5418bf0921762bda9835fa0c`。

### 优先级 5：Performance Monitor（`ecl.performance-monitor`）

- 新增隔离模块项目 `additions/performance-monitor/src/ECL.PerformanceMonitor/`，以源码链接复用 `HangDetector`、性能观测/阈值模型与最小 Core Result 兼容源，包内只交付单个模块程序集。
- 能力声明：
  - 必需：`ecl.additions.self-data.write`（初始化/监控状态）；
  - 可选：`ecl.additions.self-data.read`、`ecl.instance.files.read`（读取 `.ecl/telemetry/tick.jsonl`）、`ecl.instance.metadata.read`。
- 命令契约：
  - `status`：读取初始化状态；
  - `assess`：接收按时间排序的观测序列与可选阈值，返回逐条 HangPhase、证据、注意事项与最终阶段；校验时间戳、数量上限、数值非负/有限及阈值范围；
  - `telemetry`：经宿主受控读取实例内 `.ecl/telemetry/tick.jsonl`，解析时间戳/tick/mspt/tps 采样并评估；无文件、空文件或无可解析采样时明确返回 `performance_monitor.telemetry_unavailable`，不伪造指标。
- 状态机测试覆盖启动、正常、退化、持续 Stall、疑似 Hang 与退出，以及缺少游戏侧 telemetry 时的明确降级/不可用语义。
- 打包产物（本地暂存）：`ecl.performance-monitor-0.1.0.zip`，27,231 字节，SHA-256 `52c53c98e1a6045fa55040cbc10a4ea9396f326b412cb167f55b7737799e4066`。

### 打包、Manifest 与文档

- 新增 `scripts/pack-additions.ps1`：按固定时间戳与文件顺序生成可复现包（`addition.json` 列出逐文件大小/SHA-256、数据 schema、能力声明），输出包大小与 SHA-256；不修改 catalog 或上传资产。
- 更新四项的 `docs/additions/<id>/{manifest.json,README.md}`：
  - 契约字段补齐为 `defined` / `validated` / `reviewed`（Core API `1.0.0`–`1.0.0`、能力清单与包内 `addition.json` 一致、数据 schema 版本 1、许可与数据来源）；
  - 状态保持或更新为 `In Development`，`currentVersion` 与 `releaseAssets` 为空，未进入签名目录；
  - `docs/additions/README.md` 总目录同步两项 Data Addition 状态为 `In Development`。

## 验证

- `dotnet build ECL.sln -c Release`：通过（0 警告 / 0 错误）。
- `dotnet run --project tools/ECL.AdditionValidator --configuration Release --no-build -- D:/Ender-Craft-Launcher`：`Additions registry is valid.`
- `dotnet test tests/ECL.Tests/ECL.Tests.csproj -c Release --no-build`：通过 1,532 项（含新增 `AdditionPriorityTwoToFiveTests` 5 项：Data Addition 安装/受控读取/篡改拒绝、真实数据包验证与查询、知识库加载/规则证据链、诊断引擎隔离模块内联与实例读取/撤销、性能监控状态机与 telemetry/撤销）。
- `dotnet test tests/ECL.App.Tests/ECL.App.Tests.csproj -c Release --no-build`：通过 778 项。
- `pwsh -NoProfile -File scripts/pack-additions.ps1 -RepositoryRoot D:/Ender-Craft-Launcher -OutputDirectory D:/temp/addition-release-2-5`：生成 4 个包，大小与 SHA-256 如文中所列。

## 未完成与边界

- **未上传 Release Asset / 未签名登记**：GitHub 连接受限，尚未创建 `additions-<id>-<version>` Release、未更新 `additions/catalog.json`，因此四项均不声明 `Available`，客户端目录中不可下载安装。
- **未接原生页面**：Vanilla Toolkit 数据页、诊断中心/性能页仍由 Core 既有原生页面按 `IDiagnosticAnalysisService` / `IPerformanceMonitorService` 工作；尚未把四项 Addition 的安装状态与命令接入对应原生 UI 流程。
- **跨 Addition 数据传递**：诊断引擎通过命令参数接收知识库 JSON，Vanilla Toolkit 数据由受控 `AdditionDataStore` 读取；尚未在隔离宿主 API 中增加跨扩展数据读取能力，也未把两者自动串联进 App。
- **隔离边界**：独立宿主进程与 IPC 提供进程故障隔离和 API 调用边界，不是 OS 级沙箱；模块源码通过链接复用领域实现，包内不含 Core 程序集，但不构成第三方不可信代码的完整安全隔离。
- **游戏侧 telemetry 实机验收**：未在真实 Minecraft 运行中产生 `.ecl/telemetry/tick.jsonl` 并进行端到端验证；现有测试覆盖状态机与模拟 telemetry 文件。
