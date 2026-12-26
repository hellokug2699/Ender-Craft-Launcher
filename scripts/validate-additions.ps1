param(
    [string]$RepositoryRoot = ""
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
}

$project = Join-Path $RepositoryRoot "tools\ECL.AdditionValidator\ECL.AdditionValidator.csproj"
dotnet run --project $project --configuration Release -- $RepositoryRoot
if ($LASTEXITCODE -ne 0) {
    throw "Additions registry validation failed."
}
