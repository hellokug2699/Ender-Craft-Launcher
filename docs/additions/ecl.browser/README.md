# ECL Browser

- Addition ID: `ecl.browser`
- Type: `Feature`
- Category: Browser & Web Protection
- Registry Status: `In Development`
- Current Version: 尚未发布

## 概述

ECL Browser 是由 ECL 安装、更新和管理的通用网页浏览器 Addition。它提供正常互联网浏览能力，并以 Chromium 运行时、独立 Browser Host、Profile 隔离、宿主权限控制和本地优先内容保护构建安全边界。

Minecraft 知识获取是重要使用场景，但不是浏览范围限制。浏览器不采用固定 Minecraft 站点白名单作为安全边界。

## 功能范围

- 多标签浏览、地址栏、搜索、导航、书签、历史记录和下载管理。
- 持久化 Profile、临时会话及多个独立 Profile。
- 由宿主管理的站点权限、弹窗、下载和外部协议控制。
- 广告过滤、隐私过滤、烦扰过滤和恶意网站防护。
- 本地拦截解释页面、规则来源说明及用户规则管理。
- 在 ECL 内访问 Minecraft Wiki、模组平台、视频站、社区、文档和其他正常互联网内容。

具体首期范围和验收条件以 [ADR 0074](../../adr/0074-ecl-browser-platform-and-protection-architecture.md) 及后续 Feature Spec 为准。

## 架构边界

- Browser 是独立 Feature Addition，不是 ECL Core 的原生浏览器基础设施。
- 浏览器外壳、入口和未安装提示由 ECL 原生 UI 提供；Browser Addition 提供可选浏览执行能力。
- Browser Host 与 ECL 主 UI 分离；网页 Renderer 不得直接获得 ECL IPC 或任意宿主能力。
- Chromium Runtime 必须保留适用的操作系统沙箱（要求 M138+，支持本机 WebView2 / Edge / Chrome 自动探测）；不得以关闭 Sandbox 作为兼容性绕过。
- 广告/隐私/烦扰过滤与恶意威胁情报必须区分；广告命中不等于网站恶意。
- 网络过滤优先在本地执行；不默认将完整 URL、查询参数、页面内容、Cookie 或浏览历史发送给远程服务。
- 在线 Threat Intelligence 是可选增强，不应成为基本浏览能力的前置条件。
- 不默认使用远程代理或 HTTPS 中间人解密。

## 依赖与权限

- Addition 依赖：当前没有声明其他 Addition 依赖。
- Core 宿主要求：ECL 提供受控 Addition Runtime 与版本化宿主能力接口（Core API `1.0.0`）。
- Capability / Permission：已在 `manifest.json` 中按 ADR 0053 声明所需能力；网络请求、下载写入、站点权限、外部协议和 Profile 数据访问受宿主授权与运行时策略约束。
- 本登记不授予任何权限，也不代表相关宿主 API 已实现。
- Threat Intelligence Provider 不作为必需 Addition 依赖；未来若威胁情报数据具备独立分发和生命周期，再评估是否登记 Data Addition。

## 兼容性与发布

- Core API Compatibility：`1.0.0`–`1.0.0`（已在 `manifest.json` 定义）
- Chromium Runtime / Windows Sandbox：Chromium M138+ 与强制沙箱策略（已实现 `runtime.probe` / `runtime.check` 校验）
- Release Assets：暂无（待发布资产上传与目录签名后升为 `Available`）
- License / Data Sources：`GPL-3.0-only`（已在 `manifest.json` 审查登记；支持用户按来源与许可元数据导入 EasyList 兼容过滤列表）

## 相关文档

- [ADR 0074：ECL Browser Platform and Protection Architecture](../../adr/0074-ecl-browser-platform-and-protection-architecture.md)
- [ADR 0032：原生功能入口与按需 Additions 扩展体系](../../adr/0032-native-feature-interfaces-and-optional-additions.md)
- [ADR 0053：Additions 能力权限模型与用户授权流程](../../adr/0053-addition-capability-permission-and-user-consent.md)
- [ADR 0054：Addition 注册表、清单与生命周期治理](../../adr/0054-addition-registry-and-manifest-governance.md)
- [ADR 0043：Minecraft 威胁防护与安全分析架构](../../adr/0043-minecraft-threat-protection-and-security-analysis.md)

## 修订记录

- 2026-11-26：建立 Proposed 登记。明确通用浏览器 Addition 定位；运行时、权限、兼容性和发布资产均未定案或验证。
- 2026-12-30：ECL 0.9.4 完成扩展源码（多标签前进/后退、书签与阅读列表、EasyList 规则列表导入、跨平台 Chromium M138+ 探测、下载暂存安全导出）、工具中心原生页面、Manifest 校验与端到端测试；ADR 0074 升为 `Accepted` / `Implemented`，Registry 状态保持 `In Development`，待正式发布资产上传与目录签名后升为 `Available`。
