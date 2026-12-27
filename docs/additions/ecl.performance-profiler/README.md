# Performance Profiler

- Addition ID: `ecl.performance-profiler`
- Type: `Feature`
- Category: Performance
- Registry Status: `In Development`
- Current Version: 尚未发布

## 概述

按需启动的高级 Minecraft 性能分析能力，通过可替换 Profiler backend 捕获采样、Tick、线程与调用树证据。当前隔离模块与本地 Profile 证据导入分析已实现，尚未上传 Release Asset。

## 功能范围

- `status` 命令返回可替换 backend 列表与资源上限，并如实声明 Spark 实时 backend 当前不可用。
- `analyze` 命令经受控 `instance.files.read` 读取实例内 ECL Profile Evidence JSON（schema 1），校验样本数量、栈深度与数值范围，聚合：
  - MSPT 平均/最小/最大；
  - 热点方法（总占比/自身占比）；
  - 线程分布与各线程首要帧；
  - 有界调用树（最多 200 节点）。
- 只在用户触发时运行，不常驻、不注入游戏进程、不联网；不把导入证据表述为实时健康或确定因果结论。
- 数据位于 `<实例游戏目录>/.ecl/profiler/profile.json`（可由 Spark 导出转换或 ECL 证据格式写入）。

## 边界与限制

- 当前未捆绑真实 Spark 实时采样 backend；`status` 返回 `available = false`，不伪造采样。
- 输入文件受宿主实例读取上限（512 KiB）、样本数（20,000）与栈深度（128）约束。
- 不保存原始 Profile 副本；分析结果仅在本次命令返回中呈现。

## 依赖与权限

- 必需能力：`ecl.instance.files.read`（读取导入的 Profile 证据文件）。
- 可选能力：`ecl.instance.metadata.read`（列出受管理实例）。
- 可选依赖：`ecl.performance-monitor`。

## 兼容性与发布

- Core API Compatibility：`1.0.0`–`1.0.0`
- 平台：`windows`（已在本机自动化测试中验证）
- Release Assets：暂无；本地打包产物与待发布说明见 `docs/result/phase1-priority-6-9-additions-20261227.md`
- License / Data Sources：`GPL-3.0-only`

## 相关文档

- [ADR 0041](../../adr/0041-minecraft-performance-monitoring-and-profiling-architecture.md)
- [ADR 0033](../../adr/0033-local-minecraft-diagnostic-and-knowledge-engine.md)

## 修订记录

- 2026-11-07：依据现有 ADR 与维护者确认的产品方向建立登记条目；尚无正式发布资产。
- 2026-12-27：完成隔离模块、Profile 证据导入分析与原生页面；状态保持 `In Development`，待发布资产上传。
