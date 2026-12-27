# Network Diagnostics

- Addition ID: `ecl.network-diagnostics`
- Type: `Feature`
- Category: Connectivity
- Registry Status: `In Development`
- Current Version: 尚未发布

## 概述

本地优先的网络连通性、DNS、TCP、TLS、HTTP 与延迟诊断工具。隔离模块、宿主 HTTPS 网关探测、本地历史与原生页面已实现，尚未上传 Release Asset。

## 功能范围

- `targets` 返回固定维护的 6 个 Minecraft 生态 HTTPS 来源（Mojang 元数据、Modrinth、CurseForge、Minecraft Wiki、MC 百科、GitHub API）。
- `probe` 经宿主受控 HTTPS 网关并发发送轻量 `HEAD` 请求，测量延迟与 HTTP 状态码，明确区分“到达应用层（含 403 等拒绝响应）”与网络失败/超时。
- 结果标注网络路径为宿主 HTTPS 网关（沿用 ECL 当前代理配置）；不附加 Authorization 等凭据头，不下载测试文件、不主动测速、不持续轮询。
- `history` / `clear-history` 将最近 20 次运行保存在扩展自有数据目录（`self-data`），用户可查看与清除。
- 原生页在获得用户点击的一次探测后，还会调用 Core 原生 `INetworkDiagnosticsService` 执行一次直连分阶段探测，单独展示 DNS/TCP/TLS（及 HTTP）阶段耗时与路径标注（直连/代理），与上方经宿主 HTTPS 网关的结果分开呈现，不混淆来源，也不把原生结果伪装成 Addition 自身经网关测得的数据。

## 边界与限制

- 隔离模块自身不独立执行 DNS/TCP/TLS 探测；模块 `probe` 中这些阶段明确标记为 `notApplicable`（由宿主网关执行 HTTPS 请求）。原生页面另行展示的 Core 直连分阶段结果来自宿主原生网络诊断服务，并在界面单独标注来源与路径；两条路径（网关/代理 vs 直连）结果不得互相替代。
- 结果只描述当前设备经当前路径到特定目标的一次访问情况，不代表整体互联网质量评分。
- 诊断结果默认本地保存，不上传到 ECL 或第三方分析服务；目标服务仍会收到正常连接元数据。

## 依赖与权限

- 必需能力：`ecl.network.http.request`（目标来源限定为上述 6 个 HTTPS 来源）。
- 可选能力：`ecl.additions.self-data.read` / `.write`（本地诊断历史；未授权时探测仍可用但不保存历史）。

## 兼容性与发布

- Core API Compatibility：`1.0.0`–`1.0.0`
- 平台：`windows`（已在本机自动化测试中验证）
- Release Assets：暂无；本地打包产物与待发布说明见 `docs/result/phase1-priority-6-9-additions-20261227.md`
- License / Data Sources：`GPL-3.0-only`

## 相关文档

- [ADR 0044](../../adr/0044-local-first-network-diagnostics-and-data-sovereignty.md)
- [ADR 0032](../../adr/0032-native-feature-interfaces-and-optional-additions.md)

## 修订记录

- 2026-11-07：依据现有 ADR 与维护者确认的产品方向建立登记条目；尚无正式发布资产。
- 2026-12-27：完成隔离模块、宿主网关探测、本地历史与原生页面；状态保持 `In Development`，待发布资产上传。
- 2026-12-27（后续）：原生页新增 Core 原生分阶段探测（DNS/TCP/TLS 直连）展示并与网关探测结果分开标注；补充自动化页面测试。
