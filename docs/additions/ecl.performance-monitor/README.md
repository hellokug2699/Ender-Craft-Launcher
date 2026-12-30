# Performance Monitor

- Addition ID: `ecl.performance-monitor`
- Type: `Feature`
- Category: Performance
- Registry Status: `Available`
- Current Version: `0.1.0`

## 概述

低开销、持续运行的 Minecraft 性能健康监控，记录进程、系统资源及可可靠获取的游戏侧指标。隔离运行时模块、状态机与游戏侧 Tick 遥测链路已实现并发布。

## 功能范围

- 在独立宿主进程中运行 `ECL.PerformanceMonitor`，复用 `HangDetector` 状态机区分启动/加载、正常运行、性能退化、短暂 Stall、疑似 Hang 与进程退出。
- `assess` 命令接收按时间排序的性能观测（进程存活、CPU/内存、Tick、MSPT、TPS、窗口响应性），返回逐条评估、最终阶段与注意事项。
- `telemetry` 命令经受控 `instance.files.read` 能力读取实例内 `.ecl/telemetry/tick.jsonl`，仅评估已记录的游戏侧 Tick 观测窗口。
- 缺失指标保持 `null`/不可用，不伪造 TPS、MSPT 或把“进程仍存在”当作健康。
- 原生页提供“采集 5 秒游戏 Tick（JFR）”：宿主对运行中实例启动一次短时 JFR 录制，启用 Minecraft 内置 `minecraft.ServerTickTime` 周期事件（每 1 秒的真实平均 Tick 耗时），将 MSPT 与基于 MSPT 估算的 TPS 追加到实例 `.ecl/telemetry/tick.jsonl`；无需安装 Spark 或 Mod、不注入字节码、不修改游戏文件；采集需要 ECL 启动并监控的实例与包含 `jcmd`/`jfr` 的完整 JDK（Java 11+）。

## 边界与限制

- 游戏侧 telemetry 为可选数据源；未提供或文件不可读时返回明确错误，不猜测数值。JFR Tick 采集依赖 Minecraft 版本内置的 `minecraft.ServerTickTime` 事件（1.20.1 已核对存在），版本不提供该事件或实例未进入世界时明确失败，不伪造 MSPT/TPS。
- telemetry 评估不包含进程/CPU/内存指标，结论仅覆盖采样窗口；基础监控不依赖第三方 profiler 或网络。
- 模块只通过宿主受控 API 访问自身数据目录与已授权实例文件；不发起网络请求，不上传性能样本或诊断数据。
- 隔离运行时提供进程故障隔离与 API 调用边界，不是操作系统级沙箱。

## 依赖与权限

- 必需能力：`ecl.additions.self-data.write`（在扩展专属数据目录保存初始化与监控状态）。
- 可选能力：`ecl.additions.self-data.read`、`ecl.instance.files.read`（读取 `.ecl/telemetry/tick.jsonl`）、`ecl.instance.metadata.read`（列出受管理实例）。

## 兼容性与发布

- Core API Compatibility：`1.0.0`–`1.0.0`
- Minecraft / Loader / Platform Compatibility：不限定 Minecraft/Loader 版本；平台 `windows`（已在本机自动化测试中验证）
- Release Assets：`additions-ecl.performance-monitor-0.1.0`（`ecl.performance-monitor-0.1.0.zip`），已写入签名 `additions/catalog.json`
- License / Data Sources：`GPL-3.0-only`

## 相关文档

- [ADR 0041](../../adr/0041-minecraft-performance-monitoring-and-profiling-architecture.md)
- [ADR 0033](../../adr/0033-local-minecraft-diagnostic-and-knowledge-engine.md)

## 修订记录

- 2026-11-07：依据现有 ADR 与维护者确认的产品方向建立登记条目；尚无正式发布资产。
- 2026-12-26：完成隔离运行时模块、能力声明、命令契约与状态机/telemetry 自动化测试；状态保持 `In Development`，待发布资产上传。
- 2026-12-28：发布 `ecl.performance-monitor 0.1.0` 至 GitHub Release `additions-ecl.performance-monitor-0.1.0` 并写入已签名 `additions/catalog.json`；状态更新为 `Available`。
