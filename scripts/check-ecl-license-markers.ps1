$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
Push-Location $repoRoot
try {
    $obsoleteOrLater = "GPL-3.0" + "-or-later"
    $obsoletePlus = "GPL-3.0" + "+"
    $pattern = [regex]::Escape($obsoleteOrLater) + "|" + [regex]::Escape($obsoletePlus)
    $matches = @(git grep -n -I -E $pattern -- src additions tests scripts build .github Directory.Build.props Directory.Packages.props)
    if ($LASTEXITCODE -eq 0 -and $matches.Count -gt 0) {
        $matches | ForEach-Object { Write-Error $_ }
        throw "ECL-owned source or package metadata still declares an obsolete GPL identifier. Use GPL-3.0-only."
    }
    if ($LASTEXITCODE -gt 1) { throw "git grep failed with exit code $LASTEXITCODE." }
    Write-Host "ECL source and package metadata use no obsolete GPL-3.0-or-later identifiers."
}
finally { Pop-Location }
