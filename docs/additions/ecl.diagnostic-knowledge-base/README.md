# Diagnostic Knowledge Base

- Addition ID: `ecl.diagnostic-knowledge-base`
- Type: `Data`
- Category: Diagnostics Data
- Registry Status: `Available`
- Current Version: `1.0.0`

## 概述

可独立版本化和更新的 Minecraft 诊断知识、故障模式、兼容信息与经过审核的解决方案数据。当前知识库数据包与 7 条基线规则已实现并通过 GitHub Release 与签名目录发布。

## 功能范围

- 版本化知识库 JSON（Schema 版本 1、`knowledgeVersion = 1.0.0`），包含来源、规则、允许的严重度/置信度、建议操作、解释与停用标记。
- 基线规则覆盖 Java 类版本不兼容、JVM 内存不足、Mixin 应用失败、模组缺失依赖、Loader 不兼容组合、图形/OpenGL 问题与世界区域读取异常。
- 由 `KnowledgeBaseLoader` 校验 schema、必填字段、规则 ID 唯一性与全部正则；由 `ecl.diagnostic-engine` 或 Core 诊断编排消费。
- 数据文件位于 `additions/diagnostic-knowledge-base/data/knowledge.json`；打包为无入口程序集的数据扩展。

## 边界与限制

- 规则结论区分直接证据、高度疑似与无法确定；不把单条错误行或最后异常类包装成确定根因。
- 规则来源为维护者依据常见 Java/Minecraft 错误消息整理的原创基线，不复制第三方 Wiki 文本或社区未核实报告。
- 规则可通过 `disabled` 停用/撤回；更新知识库版本不修改既有历史诊断报告记录的知识库版本。
- 未发布前不可下载或安装；无发布资产时不在官方目录中声明。

## 依赖与权限

- 纯数据扩展，不声明任何宿主能力，不执行代码。
- 由诊断引擎或 Core 受控数据接口读取；与 `ecl.diagnostic-engine` 解耦，可独立更新。

## 兼容性与发布

- Core API Compatibility：`1.0.0`–`1.0.0`
- Data Schema：版本 1（知识库 JSON `schemaVersion = 1`）
- 平台：`windows`
- Release Assets：`additions-ecl.diagnostic-knowledge-base-1.0.0`（`ecl.diagnostic-knowledge-base-1.0.0.zip`），已写入签名 `additions/catalog.json`
- License / Data Sources：`GPL-3.0-only`；来源记录在 Manifest 与知识库 `sources`

## 相关文档

- [ADR 0033](../../adr/0033-local-minecraft-diagnostic-and-knowledge-engine.md)
- [ADR 0032](../../adr/0032-native-feature-interfaces-and-optional-additions.md)

## 修订记录

- 2026-11-07：依据现有 ADR 与维护者确认的产品方向建立登记条目；尚无正式发布资产。
- 2026-12-26：完成 1.0.0 诊断知识库数据包与加载/规则命中测试；状态更新为 `In Development`，待发布资产上传。
- 2026-12-28：发布 `ecl.diagnostic-knowledge-base 1.0.0` 至 GitHub Release `additions-ecl.diagnostic-knowledge-base-1.0.0` 并写入已签名 `additions/catalog.json`；状态更新为 `Available`。
