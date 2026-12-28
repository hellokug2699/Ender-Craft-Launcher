# Minecraft Diagnostic Engine

- Addition ID: `ecl.diagnostic-engine`
- Type: `Feature`
- Category: Diagnostics
- Registry Status: `Available`
- Current Version: 0.1.0

## 概述

本地 Minecraft 诊断引擎，负责日志与崩溃报告解析、环境关联、证据组织、规则执行和诊断报告，包括 Crash Analysis 工作流。隔离运行时模块已实现并通过 GitHub Release 与签名目录发布。

## 功能范围

- 在独立宿主进程中运行 `ECL.DiagnosticEngine`，通过 `analyze` 命令分析日志、崩溃报告、结构化事实与环境上下文。
- 支持调用方传入文本，或经宿主 `instance.files.read` 能力读取受管理实例中的 `logs/latest.log`、`crash-reports/*` 等文件。
- 复用 `ECL.Diagnostics` 的 `LatestLogParser`、`CrashReportParser`、`DiagnosticEngine` 与 `KnowledgeBaseLoader` 领域实现；输出带证据链、规则版本、知识库版本、置信度与建议的结构化诊断报告。
- `inspect-knowledge` 命令可校验调用方传入的知识库 JSON（例如从 `ecl.diagnostic-knowledge-base` 数据扩展读取的内容）。
- 调用方未传入 `knowledgeBaseJson` 时，若已授予可选能力 `ecl.additions.data.read`（targets 声明 `ecl.diagnostic-knowledge-base`），模块可经宿主受控 API 读取该已安装且启用的 Data Addition 的 `data/knowledge.json`（由宿主按安装清单逐文件校验大小与 SHA-256）；未授权、未安装或被禁用时不绕过宿主，分析仍完成并给出明确警告。

## 边界与限制

- 模块只使用宿主受控 API；不直接扫描文件系统、不读取未授权路径、不发起网络请求、不上传日志或诊断报告。
- 诊断输入上限与实例读取上限受宿主 IPC/资源上限约束；超限输入返回明确错误。
- 仅凭异常类行、最后一个模组或日志末尾位置不会得出确定性根因；知识库缺失时只完成解析并给出明确警告。
- 隔离运行时提供进程故障隔离与 API 调用边界，不是操作系统级沙箱。

## 依赖与权限

- 必需能力：`ecl.instance.files.read`（读取用户选定实例的日志与崩溃报告以执行本地诊断）。
- 可选能力：`ecl.instance.metadata.read`（列出受管理实例以选择诊断目标）。
- 可选能力：`ecl.additions.data.read`，targets 仅声明 `ecl.diagnostic-knowledge-base`（经宿主受控读取已安装知识库数据文件；未授予时可由调用方显式传入知识库 JSON，或仅执行无规则分析）。
- 可选依赖：`ecl.diagnostic-knowledge-base`；未安装知识库时基础解析仍可用，但不输出规则结论。

## 兼容性与发布

- Core API Compatibility：`1.0.0`–`1.0.0`
- Minecraft / Loader / Platform Compatibility：不限定 Minecraft/Loader 版本；平台 `windows`（已在本机自动化测试中验证）
- Release Assets：`additions-ecl.diagnostic-engine-0.1.0`（`ecl.diagnostic-engine-0.1.0.zip`），已写入签名 `additions/catalog.json`
- License / Data Sources：`GPL-3.0-only`

## 相关文档

- [ADR 0033](../../adr/0033-local-minecraft-diagnostic-and-knowledge-engine.md)
- [ADR 0030](../../adr/0030-world-diagnostics-and-chunk-fault-workflow.md)
- [ADR 0041](../../adr/0041-minecraft-performance-monitoring-and-profiling-architecture.md)

## 修订记录

- 2026-11-07：依据现有 ADR 与维护者确认的产品方向建立登记条目；尚无正式发布资产。
- 2026-12-26：完成隔离运行时模块、能力声明、命令契约与自动化测试；状态保持 `In Development`，待发布资产上传。
- 2026-12-27：新增可选 `ecl.additions.data.read` 能力与宿主受控数据读取，可在未传入知识库 JSON 时自行加载已授权的 `ecl.diagnostic-knowledge-base` 数据；补充未授权、禁用与缺失知识库的警告测试。
- 2026-12-28：发布 `ecl.diagnostic-engine 0.1.0` 至 GitHub Release `additions-ecl.diagnostic-engine-0.1.0` 并写入已签名 `additions/catalog.json`；状态更新为 `Available`。
