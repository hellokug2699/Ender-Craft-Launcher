# 仓库与保密策略

ECL 使用两个仓库：

| 仓库 | 可见性 | 内容 |
| --- | --- | --- |
| `Ender-Craft-Launcher` | public | 全部源码、文档、构建脚本、公开配置、公开密钥 |
| `Ender-Craft-Launcher-Core` | private | 仅存放极私密材料：签名证书、私钥、OAuth/上传凭据、CurseForge 代理与其凭据 |

## 1. 判断规则

**如果一个文件是构建、运行、测试、发布（不含签名）所必需的，它属于 public。**  
**只有当文件泄露会造成安全风险，且不属于产品源码时，才放进 Core。**
公开后会被无鉴权调用、消耗第三方配额的基础设施（例如 CurseForge 代理）同样属于 Core。

### public 仓库允许

- C# / XAML 源码、测试、示例配置。
- 架构文档、ADR、路线图、构建脚本。
- 更新公钥与信任库（`build/update-trust.json`，用于客户端验证签名，公钥本身不保密）。
- 本地化文件。
- “CurseForge 请求经自建代理转发”的说明，以及客户端必须使用的公开代理 API endpoint。客户端需要知道请求目的地，因此 endpoint 不是秘密；代理实现、路由配置、部署材料和 API key 仍必须保留在 private Core。
- CI 配置（不含任何密钥值）。

### Core 仓库允许

- Windows 代码签名证书（`.pfx`）及其口令。
- 更新包签名私钥、安装包签名私钥。
- OAuth 客户端机密（若未来使用需要机密的流程）。
- **CurseForge 代理服务的源码、路由与部署配置**，以及用于配置其 Secret 的 API key（仅作为部署来源，不进入构建）。
- 崩溃上传、遥测、私有 API 的访问令牌。
- 发布自动化使用的凭据、私有基础设施配置。
- 尚未公开的私密合作/分发材料。

### 绝对不允许

- 在 public 仓库提交 `.pfx`、`.p12`、`.snk`、私钥、令牌、密码。
- 在 public 仓库的提交历史、Issue、PR、Actions 日志中出现秘密。
- 在 public 仓库出现代理服务端源码、内部路由实现、部署配置、Secret 名称、密钥或部署步骤。公开客户端 endpoint 可以且必须存在于客户端配置/代码中，不得把它误当作凭据。
- 在 Core 仓库放业务代码、文档、截图、构建产物、可公开的配置。
- 让 public 仓库的构建、测试、CI 依赖 Core 仓库或私有子模块。
- 在提交中出现开发者本机绝对路径（例如非系统盘的工程目录、用户目录）、临时文件或构建产物。

### 提交卫生检查

`scripts/check-commit-hygiene.ps1` 在提交前与 CI 中检查暂存区/已跟踪文件：

```powershell
# 提交前检查暂存区
pwsh -NoProfile -File scripts/check-commit-hygiene.ps1

# 全量检查已跟踪文件（CI 使用）
pwsh -NoProfile -File scripts/check-commit-hygiene.ps1 -All
```

规则不保存任何开发者路径，而是识别形态：非系统盘绝对路径、用户目录绝对路径（Windows `%USERPROFILE%` 或 Unix home）、当前仓库绝对路径、私钥/令牌材料，以及 `bin/`、`obj/`、`artifacts/`、`*.tmp`、`.update.lock` 等不应入库的文件。命中任意规则即失败（退出码 1）。

## 2. 构建与签名分离

public 仓库必须在没有 Core 的情况下完整构建和测试：

```powershell
dotnet restore ECL.sln
dotnet build ECL.sln -c Release
dotnet test tests/ECL.Tests/ECL.Tests.csproj -c Release
```

签名是发布步骤，不是构建步骤。`build/sign.ps1` 从环境变量读取证书：

```powershell
$env:ECL_SIGNING_PFX = "C:\path\to\EnderCraft-Launcher.pfx"
$env:ECL_SIGNING_PASSWORD = "<从安全存储读取>"
./build/sign.ps1 -Files "artifacts/publish/win-x64/ECL.exe"
```

证书文件放在 Core 仓库的本地检出目录中，通过安全存储或 CI Secret 提供口令；public 仓库不保存任何证书。

### CurseForge 代理与 API key

CurseForge 请求经私有代理转发，代理与 key 都不进入 public 仓库：

- ECL 客户端、构建、发布产物与配置文件都不读取、不发送也不包含 key。
- 代理的服务端源码、内部路由实现、部署配置与 Secret 名称只存在于 private Core 仓库；public 仓库不含代理工程文件。客户端调用所需的 API endpoint 是公开配置，当前由 `CurseForgeClient.BaseAddress` 提供，且 `curseforge status` 会显示它。
- Core 仓库的 `credentials/curseforge.json` 仅作为部署时的配置来源，运行时不依赖它。
- 任何情况下都不得把 key、内部路由实现、Secret 名称或部署细节写入 public 仓库文件、CI 日志、Issue 或诊断包。客户端公开 endpoint 不属于秘密，但应配置限流与滥用防护，不能依赖隐藏 URL 作为安全措施。

泄露或滥用时的轮换流程：在 CurseForge 后台生成新 key → 更新代理的 Secret → 重新部署。客户端无需重新发布。代理侧必须配置限流，详见 [curseforge.md](curseforge.md)。

## 3. CI 与发布

推荐两种方式，任选其一：

1. **Actions Secrets**：在 public 仓库的 release workflow 中，从 GitHub Actions Secrets 读取 `ECL_SIGNING_PFX_BASE64` 与 `ECL_SIGNING_PASSWORD`，临时解码到 runner，签名后删除。
2. **Core 私有 workflow**：在 Core 仓库保存证书，通过受保护的 Environment 触发发布；public 仓库只负责构建产物。

无论哪种方式：

- PR 构建永不签名。
- 发布环境需要人工审批。
- 日志中不得输出证书路径以外的敏感信息，不得 `echo` 口令。
- 临时证书文件在 job 结束后删除（`if: always()`）。

### 更新 Manifest 签名密钥

更新协议使用独立于 Windows 代码签名的 RSA-PSS-SHA256 密钥：

- 私钥位于 private Core 仓库 `signing/update-signing.key`；公钥与 `keyId` 位于 public 仓库 `build/update-trust.json`。
- Release workflow 优先从 Actions Secret `ECL_UPDATE_SIGNING_KEY` 读取私钥；也可用只读 Core 的 `ECL_CORE_READ_TOKEN` 临时拉取。
- workflow 必须先校验私钥导出的公钥与 committed `build/update-trust.json` 完全一致，再签名。
- 私钥只写入 `RUNNER_TEMP`，不输出内容，并在 `always()` 步骤删除；PR 流程不运行 Release workflow。
- 轮换时保留旧公钥至少一个发布周期，详见 Core 的 `signing/README.md` 与 [deployment.md](deployment.md)。

## 4. 泄露处理

1. 立即吊销并轮换证书/令牌。
2. 从 public 仓库移除文件，并清理 Git 历史（`git filter-repo`），再强制推送；操作前通知协作者。
3. 检查 Actions 日志、Release 附件、Issue/PR 缓存。
4. 在 Core 记录轮换时间与影响范围（不含新密钥值）。

## 5. Core 仓库使用约定

- 根目录 README 只描述用途与目录索引，不写具体密钥值。
- 证书、私钥使用明确文件名，例如 `signing/ender-craft-launcher.pfx`。
- 口令不写入仓库文件；使用密码管理器或 CI Secret。
- 仓库访问遵循最小权限；离职/移除协作者时同步轮换其可见的密钥。
- Core 仓库的 Git 历史包含秘密是预期行为，因此**永远不要把它公开或镜像到 public**。

## 6. 许可证说明

ECL public 仓库中由项目作者原创并持有相应版权的代码，统一采用 **GNU GPL version 3 only（SPDX: `GPL-3.0-only`）**。该决定自 2026-12-01 起生效，不再采用 `GPL-3.0-or-later`。根目录 `LICENSE` 保留 GNU GPL v3 的完整标准文本；许可证版本的“only”边界由本政策、ADR 0075 和 SPDX 标识共同明确。

选择 GPL-3.0-only 的目的，是以 copyleft 维护软件使用者使用、研究、修改和再分发的自由：ECL 允许下游使用、修改、商业分发及制作竞争性产品，不以品牌、界面、商业模式或竞争关系施加额外控制；分发受 GPL 覆盖的作品/衍生作品时，必须履行 GPL 对应源码、许可证通知及其他适用义务。GPL 的适用范围取决于受版权保护的作品、衍生作品和组合分发关系，不会仅因功能相似、API 交互或独立实现相同需求而自动覆盖独立作品。

第三方代码、资源与依赖不因进入 ECL 仓库而抹去原作者版权或原始许可证。引入、复制、修改、扩展或重写外部功能前，必须逐项区分上游原始材料、ECL 独立原创代码、对上游文件的原创修改及可能构成衍生作品/组合分发的部分，并确认来源、具体文件/版本、许可证及其兼容性；保留适用的原始版权声明、许可证文本、NOTICE、署名、专利声明和其他再分发义务。ECL 独立创作且由 ECL 作者持有版权的代码采用 GPL-3.0-only；上游采用 MIT 等宽松许可证，不会仅因 ECL 使用或组合其功能，就自动要求 ECL 将独立原创代码改用上游许可证。对直接修改上游文件或形成衍生作品的情况，必须同时满足上游许可和 GPL 的兼容条件，不得通过改写 SPDX 头抹去上游权利。无法确认兼容性时不得引入。

ECL 不引入闭源代码，也不把 Source-available、All Rights Reserved（ARR）或仅公开源码但未授予符合要求的自由使用/修改/再分发权利的项目视为开源依赖。不得以“轻度使用/重度使用”之类口径绕过许可证审查；许可是否合格取决于实际授予的权利与义务，而不是使用量或功能重要性。

许可证审查覆盖直接与传递依赖，以及源码、Native 二进制、模型、规则库、数据集、字体、图标、媒体资源、生成物和构建/发布工具。不得仅凭主程序许可证推断其捆绑数据或依赖的许可证。依赖升级、替换、复制源文件或引入新资源时重新审查，并维护可追溯的第三方许可证清单。当前逐项声明见 [THIRD-PARTY-LICENSES.md](../THIRD-PARTY-LICENSES.md)。该清单已记录已确认的直接依赖、字体和 .NET 自包含运行时许可，并区分仅供测试的依赖与 ECL 独立实现；传递依赖闭包和各发布产物中的最终通知文件仍须通过实际 Restore/Publish 结果逐版本核验，未完成前不得将审计标记为完成。

签名证书、私钥、CI 凭据不是源代码的一部分，不属于 GPL 的“对应源码”分发义务；发布的二进制仍应提供对应的 public 源码。

详见 [ADR 0075](adr/0075-gpl-3-only-and-third-party-license-governance.md)。


## 7. 视觉资产与品牌身份许可

ECL 软件代码与原创视觉作品采用分层许可。由 ECL 作者原创、项目有权授权且明确纳入视觉资产清单的视觉作品，采用 **Creative Commons Attribution-ShareAlike 4.0 International（CC BY-SA 4.0）**。该许可允许商业使用、修改和再分发，同时要求适当署名，并要求传播相关改编作品时遵守相同方式共享条件。

选择 CC BY-SA 4.0 的意图，是让 ECL 原创视觉作品保持可复用、可改编和可商业使用，同时让改编作品继续保持开放。本项目不采用 CC BY-NC-SA 4.0：ECL 不希望仅因下游使用 ECL 原创视觉作品，就禁止其商业发行、收费或竞争。使用者仍须履行 CC BY-SA 4.0 的署名、许可证告知、修改标示及 ShareAlike 等适用义务。

该许可仅覆盖明确识别且权利归属已核实的 ECL 原创视觉作品，不覆盖软件代码、字体、第三方图标/图片/媒体、第三方商标或来源及授权不明的材料。第三方素材继续遵循原始许可证及通知义务；不得因其进入 ECL 仓库而重新授权。未经确认 ECL 拥有版权或足以再许可的权利，不得将资产标记为 CC BY-SA 4.0。

CC BY-SA 4.0 是版权许可，不自动授予 ECL 名称、商标、标识的商标使用权，也不代表官方认可或背书。不得虚假宣称官方关系或造成来源混淆；合法的代码分支、商业竞争及许可证允许的视觉再创作不应仅因竞争关系被禁止。具体品牌和商标边界以适用法律及另行公布的品牌政策为准。

详见 [ADR 0076](adr/0076-separate-licensing-for-visual-assets-and-brand-identity.md)。