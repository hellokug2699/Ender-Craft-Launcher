param(
    [Parameter(Mandatory = $true)][ValidateSet("main", "dev", "nightly")][string]$Channel,
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$ReleaseDirectory,
    [Parameter(Mandatory = $true)][string]$SigningKeyPath,
    [Parameter(Mandatory = $true)][string]$KeyId,
    [Parameter(Mandatory = $true)][string]$TrustStorePath,
    [string]$FeedRoot = "artifacts/channel-feed",
    [string]$Repository = "hellokug2699/Ender-Craft-Launcher"
)

$ErrorActionPreference = "Stop"
. "$PSScriptRoot/package-url-validation.ps1"
$ProgressPreference = "SilentlyContinue"
if ([string]::IsNullOrWhiteSpace($env:GH_TOKEN)) { throw "GH_TOKEN is required." }
if ([string]::IsNullOrWhiteSpace($env:CLOUDFLARE_ACCOUNT_ID) -or
    [string]::IsNullOrWhiteSpace($env:CLOUDFLARE_API_TOKEN)) {
    throw "Cloudflare Pages credentials are required."
}
foreach ($required in @($SigningKeyPath, $TrustStorePath)) {
    if (-not (Test-Path $required)) { throw "Required signing material not found: $required" }
}

$ReleaseDirectory = (Resolve-Path $ReleaseDirectory).Path
$FeedRoot = [System.IO.Path]::GetFullPath($FeedRoot)
$workRoot = Join-Path $env:RUNNER_TEMP "ecl-feed-publish"
$storeRoot = Join-Path $workRoot "packages-store"
$legacyRoot = Join-Path $workRoot "legacy"
if (Test-Path $workRoot) { Remove-Item $workRoot -Recurse -Force }
if (Test-Path $FeedRoot) { Remove-Item $FeedRoot -Recurse -Force }
New-Item -ItemType Directory -Force -Path $workRoot, $legacyRoot, $FeedRoot | Out-Null
$feedHeaders = "/*`n  Cache-Control: no-store`n"
[System.IO.File]::WriteAllText(
    (Join-Path $FeedRoot "_headers"),
    $feedHeaders,
    [System.Text.UTF8Encoding]::new($false))

$trust = Get-Content $TrustStorePath -Raw | ConvertFrom-Json
$privatePem = Get-Content $SigningKeyPath -Raw
$auth = [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes("x-access-token:$env:GH_TOKEN"))

function Invoke-Git([string[]]$Arguments) {
    & git -C $storeRoot @Arguments
    if ($LASTEXITCODE -ne 0) { throw "git $($Arguments -join ' ') failed with exit code $LASTEXITCODE" }
}

function Test-ManifestSignature([string]$ManifestPath, [string]$SignaturePath) {
    $envelope = Get-Content $SignaturePath -Raw | ConvertFrom-Json
    if ($envelope.schemaVersion -ne 1 -or $envelope.algorithm -ne "RSA-PSS-SHA256") {
        throw "Unsupported signature envelope."
    }
    $key = @($trust.keys | Where-Object { $_.keyId -ceq $envelope.keyId } | Select-Object -First 1)
    if ($key.Count -ne 1) { throw "Unknown signing key id: $($envelope.keyId)" }
    $rsa = [System.Security.Cryptography.RSA]::Create()
    try {
        $rsa.ImportFromPem([string]$key[0].publicKey)
        $valid = $rsa.VerifyData(
            [System.IO.File]::ReadAllBytes($ManifestPath),
            [Convert]::FromBase64String([string]$envelope.signature),
            [System.Security.Cryptography.HashAlgorithmName]::SHA256,
            [System.Security.Cryptography.RSASignaturePadding]::Pss)
    }
    finally { $rsa.Dispose() }
    if (-not $valid) { throw "Existing channel Manifest signature verification failed." }
}

function Compare-ReleaseVersion([string]$Left, [string]$Right) {
    $pattern = '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$'
    $leftMatch = [regex]::Match($Left, $pattern, [System.Text.RegularExpressions.RegexOptions]::CultureInvariant)
    $rightMatch = [regex]::Match($Right, $pattern, [System.Text.RegularExpressions.RegexOptions]::CultureInvariant)
    if (-not $leftMatch.Success -or -not $rightMatch.Success) {
        throw "Cannot compare release versions '$Left' and '$Right'."
    }
    foreach ($group in @(1, 2, 3)) {
        $numeric = [decimal]::Parse($leftMatch.Groups[$group].Value, [Globalization.CultureInfo]::InvariantCulture).CompareTo(
            [decimal]::Parse($rightMatch.Groups[$group].Value, [Globalization.CultureInfo]::InvariantCulture))
        if ($numeric -ne 0) { return [Math]::Sign($numeric) }
    }
    $leftPre = $leftMatch.Groups[4].Value
    $rightPre = $rightMatch.Groups[4].Value
    if (-not $leftPre -or -not $rightPre) {
        if ($leftPre -eq $rightPre) { return 0 }
        if ($leftPre) { return -1 }
        return 1
    }
    $leftParts = $leftPre.Split('.')
    $rightParts = $rightPre.Split('.')
    for ($index = 0; $index -lt [Math]::Min($leftParts.Length, $rightParts.Length); $index++) {
        $leftNumber = [decimal]0
        $rightNumber = [decimal]0
        $leftNumeric = [decimal]::TryParse(
            $leftParts[$index],
            [Globalization.NumberStyles]::None,
            [Globalization.CultureInfo]::InvariantCulture,
            [ref]$leftNumber)
        $rightNumeric = [decimal]::TryParse(
            $rightParts[$index],
            [Globalization.NumberStyles]::None,
            [Globalization.CultureInfo]::InvariantCulture,
            [ref]$rightNumber)
        if ($leftNumeric -and $rightNumeric) {
            $numeric = $leftNumber.CompareTo($rightNumber)
            if ($numeric -ne 0) { return [Math]::Sign($numeric) }
        }
        elseif ($leftNumeric -ne $rightNumeric) {
            if ($leftNumeric) { return -1 }
            return 1
        }
        else {
            $text = [string]::Compare($leftParts[$index], $rightParts[$index], [StringComparison]::OrdinalIgnoreCase)
            if ($text -ne 0) { return [Math]::Sign($text) }
        }
    }
    return [Math]::Sign($leftParts.Length.CompareTo($rightParts.Length))
}

function Get-PublishedFeedFile([string]$Url, [string]$Destination) {
    # -OutFile 模式下 Invoke-WebRequest 的 StatusCode 恒为 0（即使响应是 200/404），
    # 因此不能按状态码判断；只有 404 视为“尚未发布”，其余错误一律 fail-closed。
    try {
        Invoke-WebRequest -Uri $Url -OutFile $Destination -Headers @{ "User-Agent" = "EnderCraftLauncher/$Version" } -MaximumRedirection 0 -ErrorAction Stop | Out-Null
        return $true
    }
    catch {
        Remove-Item $Destination -Force -ErrorAction SilentlyContinue
        $statusCode = 0
        if ($_.Exception.Response) {
            $statusCode = [int]$_.Exception.Response.StatusCode
        }
        if ($statusCode -eq 404) {
            return $false
        }
        throw "Production Feed request failed with HTTP ${statusCode}: $Url ($($_.Exception.Message))"
    }
}

function Test-ProductionDeploymentExists {
    $endpoint = "https://api.cloudflare.com/client/v4/accounts/$env:CLOUDFLARE_ACCOUNT_ID/pages/projects/ender-craft-launcher-feed/deployments?env=production&per_page=1&page=1"
    $response = Invoke-RestMethod -Method Get -Uri $endpoint -Headers @{ "Authorization" = "Bearer $env:CLOUDFLARE_API_TOKEN"; "User-Agent" = "EnderCraftLauncher/$Version" } -ErrorAction Stop

    if (-not $response.success) {
        throw "Cloudflare Pages deployment inventory query failed: $($response.errors | ConvertTo-Json -Compress)"
    }

    $productionDeployments = @($response.result | Where-Object { $_.environment -eq "production" })
    return $productionDeployments.Count -gt 0
}

function Write-SignedManifest([object]$Manifest, [string]$Directory) {
    New-Item -ItemType Directory -Force -Path $Directory | Out-Null
    $manifestPath = Join-Path $Directory "update-manifest.json"
    $signaturePath = Join-Path $Directory "update-manifest.sig"
    $json = $Manifest | ConvertTo-Json -Depth 24
    [System.IO.File]::WriteAllText($manifestPath, $json, [System.Text.UTF8Encoding]::new($false))

    $rsa = [System.Security.Cryptography.RSA]::Create()
    try {
        $rsa.ImportFromPem($privatePem)
        $signature = $rsa.SignData(
            [System.IO.File]::ReadAllBytes($manifestPath),
            [System.Security.Cryptography.HashAlgorithmName]::SHA256,
            [System.Security.Cryptography.RSASignaturePadding]::Pss)
    }
    finally { $rsa.Dispose() }

    $envelope = [ordered]@{
        schemaVersion = 1
        keyId = $KeyId
        algorithm = "RSA-PSS-SHA256"
        signature = [Convert]::ToBase64String($signature)
    }
    [System.IO.File]::WriteAllText(
        $signaturePath,
        ($envelope | ConvertTo-Json -Compress),
        [System.Text.UTF8Encoding]::new($false))
}

function Add-PackageToStore(
    [string]$SourcePath,
    [string]$PackageChannel,
    [string]$PackageVersion,
    [string]$Architecture) {
    if (-not (Test-Path $SourcePath)) { throw "Package not found: $SourcePath" }
    $item = Get-Item $SourcePath
    if ($item.Length -le 0 -or $item.Length -ge 2GB) {
        throw "Package must be non-empty and smaller than GitHub's 2 GiB Release asset limit."
    }

    $digest = (Get-FileHash $SourcePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $fileName = "ECL-$PackageVersion-win-$Architecture-$digest.zip"
    $releaseTag = "$PackageChannel-packages"
    $releaseExists = $false
    $releaseCheckOutput = @(& gh release view $releaseTag --json tagName 2>&1)
    $releaseCheckExit = $LASTEXITCODE
    $releaseCheckText = ($releaseCheckOutput | Out-String).Trim()
    if ($releaseCheckExit -eq 0) {
        $releaseExists = $true
    }
    elseif ($releaseCheckText -notmatch 'release not found|HTTP 404|Not Found') {
        throw "Unable to inspect machine-only Package Release $releaseTag (exit $releaseCheckExit): $releaseCheckText"
    }

    if (-not $releaseExists) {
        # gh writes the Release page URL to stdout. This function returns the
        # immutable asset URL, so suppress CLI output to keep the function's
        # success pipeline free of unrelated URLs.
        & gh release create $releaseTag --title "ECL $PackageChannel update packages (machine-only)" --notes "Machine-only immutable update Package storage for the $PackageChannel channel. Not intended for manual downloads." --prerelease --target $env:GITHUB_SHA | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Unable to create machine-only Package Release $releaseTag." }
    }

    $assets = @(& gh release view $releaseTag --json assets --jq '.assets[].name')
    if ($LASTEXITCODE -ne 0) { throw "Unable to enumerate Package Release assets for $releaseTag." }
    if ($fileName -in $assets) {
        $verifyDirectory = Join-Path $workRoot "existing-package-$([Guid]::NewGuid().ToString('N'))"
        New-Item -ItemType Directory -Force -Path $verifyDirectory | Out-Null
        & gh release download $releaseTag --pattern $fileName --dir $verifyDirectory | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Unable to download existing immutable Package $fileName." }
        $existingPath = Join-Path $verifyDirectory $fileName
        $existingHash = (Get-FileHash $existingPath -Algorithm SHA256).Hash.ToLowerInvariant()
        $existingSize = (Get-Item $existingPath).Length
        Remove-Item $verifyDirectory -Recurse -Force
        if ($existingHash -ne $digest -or $existingSize -ne $item.Length) {
            throw "Immutable Package asset collision: $releaseTag/$fileName"
        }
    }
    else {
        $assetPath = Join-Path $workRoot $fileName
        Copy-Item $SourcePath $assetPath -Force
        & gh release upload $releaseTag $assetPath | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Unable to append Package asset $fileName to $releaseTag." }
        Remove-Item $assetPath -Force
    }

    return "https://github.com/$Repository/releases/download/$releaseTag/$fileName"
}

function Confirm-PackageUrl([string]$Url, [long]$ExpectedSize, [string]$ExpectedHash) {
    Renew-FeedLock
    $uri = Assert-ImmutablePackageUrl -Url $Url -Repository $Repository -ExpectedHash $ExpectedHash
    $normalizedHash = $ExpectedHash.Trim().ToLowerInvariant()
    $download = Join-Path $workRoot "verify-$([Guid]::NewGuid().ToString('N')).zip"
    try {
        Invoke-WebRequest -Uri $uri.AbsoluteUri -OutFile $download -Headers @{ "User-Agent" = "EnderCraftLauncher/$Version" } -MaximumRedirection 5
        $file = Get-Item $download
        $hash = (Get-FileHash $download -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($file.Length -ne $ExpectedSize -or $hash -ne $normalizedHash) {
            throw "Anonymous Package download did not match the signed size/SHA-256."
        }
    }
    finally {
        Remove-Item $download -Force -ErrorAction SilentlyContinue
    }
}
function Write-BranchFile([string]$Branch, [string]$Path, [string]$Content, [string]$Message, [string]$ExpectedOwner = "") {
    for ($attempt = 1; $attempt -le 8; $attempt++) {
        $remote = & git -C $storeRoot ls-remote --heads origin $Branch
        if ($LASTEXITCODE -ne 0) { throw "Unable to inspect $Branch branch." }
        $parent = ""
        if ($remote) {
            Invoke-Git @("fetch", "--depth=1", "origin", $Branch)
            $parent = (& git -C $storeRoot rev-parse FETCH_HEAD).Trim()
            if ($Branch -eq "feed-lock") {
                $currentLockText = (& git -C $storeRoot show ($parent + ":lock.json")) -join [Environment]::NewLine
                if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($currentLockText)) {
                    $currentLock = $currentLockText | ConvertFrom-Json
                    if ($ExpectedOwner) {
                        if ($currentLock.owner -ne $ExpectedOwner) { throw "Feed lock ownership changed." }
                    }
                    elseif ($currentLock.owner -and [DateTimeOffset]::Parse([string]$currentLock.expiresAt) -gt [DateTimeOffset]::UtcNow) {
                        throw "Feed lock is already held by another run."
                    }
                }
            }
            Invoke-Git @("read-tree", $parent)
            & git -C $storeRoot update-ref "refs/heads/$Branch" $parent
        }
        else {
            & git -C $storeRoot update-ref -d "refs/heads/$Branch" 2>$null
            Invoke-Git @("read-tree", "--empty")
        }

        $temp = Join-Path $workRoot "branch-file-$([Guid]::NewGuid().ToString('N')).json"
        [System.IO.File]::WriteAllText($temp, $Content, [System.Text.UTF8Encoding]::new($false))
        $blob = (& git -C $storeRoot hash-object -w $temp).Trim()
        Remove-Item $temp -Force
        if ($LASTEXITCODE -ne 0) { throw "Unable to create branch metadata blob." }
        Invoke-Git @("update-index", "--add", "--cacheinfo", "100644", $blob, $Path)
        $tree = (& git -C $storeRoot write-tree).Trim()
        if ($LASTEXITCODE -ne 0) { throw "Unable to create branch metadata tree." }
        $commitArgs = @("commit-tree", $tree, "-m", $Message)
        if ($parent) { $commitArgs = @("commit-tree", $tree, "-p", $parent, "-m", $Message) }
        $commit = (& git -C $storeRoot @commitArgs).Trim()
        if ($LASTEXITCODE -ne 0) { throw "Unable to create branch metadata commit." }
        if ($parent) {
            & git -C $storeRoot update-ref "refs/heads/$Branch" $commit $parent
        }
        else {
            & git -C $storeRoot update-ref "refs/heads/$Branch" $commit
        }
        if ($LASTEXITCODE -ne 0) { throw "Unable to update local $Branch ref." }
        $refspec = "refs/heads/" + $Branch + ":refs/heads/" + $Branch
        & git -C $storeRoot push origin $refspec
        if ($LASTEXITCODE -eq 0) { return $commit }
        if ($attempt -eq 8) { throw "Unable to update $Branch after concurrent writes." }
    }
    throw "Unable to update $Branch."
}

function Acquire-FeedLock {
    $script:feedLockOwner = "$env:GITHUB_RUN_ID-$env:GITHUB_RUN_ATTEMPT"
    for ($attempt = 1; $attempt -le 180; $attempt++) {
        $remote = & git -C $storeRoot ls-remote --heads origin feed-lock
        if ($LASTEXITCODE -ne 0) { throw "Unable to inspect feed-lock branch." }
        $parent = ""
        $locked = $false
        if ($remote) {
            Invoke-Git @("fetch", "--depth=1", "origin", "feed-lock")
            $parent = (& git -C $storeRoot rev-parse FETCH_HEAD).Trim()
            $objectPath = $parent + ":lock.json"
            $lockText = (& git -C $storeRoot show $objectPath) -join [Environment]::NewLine
            if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($lockText)) {
                $state = $lockText | ConvertFrom-Json
                if ($state.owner -and [DateTimeOffset]::Parse([string]$state.expiresAt) -gt [DateTimeOffset]::UtcNow) {
                    $locked = $true
                }
            }
        }
        if ($locked) {
            Write-Host "Another channel publication owns the Pages lock; waiting (attempt $attempt/180)."
            Start-Sleep -Seconds 15
            continue
        }

        $state = [ordered]@{
            owner = $script:feedLockOwner
            expiresAt = [DateTimeOffset]::UtcNow.AddMinutes(45).ToString("o")
        }
        $json = $state | ConvertTo-Json -Compress
        try {
            $null = Write-BranchFile "feed-lock" "lock.json" $json "ci(feed): acquire Production deployment lock"
            return
        }
        catch {
            if ($attempt -eq 180) { throw }
            Start-Sleep -Seconds 3
        }
    }
    throw "Timed out waiting for the Cloudflare Pages Production lock."
}

function Renew-FeedLock {
    if ([string]::IsNullOrWhiteSpace($script:feedLockOwner)) {
        throw "Cannot renew an unowned feed lock."
    }
    $renewed = [ordered]@{
        owner = $script:feedLockOwner
        expiresAt = [DateTimeOffset]::UtcNow.AddMinutes(45).ToString("o")
    }
    $null = Write-BranchFile "feed-lock" "lock.json" ($renewed | ConvertTo-Json -Compress) "ci(feed): renew Production deployment lease" $script:feedLockOwner
}

function Assert-ChannelFreshness {
    if ($env:ECL_REF_TYPE -eq "tag") { return }
    $head = & gh api "repos/$Repository/branches/$Channel" --jq ".commit.sha"
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($head)) {
        throw "Unable to verify current branch head for $Channel."
    }
    if ($head.Trim() -ne $env:GITHUB_SHA) {
        throw "Refusing stale publication for $env:GITHUB_SHA; current $Channel head is $head."
    }
}

function Release-FeedLock {
    if ([string]::IsNullOrWhiteSpace($script:feedLockOwner)) { return }
    for ($attempt = 1; $attempt -le 8; $attempt++) {
        $remote = & git -C $storeRoot ls-remote --heads origin feed-lock
        if ($LASTEXITCODE -ne 0 -or -not $remote) { return }
        Invoke-Git @("fetch", "--depth=1", "origin", "feed-lock")
        $parent = (& git -C $storeRoot rev-parse FETCH_HEAD).Trim()
        $objectPath = $parent + ":lock.json"
        $lockText = (& git -C $storeRoot show $objectPath) -join [Environment]::NewLine
        if ($LASTEXITCODE -ne 0) { return }
        $state = $lockText | ConvertFrom-Json
        if ($state.owner -ne $script:feedLockOwner) { return }

        $released = [ordered]@{
            owner = ""
            expiresAt = [DateTimeOffset]::UtcNow.AddMinutes(-1).ToString("o")
        }
        try {
            $null = Write-BranchFile "feed-lock" "lock.json" ($released | ConvertTo-Json -Compress) "ci(feed): release Production deployment lock" $script:feedLockOwner
            $script:feedLockOwner = ""
            return
        }
        catch {
            if ($attempt -eq 8) { Write-Warning "Could not release feed lock cleanly: $_" }
        }
    }
}

# Clone repository metadata only. Package commits are assembled with Git's
# index/tree plumbing, avoiding checkout/download of the entire immutable package history.
$cloneArgs = @("-c", "http.extraheader=AUTHORIZATION: basic $auth", "clone", "--depth=1", "--filter=blob:none", "--no-checkout", "https://github.com/$Repository.git", $storeRoot)
& git @cloneArgs
if ($LASTEXITCODE -ne 0) { throw "Unable to clone package repository metadata." }
& git -C $storeRoot config http.https://github.com/.extraheader "AUTHORIZATION: basic $auth"
& git -C $storeRoot config user.name "github-actions[bot]"
& git -C $storeRoot config user.email "41898282+github-actions[bot]@users.noreply.github.com"

Acquire-FeedLock
try {
Assert-ChannelFreshness
# Determine first-deployment state from Cloudflare's authenticated deployment
# inventory, not from a failed request to the public hostname. A network error
# must never be mistaken for an absent Feed.
$hasProductionDeployment = Test-ProductionDeploymentExists
if (-not $hasProductionDeployment) {
    Write-Host "Cloudflare Pages has no Production deployment; bootstrapping all channels from signed legacy Releases."
}

# Preserve all existing channels. On the first deployment, migrate each channel's
# current signed Release package into the immutable package store before Pages is
# switched. Later deployments reuse the already verified Production Feed.
foreach ($candidate in @("main", "dev", "nightly")) {
    if ($candidate -eq $Channel) { continue }
    $channelDirectory = Join-Path $FeedRoot $candidate
    $existingManifest = Join-Path $channelDirectory "update-manifest.json"
    $existingSignature = Join-Path $channelDirectory "update-manifest.sig"
    New-Item -ItemType Directory -Force -Path $channelDirectory | Out-Null
    if ($hasProductionDeployment) {
        $manifestExists = Get-PublishedFeedFile "https://updates.endercraftlauncher.top/$candidate/update-manifest.json" $existingManifest
        $signatureExists = Get-PublishedFeedFile "https://updates.endercraftlauncher.top/$candidate/update-manifest.sig" $existingSignature
    }
    else {
        $manifestExists = $false
        $signatureExists = $false
    }
    if ($manifestExists -xor $signatureExists) {
        throw "Production Feed for $candidate is incomplete; refusing to replace a partial or tampered deployment."
    }
    $isLive = $manifestExists -and $signatureExists
    if ($isLive) {
        Test-ManifestSignature $existingManifest $existingSignature
        $existing = Get-Content $existingManifest -Raw | ConvertFrom-Json
        $existingPackageUri = [Uri]$existing.package.file
        $expectedPackageName = "ECL-$([string]$existing.version)-win-$([string]$existing.architecture)-$([string]$existing.package.sha256).zip"
        $expectedPackagePath = "/$Repository/releases/download/$candidate-packages/$expectedPackageName"
        if ($existing.channel -ne $candidate -or
            $existingPackageUri.Scheme -ne "https" -or
            $existingPackageUri.Host -ne "github.com" -or
            $existingPackageUri.AbsolutePath -cne $expectedPackagePath) {
            throw "Existing Production Feed is not a valid migrated channel."
        }
        Confirm-PackageUrl $existingPackageUri.AbsoluteUri ([long]$existing.package.size) ([string]$existing.package.sha256)
    }
    else {
        Write-Host "No Production Feed exists for $candidate; migrating the current signed GitHub Release."
    }

    if (-not $isLive) {
        $legacyDirectory = Join-Path $legacyRoot $candidate
        $legacyTags = switch ($candidate) {
            "main" { @("release-main", "main", "stable") }
            "dev" { @("release-dev", "dev", "beta") }
            default { @("release-nightly", "nightly") }
        }
        $legacyDownloaded = $false
        $legacyTagExists = $false
        $selectedLegacyTag = $null
        foreach ($legacyTag in $legacyTags) {
            $releaseLookup = & gh api "repos/$Repository/releases/tags/$legacyTag" --jq ".tag_name" 2>&1
            if ($LASTEXITCODE -ne 0) {
                $lookupError = $releaseLookup -join " "
                if ($lookupError -match "HTTP 404") { continue }
                throw "Unable to determine whether legacy Release $legacyTag exists: $lookupError"
            }
            $legacyTagExists = $true
            $attemptDirectory = Join-Path $legacyDirectory $legacyTag
            New-Item -ItemType Directory -Force -Path $attemptDirectory | Out-Null
            & gh release download $legacyTag --pattern "update-manifest.json" --pattern "update-manifest.sig" --dir $attemptDirectory
            if ($LASTEXITCODE -ne 0) {
                throw "Legacy Release $legacyTag exists but its signed Feed assets could not be downloaded."
            }
            $legacyDirectory = $attemptDirectory
            $selectedLegacyTag = $legacyTag
            $legacyDownloaded = $true
            break
        }
        if (-not $legacyDownloaded) {
            if ($candidate -eq "main" -and -not $legacyTagExists) {
                Write-Host "Channel main has no published legacy Release; keeping its Feed intentionally empty until the first main release."
                continue
            }
            throw "No existing signed Release feed is available to seed channel $candidate."
        }
        $legacyManifestPath = Join-Path $legacyDirectory "update-manifest.json"
        $legacySignaturePath = Join-Path $legacyDirectory "update-manifest.sig"
        Test-ManifestSignature $legacyManifestPath $legacySignaturePath
        $legacyManifest = Get-Content $legacyManifestPath -Raw | ConvertFrom-Json
        $legacyChannel = switch ([string]$legacyManifest.channel) {
            "stable" { "main" }
            "beta" { "dev" }
            default { [string]$legacyManifest.channel }
        }
        if ($legacyChannel -ne $candidate) { throw "Legacy Release channel mismatch for $candidate." }
        $legacyManifest.channel = $candidate
        $legacyPackageName = [string]$legacyManifest.package.file
        if ([System.IO.Path]::GetFileName($legacyPackageName) -ne $legacyPackageName) {
            throw "Legacy Manifest package filename is not a leaf name."
        }
        & gh release download $selectedLegacyTag --pattern $legacyPackageName --dir $legacyDirectory
        if ($LASTEXITCODE -ne 0) { throw "Unable to download legacy Package for $candidate." }
        $legacyPackagePath = Join-Path $legacyDirectory $legacyPackageName
        $legacyHash = (Get-FileHash $legacyPackagePath -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($legacyHash -ne ([string]$legacyManifest.package.sha256).ToLowerInvariant() -or
            (Get-Item $legacyPackagePath).Length -ne [long]$legacyManifest.package.size) {
            throw "Legacy Package failed SHA-256/size validation for $candidate."
        }
        $legacyArchitecture = [string]$legacyManifest.architecture
        $legacyVersion = [string]$legacyManifest.version
        $legacyUrl = Add-PackageToStore $legacyPackagePath $candidate $legacyVersion $legacyArchitecture
        Confirm-PackageUrl $legacyUrl ([long]$legacyManifest.package.size) ([string]$legacyManifest.package.sha256)
        $legacyManifest.package.file = $legacyUrl
        Write-SignedManifest $legacyManifest $channelDirectory
    }
}

# Publish the current build's package only after it has passed local size/hash checks.
$currentManifestPath = Join-Path $ReleaseDirectory "update-manifest.json"
$currentManifest = Get-Content $currentManifestPath -Raw | ConvertFrom-Json
if ($currentManifest.channel -ne $Channel -or $currentManifest.version -ne $Version) {
    throw "Current build Manifest channel/version mismatch."
}

# A delayed build must not move a channel backwards. An exact version may only
# be republished with the same package digest; an explicit rollback remains a
# separate operator action that restores an already signed Manifest pair.
if ($hasProductionDeployment) {
    $comparisonDirectory = Join-Path $workRoot "current-channel-$Channel"
    New-Item -ItemType Directory -Force -Path $comparisonDirectory | Out-Null
    $publishedManifest = Join-Path $comparisonDirectory "update-manifest.json"
    $publishedSignature = Join-Path $comparisonDirectory "update-manifest.sig"
    $publishedManifestExists = Get-PublishedFeedFile "https://updates.endercraftlauncher.top/$Channel/update-manifest.json" $publishedManifest
    $publishedSignatureExists = Get-PublishedFeedFile "https://updates.endercraftlauncher.top/$Channel/update-manifest.sig" $publishedSignature
    if ($publishedManifestExists -xor $publishedSignatureExists) {
        throw "Published Feed for $Channel is incomplete; refusing to replace it."
    }
    if ($publishedManifestExists) {
        Test-ManifestSignature $publishedManifest $publishedSignature
        $published = Get-Content $publishedManifest -Raw | ConvertFrom-Json
        if ($published.channel -ne $Channel) {
            throw "Published Feed channel mismatch for $Channel."
        }
        $ordering = Compare-ReleaseVersion $Version ([string]$published.version)
        if ($ordering -lt 0) {
            throw "Refusing stale publication: $Channel already has $($published.version), newer than $Version."
        }
        if ($ordering -eq 0 -and
            -not ([string]$currentManifest.package.sha256).Equals(
                [string]$published.package.sha256,
                [StringComparison]::OrdinalIgnoreCase)) {
            throw "Version $Version already exists on $Channel with a different package digest."
        }
    }
}

$currentPackagePath = Join-Path $ReleaseDirectory ([string]$currentManifest.package.file)
$currentPackageHash = (Get-FileHash $currentPackagePath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($currentPackageHash -ne ([string]$currentManifest.package.sha256).ToLowerInvariant() -or
    (Get-Item $currentPackagePath).Length -ne [long]$currentManifest.package.size) {
    throw "Current build Package failed SHA-256/size validation."
}
$currentUrl = Add-PackageToStore $currentPackagePath $Channel $Version ([string]$currentManifest.architecture)
$currentManifest.package.file = $currentUrl
$currentDirectory = Join-Path $FeedRoot $Channel
Write-SignedManifest $currentManifest $currentDirectory

# Verify the signed output before deploying. The feed contains all three channels.
Test-ManifestSignature (Join-Path $currentDirectory "update-manifest.json") (Join-Path $currentDirectory "update-manifest.sig")
Confirm-PackageUrl $currentUrl ([long]$currentManifest.package.size) ([string]$currentManifest.package.sha256)

foreach ($candidate in @("main", "dev", "nightly")) {
    $channelDirectory = Join-Path $FeedRoot $candidate
    $manifestPath = Join-Path $channelDirectory "update-manifest.json"
    $signaturePath = Join-Path $channelDirectory "update-manifest.sig"
    $hasManifest = Test-Path $manifestPath
    $hasSignature = Test-Path $signaturePath
    if ($hasManifest -xor $hasSignature) {
        throw "Feed deployment is incomplete: $candidate has only one of Manifest/Signature."
    }
    if (-not $hasManifest -and $candidate -ne "main") {
        throw "Feed deployment is incomplete: required channel $candidate has no Manifest/Signature."
    }
    if (-not $hasManifest) {
        Write-Host "Channel main is intentionally unpublished; deploying it without Feed metadata."
    }
}

Assert-ChannelFreshness

# Wrangler Direct Upload replaces the complete static site in one Production
# deployment. No Pages Functions, Workers, or Package binaries are uploaded.
Renew-FeedLock
npx --yes wrangler@4 pages deploy $FeedRoot --project-name=ender-craft-launcher-feed --branch=main
if ($LASTEXITCODE -ne 0) { throw "Cloudflare Pages Production deployment failed." }

foreach ($candidate in @("main", "dev", "nightly")) {
    $localManifest = Join-Path (Join-Path $FeedRoot $candidate) "update-manifest.json"
    if (-not (Test-Path $localManifest)) {
        if ($candidate -ne "main") { throw "Required channel $candidate was not included in the deployed Feed." }
        $response = Invoke-WebRequest -Uri "https://updates.endercraftlauncher.top/main/update-manifest.json" -Headers @{ "User-Agent" = "EnderCraftLauncher/$Version" } -MaximumRedirection 0 -SkipHttpErrorCheck
        if ([int]$response.StatusCode -ne 404) {
            throw "Unpublished main channel must remain absent (HTTP 404 expected, got $([int]$response.StatusCode))."
        }
        Write-Host "Verified main has no published Feed yet (HTTP 404)."
        continue
    }

    foreach ($extension in @("json", "sig")) {
        $file = if ($extension -eq "json") { "update-manifest.json" } else { "update-manifest.sig" }
        $url = "https://updates.endercraftlauncher.top/$candidate/$file"
        $response = Invoke-WebRequest -Uri $url -Headers @{ "User-Agent" = "EnderCraftLauncher/$Version" } -MaximumRedirection 0
        if ($response.StatusCode -ne 200) { throw "Feed smoke test failed: $url" }
        if ([string]$response.Headers["Cache-Control"] -notmatch "no-store") {
            throw "Feed metadata is cacheable; expected Cache-Control: no-store on $url."
        }
    }

    $verifyDirectory = Join-Path $workRoot "deployed-$candidate"
    New-Item -ItemType Directory -Force -Path $verifyDirectory | Out-Null
    $verifyManifest = Join-Path $verifyDirectory "update-manifest.json"
    $verifySignature = Join-Path $verifyDirectory "update-manifest.sig"
    $verified = $false
    $lastVerifyError = $null
    for ($verifyAttempt = 1; $verifyAttempt -le 5; $verifyAttempt++) {
        try {
            Invoke-WebRequest -Uri "https://updates.endercraftlauncher.top/$candidate/update-manifest.json" -OutFile $verifyManifest -Headers @{ "User-Agent" = "EnderCraftLauncher/$Version" } -MaximumRedirection 0
            Invoke-WebRequest -Uri "https://updates.endercraftlauncher.top/$candidate/update-manifest.sig" -OutFile $verifySignature -Headers @{ "User-Agent" = "EnderCraftLauncher/$Version" } -MaximumRedirection 0
            Test-ManifestSignature $verifyManifest $verifySignature
            $deployed = Get-Content $verifyManifest -Raw | ConvertFrom-Json
            if ($deployed.channel -ne $candidate) { throw "Deployed channel mismatch: $candidate." }
            $verified = $true
            break
        }
        catch {
            $lastVerifyError = $_
            if ($verifyAttempt -lt 5) {
                Write-Host "Post-deploy verification attempt $verifyAttempt for $candidate failed ($($_.Exception.Message)); retrying after edge propagation delay..."
                Start-Sleep -Seconds 3
            }
        }
    }
    if (-not $verified) { throw $lastVerifyError }
    Confirm-PackageUrl ([string]$deployed.package.file) ([long]$deployed.package.size) ([string]$deployed.package.sha256)
}

Assert-ChannelFreshness

Write-Host "All published channel feeds are deployed and verified; unpublished main remains intentionally empty when no main release exists. Current package URL: $currentUrl"
}
finally {
    Release-FeedLock
    $global:LASTEXITCODE = 0
}
