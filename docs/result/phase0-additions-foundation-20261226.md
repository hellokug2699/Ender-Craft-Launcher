# 阶段 0：Additions 前置基础与首个签名发布

- 日期：2026-12-26
- 依据：私有仓库 `local/develop.md` §6 阶段 0、ADR 0053 / 0054 / 0055
- 范围：最小授权闭环、Manifest Schema 与一致性校验、隔离运行时基础、首个真实签名目录条目与 Release Asset

## 交付内容

### ADR 0053：最小能力授权闭环

- 宿主能力目录（`AdditionCapabilityCatalog`）覆盖四层受控能力：
  - 自有数据：`ecl.additions.self-data.read` / `.write`
  - 网络：`ecl.network.http.request`（声明并绑定 HTTPS 来源白名单，禁止凭据头，不自动跟随跳转，请求/响应限额）
  - 实例：`ecl.instance.metadata.read`、`ecl.instance.files.read`、`ecl.instance.files.write`（路径经实例引擎规范化，写入必须通过实例事务服务）
  - 凭据：`ecl.auth.proxy.request`（仅 Core 白名单脱敏代理操作，不暴露任何登录令牌/Refresh Token/Client Token；原始凭据读取能力不存在）
- Catalog 与包内 `addition.json` 均声明能力及网络目标来源；安装器校验包与目录声明（含 targets）一致，规划器/校验器拒绝未知能力、缺失或非法目标来源。
- 安装前授权弹窗（`AdditionConsentDialogViewModel`）逐项展示扩展身份、发布者签名密钥、验证结果、依赖、影响与能力范围：
  - 必需能力固定勾选，可选能力默认不勾选；
  - 主按钮需完整显示 5 秒阅读缓冲后才可点击，倒计时结束不自动授权；
  - 弹窗隐藏暂停计时，权限清单变化/重置时重新计时；拒绝或关闭立即取消且不产生安装副作用。
- 授权记录（`additions/grants.json`）绑定 Addition ID、发布者密钥 ID、版本、权限清单摘要、能力 ID/版本/范围与授权时间；无能力扩展也记录完整授权确认。
- 权限查看与撤销/重新授权 UI；撤销后后续隔离宿主请求立即由父进程 Broker 拒绝。
- 隔离运行时激活前检查必需能力；缺失必需授权时拒绝加载。
- 受控网关：`HostManagedNetworkGateway`（复用既有下载代理配置、禁止跳转/限制响应大小）、`HostManagedInstanceGateway`（复用实例文件访问与实例事务）、`HostManagedCredentialGateway`（只返回脱敏账户摘要）；未注入网关时能力调用 fail-closed。

### ADR 0054：Manifest Schema 与一致性校验

- 新增 `docs/additions/schema/manifest.schema.json`（`manifestSchemaVersion: 1.0.0`）。
- 新增 `AdditionRegistryValidator`、CLI 工具 `tools/ECL.AdditionValidator`、脚本 `scripts/validate-additions.ps1`，并接入 CI。
- 校验范围：Manifest 字段与状态语义、目录名/ID 一致、依赖与能力标识、相关文档存在性、README 表格与字段一致、Release Asset 与已签名 `additions/catalog.json` 交叉一致。
- 修复既有登记错误：`ecl.ai` 的错误必需依赖 `ecl.ai-harness` 改为 `ecl.ai-agent-runtime`，错误 ADR 链接改为存在的 0062 文档。

### ADR 0055：隔离 Addition 运行时基础

- 新增 `ECL.Additions.Contracts`（无宿主依赖契约）与独立进程 `ECL.AdditionHost`。
- 运行时按需启动独立宿主进程，通过命名管道 IPC 通信：
  - 随机一次性令牌握手与身份（Runtime ID/Addition ID/版本）校验、协议版本校验；
  - 长度前缀 JSON 帧，帧大小、负载大小、并发宿主请求与消息速率限制；
  - 初始化/命令/关闭超时、取消、断连与进程崩溃处理；
  - 崩溃后不自动重启；显式重新激活创建新的 Runtime ID 与新进程；
  - 宿主进程仅通过协议请求访问自有数据目录，由 ECL 父进程 `AdditionResourceBroker` 在每次调用时重新检查安装与授权记录。
- 现有进程内 `AssemblyLoadContext` 加载已从运行时移除；未实现 Native UI SDK/Host、Event Bus、Document Service、Shared/Service Runtime 与 OS 级沙箱，文档与 UI 不宣称完整沙箱。

### 首个真实签名目录条目与 Release Asset

- 发布 `ecl.vanilla-toolkit 0.1.0` 包：
  - Release Tag：`additions-ecl.vanilla-toolkit-0.1.0`
  - Asset：`ecl.vanilla-toolkit-0.1.0.zip`（23,571 字节）
  - SHA-256：`ead942f4810a91d677e86f42d4c9ffd9401525c72bc8f62ea9b2bbdafb72577e`
- `docs/additions/ecl.vanilla-toolkit/{README.md,manifest.json}` 与 `docs/additions/README.md` 更新为 `Available`，补齐 Core API 范围、能力声明、平台、许可、发布资产与签名信息。
- `additions/catalog.json` 登记该条目并由 `signing/additions-signing.key`（keyId `ecl-additions`）生成 `catalog.json.sig`；`build/additions-trust.json` 验签通过。
- 下载公开资产复核大小与 SHA-256 一致。

## 验证

- `dotnet build ECL.sln`：通过。
- `dotnet run --project tools/ECL.AdditionValidator --no-build -- <repo-root>`：`Additions registry is valid.`
- `dotnet test tests/ECL.Tests/ECL.Tests.csproj --filter "FullyQualifiedName~Ecl.Tests.Additions"`：通过（含隔离进程激活/命令/能力撤销/崩溃隔离/显式重启、真实 VanillaToolkit 模块无 Ecl.Core 加载、Registry 负向校验、官方目录验签）。
- `dotnet test tests/ECL.App.Tests/ECL.App.Tests.csproj --filter "FullyQualifiedName~Additions"`：通过（含授权弹窗 5 秒缓冲/拒绝/暂停重置、权限查看与撤销、页面计划授权流程）。

## 已知限制

- 能力目录已覆盖自有数据、声明来源的 HTTPS 网络、受管理实例元数据/文件（含事务写入）与脱敏凭据代理；凭据代理目前只实现 `account.summary`，其他认证操作必须逐项加入 Core 白名单；尚不支持任意端点、任意文件系统或原始凭据访问。
- 隔离运行时提供进程故障隔离与 API 边界，不是操作系统级沙箱。
- 官方目录地址仍需通过 `ECL_ADDITIONS_CATALOG`（HTTPS）显式配置；Catalog 签名公钥随程序提供。
- 发布品类与页面的完整验收仍属后续 P1 阶段；0.1.0 为基础运行时版本。
