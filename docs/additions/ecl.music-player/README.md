# ECL Music Player

- Addition ID: `ecl.music-player`
- Type: `Feature`
- Category: Music and Audio
- Registry Status: `In Development`
- Current Version: 尚未发布

## 概述

ECL Music Player 是 ECL 的可选本地音乐播放 Addition，面向玩家在 Minecraft 游戏过程中播放自己提供的背景音乐，并在需要仔细听取游戏声音时快速暂停外部音乐。

播放器由 ECL Core 托管音频播放服务；Addition 提供播放器工作区、音乐库、播放列表和播放控制体验。Minecraft 游戏内音量控制由随 Addition 提供的 ECL Audio Bridge Java Agent 实现。

本条目当前处于 `In Development`：隔离扩展实现、工具中心原生入口、Manifest（Core API `1.0.0`）与端到端测试已完成，待发布资产上传与目录签名后升为 `Available`。

## 功能方向

- 使用用户自行提供的本地音乐文件；ECL 不分发音乐曲库。
- 管理音乐库索引、元数据和播放列表；不擅自修改或转码原始音乐文件。
- 通过 ECL Core 托管的音频服务播放、暂停、继续和停止音乐。
- 提供可在播放器工作区之外触发的快速暂停控制，便于玩家临时仔细听取游戏声音。
- 在用户明确授权并且目标实例兼容时，通过 ECL Audio Bridge 控制 Minecraft 游戏内 `MUSIC` 分类音量。
- 支持与 Minecraft 实例会话绑定的控制；多个游戏实例不得互相误控。

## 音频控制行为

| ECL Music Player 状态 | Minecraft `MUSIC` 分类音量 |
|---|---:|
| ECL 音乐正在播放 | `0.0` |
| ECL 音乐暂停 | `1.0` |
| ECL 音乐停止或释放控制 | `1.0`，随后执行会话清理 |

只控制 `MUSIC` 分类，不主动修改唱片机 `RECORDS` 或其他游戏音量分类。模组若使用其他声音分类播放音乐，不保证被此桥接静音。

## ECL Audio Bridge

- Audio Bridge 是本 Addition 随附的独立 Java Agent 运行时组件，不是单独的 Addition，也不是必须安装的 Fabric/Forge/NeoForge Mod。
- ECL Core 继续使用现有技术栈，只负责在用户授权和选择目标实例后注入启动参数并通过受控本地通信发送最小音量控制指令。
- Agent 在目标 Minecraft JVM 内运行，负责客户端对象定位、版本适配和客户端线程调度；不负责音乐播放、解码、音乐库扫描或 UI。
- 不同 Minecraft 版本可以使用不同 Adapter；Loader 环境必须逐项实机验证。映射/Javadoc 查证不等于兼容性通过。
- Agent 在 Minecraft 进程内执行，具有目标进程相同的操作系统用户权限；它不是完整 OS 沙箱。其预期用途虽限于游戏音量控制，但不能宣称技术上只能访问音量。
- 不支持或未授权时，播放器仍可使用 Core 音频服务；游戏内 BGM 自动控制不可用。

## 进程修改授权与重要提示

启用游戏内音量集成需要将 Java Agent 注入用户选择的 Minecraft JVM。这属于实际修改 Minecraft 进程，必须遵循 ADR 0053 的能力授权流程。

权限授权弹窗必须以独立、不可折叠且高显著性的警示区域，完整显示以下原文；不得删减、改写、弱化或仅放在二级详情中：

> **此扩展会更改Minecraft进程**  
> **ECL 音乐播放器依靠Java Agent更改游戏内音量，以避免多音源冲突**

该警示必须在用户作出授权决定前完整可见。用户拒绝或撤销授权后，ECL 不得向目标实例注入 Agent；本地音乐播放仍可使用，但 Minecraft BGM 不会自动静音/恢复，可能与 ECL 音乐同时播放。

Agent 包必须经过来源、签名/完整性和兼容性检查。授权不覆盖验证失败。Agent 不得被描述为 OS 沙箱，也不得获得通用代码执行或任意资源访问接口。

## 依赖与权限

- Required Additions：无。
- Optional Additions：无。
- Core Audio Service：由 ECL Core 提供（Core API `1.0.0`）。
- Minecraft Process Modification：已在 `manifest.json` 中声明 `ecl.minecraft.process.modify` 能力，并由用户明确授权。
- 本登记不自动授予进程修改权限，也不代表任何实例已获授权。

## 兼容性与发布

- **多 Java 目标构建（非仅限 Java 8）**：随 `ecl.music-player` 一并提供面向不同 Minecraft 世代与 Java 运行时的原生 ABA 变体目录（`agent/aba-catalog.json`）：
  - `aba-legacy-java8`（Java 8 字节码 v52）：Minecraft 1.7.10–1.16.5（Vanilla / Forge / Fabric）
  - `aba-modern-java17`（Java 17 字节码 v61 + JPMS）：Minecraft 1.17–1.20.4（Vanilla / Fabric / Forge / NeoForge）
  - `aba-modern-java21`（Java 21 字节码 v65 + JPMS）：Minecraft 1.20.5–1.21.x（Vanilla / Fabric / Forge / NeoForge）及 Java 21+ Cleanroom 1.12.2
  - `aba-next-java25`（Java 25 字节码 v69 + JPMS）：Minecraft 26.1+ 非混淆官方映射（Vanilla / Fabric / NeoForge / Forge）
  - `aba-universal-mr`（Java 8 基线 + `META-INF/versions/17` Multi-Release JAR）：未知版本或自定义运行时的兜底变体
- **安装时自动推荐**：在安装授权弹窗与「ECL 音乐播放器」页面中，ECL 会根据所选实例的 Minecraft 版本、加载器与实际 Java 运行时自动推荐对应 ABA 变体与映射适配档案，并在游戏启动前复核 SHA-256 与 Java 字节码兼容性（不兼容时自动回退或安全跳过，不阻塞游戏启动）。
- **Loader 实机边界**：多 JDK JVM Harness（JDK 8 / 17 / 21 / 25 / 26）已完成协议与双代音频接口（Legacy Float + OptionInstance<Double>）验证；具体真机 Minecraft 整合包矩阵仍须按版本持续实测，无法可靠定位 `MUSIC` 分类时按 ADR 0067 §4/§7 安全降级为纯本地播放。
- Platform Compatibility：Windows。
- Release Assets：暂无（`In Development`）。
- License：`GPL-3.0-only`。

## 修订记录

- 2026-11-09：建立 Proposed 登记条目；明确 Core 托管音频播放、随 Addition 提供的 Java Agent、游戏内 `MUSIC` 分类控制、进程修改授权警示及待验证兼容性范围。无正式发布资产。
- 2026-12-30：升级为多 Java 目标 ABA 构件矩阵（Java 8 / 17 / 21 / 25 + Universal Multi-Release），接入 Minecraft 1.19+ `OptionInstance<Double>` 与 26.1+ 非混淆适配、启动管线 Java 字节码护栏及按 MC 版本/加载器自动推荐安装。
- 2026-12-30：ECL 0.9.4 同步更新正文状态说明与权限声明；状态保持 `In Development`，待发布资产上传与目录签名后升为 `Available`。
