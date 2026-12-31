# NBT Explorer

- Addition ID: `ecl.nbt-explorer`
- Type: `Feature`
- Category: World Data
- Registry Status: `Available`
- Current Version: `0.1.0`

## 概述

Minecraft NBT 结构浏览、检索与受控编辑；复用 Native World Engine 的格式解析与安全写入能力。只读浏览/检索、受控编辑隔离模块与原生页面均已实现并发布。

## 功能范围

- `status` 返回模块能力与上限（支持只读浏览与经实例事务的受控编辑）。
- `inspect` 命令经受控 `instance.files.read` 读取实例内 NBT 文件，复用 `ECL.World.Nbt.NbtFile` / `NbtTag` 解析（GZip/Zlib/无压缩）。
- 输出有界扁平节点（最多 2000 节点，默认 500）：路径、名称、类型、值、深度；支持路径/名称/类型/值大小写不敏感检索与截断提示，并在 `input.sha256` 返回读取内容的 SHA-256。
- `edit` 命令在已授予 `ecl.instance.files.write` 时提交一次受控修改（最多 16 项 `set`/`remove` 操作，路径形如 `LevelName`、`Items[0]/Count`、`Stats/Mode`）：
  - 必须提供读取时返回的 `expectedSha256`，文件在读取后发生变化则返回 `nbt_explorer.conflict` 中止；
  - 仅支持标量与字符串类型（Byte/Short/Int/Long/Float/Double/String），不自动创建中间节点、不修改或删除根节点、不追加列表元素；列表元素类型不匹配返回 `nbt_explorer.type_mismatch`；
  - 修改后在内存中按原压缩方式（GZip/Zlib/无压缩）重新序列化，输出超过 512 KiB 上限时拒绝写入；内容无变化时不写入（`unchanged = true`）；
  - 实际写入调用宿主 `instance.files.write`，经实例事务服务（并发锁、快照与恢复边界）完成；响应返回修改前后字节数、压缩方式、`applied` 与新的 SHA-256。
- 通过原生页面选择实例、输入相对路径（例如 `saves/New World/level.dat`）、本地检索节点；当已授予可选写入能力时显示受控编辑面板，必须勾选确认项后才能提交修改，写入成功后自动重新读取文件。

## 边界与限制

- 浏览默认只读；任何写入都必须由用户明确确认、持有可选 `ecl.instance.files.write` 授权并通过 `expectedSha256` 防并发覆盖校验，由宿主实例事务服务执行（并发锁、快照与恢复由实例事务边界负责），模块不直接改写实例文件。
- 隔离文件读取与写入内容上限均为 512 KiB（宿主限制）；解析深度/数组/字符串上限由模块与 NbtReadOptions 共同约束。
- 编辑不自动扩展结构（不创建中间节点、不追加或重排列表、不替换/删除根节点）；不支持 Compound/List/数组类型赋值。
- 损坏/非 NBT 输入返回 `nbt_explorer.invalid_nbt`，不阻塞宿主或其他功能。

## 依赖与权限

- 必需能力：`ecl.instance.files.read`（读取用户选定实例的 NBT 文件）。
- 可选能力：`ecl.instance.files.write`（在用户确认后经实例事务写回 NBT 修改；未授予时仅可浏览与检索，编辑被拒绝）。
- 可选能力：`ecl.instance.metadata.read`（列出受管理实例）。

## 兼容性与发布

- Core API Compatibility：`1.0.0`–`1.0.0`
- Minecraft / Loader：不限定；格式解析复用 Native World Engine 的 NBT 实现
- 平台：`windows`（已在本机自动化测试中验证）
- Release Assets：`additions-ecl.nbt-explorer-0.1.0`（`ecl.nbt-explorer-0.1.0.zip`），已写入签名 `additions/catalog.json`
- License / Data Sources：`GPL-3.0-only`

## 相关文档

- [ADR 0027](../../adr/0027-native-world-engine.md)
- [ADR 0032](../../adr/0032-native-feature-interfaces-and-optional-additions.md)
- [ADR 0042](../../adr/0042-instance-file-explorer-and-crash-report-workflow.md)

## 修订记录

- 2026-11-07：依据现有 ADR 与维护者确认的产品方向建立登记条目；尚无正式发布资产。
- 2026-12-27：完成只读 NBT 浏览/检索隔离模块与原生页面；状态更新为 `In Development`。
- 2026-12-27（后续）：新增经宿主实例事务与哈希防冲突校验的受控编辑 `edit` 命令、可选 `ecl.instance.files.write` 能力声明、原生编辑面板与自动化测试；发布资产仍待上传。
- 2026-12-28：发布 `ecl.nbt-explorer 0.1.0` 至 GitHub Release `additions-ecl.nbt-explorer-0.1.0` 并写入已签名 `additions/catalog.json`；状态更新为 `Available`。
