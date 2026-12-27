# GitHub Project Center

- Addition ID: `ecl.github-project-center`
- Type: `Feature`
- Category: Project Collaboration
- Registry Status: `In Development`
- Current Version: 尚未发布

## 概述

在 ECL 原生 UI 中查看指定项目仓库的 Releases、Issues、Pull Requests、Discussions 等协作信息，并提供受控反馈能力。当前匿名只读隔离模块、仓库引用解析与原生页面已实现，尚未上传 Release Asset。

## 功能范围

- 固定仓库 `hellokug2699/Ender-Craft-Launcher`；所有 API 请求经宿主受控 HTTPS 网关发往 `https://api.github.com` 并再次核对目标仓库路径边界。
- 命令：`status`、`releases`、`issues`（按 `open`/`closed`/`all`）、`pulls`（按 `open`/`closed`/`all`，只读 Pull Request 摘要、草稿与合并状态）、`comments`、`resolve`。
- 返回结构化的 Release/Issue/评论摘要（正文有界预览），不渲染或执行远程 HTML/脚本，不加载远程图片。
- `resolve` 复用 `GitHubRepositoryPolicy`，将固定仓库内 GitHub 引用解析为原生路由（如 `github://repository/issues/42`），拒绝其他仓库或外部链接。
- 原生页面支持加载 Releases/Issues/Pull Requests、查看摘要与解析仓库引用。

## 边界与限制

- 当前仅匿名公开只读：Addition 不持有用户令牌，不执行创建 Issue/评论、编辑、关闭等写入操作；GitHub App 授权与安全令牌存储仍属后续阶段。
- 响应大小、正文预览、跨仓库请求由宿主网关与仓库策略共同约束；GitHub 返回内容一律作为不可信输入处理。
- 速率限制（403/429）与 401 以稳定错误码呈现，不静默降级为“空列表”。

## 依赖与权限

- 必需能力：`ecl.network.http.request`（目标来源仅 `https://api.github.com`）。

## 兼容性与发布

- Core API Compatibility：`1.0.0`–`1.0.0`
- 平台：`windows`（已在本机自动化测试中验证）
- Release Assets：暂无；本地打包产物与待发布说明见 `docs/result/phase1-priority-6-9-additions-20261227.md`
- License / Data Sources：`GPL-3.0-only`

## 相关文档

- [ADR 0049](../../adr/0049-native-github-integration-and-repository-bounded-navigation.md)
- [ADR 0032](../../adr/0032-native-feature-interfaces-and-optional-additions.md)

## 修订记录

- 2026-11-07：依据现有 ADR 与维护者确认的产品方向建立登记条目；尚无正式发布资产。
- 2026-12-27：完成匿名只读隔离模块、仓库引用解析与原生页面；状态保持 `In Development`，写入授权与发布资产待后续阶段。
- 2026-12-27（后续）：新增只读 `pulls` 命令与页面入口（状态筛选、草稿/合并标注）；GitHub App 授权、写入与 Discussions 仍需后续授权设计。
