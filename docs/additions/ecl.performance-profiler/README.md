# Performance Profiler

- Addition ID: `ecl.performance-profiler`
- Type: `Feature`
- Category: Performance
- Registry Status: `Available`
- Current Version: `0.1.0`

## 概述

按需启动的高级 Minecraft 性能分析能力，通过可替换 Profiler backend 捕获采样、Tick、线程与调用树证据。当前已实现隔离模块、本地 Profile 证据导入分析、由宿主管理的真实 JVM 实时采样（JFR backend）与原生页面，并已发布。

## 功能范围

- `status` 命令返回可替换 backend 列表与资源上限：内建 `jfr` 实时 backend（经宿主受控会话能力读取）、`ecl.profile-import` 离线导入；`spark` 实时桥接尚未集成并如实标注 `available = false`。
- `analyze` 命令经受控 `instance.files.read` 读取实例内 ECL Profile Evidence JSON（schema 1），校验样本数量、栈深度与数值范围，聚合：
  - MSPT 平均/最小/最大；
  - 热点方法（总占比/自身占比）；
  - 线程分布与各线程首要帧；
  - 有界调用树（最多 200 节点）。
- 实时 JVM 采样（JFR backend，无需用户安装 Spark）：
  - `live-backends` 返回宿主声明且已授权的实时 backend 列表；
  - `live-start` 请求宿主对运行中的实例进程启动 JFR 录制（`jcmd JFR.start`，`settings=profile`，时长 15–300 秒，默认 60 秒），会话由宿主管理；同一实例同一时刻仅允许一个进行中的会话；
  - `live-stop` 停止录制并由宿主用 `jfr print --json` 读取 `jdk.ExecutionSample` / `jdk.NativeMethodSample`，归一化为 ECL Profile Evidence schema 1（保留样本、线程、采样元数据与截断标记），写入 ECL 自有目录的会话文件（不写入实例目录）；
  - `live-status` 查询会话状态；
  - `live-analyze` 通过宿主分块读取接口读取归一化证据（每块最多 256 KiB，总上限 16 MiB），校验 SHA-256 后复用现有热点/线程/调用树聚合；不把 JFR CPU 样本冒充 MSPT、Tick 健康或确定性因果结论。
- 只在用户触发时运行，不常驻、不注入游戏进程、不联网；离线导入数据位于 `<实例游戏目录>/.ecl/profiler/profile.json`（可由 Spark 导出转换或 ECL 证据格式写入）。

## 边界与限制

- **Spark 实时桥接未集成**：`spark` backend 仍标记为不可用；当前真实实时采样使用目标实例所用 JDK 的 JFR 工具（要求 Java 11+ 且包含 `jcmd` 与 `jfr` 的完整 JDK），不伪造 Spark 可用性。
- JFR backend 只提供线程 CPU 采样（ExecutionSample / NativeMethodSample），没有 MSPT、Tick、Slow Tick、模组/包级归因；这些仍需结合 Performance Monitor 的游戏侧 telemetry。
- 需要目标实例正在运行且受 Performance Monitor 记录进程；工具缺失、权限不足、采样为空或录制文件缺失时明确失败，不影响游戏进程与基础监控。
- JFR 归一化证据最多保留 5,000 条样本（超过时按等距降采样并在 `sampling.truncated` 标记）、每样本最多 64 帧，总输出上限 16 MiB；会话目录保存在 ECL 数据目录，原始 `.jfr` 仅本地保留供手工排查，不上传。
- 离线输入文件受宿主实例读取上限（512 KiB）、样本数（20,000）与栈深度（128）约束；不保存原始离线 Profile 副本。
- 会话控制仅允许已声明 backend（`jfr`），不接受任意 JVM 参数、任意进程操作或会话间跨扩展访问；撤销能力后后续调用立即被拒绝。

## 依赖与权限

- 必需能力：`ecl.instance.files.read`（读取导入的 Profile 证据文件）。
- 可选能力：`ecl.instance.metadata.read`（列出受管理实例）。
- 可选能力：`ecl.instance.profiler.session`，targets 声明 `jfr`（启动/停止/查询宿主管理的实时采样会话并分块读取归一化证据；未授予时实时采样禁用，离线导入仍可用）。
- 可选依赖：`ecl.performance-monitor`（实时会话依赖其报告的运行中实例进程）。

## 兼容性与发布

- Core API Compatibility：`1.0.0`–`1.0.0`
- 平台：`windows`（已在本机自动化测试中验证；JFR 工具调用通过可替换运行器测试）
- Release Assets：`additions-ecl.performance-profiler-0.1.0`（`ecl.performance-profiler-0.1.0.zip`），已写入签名 `additions/catalog.json`
- License / Data Sources：`GPL-3.0-only`（JFR 为 JDK 自带工具，未捆绑 Spark 或第三方采样器）

## 相关文档

- [ADR 0041](../../adr/0041-minecraft-performance-monitoring-and-profiling-architecture.md)
- [ADR 0033](../../adr/0033-local-minecraft-diagnostic-and-knowledge-engine.md)
- [ADR 0053](../../adr/0053-addition-capability-permission-and-user-consent.md)

## 修订记录

- 2026-11-07：依据现有 ADR 与维护者确认的产品方向建立登记条目；尚无正式发布资产。
- 2026-12-27：完成隔离模块、Profile 证据导入分析与原生页面；状态保持 `In Development`，待发布资产上传。
- 2026-12-27（后续）：落地宿主受控实时 Profiler 会话能力（`ecl.instance.profiler.session`）与真实 JVM 实时采样 JFR backend、归一化证据与分块读取、原生页实时会话控制与自动化测试；Spark 实时桥接仍需游戏侧组件/许可确认，发布资产仍待上传。
- 2026-12-28：发布 `ecl.performance-profiler 0.1.0` 至 GitHub Release `additions-ecl.performance-profiler-0.1.0` 并写入已签名 `additions/catalog.json`；状态更新为 `Available`。
