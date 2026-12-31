$ErrorActionPreference = "Stop"

$keyPath = Join-Path $env:RUNNER_TEMP "ci-signing.key"
$pubPath = Join-Path $env:RUNNER_TEMP "ci-signing.pub"
try {
    $rsa = [System.Security.Cryptography.RSA]::Create(3072)
    try {
        [System.IO.File]::WriteAllText($keyPath, $rsa.ExportPkcs8PrivateKeyPem())
        [System.IO.File]::WriteAllText($pubPath, $rsa.ExportSubjectPublicKeyInfoPem())
    }
    finally { $rsa.Dispose() }

    pwsh -NoProfile -File build/pack-release.ps1 -Version 1.0.0-ci -Channel nightly -OutputRoot artifacts/ci-signed -SigningKeyPath $keyPath -KeyId "ci" -PublicKeyPath $pubPath -SelfContained
    if ($LASTEXITCODE -ne 0) { throw "signed pack-release failed" }

    $release = "artifacts/ci-signed/1.0.0-ci"
    $installer = Join-Path $release "ECL.Installer-1.0.0-ci-win-x64.exe"
    $checksum = "$installer.sha256"
    if (-not (Test-Path $installer) -or -not (Test-Path $checksum)) {
        throw "Standalone installer or SHA-256 sidecar was not produced."
    }
    $expectedHash = (Get-Content $checksum -Raw).Trim().Split()[0]
    $actualHash = (Get-FileHash $installer -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($expectedHash -ne $actualHash) { throw "Installer SHA-256 sidecar does not match the final EXE." }

    $media = Join-Path $release "installer-media"
    foreach ($file in @(
        "ECL.Bootstrapper.exe",
        "ECL.Uninstaller.exe",
        "update-manifest.json",
        "update-manifest.sig",
        "update-trust.json",
        "ECL-package.zip"
    )) {
        if (-not (Test-Path (Join-Path $media $file))) { throw "嵌入介质缺少 $file" }
    }

    $standaloneBootstrapper = Join-Path $release "bootstrapper/ECL.Bootstrapper.exe"
    $embeddedBootstrapper = Join-Path $media "ECL.Bootstrapper.exe"
    $standaloneHash = (Get-FileHash $standaloneBootstrapper -Algorithm SHA256).Hash
    $embeddedHash = (Get-FileHash $embeddedBootstrapper -Algorithm SHA256).Hash
    if ($standaloneHash -ne $embeddedHash) { throw "独立与内嵌 Bootstrapper 并非同一构建。" }

    $standaloneNotices = & $standaloneBootstrapper --notices 2>&1
    if ($LASTEXITCODE -eq 126) {
        $elevationText = $standaloneNotices -join [Environment]::NewLine
        foreach ($requiredLine in @(
            "ECL 不接受使用管理员身份启动",
            "过度授权可能会造成意外的后果",
            "请以正常形式启动 ECL"
        )) {
            if ($elevationText -notmatch [regex]::Escape($requiredLine)) {
                throw "Elevated token was rejected without the required message: $requiredLine"
            }
        }
        Write-Host "Real elevated-token rejection passed on this runner (exit 126, required message, no deployment)."
        return
    }
    if ($LASTEXITCODE -ne 0) { throw "Bootstrapper --notices failed: $LASTEXITCODE" }
    $noticeText = $standaloneNotices -join [Environment]::NewLine
    foreach ($requiredNotice in @("GNU GENERAL PUBLIC LICENSE", "Third-Party Licenses and Notices", ".NET Runtime Third-Party Notices")) {
        if ($noticeText -notmatch [regex]::Escape($requiredNotice)) {
            throw "Standalone Bootstrapper is missing embedded notice: $requiredNotice"
        }
    }

    $package = Join-Path $release "ECL-1.0.0-ci-win-x64.zip"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::OpenRead($package)
    try {
        $names = $zip.Entries | ForEach-Object { $_.FullName }
        foreach ($required in @("ECL.exe", "ECL.LogHost.exe", "ECL.AdditionHost.exe", "ECL.Uninstaller.exe")) {
            if ($names -notcontains $required) { throw "程序包缺少 $required" }
        }
    }
    finally { $zip.Dispose() }

    $target = Join-Path $env:RUNNER_TEMP "ecl-ci-install"
    # No --media argument: verify that the single-file EXE releases its embedded media.
    $process = Start-Process -FilePath $installer -ArgumentList @("--silent", "--accept-unverified", "--install-root", $target) -PassThru -Wait
    if ($process.ExitCode -ne 0) { throw "静默安装失败：$($process.ExitCode)" }
    if (-not (Test-Path (Join-Path $target "current.json"))) { throw "安装后缺少 current.json" }
    $versionDir = Join-Path $target "versions/1.0.0-ci"
    if (-not (Test-Path (Join-Path $versionDir "ECL.exe"))) { throw "安装后缺少版本可执行文件" }
    if (-not (Test-Path (Join-Path $target "install-manifest.json"))) { throw "安装后缺少安装清单" }
    if (-not (Test-Path (Join-Path $target "ECL.Uninstaller.exe"))) { throw "安装后缺少独立卸载器" }

    $userData = Join-Path $env:RUNNER_TEMP "ecl-ci-user-data"
    New-Item -ItemType Directory -Force -Path $userData | Out-Null
    $userDataFile = Join-Path $userData "keep.txt"
    [System.IO.File]::WriteAllText($userDataFile, "user-data-must-survive")

    $uninstallerPsi = [System.Diagnostics.ProcessStartInfo]::new((Join-Path $target "ECL.Uninstaller.exe"))
    $uninstallerPsi.Arguments = "--notices"
    $uninstallerPsi.UseShellExecute = $false
    $uninstallerPsi.RedirectStandardOutput = $true
    $uninstallerPsi.RedirectStandardError = $true
    $uninstallerProc = [System.Diagnostics.Process]::Start($uninstallerPsi)
    $uninstallerNotices = $uninstallerProc.StandardOutput.ReadToEnd()
    $uninstallerErr = $uninstallerProc.StandardError.ReadToEnd()
    $uninstallerProc.WaitForExit()
    if ($uninstallerProc.ExitCode -ne 0) { throw "Uninstaller --notices failed: $($uninstallerProc.ExitCode) $uninstallerErr" }
    if ($uninstallerNotices -notmatch [regex]::Escape(".NET Runtime License")) {
        throw "Installed Uninstaller is missing embedded runtime license."
    }

    # Build a second real self-contained release with the same trusted key and
    # exercise update, corruption detection, offline repair, and rollback.
    pwsh -NoProfile -File build/pack-release.ps1 -Version 1.0.1-ci -Channel nightly `
        -OutputRoot artifacts/ci-signed-update `
        -SigningKeyPath $keyPath -KeyId "ci" -TrustStorePath (Join-Path $release "update-trust.json") -SelfContained
    if ($LASTEXITCODE -ne 0) { throw "second signed pack-release failed" }
    $update = "artifacts/ci-signed-update/1.0.1-ci"
    $bootstrapper = Join-Path $target "ECL.Bootstrapper.exe"
    & $bootstrapper --install-root $target --apply `
        --manifest (Join-Path $update "update-manifest.json") `
        --signature (Join-Path $update "update-manifest.sig") `
        --package (Join-Path $update "ECL-1.0.1-ci-win-x64.zip") `
        --trust (Join-Path $target "update-trust.json") --deploy-only
    if ($LASTEXITCODE -ne 0) { throw "real update apply failed: $LASTEXITCODE" }
    $current = Get-Content (Join-Path $target "current.json") -Raw | ConvertFrom-Json
    if ($current.version -ne "1.0.1-ci" -or $current.previousVersion -ne "1.0.0-ci") {
        throw "Update did not switch current/previous pointers correctly."
    }
    if (-not (Test-Path (Join-Path $target "recovery/versions/1.0.1-ci/recovery-entry.json"))) {
        throw "Update deployment did not capture a local recovery entry."
    }

    $damagedRelative = "licenses/THIRD-PARTY-LICENSES.md"
    $damagedFile = Join-Path $target "versions/1.0.1-ci/$damagedRelative"
    $updateManifest = Get-Content (Join-Path $update "update-manifest.json") -Raw | ConvertFrom-Json
    $expectedDamagedHash = ([string](@($updateManifest.files | Where-Object path -eq $damagedRelative)[0].sha256)).ToLowerInvariant()
    [System.IO.File]::WriteAllText($damagedFile, "damaged")
    & $bootstrapper --install-root $target --verify
    if ($LASTEXITCODE -ne 6) { throw "Corrupt current version did not fail verification with integrity code 6: $LASTEXITCODE" }
    & $bootstrapper --install-root $target --repair
    if ($LASTEXITCODE -ne 0) { throw "Offline repair failed: $LASTEXITCODE" }
    $restoredHash = (Get-FileHash $damagedFile -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($restoredHash -ne $expectedDamagedHash) { throw "Repair did not restore the damaged file to its Manifest hash." }

    & $bootstrapper --install-root $target --rollback --deploy-only
    if ($LASTEXITCODE -ne 0) { throw "Real rollback failed: $LASTEXITCODE" }
    $rolledBack = Get-Content (Join-Path $target "current.json") -Raw | ConvertFrom-Json
    if ($rolledBack.version -ne "1.0.0-ci" -or $rolledBack.previousVersion -ne "1.0.1-ci") {
        throw "Rollback did not restore the old version pointer."
    }
    if (-not (Test-Path (Join-Path $target "versions/1.0.1-ci/ECL.exe"))) {
        throw "Rollback deleted the newer retained version directory."
    }
    if ((Get-Content $userDataFile -Raw) -ne "user-data-must-survive") {
        throw "Deployment lifecycle modified user data outside the install root."
    }

    # The standalone uninstaller must clean all ECL program files, manifests, logs, ECL config, and Additions
    # while strictly preserving user Minecraft data.
    $ciAppData = Join-Path $env:RUNNER_TEMP "ecl-ci-appdata"
    New-Item -ItemType Directory -Force -Path `
        (Join-Path $ciAppData "config"), `
        (Join-Path $ciAppData "additions/ecl.demo"), `
        (Join-Path $ciAppData "instances/demo"), `
        (Join-Path $ciAppData "saves/world1") | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $ciAppData "config/global.json"), "{}")
    [System.IO.File]::WriteAllText((Join-Path $ciAppData "additions/ecl.demo/addition.json"), "{}")
    [System.IO.File]::WriteAllText((Join-Path $ciAppData "instances/demo/instance.json"), "keep-instance")
    [System.IO.File]::WriteAllText((Join-Path $ciAppData "saves/world1/level.dat"), "keep-world")

    $uninstall = Start-Process -FilePath (Join-Path $target "ECL.Uninstaller.exe") -ArgumentList @("--silent", "--install-root", $target, "--data-dir", $ciAppData) -PassThru -Wait
    if ($uninstall.ExitCode -ne 0) { throw "静默卸载失败：$($uninstall.ExitCode)" }
    if (Test-Path (Join-Path $target "current.json")) { throw "卸载后仍存在 current.json" }
    if (Test-Path (Join-Path $target "install-manifest.json")) { throw "卸载后仍存在 install-manifest.json" }
    if (Test-Path (Join-Path $target "recovery")) { throw "卸载后仍存在 recovery 目录" }
    if (Test-Path (Join-Path $versionDir "ECL.exe")) { throw "卸载后仍存在版本可执行文件" }
    if (Test-Path (Join-Path $ciAppData "config")) { throw "卸载后仍存在 ECL 配置目录" }
    if (Test-Path (Join-Path $ciAppData "additions")) { throw "卸载后仍存在 Additions 目录" }
    if (-not (Test-Path (Join-Path $ciAppData "instances/demo/instance.json"))) { throw "卸载误删了用户实例数据" }
    if (-not (Test-Path (Join-Path $ciAppData "saves/world1/level.dat"))) { throw "卸载误删了用户存档数据" }
    Remove-Item $ciAppData -Recurse -Force -ErrorAction SilentlyContinue

    # A tampered Manifest must fail closed and must not create a current pointer.
    $bad = Join-Path $env:RUNNER_TEMP "ecl-ci-bad-media"
    Copy-Item $media $bad -Recurse
    $manifest = Join-Path $bad "update-manifest.json"
    (Get-Content $manifest -Raw).Replace('1.0.0-ci', '9.9.9-tampered') | Set-Content $manifest -Encoding utf8NoBOM
    $badTarget = Join-Path $env:RUNNER_TEMP "ecl-ci-install-bad"
    $badProcess = Start-Process -FilePath $installer -ArgumentList @("--silent", "--accept-unverified", "--install-root", $badTarget, "--media", $bad) -PassThru -Wait
    if ($badProcess.ExitCode -eq 0) { throw "篡改介质被错误接受" }
    if (Test-Path (Join-Path $badTarget "current.json")) { throw "篡改介质不应生成 current 指针" }

    Write-Host "Standalone Installer, embedded notices/media, silent install, real update, corruption detection, offline repair, rollback, user-data preservation, uninstall and tamper rejection passed."
}
finally {
    Remove-Item $keyPath, $pubPath -Force -ErrorAction SilentlyContinue
}
