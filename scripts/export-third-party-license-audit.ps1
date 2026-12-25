param([string]$OutputDirectory = "artifacts/license-audit")
$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$outputRoot = Join-Path $repoRoot $OutputDirectory
$noticeRoot = Join-Path $outputRoot "package-notices"
New-Item -ItemType Directory -Force -Path $noticeRoot | Out-Null

$records = @{}
$assetFiles = @(Get-ChildItem -Path $repoRoot -Filter "project.assets.json" -File -Recurse |
    Where-Object { $_.FullName -notmatch '[\\/]\.git[\\/]' })
if ($assetFiles.Count -eq 0) { throw "No project.assets.json files found. Run dotnet restore before the audit." }

foreach ($assetFile in $assetFiles) {
    $assets = Get-Content -LiteralPath $assetFile.FullName -Raw | ConvertFrom-Json -AsHashtable
    $projectDirectory = Split-Path (Split-Path $assetFile.FullName -Parent) -Parent
    $projectPath = [System.IO.Path]::GetRelativePath($repoRoot, $projectDirectory)
    $packageRoot = @($assets.packageFolders.Keys | Select-Object -First 1)[0]
    foreach ($entry in $assets.libraries.GetEnumerator()) {
        if ($entry.Value.type -ne "package") { continue }
        $separator = $entry.Key.LastIndexOf("/")
        if ($separator -lt 1) { continue }
        $id = $entry.Key.Substring(0, $separator)
        $version = $entry.Key.Substring($separator + 1)
        $key = "$id/$version"
        $packageDirectory = Join-Path (Join-Path $packageRoot $id.ToLowerInvariant()) $version.ToLowerInvariant()
        $nuspecPath = Join-Path $packageDirectory "$($id.ToLowerInvariant()).nuspec"
        $license = "NOASSERTION"
        $licenseType = "unknown"
        $licenseFile = $null
        $licenseUrl = $null
        $copyright = $null
        if (Test-Path -LiteralPath $nuspecPath) {
            [xml]$nuspec = Get-Content -LiteralPath $nuspecPath -Raw
            $metadata = $nuspec.package.metadata
            $copyright = [string]$metadata.copyright
            $licenseUrl = [string]$metadata.licenseUrl
            if ($metadata.license) {
                $licenseType = [string]$metadata.license.type
                if ($licenseType -eq "expression") { $license = [string]$metadata.license.InnerText }
                elseif ($licenseType -eq "file") {
                    $licenseFile = [string]$metadata.license
                    $license = "SEE LICENSE FILE: $licenseFile"
                } else { $license = "UNRECOGNIZED LICENSE METADATA" }
            } elseif ($licenseUrl) {
                $license = "LEGACY LICENSE URL (REVIEW REQUIRED): $licenseUrl"
                $licenseType = "legacy-url"
            }
        } else { $license = "NUSPEC MISSING — REVIEW REQUIRED" }

        if (-not $records.ContainsKey($key)) {
            $records[$key] = [ordered]@{
                id = $id; version = $version; license = $license; licenseMetadataType = $licenseType
                licenseFile = $licenseFile; legacyLicenseUrl = $licenseUrl; copyright = $copyright
                sha512 = [string]$entry.Value.sha512; projects = @(); noticeFiles = @()
                packageDirectory = $packageDirectory
            }
        }
        if ($projectPath -notin $records[$key].projects) { $records[$key].projects += $projectPath }
    }
}

foreach ($record in $records.Values) {
    $safeId = $record.id -replace '[^A-Za-z0-9._-]', '_'
    $destination = Join-Path (Join-Path $noticeRoot $safeId) $record.version
    New-Item -ItemType Directory -Force -Path $destination | Out-Null
    if (Test-Path -LiteralPath $record.packageDirectory) {
        $noticeFiles = @(Get-ChildItem -LiteralPath $record.packageDirectory -File -Recurse |
            Where-Object { $_.Name -match '^(LICENSE|LICENCE|COPYING|NOTICE|PATENTS)(\.|$|[-_])' })
        foreach ($file in $noticeFiles) {
            $relative = [System.IO.Path]::GetRelativePath($record.packageDirectory, $file.FullName)
            $target = Join-Path $destination $relative
            New-Item -ItemType Directory -Force -Path (Split-Path $target -Parent) | Out-Null
            Copy-Item -LiteralPath $file.FullName -Destination $target -Force
            $record.noticeFiles += $relative
        }
    }
    $record.Remove("packageDirectory")
}

$runtimeList = @()
$dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
$dotnetRoot = $null
if ($dotnetCommand) {
    $dotnetRoot = Split-Path $dotnetCommand.Source -Parent
    $runtimeList = @(dotnet --list-runtimes 2>&1 | ForEach-Object { [string]$_ })
    foreach ($name in @("LICENSE.txt", "ThirdPartyNotices.txt")) {
        $source = Join-Path $dotnetRoot $name
        if (Test-Path -LiteralPath $source) {
            Copy-Item -LiteralPath $source -Destination (Join-Path $outputRoot "dotnet-$name") -Force
        }
    }
}

$report = [ordered]@{
    generatedAtUtc = [DateTime]::UtcNow.ToString("O")
    commit = $env:GITHUB_SHA
    branch = $env:GITHUB_REF_NAME
    projectsRestored = @($assetFiles | ForEach-Object {
        [System.IO.Path]::GetRelativePath($repoRoot, (Split-Path (Split-Path $_.FullName -Parent) -Parent))
    } | Sort-Object -Unique)
    packageCount = $records.Count
    packages = @($records.Values | Sort-Object id, version)
    dotnetRuntimes = $runtimeList
    dotnetRoot = $dotnetRoot
    auditLimitations = @(
        "NuGet package license metadata and package-provided LICENSE/NOTICE/COPYING/PATENTS files are read from the restored package cache.",
        "A package license expression does not prove that every embedded asset has the same license; package notices require individual review.",
        "The .NET runtime notice files are copied when present in the installed SDK root; verify they correspond to the runtime pack used by each self-contained publish.",
        "User-downloaded Minecraft, mod, modpack, resource-pack, shader-pack, and other user content is outside the ECL application dependency inventory."
    )
}
$report | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $outputRoot "nuget-license-audit.json") -Encoding utf8
$markdown = [System.Collections.Generic.List[string]]::new()
$markdown.Add("# Resolved NuGet License Audit")
$markdown.Add("")
$markdown.Add("- Commit: $env:GITHUB_SHA")
$markdown.Add("- Branch: $env:GITHUB_REF_NAME")
$markdown.Add("- Restored projects: $($assetFiles.Count)")
$markdown.Add("- Distinct package ID/version pairs: $($records.Count)")
$markdown.Add("")
$markdown.Add("| Package | Version | License metadata | Projects | Notice files |")
$markdown.Add("| --- | --- | --- | --- | --- |")
foreach ($record in ($records.Values | Sort-Object id, version)) {
    $projects = ($record.projects -join ", ").Replace("|", "\\|")
    $notices = ($record.noticeFiles -join ", ").Replace("|", "\\|")
    $licenseText = ([string]$record.license).Replace("|", "\\|")
    $markdown.Add("| $($record.id) | $($record.version) | $licenseText | $projects | $notices |")
}
$markdown.Add("")
$markdown.Add("Review every NOASSERTION, legacy URL, missing nuspec, and file-based license. Package-provided notice files are preserved under package-notices.")
$markdown -join "`n" | Set-Content -LiteralPath (Join-Path $outputRoot "nuget-license-audit.md") -Encoding utf8
Write-Host "Resolved $($records.Count) distinct NuGet package ID/version pairs from $($assetFiles.Count) restored projects."
Write-Host "License audit written to $outputRoot"
