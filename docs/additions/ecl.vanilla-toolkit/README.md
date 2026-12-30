# Vanilla Toolkit

- Addition ID: `ecl.vanilla-toolkit`
- Type: `Feature`
- Category: Gameplay Tools
- Registry Status: `Available`
- Current Version: `0.1.0`

## 概述

面向 Minecraft 原版规则的查询、计算、模拟与辅助工具集合。

## 功能范围

- 通过 ECL 原生页面和受控 Core API 提供可选领域能力。
- 按需安装和使用，不进入普通启动链。
- 0.1.0 作为首个可安装基础版本，交付隔离运行时模块、版本化数据模板与注册表查询领域代码；完整原生页面与领域工作流将在后续版本继续完善。

## 边界与限制

- 本条目登记的是 ECL 自主提供的能力；第三方产品仅可作为功能参照，不构成默认运行时依赖。
- 扩展运行于独立宿主进程，仅通过受控宿主 API 读写自己的 `additions/data/ecl.vanilla-toolkit/` 数据目录；不直接接触实例、世界、登录凭据或其他扩展数据。
- 独立进程提供故障隔离与 API 边界，但不是操作系统级沙箱；不宣称阻止任意本机代码。
- 任何新增文件写入、外部访问或敏感数据处理都必须延续 Core、安全和用户授权边界。

## 依赖与权限

- 必需依赖：无。
- 可选依赖：无。
- 声明能力：
  - `ecl.additions.self-data.write`（必需，v1.0.0）：在扩展专属数据目录保存初始化标记与用户配置。
  - `ecl.additions.self-data.read`（可选，v1.0.0）：读取扩展自己保存的初始化与查询状态。
- 安装前逐项授权；必需能力未获授权时扩展不能启用或加载；可在设置 → 扩展管理中查看、撤销或重新授予能力。撤销只影响后续调用。

## 兼容性与发布

- Core API Compatibility：1.0.0–1.0.0
- Minecraft / Loader：不依赖特定 Minecraft 版本或 Loader（数据模板当前样例为 1.20.1）
- Platform：Windows
- Release Asset：`ecl.vanilla-toolkit-0.1.0.zip`（23,571 字节，SHA-256 `ead942f4810a91d677e86f42d4c9ffd9401525c72bc8f62ea9b2bbdafb72577e`），由 `additions/catalog.json` 的 RSA-PSS-SHA256 签名（keyId `ecl-additions`）覆盖。
- License：GPL-3.0-only

## 相关文档

- [ADR 0040](../../adr/0040-vanilla-toolkit-addition.md)
- [ADR 0032](../../adr/0032-native-feature-interfaces-and-optional-additions.md)

## 修订记录

- 2026-12-26：发布 0.1.0 正式 Release Asset，补齐 Core API 范围、能力声明、环境兼容性、许可与签名元数据；状态更新为 Available。
- 2026-11-07：依据现有 ADR 与维护者确认的产品方向建立登记条目；尚无正式发布资产。
