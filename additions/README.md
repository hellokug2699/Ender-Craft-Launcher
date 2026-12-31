# 官方 Additions 目录镜像

本目录在 ECL 主仓库中保留官方扩展签名目录镜像（`catalog.json` 与 `catalog.json.sig`）。全部 **25 个官方扩展**的源码、测试套件、打包脚本与 GitHub Releases 分发已迁移至独立仓库：

- **独立扩展仓库**：[hellokug2699/Ender-Craft-Launcher-Additions](https://github.com/hellokug2699/Ender-Craft-Launcher-Additions)
- **官方注册目录与清单**：[docs/additions/README.md](../docs/additions/README.md)
- **架构约束**：[ADR 0032](../docs/adr/0032-native-feature-interfaces-and-optional-additions.md)、[ADR 0040](../docs/adr/0040-vanilla-toolkit-addition.md)、[ADR 0054](../docs/adr/0054-addition-registry-and-manifest-governance.md)

## 目录内容

```text
additions/
├─ catalog.json      # 官方 25 项扩展总目录（由独立扩展仓库同步，客户端用 build/additions-trust.json 验证）
└─ catalog.json.sig  # 目录的 detached RSA-PSS-SHA256 签名信封
```

## 默认下载与发布通道

- **目录地址**：`https://raw.githubusercontent.com/hellokug2699/Ender-Craft-Launcher-Additions/main/catalog.json`
- **签名地址**：`https://raw.githubusercontent.com/hellokug2699/Ender-Craft-Launcher-Additions/main/catalog.json.sig`
- **资产发布**：在 `Ender-Craft-Launcher-Additions` 仓库运行 `scripts/pack-additions.ps1` 与 `scripts/publish-addition.ps1`，以 `additions-<id>-<version>` 标签发布为 GitHub Release 资产，随后同步更新签名目录与主仓库 `docs/additions/<id>/manifest.json`。

## 约束

- 主仓库不重复存放扩展源码、二进制或大型数据包；常规构建与测试不依赖独立扩展仓库。
- 目录与包内容必须一致；哈希或签名验证失败时客户端拒绝安装并保留原有可用版本。
- 未安装或禁用扩展时，普通启动、实例管理与游戏启动不受影响。
