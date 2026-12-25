param(
    [Parameter(Mandatory = $true)]
    [ValidateSet("main", "dev", "nightly")]
    [string]$Channel,

    [Parameter(Mandatory = $true)]
    [string]$TrustStorePath,

    [Parameter(Mandatory = $true)]
    [string]$OutputPath,

    [string]$FeedBase = "https://updates.endercraftlauncher.top/",
    [string]$Repository = "hellokug2699/Ender-Craft-Launcher",
    [string]$WorkDirectory = "",
    [string]$ProxyUrl = ""
)

$ErrorActionPreference = "Stop"
. "$PSScriptRoot/package-url-validation.ps1"
$trustPath = (Resolve-Path $TrustStorePath).Path
$feedBase = $FeedBase.TrimEnd("/") + "/"
$OutputPath = [System.IO.Path]::GetFullPath($OutputPath)
if ([string]::IsNullOrWhiteSpace($WorkDirectory)) {
    $WorkDirectory = Join-Path ([System.IO.Path]::GetDirectoryName($OutputPath)) "feed-verify-$Channel"
}
if (Test-Path $WorkDirectory) { Remove-Item $WorkDirectory -Recurse -Force }
New-Item -ItemType Directory -Force -Path $WorkDirectory | Out-Null

$headers = @{ "User-Agent" = "EnderCraftLauncher/0.9.1 FeedVerifier" }
$manifestPath = Join-Path $WorkDirectory "update-manifest.json"
$signaturePath = Join-Path $WorkDirectory "update-manifest.sig"
$packagePath = Join-Path $WorkDirectory "package.zip"

$handler = [System.Net.Http.SocketsHttpHandler]::new()
$handler.SslOptions.CertificateRevocationCheckMode =
    [System.Security.Cryptography.X509Certificates.X509RevocationMode]::NoCheck
if (-not [string]::IsNullOrWhiteSpace($ProxyUrl)) {
    $proxy = [Uri]$ProxyUrl
    if ($proxy.Scheme -notin @("http", "https") -or -not $proxy.IsAbsoluteUri) {
        throw "ProxyUrl must be an absolute HTTP(S) URI. Credentials are not accepted or stored."
    }
    if (-not [string]::IsNullOrEmpty($proxy.UserInfo)) {
        throw "ProxyUrl must not contain credentials."
    }
    $handler.UseProxy = $true
    $handler.Proxy = [System.Net.WebProxy]::new($proxy)
}
$handler.AllowAutoRedirect = $true
$handler.MaxAutomaticRedirections = 5
$client = [System.Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromMinutes(10)
$client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "EnderCraftLauncher/0.9.1 FeedVerifier") | Out-Null

function Get-Bytes([Uri]$Uri, [string]$Destination) {
    $response = $client.GetAsync($Uri).GetAwaiter().GetResult()
    try {
        if (-not $response.IsSuccessStatusCode) {
            throw "Anonymous request failed with HTTP $([int]$response.StatusCode): $Uri"
        }
        $cacheValues = @($response.Headers.CacheControl.NoStore)
        if (-not $response.Headers.CacheControl.NoStore) {
            throw "Production Feed metadata is missing Cache-Control: no-store: $Uri"
        }
        $bytes = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
        [System.IO.File]::WriteAllBytes($Destination, $bytes)
    }
    finally { $response.Dispose() }
}
Get-Bytes ([Uri]"${feedBase}${Channel}/update-manifest.json") $manifestPath
Get-Bytes ([Uri]"${feedBase}${Channel}/update-manifest.sig") $signaturePath
$client.Dispose()

$trust = Get-Content -LiteralPath $trustPath -Raw | ConvertFrom-Json
$signature = Get-Content -LiteralPath $signaturePath -Raw | ConvertFrom-Json
if ($signature.schemaVersion -ne 1 -or $signature.algorithm -ne "RSA-PSS-SHA256") {
    throw "Unsupported Manifest signature envelope."
}
$keys = @($trust.keys | Where-Object { $_.keyId -ceq $signature.keyId })
if ($keys.Count -ne 1) { throw "Manifest signature key id is not trusted: $($signature.keyId)" }
$rsa = [System.Security.Cryptography.RSA]::Create()
try {
    $rsa.ImportFromPem([string]$keys[0].publicKey)
    $signatureValid = $rsa.VerifyData(
        [System.IO.File]::ReadAllBytes($manifestPath),
        [Convert]::FromBase64String([string]$signature.signature),
        [System.Security.Cryptography.HashAlgorithmName]::SHA256,
        [System.Security.Cryptography.RSASignaturePadding]::Pss)
}
finally { $rsa.Dispose() }
if (-not $signatureValid) { throw "Manifest signature verification failed." }

$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
if ($manifest.schemaVersion -ne 1 -or $manifest.product -cne "ECL" -or
    $manifest.channel -cne $Channel -or $manifest.platform -ne "windows" -or
    $manifest.architecture -notin @("x64", "arm64")) {
    throw "Manifest product/channel/platform/architecture is invalid."
}
$expectedPackageHash = ([string]$manifest.package.sha256).Trim().ToLowerInvariant()
if ($expectedPackageHash -notmatch "^[0-9a-f]{64}$") {
    throw "Manifest Package SHA-256 is invalid."
}
$packageUri = Assert-ImmutablePackageUrl `
    -Url ([string]$manifest.package.file) `
    -Repository $Repository `
    -ExpectedHash $expectedPackageHash
$expectedReleaseTag = "$Channel-packages"
if (-not $packageUri.AbsolutePath.StartsWith(
        "/$Repository/releases/download/$expectedReleaseTag/",
        [StringComparison]::Ordinal)) {
    throw "Manifest Package URL points at a different channel Release."
}

$curlArguments = @(
    "--location",
    "--fail",
    "--silent",
    "--show-error",
    "--ssl-no-revoke",
    "--max-redirs", "5",
    "--output", $packagePath,
    "--write-out", "%{url_effective}"
)
if (-not [string]::IsNullOrWhiteSpace($ProxyUrl)) {
    $curlArguments += @("--proxy", $ProxyUrl)
}
$curlArguments += $packageUri.AbsoluteUri
$finalUrl = (& curl.exe @curlArguments)
if ($LASTEXITCODE -ne 0) {
    throw "Anonymous Package download failed with curl exit code $LASTEXITCODE."
}
$finalUri = [Uri]$finalUrl
$allowedDownloadHosts = @(
    "github.com",
    "release-assets.githubusercontent.com",
    "objects.githubusercontent.com"
)
if (-not $finalUri.Scheme.Equals("https", [StringComparison]::OrdinalIgnoreCase) -or
    $finalUri.Host -notin $allowedDownloadHosts) {
    throw "Package redirect left the approved HTTPS download hosts: $($finalUri.Host)"
}
$packageFile = Get-Item -LiteralPath $packagePath
if ($packageFile.Length -ne [long]$manifest.package.size) {
    throw "Package byte length differs from the signed Manifest."
}
$packageHash = (Get-FileHash -LiteralPath $packagePath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($packageHash -cne $expectedPackageHash) {
    throw "Package SHA-256 differs from the signed Manifest."
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::OpenRead($packagePath)
try {
    $entries = @{}
    foreach ($entry in $archive.Entries) {
        if ([string]::IsNullOrEmpty($entry.Name)) { continue }
        $normalized = $entry.FullName.Replace('\', '/')
        if ($normalized.StartsWith("/") -or $normalized.Contains("../") -or
            $entries.ContainsKey($normalized)) {
            throw "Package contains an unsafe or duplicate path: $normalized"
        }
        $entries.Add($normalized, $entry)
    }
    $declared = @($manifest.files)
    foreach ($file in $declared) {
        $path = [string]$file.path
        if (-not $entries.ContainsKey($path)) {
            throw "Package is missing a Manifest-declared file: $path"
        }
        $entry = $entries[$path]
        if ($entry.Length -ne [long]$file.size) {
            throw "Package entry size differs from Manifest: $path"
        }
        $stream = $entry.Open()
        try {
            $entryHash = [Convert]::ToHexString(
                [System.Security.Cryptography.SHA256]::HashData($stream)
            ).ToLowerInvariant()
        }
        finally { $stream.Dispose() }
        if ($entryHash -cne ([string]$file.sha256).ToLowerInvariant()) {
            throw "Package entry SHA-256 differs from Manifest: $path"
        }
        $entries.Remove($path)
    }
    if ($entries.Count -gt 0) {
        throw "Package contains files not declared by Manifest: $($entries.Keys | Select-Object -First 5)"
    }
}
finally { $archive.Dispose() }

$evidence = [ordered]@{
    verifiedAtUtc = [DateTimeOffset]::UtcNow.ToString("o")
    feed = $feedBase
    channel = $Channel
    version = [string]$manifest.version
    signatureKeyId = [string]$signature.keyId
    signatureVerified = $true
    cacheControl = "no-store"
    packageUrl = $packageUri.AbsoluteUri
    packageSize = $packageFile.Length
    packageSha256 = $packageHash
    verifiedFiles = @($manifest.files).Count
    undeclaredFiles = 0
}
New-Item -ItemType Directory -Force -Path (Split-Path $OutputPath -Parent) | Out-Null
[System.IO.File]::WriteAllText(
    $OutputPath,
    ($evidence | ConvertTo-Json -Depth 5) + "`n",
    [System.Text.UTF8Encoding]::new($false))
Write-Host "Verified $Channel $($manifest.version): signature, size/hash, and $($evidence.verifiedFiles) package files."
