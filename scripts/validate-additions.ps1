param(
    [string]$RepositoryRoot = ""
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
}

$registryReadme = Join-Path $RepositoryRoot "docs\additions\README.md"
if (-not (Test-Path -LiteralPath $registryReadme -PathType Leaf)) {
    Write-Host "No docs/additions registry found under $RepositoryRoot; skipping registry validation."
    exit 0
}

$project = Join-Path $RepositoryRoot "tools\ECL.AdditionValidator\ECL.AdditionValidator.csproj"
dotnet run --project $project --configuration Release -- $RepositoryRoot
if ($LASTEXITCODE -ne 0) {
    throw "Additions registry validation failed."
}
