# NBT Explorer

- Addition ID: `ecl.nbt-explorer`
- Type: `Feature`
- Category: World Data
- Registry Status: `In Development`
- Current Version: 尚未发布

## 概述

Minecraft NBT 结构浏览、检索与受控编辑；复用 Native World Engine 的格式解析与安全写入能力。当前只读浏览/检索隔离模块与原生页面已实现，受控编辑与发布资产尚未完成。

## 功能范围

- `inspect` 命令经受控 `instance.files.read` 读取实例内 NBT 文件，复用 `ECL.World.Nbt.NbtFile` / `NbtTag` 解析（GZip/Zlib/无压缩）。
- 输出有界扁平节点（最多 2000 节点，默认 500）：路径、名称、类型、值、深度；支持路径/名称/类型/值大小写不敏感检索与截断提示。
- 通过原生页面选择实例、输入相对路径（例如 `saves/New World/level.dat`）并本地检索结果。

## 边界与限制

- 只读：当前版本不写入实例文件；受控编辑必须经 Instance Engine 事务/快照边界，尚未开放。
- 隔离文件读取上限 512 KiB（宿主限制）；解析深度/数组/字符串上限由模块与 NbtReadOptions 共同约束。
- 损坏/非 NBT 输入返回 `nbt_explorer.invalid_nbt`，不阻塞宿主或其他功能。

## 依赖与权限

- 必需能力：`ecl.instance.files.read`（读取用户选定实例的 NBT 文件）。
- 可选能力：`ecl.instance.metadata.read`（列出受管理实例）。

## 兼容性与发布

- Core API Compatibility：`1.0.0`–`1.0.0`
- Minecraft / Loader：不限定；格式解析复用 Native World Engine 的 NBT 实现
- 平台：`windows`（已在本机自动化测试中验证）
- Release Assets：暂无；本地打包产物与待发布说明见 `docs/result/phase1-priority-6-9-additions-20261227.md`
- License / Data Sources：`GPL-3.0-only`

## 相关文档

- [ADR 0027](../../adr/0027-native-world-engine.md)
- [ADR 0032](../../adr/0032-native-feature-interfaces-and-optional-additions.md)
- [ADR 0042](../../adr/0042-instance-file-explorer-and-crash-report-workflow.md)

## 修订记录

- 2026-11-07：依据现有 ADR 与维护者确认的产品方向建立登记条目；尚无正式发布资产。
- 2026-12-27：完成只读 NBT 浏览/检索隔离模块与原生页面；状态更新为 `In Development`，受控写入与发布资产待后续阶段。
