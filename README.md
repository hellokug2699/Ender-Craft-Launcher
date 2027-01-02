# Ender Craft Launcher（ECL）

> 面向 Windows 的开源模块化 Minecraft 启动器与工具工作区，基于 C# / .NET 10 / WPF 构建（当前版本：`0.9.5`）。

> **0.9.5 重点更新**：收口扩展入口与真实状态徽标（工具中心/右侧 Rail/主页流体云/实例侧栏联动），重型工具支持独立多标签 Workspace 打开并拆分 `ToolPageTemplates.xaml`；阶段 2/3 高频扩展升级下拉选择/快捷列表并默认折叠原始 JSON；完善崩溃自动诊断一键修复、Java 精确闭区间与随附参数安全剥离、整合包原地增量升级、模组二分排错持久化、Prism/GTNH 运行参数保留、下载镜像重试、QuickPlay 直连、智能内存推荐、启动钩子/环境变量 UI、游玩时长实时刷新与工具收藏/3D 后端持久化。

ECL 以 Minecraft 实例工作区为核心，提供游戏与多加载器部署、多版本 Java 管理、账户认证、模组与内容管理、日志/崩溃诊断、存储安全清理、独立安装更新链、CLI 以及基于隔离宿主的官方 Additions 扩展生态。

## 核心特性

### 1. 实例工作区与多加载器部署
- **多来源实例管理**：创建、导入并统一管理独立 Minecraft 实例，支持多来源目录扫描、实例配置修改、快照/恢复与事务并发保护。
- **游戏与加载器**：支持 Minecraft 原版、Fabric、Forge、NeoForge 与 Cleanroom 的版本解析、安装与分阶段启动流水线（含 Dry-Run）。
- **内容与整合包管理**：内置模组、资源包、光影包、数据包、截图、投影与导出管理；支持 Modrinth `.mrpack` 与 CurseForge `.zip` 整合包导入及导出，支持 CurseForge / Modrinth 内容发现与安装。
- **实例工作台**：查看/备份/删除本地存档、读取 `servers.dat` 并查询服务器状态、执行世界诊断与只读地图/NBT 浏览。

### 2. 多版本 Java 管理与智能适配
- **自动发现与验证**：探测本机已安装 Java，按 Minecraft / Loader / Mod 的有效版本要求与全局优先级排序，支持实例级固定、兼容风险确认、自动下载与 JVM 参数预设。
- **多 Java Audio Bridge Agent**：`ecl.music-player` 随附覆盖 Java 8 / 17 / 21 / 25 与 Universal Multi-Release 的 ABA 变体，按目标实例 Minecraft 版本、加载器与 Java 运行时自动推荐并在启动前做字节码兼容检查。

### 3. 账户认证与安全机制
- **多类型账户**：支持 Microsoft 正版账户（OAuth 2.0 + PKCE 本机回环回调与一次性会话终止保护）、Yggdrasil 外置登录、离线账户及 GitHub 账户授权（Windows DPAPI 受保护凭据存储）。
- **ECL 风格 OAuth 浏览器返回页**：Microsoft 与 GitHub 本机回环回调页采用 100% 离线自包含单文件页面，与桌面端共享 Dark/Light 色板，内置跟随系统/手动深浅色切换及连接与主题诊断抽屉。
- **安全与运行边界**：提供安全中心扫描、Bootstrapper 非提权运行校验、自签名证书信任引导与脱敏诊断包导出。

### 4. Material 3 自适应主题与现代桌面体验
- **深浅色主题体系**：遵循 Material 3 语义画刷体系，支持 `跟随系统` / `浅色` / `深色` 实时切换与 WCAG AA 对比度门禁。
- **混合工作区**：支持标签页工作区、右侧辅助栏（Inspector / Tools）、会话布局恢复、统一模态弹窗引擎及系统「减少动画」偏好适配。

### 5. 原生工具中心与 Additions 扩展平台
- **隔离运行与知情授权**：采用“原生入口 + 按需可选 Addition”架构，通过独立进程宿主 `ECL.AdditionHost`、Native UI SDK（含 3D 与富媒体控件）及基于能力声明的用户授权模型运行扩展。
- **25 个官方 Additions（全部 `Available`）**：源码、构建与 Release 分发已独立托管至 [Ender-Craft-Launcher-Additions](https://github.com/hellokug2699/Ender-Craft-Launcher-Additions)，本仓库保留注册表清单（[Additions 注册目录](docs/additions/README.md)）与已签名目录镜像（`additions/catalog.json` / `catalog.json.sig`），用户可在 ECL 应用内在线一键安装，也可将从 GitHub 手动下载的 `.zip` 扩展包完全离线导入安装。

### 6. 存储清理、日志诊断与部署链路
- **日志与诊断**：按游戏进程隔离日志会话，提供虚拟化阅读器、正则筛选、证据清单、崩溃分析与脱敏诊断导出。
- **存储管理**：按磁盘统计 Minecraft、ECL、扩展、备份等占用分布，提供白名单安全清理与托管工作区迁移。
- **安装与更新**：独立自包含 `ECL.Installer`、`ECL.Bootstrapper` 与 `ECL.Uninstaller`，支持三频道（`main` / `dev` / `nightly`）签名更新检查。

## 扩展（Additions）安装方式与目录结构

ECL 主程序保持精简，不强行预装可选扩展。所有扩展支持**在线安装**与**本地 `.zip` 导入（含纯离线安装）**，并按三段安全校验机制执行防护：

- **A 档 · 在线下载安装**：在 **设置 → 扩展管理** 点击 **「检查目录更新」** 获取独立仓库 `hellokug2699/Ender-Craft-Launcher-Additions` 的已签名 `catalog.json` + `catalog.json.sig`，自动验证 RSA-PSS 签名、包体积与 SHA-256、Zip-Slip 路径安全与逐文件清单哈希，并在授权弹窗确认后安装。
- **B 档 · 本地 `.zip` 命中签名目录校验**：从 [Ender-Craft-Launcher-Additions Releases](https://github.com/hellokug2699/Ender-Craft-Launcher-Additions/releases) 手动下载 `.zip`（可选归档到 `<ECL安装目录>\additions\imports\`）并点击 **「导入本地扩展 (.zip)」** 时，优先尝试在线获取最新签名目录（断网时自动使用本地缓存 / 随包签名目录）核对包体积与 SHA-256。若命中同一版本的官方记录且哈希**完全一致**，显示 B 档已核验状态并安装；若同一版本哈希**冲突**（文件损坏或被篡改），**直接拒绝安装**。
- **C 档 · 纯离线未验签安装**：若处于离线状态且本地签名目录未收录该版本（如刚发布的手动包或自构建包），弹出高显著性风险警告，明确提示**无法检验扩展完整性和安全性**，跳过官方签名与目录包哈希校验（仍保留 Zip-Slip 路径穿越防护与包内 `addition.json` 完整性检查），并在安装按钮完成 **5 秒倒计时** 后由用户手动确认继续。

### 安装目录与扩展数据布局

由于 `ECL.Installer` 拒绝安装到需要管理员提权的只读目录，正式安装版的数据与扩展全部默认收拢在 **ECL 安装根目录**下（装在 D 盘就全在 D 盘，不占用 C 盘空间；升级与覆盖重装仅更新 `versions\`，保留 `additions\` 与 `data\`；卸载时随安装目录一并彻底清理，且不触碰用户的 Minecraft 实例与存档）：

```text
<ECL安装目录>\
├── current.json                # 当前生效版本指针
├── install-manifest.json       # 安装清单
├── ECL.Uninstaller.exe         # 图形化卸载器
├── versions\
│   └── <version>\ECL.exe       # 程序本体（默认保留当前 + 上一版）
├── recovery\                   # 恢复缓存
├── additions\                  # 扩展总目录（与 versions\ 平级，升级不丢失）
│   ├── installed.json          # 已安装扩展登记表（版本、启用状态、入口程序集、文件哈希清单）
│   ├── grants.json             # 扩展能力逐项授权记录（与发布者 keyId 及权限摘要绑定）
│   ├── packages\<id>\<ver>\    # 扩展程序集、addition.json 与资源（升级保留上一版本以支持回滚）
│   ├── data\<id>\              # 扩展自身持久化数据（卸载扩展时保留，卸载 ECL 主程序时统一清理）
│   ├── catalog\                # 本地缓存的已签名官方目录（catalog.json / .sig / catalog-meta.json）
│   ├── imports\                # 用户手动归档离线 .zip 扩展包的推荐目录（点击「打开导入目录」直达）
│   └── tmp\                    # 在线下载与安装暂存目录（安装完成后自动清理）
└── data\                       # ECL 运行数据（config\、accounts\、Runtimes\、cache\、downloads\、logs\、injector\）
```

> **开发运行 / 便携模式 / 环境变量覆盖**：
> - 从源码构建目录（如 `src/ECL.App/bin/Release/`）直接调试运行时，为避免 `dotnet clean` 清除数据，默认回退到 `%LOCALAPPDATA%\EnderCraftLauncher\`（扩展位于 `%LOCALAPPDATA%\EnderCraftLauncher\additions\`）。
> - 老版本升级到正式安装版后，首次启动会自动将 `%LOCALAPPDATA%\EnderCraftLauncher\` 中的配置、账户与已安装扩展平滑迁入 `<ECL安装目录>\data\` 与 `<ECL安装目录>\additions\`。
> - 支持通过 `ECL_DATA_DIR`（数据目录）、`ECL_ADDITIONS_DIR`（扩展目录）、`ECL_GAME_DIR`（游戏工作区）或便携标记 `portable.flag` 自定义路径。

## 仓库结构

```text
├── src/                  # ECL Core、WPF 桌面端、CLI、认证、下载、世界引擎、部署与 AdditionHost
├── additions/            # 官方已签名 Additions 目录镜像（catalog.json / catalog.json.sig）；25 个扩展源码见独立仓库
├── tools/                # 校验工具（如 ECL.AdditionValidator）
├── tests/                # Core/领域单元测试（ECL.Tests）与 WPF/UI 测试（ECL.App.Tests）
├── docs/
│   ├── adr/              # 正式架构决策记录（ADR 0001–0077）
│   └── additions/        # 官方 Additions 注册目录、Manifest 与 Schema
├── build/                # 发布频道 Feed 生成与校验脚本
└── scripts/              # 文档检查、扩展校验、许可证与提交卫生检查脚本
```

## 分支工作流

```text
nightly  ──持续开发──>  dev  ──集成验证与验收──>  main
```

| 分支 | 定位 |
| --- | --- |
| `nightly` | 高频开发、架构调整和新功能首先集成的分支。 |
| `dev` | 集成验证与候选基线，用于确认跨模块协作、回归与 CI。 |
| `main` | 正式稳定基线，优先保持可用性与发布质量。 |

## 获取、构建与测试

### 环境要求

- **Windows 10 1809+ / Windows 11**：运行 WPF 桌面端（`ECL.App`）。
- **.NET 10 SDK**：具体版本见仓库 [global.json](global.json)。
- **Java**：按目标 Minecraft / Loader / Mod 要求由 ECL 自动选择或下载；构建多版本 ABA 构件需本机 JDK（8 / 17 / 21 / 25）。
- **Linux / macOS**：可构建与测试 Core、CLI 等非 WPF 项目。

### 构建与运行

```powershell
git clone https://github.com/hellokug2699/Ender-Craft-Launcher.git
cd Ender-Craft-Launcher
git switch <main|dev|nightly>

dotnet restore ECL.sln
dotnet build ECL.sln -c Release

# 运行完整测试套件
dotnet test tests/ECL.Tests/ECL.Tests.csproj -c Release --no-build
dotnet test tests/ECL.App.Tests/ECL.App.Tests.csproj -c Release --no-build

# 运行文档、扩展注册表、许可证与视觉资产校验
python scripts/check_docs.py
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/validate-additions.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/check-ecl-license-markers.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/check-visual-asset-inventory.ps1

# 启动桌面端
dotnet run --project src/ECL.App
```

### CLI 示例

```powershell
dotnet run --project src/ECL.Cli -- version
dotnet run --project src/ECL.Cli -- instance create "Survival" --version 1.21.1
dotnet run --project src/ECL.Cli -- install <实例ID>
dotnet run --project src/ECL.Cli -- launch <实例ID> --dry-run
```

## 文档

- [架构决策记录（ADR）](docs/adr/README.md)
- [Additions 官方扩展注册目录](docs/additions/README.md)
- [第三方许可证清单](THIRD-PARTY-LICENSES.md)

## 仓库与安全

公开仓库存放源码、公开文档、构建脚本与公开配置；私有仓库 `Ender-Craft-Launcher-Core` 仅用于签名私钥及内部资料，公开仓库常规构建与测试不依赖私有仓库。

请勿提交证书私钥、访问令牌、密码、API 密钥或本机绝对路径；分享日志或诊断包前请检查是否包含个人路径或其他敏感信息。

## 反馈

提交 Issue 时请尽量提供 ECL 版本（如 `0.9.5`）、Windows / Java / Minecraft / 加载器版本、复现步骤以及脱敏后的日志或诊断包。

## 许可证

- 软件源码采用 **GPL-3.0-only**，详见 [LICENSE](LICENSE) 与 [ADR 0075](docs/adr/0075-gpl-3-only-and-third-party-license-governance.md)。
- 明确纳入范围的 ECL 原创视觉作品采用 **CC BY-SA 4.0**，详见 [ADR 0076](docs/adr/0076-separate-licensing-for-visual-assets-and-brand-identity.md)。
- 第三方依赖、字体与运行时许可见 [THIRD-PARTY-LICENSES.md](THIRD-PARTY-LICENSES.md)。
- Minecraft 是 Mojang Studios 的商标，本项目与 Mojang Studios 或 Microsoft 无关联。
