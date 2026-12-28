param(
    [string]$RepositoryRoot = "",
    [string]$OutputDirectory = "",
    [string]$Configuration = "Release",
    [string[]]$Only = @()
)

# 构建并打包 P1 排名 2–5 的官方 Additions。脚本只产生可校验的包文件，不修改 catalog 或上传资产；
# 发布仍需在具备 GitHub 连接的环境上传 Release Asset、更新 catalog 并由私钥签名。

$ErrorActionPreference = "Stop"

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
    & dotnet build $ProjectPath -c $Configuration --nologo | Out-Host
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
    }
)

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
    Write-Host ("{0} {1}: {2} bytes  {3}" -f $result.Id, $result.Version, $result.Size, $result.Sha256)
}
