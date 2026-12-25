$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$inventoryPath = Join-Path $repoRoot "licenses\visual-assets.json"
$inventory = Get-Content -LiteralPath $inventoryPath -Raw | ConvertFrom-Json
if ($inventory.schemaVersion -ne 1) {
    throw "Unsupported visual asset inventory schema."
}

function Get-RepoHash([string]$RelativePath) {
    $fullPath = Join-Path $repoRoot $RelativePath
    if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf)) {
        throw "Inventoried file is missing: $RelativePath"
    }
    return (Get-FileHash -LiteralPath $fullPath -Algorithm SHA256).Hash.ToLowerInvariant()
}

$inventoried = @{}
foreach ($asset in @($inventory.assets)) {
    foreach ($field in @("id", "path", "name", "rightsHolder", "source", "license", "licenseUrl", "evidence", "sha256")) {
        if ([string]::IsNullOrWhiteSpace([string]$asset.$field)) {
            throw "Visual asset entry is missing '$field'."
        }
    }
    if ($asset.id -in $inventoried.Keys) {
        throw "Duplicate visual asset id: $($asset.id)"
    }
    if ($null -eq $asset.original) {
        throw "Visual asset $($asset.id) must declare original as true or false."
    }
    if ($asset.original -and $asset.license -cne "CC BY-SA 4.0") {
        throw "ECL-authored visual asset $($asset.id) must use the approved CC BY-SA 4.0 license."
    }
    if (-not $asset.original -and $asset.license -ceq "CC BY-SA 4.0") {
        throw "Third-party visual asset $($asset.id) cannot be relicensed as CC BY-SA 4.0 without recorded authority."
    }

    $actualHash = Get-RepoHash ([string]$asset.path)
    if ($actualHash -cne [string]$asset.sha256) {
        throw "Visual asset bytes changed without inventory review: $($asset.path)"
    }
    if ($asset.noticePath) {
        $noticeHash = Get-RepoHash ([string]$asset.noticePath)
        if ($noticeHash -cne [string]$asset.noticeSha256) {
            throw "License/notice text changed without inventory review: $($asset.noticePath)"
        }
    }
    $inventoried[$asset.id] = $asset
}

$trackedVisualExtensions = @(
    ".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg", ".ico", ".bmp",
    ".ttf", ".otf", ".woff", ".woff2"
)
$tracked = @(& git -C $repoRoot ls-files | Where-Object {
    $trackedVisualExtensions -contains [System.IO.Path]::GetExtension($_).ToLowerInvariant()
})
if ($LASTEXITCODE -ne 0) {
    throw "Unable to enumerate tracked visual assets."
}
$inventoriedPaths = @($inventory.assets | ForEach-Object { ([string]$_.path).Replace('\', '/') })
foreach ($path in $tracked) {
    if ($path -notin $inventoriedPaths) {
        throw "Tracked visual asset is absent from licenses/visual-assets.json: $path"
    }
}
foreach ($path in $inventoriedPaths) {
    if ($path -notin $tracked -and $path -notlike "*.xaml") {
        throw "Visual asset inventory contains a file that is not tracked: $path"
    }
}

Write-Host "Visual asset inventory matches all tracked assets ($($inventory.assets.Count) reviewed entries)."
