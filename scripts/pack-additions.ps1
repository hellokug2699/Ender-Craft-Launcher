param(
    [string]$RepositoryRoot = "",
    [string]$OutputDirectory = "",
    [string]$Configuration = "Release",
    [string[]]$Only = @()
)

# 构建并打包 P1 排名 2–5 的官方 Additions。脚本只产生可校验的包文件，不修改 catalog 或上传资产；
# 发布仍需在具备 GitHub 连接的环境上传 Release Asset、更新 catalog 并由私钥签名。

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression

if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
}

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $RepositoryRoot "artifacts\addition-packages"
}

$OutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null

$fixedTime = [DateTimeOffset]::new(2026, 12, 26, 0, 0, 0, [TimeSpan]::Zero)

function Get-Sha256Lower {
    param([byte[]]$Bytes)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        return ([System.BitConverter]::ToString($sha.ComputeHash($Bytes)) -replace "-", "").ToLowerInvariant()
    }
    finally {
        $sha.Dispose()
    }
}

function Build-ModuleProject {
    param([string]$ProjectPath)
    & dotnet build $ProjectPath -c $Configuration --nologo -p:UseSharedCompilation=false | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "构建失败：$ProjectPath"
    }
}

function Read-PackageFile {
    param([string]$SourcePath, [string]$PackagePath)
    $bytes = [System.IO.File]::ReadAllBytes($SourcePath)
    return [ordered]@{
        PackagePath = $PackagePath.Replace("\", "/")
        Bytes = $bytes
        Size = $bytes.Length
        Sha256 = Get-Sha256Lower $bytes
    }
}

function Write-AdditionPackage {
    param(
        [string]$Id,
        [string]$Version,
        [string]$EntryAssembly,
        [int]$DataSchemaVersion,
        [object[]]$Capabilities,
        [object[]]$Files
    )

    $sortedFiles = $Files | Sort-Object { $_.PackagePath }
    $manifest = [ordered]@{
        schemaVersion = 1
        id = $Id
        version = $Version
    }
    if (-not [string]::IsNullOrWhiteSpace($EntryAssembly)) {
        $manifest.entryAssembly = $EntryAssembly
    }
    $manifest.files = @($sortedFiles | ForEach-Object {
        [ordered]@{
            path = $_.PackagePath
            size = $_.Size
            sha256 = $_.Sha256
        }
    })
    if ($DataSchemaVersion -gt 0) {
        $manifest.dataSchemaVersion = $DataSchemaVersion
    }
    $manifest.capabilities = @($Capabilities)

    $manifestJson = ($manifest | ConvertTo-Json -Depth 12)
    $manifestBytes = [System.Text.UTF8Encoding]::new($false).GetBytes($manifestJson)
    $zipPath = Join-Path $OutputDirectory "$Id-$Version.zip"
    if (Test-Path $zipPath) {
        Remove-Item $zipPath -Force
    }

    $stream = [System.IO.File]::Open($zipPath, [System.IO.FileMode]::CreateNew)
    try {
        $archive = [System.IO.Compression.ZipArchive]::new($stream, [System.IO.Compression.ZipArchiveMode]::Create)
        try {
            $manifestEntry = $archive.CreateEntry("addition.json", [System.IO.Compression.CompressionLevel]::Optimal)
            $manifestEntry.LastWriteTime = $fixedTime
            $manifestStream = $manifestEntry.Open()
            try {
                $manifestStream.Write($manifestBytes, 0, $manifestBytes.Length)
            }
            finally {
                $manifestStream.Dispose()
            }

            foreach ($file in $sortedFiles) {
                $entry = $archive.CreateEntry($file.PackagePath, [System.IO.Compression.CompressionLevel]::Optimal)
                $entry.LastWriteTime = $fixedTime
                $entryStream = $entry.Open()
                try {
                    $entryStream.Write($file.Bytes, 0, $file.Bytes.Length)
                }
                finally {
                    $entryStream.Dispose()
                }
            }
        }
        finally {
            $archive.Dispose()
        }
    }
    finally {
        $stream.Dispose()
    }

    $zipBytes = [System.IO.File]::ReadAllBytes($zipPath)
    [pscustomobject]@{
        Id = $Id
        Version = $Version
        Path = $zipPath
        Size = $zipBytes.Length
        Sha256 = Get-Sha256Lower $zipBytes
    }
}

function Write-RepoDataFiles {
    param([string]$SourceDirectory, [string]$PackagePrefix)
    $files = @()
    foreach ($file in (Get-ChildItem -Path $SourceDirectory -Recurse -File | Sort-Object FullName)) {
        $relative = $file.FullName.Substring($SourceDirectory.Length).TrimStart('\', '/')
        $packagePath = "$PackagePrefix/$($relative.Replace('\', '/'))"
        $files += Read-PackageFile -SourcePath $file.FullName -PackagePath $packagePath
    }
    return $files
}

$definitions = @(
    @{
        Id = "ecl.vanilla-toolkit-data"
        Version = "1.0.0"
        Kind = "data"
        DataSchemaVersion = 1
        Capabilities = @()
        Files = {
            Write-RepoDataFiles `
                -SourceDirectory (Join-Path $RepositoryRoot "additions\vanilla-toolkit-data\data") `
                -PackagePrefix "data"
        }
    },
    @{
        Id = "ecl.diagnostic-engine"
        Version = "0.2.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\diagnostic-engine\src\ECL.DiagnosticEngine\ECL.DiagnosticEngine.csproj"
        EntryAssembly = "ECL.DiagnosticEngine.dll"
        Capabilities = @(
            [ordered]@{
                id = "ecl.instance.files.read"
                version = "1.0.0"
                required = $true
                purpose = "读取用户选定实例的日志与崩溃报告以执行本地诊断。"
            },
            [ordered]@{
                id = "ecl.instance.metadata.read"
                version = "1.0.0"
                required = $false
                purpose = "列出受管理实例以选择诊断目标。"
            },
            [ordered]@{
                id = "ecl.additions.data.read"
                version = "1.0.0"
                required = $false
                purpose = "在调用方未传入知识库时，经宿主受控 API 读取已安装的诊断知识库数据扩展。"
                targets = @(
                    "ecl.diagnostic-knowledge-base"
                )
            },
            [ordered]@{
                id = "ecl.instance.log-session.read"
                version = "1.0.0"
                required = $false
                purpose = "读取用户选定的 ECL 游戏日志会话的会话专属日志、stdout/stderr、会话捕获的共享 latest.log（归属不确定）或会话证据（崩溃报告/JVM 致命错误日志）以执行本地诊断。"
            }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.DiagnosticEngine.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.DiagnosticEngine.dll")
        }
    },
    @{
        Id = "ecl.diagnostic-knowledge-base"
        Version = "1.0.0"
        Kind = "data"
        DataSchemaVersion = 1
        Capabilities = @()
        Files = {
            Write-RepoDataFiles `
                -SourceDirectory (Join-Path $RepositoryRoot "additions\diagnostic-knowledge-base\data") `
                -PackagePrefix "data"
        }
    },
    @{
        Id = "ecl.performance-monitor"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\performance-monitor\src\ECL.PerformanceMonitor\ECL.PerformanceMonitor.csproj"
        EntryAssembly = "ECL.PerformanceMonitor.dll"
        Capabilities = @(
            [ordered]@{
                id = "ecl.additions.self-data.read"
                version = "1.0.0"
                required = $false
                purpose = "读取扩展保存的初始化状态。"
            },
            [ordered]@{
                id = "ecl.additions.self-data.write"
                version = "1.0.0"
                required = $true
                purpose = "在扩展专属数据目录保存初始化与监控状态。"
            },
            [ordered]@{
                id = "ecl.instance.files.read"
                version = "1.0.0"
                required = $false
                purpose = "读取实例内游戏侧 Tick telemetry 文件（.ecl/telemetry/tick.jsonl）。"
            },
            [ordered]@{
                id = "ecl.instance.metadata.read"
                version = "1.0.0"
                required = $false
                purpose = "列出受管理实例以选择监控目标。"
            }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.PerformanceMonitor.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.PerformanceMonitor.dll")
        }
    },
    @{
        Id = "ecl.performance-profiler"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\performance-profiler\src\ECL.PerformanceProfiler\ECL.PerformanceProfiler.csproj"
        EntryAssembly = "ECL.PerformanceProfiler.dll"
        Capabilities = @(
            [ordered]@{
                id = "ecl.instance.files.read"
                version = "1.0.0"
                required = $true
                purpose = "读取用户选定实例内导入的 Profile 证据文件。"
            },
            [ordered]@{
                id = "ecl.instance.metadata.read"
                version = "1.0.0"
                required = $false
                purpose = "列出受管理实例以选择分析目标。"
            },
            [ordered]@{
                id = "ecl.instance.profiler.session"
                version = "1.0.0"
                required = $false
                purpose = "控制宿主受控的实时性能分析会话（启动、停止、读取归一化证据）。"
                targets = @(
                    "jfr"
                )
            }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.PerformanceProfiler.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.PerformanceProfiler.dll")
        }
    },
    @{
        Id = "ecl.network-diagnostics"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\network-diagnostics\src\ECL.NetworkDiagnostics\ECL.NetworkDiagnostics.csproj"
        EntryAssembly = "ECL.NetworkDiagnostics.dll"
        Capabilities = @(
            [ordered]@{
                id = "ecl.network.http.request"
                version = "1.0.0"
                required = $true
                purpose = "经宿主 HTTPS 网关探测清单声明的 Minecraft 生态来源。"
                targets = @(
                    "https://launchermeta.mojang.com",
                    "https://api.modrinth.com",
                    "https://api.curseforge.com",
                    "https://zh.minecraft.wiki",
                    "https://www.mcmod.cn",
                    "https://api.github.com"
                )
            },
            [ordered]@{
                id = "ecl.additions.self-data.read"
                version = "1.0.0"
                required = $false
                purpose = "读取扩展自有的本地网络诊断历史。"
            },
            [ordered]@{
                id = "ecl.additions.self-data.write"
                version = "1.0.0"
                required = $false
                purpose = "保存和清除扩展自有的本地网络诊断历史。"
            }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.NetworkDiagnostics.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.NetworkDiagnostics.dll")
        }
    },
    @{
        Id = "ecl.nbt-explorer"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\nbt-explorer\src\ECL.NbtExplorer\ECL.NbtExplorer.csproj"
        EntryAssembly = "ECL.NbtExplorer.dll"
        Capabilities = @(
            [ordered]@{
                id = "ecl.instance.files.read"
                version = "1.0.0"
                required = $true
                purpose = "读取用户选定实例中的 NBT 文件用于只读浏览与检索。"
            },
            [ordered]@{
                id = "ecl.instance.files.write"
                version = "1.0.0"
                required = $false
                purpose = "在用户确认后经实例事务写回 NBT 修改，并校验读取时的文件哈希。"
            },
            [ordered]@{
                id = "ecl.instance.metadata.read"
                version = "1.0.0"
                required = $false
                purpose = "列出受管理实例以选择浏览目标。"
            }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.NbtExplorer.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.NbtExplorer.dll")
        }
    },
    @{
        Id = "ecl.github-project-center"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\github-project-center\src\ECL.GitHubProjectCenter\ECL.GitHubProjectCenter.csproj"
        EntryAssembly = "ECL.GitHubProjectCenter.dll"
        Capabilities = @(
            [ordered]@{
                id = "ecl.network.http.request"
                version = "1.0.0"
                required = $true
                purpose = "经宿主 HTTPS 网关只读访问固定 ECL 仓库的公开 GitHub API。"
                targets = @(
                    "https://api.github.com"
                )
            },
            [ordered]@{
                id = "ecl.github.authorized.read"
                version = "1.0.0"
                required = $false
                purpose = "使用宿主受保护存储中的 GitHub App 用户令牌读取固定仓库的 Discussions 与当前授权账户摘要；令牌不返回给扩展。"
            },
            [ordered]@{
                id = "ecl.github.authorized.write"
                version = "1.0.0"
                required = $false
                purpose = "在用户明确确认后，由宿主使用 GitHub App 用户令牌在固定仓库创建 Issue、发表评论，并编辑或关闭用户有权操作的 Issue；令牌不返回给扩展。"
            }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.GitHubProjectCenter.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.GitHubProjectCenter.dll")
        }
    },
    @{
        Id = "ecl.world-region-selector"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\world-region-selector\src\ECL.WorldRegionSelector\ECL.WorldRegionSelector.csproj"
        EntryAssembly = "ECL.WorldRegionSelector.dll"
        Capabilities = @(
            [ordered]@{ id = "ecl.instance.metadata.read"; version = "1.0.0"; required = $true; purpose = "列出受管理实例以便选择只读浏览目标世界。" },
            [ordered]@{ id = "ecl.instance.files.list"; version = "1.0.0"; required = $true; purpose = "有界列举实例 saves 目录、维度目录与 Region 目录。" },
            [ordered]@{ id = "ecl.instance.files.stream.read"; version = "1.0.0"; required = $true; purpose = "分块只读 .mca Region 文件头与区块摘要。" },
            [ordered]@{ id = "ecl.instance.files.read"; version = "1.0.0"; required = $false; purpose = "读取世界 level.dat 以显示世界名称与指纹。" },
            [ordered]@{ id = "ecl.additions.self-data.read"; version = "1.0.0"; required = $true; purpose = "读取扩展保存的视图偏好与最近实例标识。" },
            [ordered]@{ id = "ecl.additions.self-data.write"; version = "1.0.0"; required = $true; purpose = "保存扩展视图偏好与最近实例标识。" },
            [ordered]@{ id = "ecl.additions.temp-workspace.read"; version = "1.0.0"; required = $true; purpose = "读取 Region 头缓存与派生预览数据。" },
            [ordered]@{ id = "ecl.additions.temp-workspace.write"; version = "1.0.0"; required = $true; purpose = "在隔离临时工作区写入可丢弃的 Region 头摘要缓存。" }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.WorldRegionSelector.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.WorldRegionSelector.dll")
        }
    },
    @{
        Id = "ecl.schematic-preview"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\schematic-preview\src\ECL.SchematicPreview\ECL.SchematicPreview.csproj"
        EntryAssembly = "ECL.SchematicPreview.dll"
        Capabilities = @(
            [ordered]@{ id = "ecl.instance.metadata.read"; version = "1.0.0"; required = $true; purpose = "列出受管理实例以便选择投影文件目录。" },
            [ordered]@{ id = "ecl.instance.files.list"; version = "1.0.0"; required = $true; purpose = "有界列举实例中的 schematics 等候选投影目录。" },
            [ordered]@{ id = "ecl.instance.files.stream.read"; version = "1.0.0"; required = $true; purpose = "分块只读 .litematic / .schem / .schematic / .nbt 投影文件。" },
            [ordered]@{ id = "ecl.additions.file.import"; version = "1.0.0"; required = $false; purpose = "允许用户通过宿主文件对话框导入本地投影文件至隔离工作区。" },
            [ordered]@{ id = "ecl.additions.temp-workspace.read"; version = "1.0.0"; required = $true; purpose = "读取工作区暂存投影与派生摘要/切片缓存。" },
            [ordered]@{ id = "ecl.additions.temp-workspace.write"; version = "1.0.0"; required = $true; purpose = "写入与清理派生摘要缓存及切片预览产物。" },
            [ordered]@{ id = "ecl.additions.self-data.read"; version = "1.0.0"; required = $true; purpose = "读取扩展偏好设置。" },
            [ordered]@{ id = "ecl.additions.self-data.write"; version = "1.0.0"; required = $true; purpose = "保存扩展偏好设置。" }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.SchematicPreview.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.SchematicPreview.dll")
        }
    },
    @{
        Id = "ecl.resource-pack-studio"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\resource-pack-studio\src\ECL.ResourcePackStudio\ECL.ResourcePackStudio.csproj"
        EntryAssembly = "ECL.ResourcePackStudio.dll"
        Capabilities = @(
            [ordered]@{ id = "ecl.additions.archive.read"; version = "1.0.0"; required = $true; purpose = "经宿主安全归档网关按需列举与读取资源包 ZIP 条目。" },
            [ordered]@{ id = "ecl.instance.metadata.read"; version = "1.0.0"; required = $false; purpose = "列出受管理实例以浏览实例内资源包。" },
            [ordered]@{ id = "ecl.instance.files.stream.read"; version = "1.0.0"; required = $false; purpose = "分块只读受管理实例中的资源包归档来源。" },
            [ordered]@{ id = "ecl.additions.file.import"; version = "1.0.0"; required = $false; purpose = "允许用户导入本地资源包 ZIP 至隔离工作区检查。" },
            [ordered]@{ id = "ecl.additions.temp-workspace.read"; version = "1.0.0"; required = $false; purpose = "读取暂存至工作区的本地资源包。" },
            [ordered]@{ id = "ecl.additions.temp-workspace.write"; version = "1.0.0"; required = $false; purpose = "暂存导入的资源包与按需解析缓存。" }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.ResourcePackStudio.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.ResourcePackStudio.dll")
        }
    },
    @{
        Id = "ecl.appearance-enhance"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\appearance-enhance\src\ECL.AppearanceEnhance\ECL.AppearanceEnhance.csproj"
        EntryAssembly = "ECL.AppearanceEnhance.dll"
        Capabilities = @(
            [ordered]@{ id = "ecl.account.appearance.read"; version = "1.0.0"; required = $true; purpose = "经 Core 只读外观网关读取当前或指定账户的外观状态、模型与皮肤 PNG。" },
            [ordered]@{ id = "ecl.additions.self-data.read"; version = "1.0.0"; required = $true; purpose = "读取扩展专属目录中的本地衣柜元数据与内容寻址皮肤文件。" },
            [ordered]@{ id = "ecl.additions.self-data.write"; version = "1.0.0"; required = $true; purpose = "在扩展专属目录中写入经校验的 PNG 皮肤资产与元数据。" },
            [ordered]@{ id = "ecl.documents.edit"; version = "1.0.0"; required = $true; purpose = "通过 Document Service 修订与冲突保护保存 wardrobe.json 与恢复草稿。" },
            [ordered]@{ id = "ecl.additions.file.import"; version = "1.0.0"; required = $false; purpose = "允许用户通过宿主文件对话框选择本地 PNG 皮肤导入衣柜。" },
            [ordered]@{ id = "ecl.additions.temp-workspace.read"; version = "1.0.0"; required = $false; purpose = "读取宿主导入暂存的皮肤文件。" },
            [ordered]@{ id = "ecl.additions.temp-workspace.write"; version = "1.0.0"; required = $false; purpose = "暂存并清理导入皮肤中间文件。" },
            [ordered]@{ id = "ecl.auth.proxy.request"; version = "1.0.0"; required = $false; purpose = "通过脱敏凭据代理读取账户列表摘要以切换只读外观查看。" }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.AppearanceEnhance.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.AppearanceEnhance.dll")
        }
    },
    @{
        Id = "ecl.map-art-studio"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\map-art-studio\src\ECL.MapArtStudio\ECL.MapArtStudio.csproj"
        EntryAssembly = "ECL.MapArtStudio.dll"
        Capabilities = @(
            [ordered]@{ id = "ecl.additions.file.import"; version = "1.0.0"; required = $false; purpose = "允许用户通过宿主文件对话框导入本地图片至隔离工作区。" },
            [ordered]@{ id = "ecl.additions.temp-workspace.read"; version = "1.0.0"; required = $false; purpose = "读取暂存至工作区的图片与中间画布缓存。" },
            [ordered]@{ id = "ecl.additions.temp-workspace.write"; version = "1.0.0"; required = $false; purpose = "在隔离工作区暂存导入图片与导出材料清单。" },
            [ordered]@{ id = "ecl.instance.files.stream.read"; version = "1.0.0"; required = $false; purpose = "只读受管理实例中的原生 map_*.dat 地图数据以还原像素与元数据。" },
            [ordered]@{ id = "ecl.additions.self-data.read"; version = "1.0.0"; required = $false; purpose = "读取地图画项目偏好。" },
            [ordered]@{ id = "ecl.additions.self-data.write"; version = "1.0.0"; required = $false; purpose = "保存地图画项目偏好。" }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.MapArtStudio.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.MapArtStudio.dll")
        }
    },
    @{
        Id = "ecl.music-player"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\music-player\src\ECL.MusicPlayer\ECL.MusicPlayer.csproj"
        EntryAssembly = "ECL.MusicPlayer.dll"
        Capabilities = @(
            [ordered]@{ id = "ecl.audio.playback"; version = "1.0.0"; required = $true; purpose = "使用 Core 托管音频服务播放、暂停、停止和调节本地背景音乐。" },
            [ordered]@{ id = "ecl.additions.self-data.read"; version = "1.0.0"; required = $true; purpose = "读取音乐库索引与播放列表。" },
            [ordered]@{ id = "ecl.additions.self-data.write"; version = "1.0.0"; required = $true; purpose = "保存音乐库索引与播放列表。" },
            [ordered]@{ id = "ecl.additions.file.import"; version = "1.0.0"; required = $false; purpose = "允许用户通过宿主文件对话框导入本地音乐文件至工作区播放。" },
            [ordered]@{ id = "ecl.additions.temp-workspace.read"; version = "1.0.0"; required = $false; purpose = "读取工作区音频样本用于波形分析与播放。" },
            [ordered]@{ id = "ecl.additions.temp-workspace.write"; version = "1.0.0"; required = $false; purpose = "在隔离工作区暂存导入的音乐副本。" },
            [ordered]@{ id = "ecl.instance.metadata.read"; version = "1.0.0"; required = $false; purpose = "读取实例的 Minecraft 版本与加载器元数据，以便自动推荐对应的多 Java 版本 Audio Bridge Agent。" },
            [ordered]@{ id = "ecl.minecraft.audio-bridge"; version = "1.0.0"; required = $false; purpose = "仅在用户明确选择目标实例并确认进程修改警示后，通过匹配该实例 Java/MC/加载器的 Audio Bridge Java Agent 控制游戏内 MUSIC 分类音量。" }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.MusicPlayer.dll"
            $agentDir = Join-Path $RepositoryRoot "additions\music-player\agent\build"
            @(
                Read-PackageFile -SourcePath $bin -PackagePath "ECL.MusicPlayer.dll"
                Read-PackageFile -SourcePath (Join-Path $agentDir "aba-catalog.json") -PackagePath "agent/aba-catalog.json"
                Read-PackageFile -SourcePath (Join-Path $agentDir "ecl-audio-bridge-agent-java8.jar") -PackagePath "agent/ecl-audio-bridge-agent-java8.jar"
                Read-PackageFile -SourcePath (Join-Path $agentDir "ecl-audio-bridge-agent-java17.jar") -PackagePath "agent/ecl-audio-bridge-agent-java17.jar"
                Read-PackageFile -SourcePath (Join-Path $agentDir "ecl-audio-bridge-agent-java21.jar") -PackagePath "agent/ecl-audio-bridge-agent-java21.jar"
                Read-PackageFile -SourcePath (Join-Path $agentDir "ecl-audio-bridge-agent-java25.jar") -PackagePath "agent/ecl-audio-bridge-agent-java25.jar"
                Read-PackageFile -SourcePath (Join-Path $agentDir "ecl-audio-bridge-agent.jar") -PackagePath "agent/ecl-audio-bridge-agent.jar"
            )
        }
    },
    @{
        Id = "ecl.media-engine"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\media-engine\src\ECL.MediaEngine\ECL.MediaEngine.csproj"
        EntryAssembly = "ECL.MediaEngine.dll"
        Capabilities = @(
            [ordered]@{ id = "ecl.additions.temp-workspace.read"; version = "1.0.0"; required = $true; purpose = "读取隔离临时工作区中的媒体工作副本与未完成任务。" },
            [ordered]@{ id = "ecl.additions.temp-workspace.write"; version = "1.0.0"; required = $true; purpose = "在隔离临时工作区创建编辑产物与预览缓存，保护源文件不被直接改写。" },
            [ordered]@{ id = "ecl.additions.file.import"; version = "1.0.0"; required = $false; purpose = "允许用户通过宿主文件对话框导入本地媒体到工作区副本。" },
            [ordered]@{ id = "ecl.additions.file.export"; version = "1.0.0"; required = $false; purpose = "将工作区编辑成品导出为新文件，或在用户显式确认且通过指纹校验后安全替换源文件。" }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.MediaEngine.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.MediaEngine.dll")
        }
    },
    @{
        Id = "ecl.player-workspace"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\player-workspace\src\ECL.PlayerWorkspace\ECL.PlayerWorkspace.csproj"
        EntryAssembly = "ECL.PlayerWorkspace.dll"
        Capabilities = @(
            [ordered]@{ id = "ecl.additions.self-data.read"; version = "1.0.0"; required = $true; purpose = "读取本地优先存储的玩家工作空间资料。" },
            [ordered]@{ id = "ecl.additions.self-data.write"; version = "1.0.0"; required = $true; purpose = "保存玩家项目、表格、目标、任务与笔记资料；卸载时不删除。" },
            [ordered]@{ id = "ecl.documents.edit"; version = "1.0.0"; required = $true; purpose = "通过 Document Service 修订冲突保护与草稿恢复保存 workspace-db.json。" }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.PlayerWorkspace.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.PlayerWorkspace.dll")
        }
    },
    @{
        Id = "ecl.world-generation-analysis"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\world-generation-analysis\src\ECL.WorldGenerationAnalysis\ECL.WorldGenerationAnalysis.csproj"
        EntryAssembly = "ECL.WorldGenerationAnalysis.dll"
        Capabilities = @(
            [ordered]@{ id = "ecl.instance.metadata.read"; version = "1.0.0"; required = $false; purpose = "列出受管理实例以便选择目标世界读取种子与数据包。" },
            [ordered]@{ id = "ecl.instance.files.list"; version = "1.0.0"; required = $false; purpose = "有界列举世界的 datapacks 与 region 目录以分析覆盖与已生成区块。" },
            [ordered]@{ id = "ecl.instance.files.read"; version = "1.0.0"; required = $false; purpose = "只读世界 level.dat 以提取种子、版本与启用数据包信息。" },
            [ordered]@{ id = "ecl.instance.files.stream.read"; version = "1.0.0"; required = $false; purpose = "分块只读 .mca Region 文件头以叠加对比已生成区块。" },
            [ordered]@{ id = "ecl.additions.archive.read"; version = "1.0.0"; required = $false; purpose = "经宿主安全归档网关静态检查数据包 ZIP 中的 worldgen 定义。" },
            [ordered]@{ id = "ecl.additions.self-data.read"; version = "1.0.0"; required = $false; purpose = "读取扩展保存的最近分析偏好。" },
            [ordered]@{ id = "ecl.additions.self-data.write"; version = "1.0.0"; required = $false; purpose = "保存扩展最近分析的种子与版本偏好。" }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.WorldGenerationAnalysis.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.WorldGenerationAnalysis.dll")
        }
    },
    @{
        Id = "ecl.ai-agent-runtime"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\ai-agent-runtime\src\ECL.AiAgentRuntime\ECL.AiAgentRuntime.csproj"
        EntryAssembly = "ECL.AiAgentRuntime.dll"
        Capabilities = @(
            [ordered]@{ id = "ecl.additions.self-data.read"; version = "1.0.0"; required = $true; purpose = "读取已保存的任务计划与检查点状态。" },
            [ordered]@{ id = "ecl.additions.self-data.write"; version = "1.0.0"; required = $true; purpose = "持久化任务检查点与变更集审查记录。" },
            [ordered]@{ id = "ecl.documents.edit"; version = "1.0.0"; required = $false; purpose = "经 Document Service 进行检查点修订冲突保护与草稿恢复。" },
            [ordered]@{ id = "ecl.additions.temp-workspace.read"; version = "1.0.0"; required = $false; purpose = "读取隔离工作区中的任务草稿与差异产物。" },
            [ordered]@{ id = "ecl.additions.temp-workspace.write"; version = "1.0.0"; required = $false; purpose = "在隔离工作区暂存待审查的变更草案。" },
            [ordered]@{ id = "ecl.instance.metadata.read"; version = "1.0.0"; required = $false; purpose = "列出受管理实例以便校验任务目标范围。" },
            [ordered]@{ id = "ecl.instance.files.read"; version = "1.0.0"; required = $false; purpose = "在生成写操作前读取目标文件并计算 SHA-256 基线。" },
            [ordered]@{ id = "ecl.events.publish"; version = "1.0.0"; required = $false; purpose = "发布任务调度与变更集状态变更事件。" }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.AiAgentRuntime.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.AiAgentRuntime.dll")
        }
    },
    @{
        Id = "ecl.ai"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\ai\src\ECL.Ai\ECL.Ai.csproj"
        EntryAssembly = "ECL.Ai.dll"
        Capabilities = @(
            [ordered]@{ id = "ecl.additions.self-data.read"; version = "1.0.0"; required = $true; purpose = "读取隔离对话历史、共享知识条目与推理后端配置（不含凭据）。" },
            [ordered]@{ id = "ecl.additions.self-data.write"; version = "1.0.0"; required = $true; purpose = "保存与删除隔离对话记录及用户显式维护的共享知识。" },
            [ordered]@{ id = "ecl.instance.metadata.read"; version = "1.0.0"; required = $false; purpose = "在诊断模式中读取受管理实例基础元数据。" },
            [ordered]@{ id = "ecl.instance.log-session.read"; version = "1.0.0"; required = $false; purpose = "在诊断模式中按需读取用户选定的游戏日志会话内容。" },
            [ordered]@{ id = "ecl.additions.data.read"; version = "1.0.0"; required = $false; purpose = "当可选诊断知识库已安装时读取其规则数据进行诊断增强。"; targets = @("ecl.diagnostic-knowledge-base") },
            [ordered]@{ id = "ecl.network.http.request"; version = "1.0.0"; required = $false; purpose = "在用户显式开启受控联网搜索时访问声明的公开 Minecraft 资料站点。"; targets = @("https://zh.minecraft.wiki", "https://minecraft.wiki", "https://api.modrinth.com") },
            [ordered]@{ id = "ecl.auth.proxy.request"; version = "1.0.0"; required = $false; purpose = "经 Core 受保护凭据代理访问用户自备的远程模型接口；密钥不暴露给扩展。" }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.Ai.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.Ai.dll")
        }
    },
    @{
        Id = "ecl.multiplayer"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\multiplayer\src\ECL.Multiplayer\ECL.Multiplayer.csproj"
        EntryAssembly = "ECL.Multiplayer.dll"
        Capabilities = @(
            [ordered]@{ id = "ecl.additions.self-data.read"; version = "1.0.0"; required = $true; purpose = "读取私人联机会话元数据与适配器配置。" },
            [ordered]@{ id = "ecl.additions.self-data.write"; version = "1.0.0"; required = $true; purpose = "保存私人会话快照与清理记录。" },
            [ordered]@{ id = "ecl.instance.metadata.read"; version = "1.0.0"; required = $false; purpose = "读取目标实例的 Minecraft 版本与加载器信息用于联机环境核对。" },
            [ordered]@{ id = "ecl.additions.data.read"; version = "1.0.0"; required = $false; purpose = "当发布者信任数据库已安装时读取只读来源与撤销参考记录。"; targets = @("ecl.publisher-trust-database") }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.Multiplayer.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.Multiplayer.dll")
        }
    },
    @{
        Id = "ecl.shader-studio"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\shader-studio\src\ECL.ShaderStudio\ECL.ShaderStudio.csproj"
        EntryAssembly = "ECL.ShaderStudio.dll"
        Capabilities = @(
            [ordered]@{ id = "ecl.additions.archive.read"; version = "1.0.0"; required = $true; purpose = "经宿主安全归档网关浏览光影包 ZIP 与有界读取 GLSL 源码。" },
            [ordered]@{ id = "ecl.instance.files.stream.read"; version = "1.0.0"; required = $false; purpose = "分块只读受管理实例中的光影包归档来源。" },
            [ordered]@{ id = "ecl.instance.metadata.read"; version = "1.0.0"; required = $false; purpose = "列出受管理实例以便检查 shaderpacks 目录下的光影包。" },
            [ordered]@{ id = "ecl.additions.self-data.read"; version = "1.0.0"; required = $false; purpose = "读取用户保存的官方场景与时间光照偏好。" },
            [ordered]@{ id = "ecl.additions.self-data.write"; version = "1.0.0"; required = $false; purpose = "保存官方预览场景与相机基线偏好。" }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.ShaderStudio.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.ShaderStudio.dll")
        }
    },
    @{
        Id = "ecl.publisher-trust-database"
        Version = "1.0.0"
        Kind = "data"
        DataSchemaVersion = 1
        Capabilities = @()
        Files = {
            Write-RepoDataFiles `
                -SourceDirectory (Join-Path $RepositoryRoot "additions\publisher-trust-database\data") `
                -PackagePrefix "data"
        }
    },
    @{
        Id = "ecl.browser"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\browser\src\ECL.Browser\ECL.Browser.csproj"
        EntryAssembly = "ECL.Browser.dll"
        Capabilities = @(
            [ordered]@{ id = "ecl.additions.self-data.read"; version = "1.0.0"; required = $true; purpose = "读取隔离 Profile、书签、站点权限与用户内容保护规则。" },
            [ordered]@{ id = "ecl.additions.self-data.write"; version = "1.0.0"; required = $true; purpose = "保存持久化 Profile 元数据与用户自定义过滤规则；临时会话关闭自动清理。" },
            [ordered]@{ id = "ecl.additions.temp-workspace.read"; version = "1.0.0"; required = $false; purpose = "读取隔离临时工作区中的下载暂存文件与本地拦截页缓存。" },
            [ordered]@{ id = "ecl.additions.temp-workspace.write"; version = "1.0.0"; required = $false; purpose = "在隔离临时工作区暂存待安全扫描的下载文件。" },
            [ordered]@{ id = "ecl.additions.file.export"; version = "1.0.0"; required = $false; purpose = "经宿主保存确认对话框将已下载文件导出到用户指定目录。" }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.Browser.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.Browser.dll")
        }
    },
    @{
        Id = "ecl.recipe-explorer"
        Version = "0.1.0"
        Kind = "feature"
        DataSchemaVersion = 0
        Project = Join-Path $RepositoryRoot "additions\recipe-explorer\src\ECL.RecipeExplorer\ECL.RecipeExplorer.csproj"
        EntryAssembly = "ECL.RecipeExplorer.dll"
        Capabilities = @(
            [ordered]@{ id = "ecl.instance.metadata.read"; version = "1.0.0"; required = $true; purpose = "读取目标受管理实例的基础版本与加载器信息。" },
            [ordered]@{ id = "ecl.instance.files.list"; version = "1.0.0"; required = $true; purpose = "列举实例 mods/、saves/*/datapacks/、kubejs/ 与 scripts/ 目录以发现归档与魔改脚本。" },
            [ordered]@{ id = "ecl.instance.files.read"; version = "1.0.0"; required = $true; purpose = "读取实例内可选的 L3 运行时配方快照（.ecl/recipe-snapshot.json）。" },
            [ordered]@{ id = "ecl.instance.files.stream.read"; version = "1.0.0"; required = $true; purpose = "通过宿主受控流式通道读取实例内的原版 JAR、模组 JAR 与数据包归档来源。" },
            [ordered]@{ id = "ecl.additions.archive.read"; version = "1.0.0"; required = $true; purpose = "只读解析原版 JAR、模组 JAR 与数据包 ZIP 中的配方、标签与语言 JSON。" },
            [ordered]@{ id = "ecl.additions.self-data.read"; version = "1.0.0"; required = $false; purpose = "读取已缓存的索引元数据与导入的运行时快照。" },
            [ordered]@{ id = "ecl.additions.self-data.write"; version = "1.0.0"; required = $false; purpose = "持久化实例配方索引元数据与用户导入的 L3 运行时快照。" }
        )
        Files = {
            param($entry)
            $bin = Join-Path (Split-Path $entry.Project -Parent) "bin\$Configuration\net10.0\ECL.RecipeExplorer.dll"
            @(Read-PackageFile -SourcePath $bin -PackagePath "ECL.RecipeExplorer.dll")
        }
    }
)

$additionsRepository = "hellokug2699/Ender-Craft-Launcher-Additions"
$built = @{}
foreach ($definition in $definitions) {
    if ($Only.Count -gt 0 -and ($Only -notcontains $definition.Id)) {
        continue
    }

    if (-not [string]::IsNullOrWhiteSpace($definition.Project) -and -not $built.ContainsKey($definition.Project)) {
        Build-ModuleProject -ProjectPath $definition.Project
        $built[$definition.Project] = $true
    }

    $files = & $definition.Files $definition
    $result = Write-AdditionPackage `
        -Id $definition.Id `
        -Version $definition.Version `
        -EntryAssembly $definition.EntryAssembly `
        -DataSchemaVersion $definition.DataSchemaVersion `
        -Capabilities $definition.Capabilities `
        -Files $files
    $releaseUrl = "https://github.com/$additionsRepository/releases/download/additions-$($result.Id)-$($result.Version)/$($result.Id)-$($result.Version).zip"
    Write-Host ("{0} {1}: {2} bytes  {3}  -> {4}" -f $result.Id, $result.Version, $result.Size, $result.Sha256, $releaseUrl)
}
