# SPDX-License-Identifier: GPL-3.0-only
param(
    [string]$RepositoryRoot = "",
    [string]$JdkRoot = "",
    [string]$AgentVersion = "0.2.0"
)

# 编译 ECL Minecraft Audio Bridge Java Agent 多版本构件（Java 8 / 17 / 21 / 25 及通用 Multi-Release JAR），
# 并生成含真实 SHA-256 摘要的 agent/build/aba-catalog.json。

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
}

$agentRoot = Join-Path $RepositoryRoot "additions\music-player\agent"
$srcBase = Join-Path $agentRoot "src"
$srcJava9 = Join-Path $agentRoot "src-java9"
$buildDir = Join-Path $agentRoot "build"
$stagingDir = Join-Path $buildDir "_staging"

New-Item -ItemType Directory -Force -Path $buildDir | Out-Null
if (Test-Path $stagingDir) {
    Remove-Item -Recurse -Force $stagingDir
}
New-Item -ItemType Directory -Force -Path $stagingDir | Out-Null

function Get-Sha256Lower {
    param([string]$FilePath)
    $bytes = [System.IO.File]::ReadAllBytes($FilePath)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        return ([System.BitConverter]::ToString($sha.ComputeHash($bytes)) -replace "-", "").ToLowerInvariant()
    }
    finally {
        $sha.Dispose()
    }
}

function Find-JdkCandidates {
    param([string]$ExplicitRoot)
    $roots = @()
    if (-not [string]::IsNullOrWhiteSpace($ExplicitRoot) -and (Test-Path $ExplicitRoot)) {
        $roots += $ExplicitRoot
    }
    if (-not [string]::IsNullOrWhiteSpace($env:ECL_JDK_ROOT) -and (Test-Path $env:ECL_JDK_ROOT)) {
        $roots += $env:ECL_JDK_ROOT
    }
    if (-not [string]::IsNullOrWhiteSpace($env:JAVA_HOME) -and (Test-Path $env:JAVA_HOME)) {
        $roots += $env:JAVA_HOME
        $parent = Split-Path $env:JAVA_HOME -Parent
        if (-not [string]::IsNullOrWhiteSpace($parent) -and (Test-Path $parent)) {
            $roots += $parent
        }
    }
    foreach ($defaultRoot in @("C:\Program Files\Java", "C:\Program Files\Eclipse Adoptium", "C:\Program Files\Microsoft")) {
        if (Test-Path $defaultRoot) {
            $roots += $defaultRoot
        }
    }

    $found = @{}
    foreach ($root in ($roots | Select-Object -Unique)) {
        $candidates = @($root)
        if (Test-Path $root) {
            $candidates += (Get-ChildItem -Path $root -Directory -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName })
        }
        foreach ($dir in $candidates) {
            $javac = Join-Path $dir "bin\javac.exe"
            $jar = Join-Path $dir "bin\jar.exe"
            if ((Test-Path $javac) -and (Test-Path $jar)) {
                $prevEap = $ErrorActionPreference
                $ErrorActionPreference = "Continue"
                try {
                    $verOut = (& $javac -version 2>&1 | Out-String).Trim()
                }
                finally {
                    $ErrorActionPreference = $prevEap
                }
                if ($verOut -match 'javac\s+1\.(\d+)') {
                    $major = [int]$Matches[1]
                }
                elseif ($verOut -match 'javac\s+(\d+)') {
                    $major = [int]$Matches[1]
                }
                else {
                    continue
                }
                if (-not $found.ContainsKey($major)) {
                    $found[$major] = [pscustomobject]@{
                        Major = $major
                        Home = $dir
                        Javac = $javac
                        Jar = $jar
                        Java = (Join-Path $dir "bin\java.exe")
                        VersionText = $verOut
                    }
                }
            }
        }
    }
    return $found
}

$jdks = Find-JdkCandidates -ExplicitRoot $JdkRoot
Write-Host "Discovered JDKs:"
foreach ($key in ($jdks.Keys | Sort-Object)) {
    Write-Host ("  Java {0}: {1} ({2})" -f $key, $jdks[$key].Home, $jdks[$key].VersionText)
}

function Resolve-CompilerForTarget {
    param([int]$TargetMajor)
    if ($jdks.ContainsKey($TargetMajor)) {
        return $jdks[$TargetMajor]
    }
    $higher = $jdks.Keys | Where-Object { $_ -ge $TargetMajor } | Sort-Object | Select-Object -First 1
    if ($null -ne $higher) {
        return $jdks[$higher]
    }
    throw "No JDK >= $TargetMajor available to compile Java $TargetMajor ABA target."
}

$targets = @(
    [ordered]@{
        VariantId = "aba-legacy-java8"
        DisplayName = "Audio Bridge Agent (Java 8 · 经典版 1.7.10–1.16.5)"
        FileName = "ecl-audio-bridge-agent-java8.jar"
        BytecodeJavaMajor = 8
        MinJavaMajor = 8
        MaxJavaMajor = 26
        MinecraftRange = "1.7.10–1.16.5"
        SupportedLoaders = @("vanilla", "forge", "fabric")
        VolumeApiFamily = "legacy-float"
        UseJava9Opener = $false
        Notes = "原生 Java 8 字节码（classfile v52），适配 Minecraft 1.7.10–1.16.5（Vanilla / Forge LaunchWrapper & ModLauncher / Fabric 1.14–1.16.5）的 GameSettings/Options float 音量接口。"
    },
    [ordered]@{
        VariantId = "aba-modern-java17"
        DisplayName = "Audio Bridge Agent (Java 17 · 过渡与现代版 1.17–1.20.4)"
        FileName = "ecl-audio-bridge-agent-java17.jar"
        BytecodeJavaMajor = 17
        MinJavaMajor = 17
        MaxJavaMajor = 26
        MinecraftRange = "1.17–1.20.4"
        SupportedLoaders = @("vanilla", "fabric", "forge", "neoforge")
        VolumeApiFamily = "hybrid-1.17-1.20"
        UseJava9Opener = $true
        Notes = "原生 Java 17 字节码（classfile v61）+ JPMS redefineModule，同时兼容 1.17–1.18.2 float 接口与 1.19–1.20.4 OptionInstance<Double>（Fabric Intermediary / Forge SRG / NeoForge Mojang）。"
    },
    [ordered]@{
        VariantId = "aba-modern-java21"
        DisplayName = "Audio Bridge Agent (Java 21 · 现代版 1.20.5–1.21.x & Cleanroom)"
        FileName = "ecl-audio-bridge-agent-java21.jar"
        BytecodeJavaMajor = 21
        MinJavaMajor = 21
        MaxJavaMajor = 26
        MinecraftRange = "1.20.5–1.21.11 / Cleanroom 1.12.2"
        SupportedLoaders = @("vanilla", "fabric", "forge", "neoforge", "cleanroom")
        VolumeApiFamily = "option-instance-double-and-cleanroom"
        UseJava9Opener = $true
        Notes = "原生 Java 21 字节码（classfile v65）+ JPMS redefineModule，适配 Minecraft 1.20.5–1.21.x（Vanilla / Fabric / Forge / NeoForge）及运行在 Java 21+ 的 Cleanroom 1.12.2。"
    },
    [ordered]@{
        VariantId = "aba-next-java25"
        DisplayName = "Audio Bridge Agent (Java 25 · 新一代非混淆版 26.1+)"
        FileName = "ecl-audio-bridge-agent-java25.jar"
        BytecodeJavaMajor = 25
        MinJavaMajor = 25
        MaxJavaMajor = 26
        MinecraftRange = "26.1+"
        SupportedLoaders = @("vanilla", "fabric", "neoforge", "forge")
        VolumeApiFamily = "unobfuscated-26+"
        UseJava9Opener = $true
        Notes = "原生 Java 25 字节码（classfile v69）+ JPMS redefineModule，针对 Minecraft 26.1+（Java 25+ 官方非混淆 Mojang 映射）的 OptionInstance<Double> 与 SoundManager 音量接口优化。"
    }
)

$agentSource = Join-Path $srcBase "org\endercraftlauncher\audiobridge\EclAudioBridgeAgent.java"
$openerJava8Source = Join-Path $srcBase "org\endercraftlauncher\audiobridge\JpmsModuleOpener.java"
$openerJava9Source = Join-Path $srcJava9 "org\endercraftlauncher\audiobridge\JpmsModuleOpener.java"

$catalogVariants = @()

foreach ($t in $targets) {
    $jdk = Resolve-CompilerForTarget -TargetMajor $t.BytecodeJavaMajor
    $outClasses = Join-Path $stagingDir $t.VariantId
    New-Item -ItemType Directory -Force -Path $outClasses | Out-Null

    $sources = if ($t.UseJava9Opener) { @($agentSource, $openerJava9Source) } else { @($agentSource, $openerJava8Source) }

    if ($jdk.Major -eq 8) {
        & $jdk.Javac -encoding UTF-8 -source 8 -target 8 -d $outClasses @sources
    }
    else {
        & $jdk.Javac -encoding UTF-8 --release $t.BytecodeJavaMajor -d $outClasses @sources
    }
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to compile $($t.VariantId) using $($jdk.Javac)"
    }

    $manifestPath = Join-Path $stagingDir "$($t.VariantId)-MANIFEST.MF"
    $manifestContent = @(
        "Manifest-Version: 1.0"
        "Premain-Class: org.endercraftlauncher.audiobridge.EclAudioBridgeAgent"
        "Can-Redefine-Classes: false"
        "Can-Retransform-Classes: false"
        "Implementation-Title: ECL Minecraft Audio Bridge Agent ($($t.VariantId))"
        "Implementation-Version: $AgentVersion"
        "X-ECL-ABA-Variant: $($t.VariantId)"
        "X-ECL-ABA-Target-Java: $($t.BytecodeJavaMajor)"
        ""
    ) -join "`r`n"
    [System.IO.File]::WriteAllText($manifestPath, $manifestContent, [System.Text.UTF8Encoding]::new($false))

    $jarPath = Join-Path $buildDir $t.FileName
    if (Test-Path $jarPath) { Remove-Item $jarPath -Force }
    & $jdk.Jar cfm $jarPath $manifestPath -C $outClasses .
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to package $($t.FileName)"
    }

    $sha = Get-Sha256Lower -FilePath $jarPath
    $size = (Get-Item $jarPath).Length
    Write-Host ("Built {0} (Java {1} via JDK {2}): {3} bytes  {4}" -f $t.FileName, $t.BytecodeJavaMajor, $jdk.Major, $size, $sha)

    $catalogVariants += [ordered]@{
        variantId = $t.VariantId
        displayName = $t.DisplayName
        version = $AgentVersion
        relativePath = "agent/$($t.FileName)"
        sha256 = $sha
        sizeBytes = $size
        bytecodeJavaMajor = $t.BytecodeJavaMajor
        minJavaMajor = $t.MinJavaMajor
        maxJavaMajor = $t.MaxJavaMajor
        minecraftRange = $t.MinecraftRange
        supportedLoaders = $t.SupportedLoaders
        volumeApiFamily = $t.VolumeApiFamily
        jpmsModuleSupport = $t.UseJava9Opener
        notes = $t.Notes
    }
}

# Build universal Multi-Release JAR (Java 8 baseline + META-INF/versions/17 JPMS opener) for backward compatibility
$jdk17 = Resolve-CompilerForTarget -TargetMajor 17
$universalBase = Join-Path $stagingDir "aba-legacy-java8"
$universalV17 = Join-Path $stagingDir "universal-v17"
New-Item -ItemType Directory -Force -Path $universalV17 | Out-Null
& $jdk17.Javac -encoding UTF-8 --release 17 -d $universalV17 $openerJava9Source
if ($LASTEXITCODE -ne 0) {
    throw "Failed to compile Java 17 multi-release overlay"
}

$universalManifest = Join-Path $stagingDir "universal-MANIFEST.MF"
$universalManifestContent = @(
    "Manifest-Version: 1.0"
    "Multi-Release: true"
    "Premain-Class: org.endercraftlauncher.audiobridge.EclAudioBridgeAgent"
    "Can-Redefine-Classes: false"
    "Can-Retransform-Classes: false"
    "Implementation-Title: ECL Minecraft Audio Bridge Agent (Universal Multi-Release)"
    "Implementation-Version: $AgentVersion"
    "X-ECL-ABA-Variant: aba-universal-mr"
    "X-ECL-ABA-Target-Java: 8+"
    ""
) -join "`r`n"
[System.IO.File]::WriteAllText($universalManifest, $universalManifestContent, [System.Text.UTF8Encoding]::new($false))

$universalJarPath = Join-Path $buildDir "ecl-audio-bridge-agent.jar"
if (Test-Path $universalJarPath) { Remove-Item $universalJarPath -Force }
& $jdk17.Jar cfm $universalJarPath $universalManifest -C $universalBase . --release 17 -C $universalV17 .
if ($LASTEXITCODE -ne 0) {
    throw "Failed to package universal Multi-Release ecl-audio-bridge-agent.jar"
}
$universalSha = Get-Sha256Lower -FilePath $universalJarPath
$universalSize = (Get-Item $universalJarPath).Length
Write-Host ("Built ecl-audio-bridge-agent.jar (Universal MR Java 8+/17+): {0} bytes  {1}" -f $universalSize, $universalSha)

$catalogVariants += [ordered]@{
    variantId = "aba-universal-mr"
    displayName = "Audio Bridge Agent (Universal Multi-Release · Java 8–26 兜底版)"
    version = $AgentVersion
    relativePath = "agent/ecl-audio-bridge-agent.jar"
    sha256 = $universalSha
    sizeBytes = $universalSize
    bytecodeJavaMajor = 8
    minJavaMajor = 8
    maxJavaMajor = 26
    minecraftRange = "1.7.10–26.1+ (Fallback)"
    supportedLoaders = @("vanilla", "forge", "fabric", "neoforge", "cleanroom")
    volumeApiFamily = "universal-multi-release"
    jpmsModuleSupport = $true
    notes = "Java 8 基线 + META-INF/versions/17 Multi-Release JAR，用于未知版本或自定义 Java 运行时的兼容兜底。"
}

$catalog = [ordered]@{
    schemaVersion = 1
    agentVersion = $AgentVersion
    variants = $catalogVariants
}
$catalogPath = Join-Path $buildDir "aba-catalog.json"
[System.IO.File]::WriteAllText($catalogPath, ($catalog | ConvertTo-Json -Depth 10), [System.Text.UTF8Encoding]::new($false))
Write-Host "Wrote $catalogPath"

Remove-Item -Recurse -Force $stagingDir
