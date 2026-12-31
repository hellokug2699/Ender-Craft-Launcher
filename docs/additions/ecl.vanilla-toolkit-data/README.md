# Vanilla Toolkit Data

- Addition ID: `ecl.vanilla-toolkit-data`
- Type: `Data`
- Category: Gameplay Data
- Registry Status: `Available`
- Current Version: `1.0.0`

## 概述

供 Vanilla Toolkit 使用的 Minecraft 原版版本化结构化数据包，与工具实现分离并可独立更新。当前数据骨架与 1.20.1 注册表数据已实现，并通过 GitHub Release 与签名目录发布。

## 功能范围

- 按 Minecraft 版本与数据域组织版本化数据，并通过 `manifest.json` 声明数据域、大小与 SHA-256。
- `1.20.1` 注册表数据域包含 30 条已核对的原版标识符（方块、物品、群系、实体），附带中英文名称、别名、来源与 `verified` 质量标注。
- 数据包由 `VanillaDataPackLoader` 校验路径、大小、哈希与 schema；由受控数据读取入口 `AdditionDataStore` 在安装后按清单逐文件复核。
- 数据文件位于 `additions/vanilla-toolkit-data/data/`；打包脚本生成无入口程序集的数据扩展包，不执行任何代码。

## 边界与限制

- 仅包含事实性标识符与名称，不包含 Minecraft 游戏资产、纹理、模型或未经授权再分发的 Wiki 文本。
- 仅覆盖 Minecraft 1.20.1 与当前公开的 `registry` 数据域；版本不匹配时工具拒绝查询，不会静默回退到其他版本。
- 数据质量标注为 `verified` 表示标识符与英文名称已对照本地 1.20.1 客户端语言/注册表核对；中文名称为通行译名。
- 未发布前不代表可下载或可安装；`additions/catalog.json` 中尚无可验证的发布资产。

## 依赖与权限

- 本条目为纯数据扩展，不声明任何宿主能力（`capabilitiesPermissions.status = defined`，能力清单为空），不执行代码。
- 消费方通过受控数据接口读取；未来如需作为 Vanilla Toolkit 必需依赖，将在发布前同步更新双方 Manifest 与目录。

## 兼容性与发布

- Core API Compatibility：`1.0.0`–`1.0.0`
- Data Schema：版本 1（`additions/vanilla-toolkit/data-template/schemas/data-pack.schema.json` 约定）
- Minecraft 版本：`1.20.1`
- 平台：`windows`
- Release Assets：`additions-ecl.vanilla-toolkit-data-1.0.0`（`ecl.vanilla-toolkit-data-1.0.0.zip`），已写入签名 `additions/catalog.json`
- License / Data Sources：`GPL-3.0-only`；数据来源与许可记录在数据包 `manifest.json` 与本 Manifest 中

## 相关文档

- [ADR 0040](../../adr/0040-vanilla-toolkit-addition.md)
- [ADR 0032](../../adr/0032-native-feature-interfaces-and-optional-additions.md)

## 修订记录

- 2026-11-07：依据现有 ADR 与维护者确认的产品方向建立登记条目；尚无正式发布资产。
- 2026-12-26：完成 1.20.1 注册表数据包与数据扩展受控读取链路；状态更新为 `In Development`，仍待发布资产上传与签名目录登记。
- 2026-12-28：发布 `ecl.vanilla-toolkit-data 1.0.0` 至 GitHub Release `additions-ecl.vanilla-toolkit-data-1.0.0` 并写入已签名 `additions/catalog.json`；状态更新为 `Available`。
