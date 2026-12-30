# GitHub Project Center

- Addition ID: `ecl.github-project-center`
- Type: `Feature`
- Category: Project Collaboration
- Registry Status: `Available`
- Current Version: `0.1.0`

## 概述

在 ECL 原生 UI 中查看指定项目仓库的 Releases、Issues、Pull Requests、Discussions 等协作信息，并提供受控反馈能力。匿名只读隔离模块、GitHub App 用户授权、宿主代执行写入与原生页面均已实现并发布（真实 GitHub 网络与授权联调尚未进行，见边界与限制）。

## 功能范围

- 固定仓库 `hellokug2699/Ender-Craft-Launcher`；公开读取经宿主受控 HTTPS 网关发往 `https://api.github.com` 并再次核对目标仓库路径边界；授权读取/写入由宿主 GitHub 网关使用受保护令牌执行，令牌不返回给扩展或 UI。
- 匿名只读命令：`status`、`releases`、`issues`（按 `open`/`closed`/`all`）、`pulls`（按 `open`/`closed`/`all`，只读 Pull Request 摘要、草稿与合并状态）、`comments`、`resolve`。
- 授权命令：`account`（当前授权账户摘要）、`discussions`（固定仓库公开 Discussions 只读）、`create-issue`、`create-comment`、`update-issue`（编辑标题/正文）、`close-issue`；写入需同时通过宿主能力授权、UI 明确勾选确认、宿主对象级权限校验与 GitHub 服务端授权。
- 返回结构化的 Release/Issue/评论/Discussion 摘要（正文有界预览），不渲染或执行远程 HTML/脚本，不加载远程图片。
- `resolve` 复用 `GitHubRepositoryPolicy`，将固定仓库内 GitHub 引用解析为原生路由（如 `github://repository/issues/42`），拒绝其他仓库或外部链接。
- GitHub App 用户授权采用设备流程（Device Flow），默认 Client ID 为 `Iv23liNYkfytw9kJmxuR`（公开标识符，非密钥）；访问令牌与刷新令牌由宿主写入 Windows DPAPI（CurrentUser）保护的 `config/github-app-credentials.dat`，访问令牌临近过期时使用刷新令牌续期；用户可在页面断开并清除凭据。
- 原生页面支持加载 Releases/Issues/Pull Requests、解析仓库引用、连接/断开 GitHub、加载 Discussions、创建 Issue、评论 Issue、编辑或关闭自己有权操作的 Issue。

## 边界与限制

- 写入对象限制为固定仓库的普通 Issue：仅作者本人或仓库维护者（`OWNER`/`MEMBER`/`COLLABORATOR`）可编辑或关闭，且以 GitHub 服务端实际授权为准；Pull Request 不在此界面编辑；第一阶段不提供重新打开 Issue、编辑/删除评论、删除 Issue。
- Discussions 仅只读，不创建、回复、编辑或删除；不提供任意 REST/GraphQL 请求接口。
- 速率限制（403/429）与 401 以稳定错误码呈现，不静默降级为“空列表”；授权失效时需重新连接 GitHub。
- 宿主在 Windows 之外的平台不支持 DPAPI 凭据存储，页面会如实显示授权不可用；公开匿名读取仍可用。
- 真实 GitHub 设备流授权、令牌刷新与写入操作尚未进行在线端到端验证（测试使用受控 HTTP / GitHub API 替身），且 GitHub App 需在其设置中启用 Device Flow。

## 依赖与权限

- 必需能力：`ecl.network.http.request`（目标来源仅 `https://api.github.com`，匿名公开读取）。
- 可选能力：`ecl.github.authorized.read`（宿主使用受保护令牌执行账户摘要与 Discussions 只读）。
- 可选能力：`ecl.github.authorized.write`（宿主使用受保护令牌创建 Issue/评论、编辑或关闭用户有权操作的 Issue）。
- 可选能力未授予时对应命令由宿主拒绝，匿名读取不受影响；令牌永远不通过能力返回给扩展。

## 兼容性与发布

- Core API Compatibility：`1.0.0`–`1.0.0`
- 平台：`windows`（已在本机自动化测试中验证）
- Release Assets：`additions-ecl.github-project-center-0.1.0`（`ecl.github-project-center-0.1.0.zip`），已写入签名 `additions/catalog.json`
- License / Data Sources：`GPL-3.0-only`

## 相关文档

- [ADR 0049](../../adr/0049-native-github-integration-and-repository-bounded-navigation.md)
- [ADR 0032](../../adr/0032-native-feature-interfaces-and-optional-additions.md)

## 修订记录

- 2026-11-07：依据现有 ADR 与维护者确认的产品方向建立登记条目；尚无正式发布资产。
- 2026-12-27：完成匿名只读隔离模块、仓库引用解析与原生页面；状态保持 `In Development`，写入授权与发布资产待后续阶段。
- 2026-12-27（后续）：新增只读 `pulls` 命令与页面入口（状态筛选、草稿/合并标注）；GitHub App 授权、写入与 Discussions 仍需后续授权设计。
- 2026-12-28：新增 GitHub App 设备流授权与 DPAPI 保护令牌存储/刷新、宿主 GitHub 网关与 `ecl.github.authorized.read` / `.write` 能力、Discussions 读取与 Issue 创建/评论/编辑/关闭命令及原生 UI 表单；发布 `0.1.0` 至 `additions-ecl.github-project-center-0.1.0` 并写入签名目录，状态更新为 `Available`。
