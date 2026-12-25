param(
    [switch]$Check,
    [switch]$UpdateBaseline
)

$ErrorActionPreference = "Stop"
if ($Check -eq $UpdateBaseline) {
    throw "Choose exactly one of -Check or -UpdateBaseline."
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$reviewPath = Join-Path $repoRoot "licenses\package-review.json"
$baselinePath = Join-Path $repoRoot "licenses\nuget-baseline.json"
$review = Get-Content -LiteralPath $reviewPath -Raw | ConvertFrom-Json
$allowedLicenses = @($review.allowedLicenses |
    ForEach-Object { ([string]$_).Trim() } |
    Sort-Object -Unique)

$assetFiles = @(Get-ChildItem -Path $repoRoot -Filter "project.assets.json" -File -Recurse |
    Where-Object { $_.FullName -notmatch '[\\/](\.git|artifacts|bin)[\\/]' })
if ($assetFiles.Count -eq 0) {
    throw "No project.assets.json files found. Run dotnet restore before checking the license baseline."
}

$packages = @{}
foreach ($assetFile in $assetFiles) {
    $assets = Get-Content -LiteralPath $assetFile.FullName -Raw | ConvertFrom-Json -AsHashtable
    $packageRoot = @($assets.packageFolders.Keys | Select-Object -First 1)[0]
    foreach ($entry in $assets.libraries.GetEnumerator()) {
        if ($entry.Value.type -ne "package") { continue }
        $separator = $entry.Key.LastIndexOf("/")
        if ($separator -lt 1) { continue }
        $id = $entry.Key.Substring(0, $separator)
        $version = $entry.Key.Substring($separator + 1)
        $key = "$($id.ToLowerInvariant())/$version"
        if ($packages.ContainsKey($key)) { continue }

        $packageDirectory = Join-Path (Join-Path $packageRoot $id.ToLowerInvariant()) $version.ToLowerInvariant()
        $nuspecPath = Join-Path $packageDirectory "$($id.ToLowerInvariant()).nuspec"
        if (-not (Test-Path -LiteralPath $nuspecPath)) {
            throw "Package $id $version has no readable nuspec: $nuspecPath"
        }

        [xml]$nuspec = Get-Content -LiteralPath $nuspecPath -Raw
        $metadata = $nuspec.package.metadata
        $licenseType = [string]$metadata.license.type
        $declaredLicense = ""
        if ($metadata.license) {
            if ($licenseType -eq "expression") {
                $declaredLicense = ([string]$metadata.license.InnerText).Trim()
            }
            elseif ($licenseType -eq "file") {
                $declaredLicense = "SEE LICENSE FILE: $([string]$metadata.license.InnerText)"
            }
        }
        elseif ($metadata.licenseUrl) {
            $declaredLicense = "LEGACY LICENSE URL: $([string]$metadata.licenseUrl)"
            $licenseType = "legacy-url"
        }
        if ([string]::IsNullOrWhiteSpace($declaredLicense)) {
            throw "Package $id $version has no reviewable license metadata."
        }

        $conditional = @($review.conditionalPackages | Where-Object {
            ([string]$_.id).Equals($id, [StringComparison]::OrdinalIgnoreCase) -and
            [string]$_.version -ceq $version
        })
        if ($conditional.Count -gt 1) {
            throw "Conditional package $id $version has more than one review record."
        }
        $override = @($review.reviewedPackages | Where-Object {
            ([string]$_.id).Equals($id, [StringComparison]::OrdinalIgnoreCase) -and
            [string]$_.version -ceq $version
        })
        if ($override.Count -gt 1) {
            throw "Package $id $version has more than one manual review record."
        }

        $reviewedLicense = $declaredLicense
        $reviewReference = $null
        if ($conditional.Count -eq 1) {
            if ([string]$conditional[0].declaredLicense -cne $declaredLicense) {
                throw "Conditional package $id $version changed its declared license metadata; review it again."
            }
            $reviewedLicense = ([string]$conditional[0].reviewedLicense).Trim()
            $reviewReference = [string]$conditional[0].sourceUrl
        }
        elseif ($override.Count -eq 1) {
            if ([string]$override[0].declaredLicense -cne $declaredLicense) {
                throw "Reviewed package $id $version changed its declared license metadata; review it again."
            }
            $reviewedLicense = ([string]$override[0].reviewedLicense).Trim()
            $reviewReference = [string]$override[0].sourceUrl
        }
        if ($reviewedLicense -notin $allowedLicenses) {
            throw "Package $id $version resolves to unreviewed license '$reviewedLicense'. Add an evidence-backed review only after compatibility review."
        }
        if ($conditional.Count -eq 1) {
            continue
        }

        $noticeFiles = @(Get-ChildItem -LiteralPath $packageDirectory -File -Recurse |
            Where-Object { $_.Name -match '^(LICENSE|LICENCE|COPYING|NOTICE|PATENTS)(\.|$|[-_])' } |
            ForEach-Object { [System.IO.Path]::GetRelativePath($packageDirectory, $_.FullName).Replace('\', '/') } |
            Sort-Object)
        $packages[$key] = [ordered]@{
            id = $id
            version = $version
            declaredLicense = $declaredLicense
            reviewedLicense = $reviewedLicense
            licenseMetadataType = $licenseType
            copyright = ([string]$metadata.copyright).Trim()
            packageSha512 = ([string]$entry.Value.sha512).Trim()
            noticeFiles = $noticeFiles
            reviewReference = $reviewReference
        }
    }
}

$current = [ordered]@{
    schemaVersion = 1
    scope = "Resolved NuGet dependency closure restored from project.assets.json files."
    packages = @($packages.Values | Sort-Object @{ Expression = { ([string]$_.id).ToLowerInvariant() } }, version)
    conditionalPackages = @($review.conditionalPackages |
        Sort-Object @{ Expression = { ([string]$_.id).ToLowerInvariant() } }, version |
        ForEach-Object {
            [ordered]@{
                id = [string]$_.id
                version = [string]$_.version
                reviewedLicense = [string]$_.reviewedLicense
                sourceUrl = [string]$_.sourceUrl
                context = "self-contained single-file publish"
            }
        })
}
$currentJson = $current | ConvertTo-Json -Depth 12

if ($UpdateBaseline) {
    New-Item -ItemType Directory -Force -Path (Split-Path $baselinePath -Parent) | Out-Null
    [System.IO.File]::WriteAllText($baselinePath, $currentJson + "`n", [System.Text.UTF8Encoding]::new($false))
    Write-Host "License baseline updated with $($current.packages.Count) ordinary and $($current.conditionalPackages.Count) conditional NuGet package ID/version pairs."
    exit 0
}

if (-not (Test-Path -LiteralPath $baselinePath)) {
    throw "License baseline is missing: $baselinePath"
}
$baseline = Get-Content -LiteralPath $baselinePath -Raw | ConvertFrom-Json
function Convert-PackageToCanonicalJson($Package) {
    return ([ordered]@{
        id = [string]$Package.id
        version = [string]$Package.version
        declaredLicense = [string]$Package.declaredLicense
        reviewedLicense = [string]$Package.reviewedLicense
        licenseMetadataType = [string]$Package.licenseMetadataType
        copyright = [string]$Package.copyright
        packageSha512 = [string]$Package.packageSha512
        noticeFiles = @($Package.noticeFiles | ForEach-Object { [string]$_ })
        reviewReference = if ($null -eq $Package.reviewReference) { $null } else { [string]$Package.reviewReference }
    } | ConvertTo-Json -Depth 6 -Compress)
}

$mismatch = $false
$expectedByKey = @{}
foreach ($package in $baseline.packages) {
    $expectedByKey["$(([string]$package.id).ToLowerInvariant())/$(([string]$package.version))"] = $package
}
foreach ($package in $current.packages) {
    $key = "$(([string]$package.id).ToLowerInvariant())/$(([string]$package.version))"
    if (-not $expectedByKey.ContainsKey($key)) {
        Write-Error "New or upgraded package: $($package.id) $($package.version)"
        $mismatch = $true
        continue
    }
    $expected = Convert-PackageToCanonicalJson $expectedByKey[$key]
    $actual = Convert-PackageToCanonicalJson $package
    if ($expected -cne $actual) {
        Write-Error "Package metadata changed: $($package.id) $($package.version)"
        $mismatch = $true
    }
    $expectedByKey.Remove($key)
}
foreach ($removed in $expectedByKey.Values) {
    Write-Error "Package removed from the resolved graph: $($removed.id) $($removed.version)"
    $mismatch = $true
}
if ($mismatch) {
    throw "Resolved NuGet packages differ from licenses/nuget-baseline.json. Review the change, then run scripts/sync-license-baseline.ps1 -UpdateBaseline."
}

Write-Host "Resolved NuGet dependency closure matches the reviewed baseline ($($current.packages.Count) ordinary, $($current.conditionalPackages.Count) conditional packages)."
