$ErrorActionPreference = "Stop"

$workflowPath = ".github/workflows/release.yml"
$lines = Get-Content $workflowPath
$workflow = Get-Content $workflowPath -Raw
$validated = 0

if ($workflow -notmatch '\$tag = "release-main"') {
    throw "Stable channel Release must use the dedicated release-main tag."
}
if ($workflow -notmatch '\$tag = "release-\$env:ECL_CHANNEL"') {
    throw "Rolling channel Releases must use release-<channel> tags."
}
if ($workflow -match '\$tag = \$env:ECL_CHANNEL') {
    throw "Rolling channel Release tags must not reuse long-lived branch names."
}
if ($workflow -notmatch '(?m)^\s+paths-ignore:\s*\r?\n\s+- "docs/\*\*"\s*$') {
    throw "Documentation-only branch pushes must not trigger signed channel publishing."
}
if ($workflow -match 'gh\s+[^\r\n]*2>\$null') {
    throw "release.yml must not swallow gh CLI errors with 2>`$null (leaks non-zero LASTEXITCODE without diagnostics); capture 2>&1 and check explicitly."
}

for ($i = 0; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -notmatch '^(\s*)run:\s*\|\s*$') {
        continue
    }

    $blockIndent = $Matches[1].Length
    $scriptLines = [System.Collections.Generic.List[string]]::new()
    $startLine = $i + 2

    for ($j = $i + 1; $j -lt $lines.Count; $j++) {
        $candidate = $lines[$j]
        if ([string]::IsNullOrWhiteSpace($candidate)) {
            $scriptLines.Add("")
            continue
        }

        $leading = [regex]::Match($candidate, '^\s*').Length
        if ($leading -le $blockIndent) {
            break
        }
        if ($leading -lt ($blockIndent + 2)) {
            throw "Invalid YAML indentation in PowerShell run block near line $($j + 1)."
        }

        $scriptLines.Add($candidate.Substring($blockIndent + 2))
    }

    $script = $scriptLines -join [Environment]::NewLine
    try {
        [void][scriptblock]::Create($script)
    }
    catch {
        throw "Invalid PowerShell in release.yml run block starting at line ${startLine}: $($_.Exception.Message)"
    }

    $validated++
    $i = $j - 1
}

if ($validated -eq 0) {
    throw "No PowerShell run blocks were found in $workflowPath."
}

$feedScriptPath = "build/publish-channel-feed.ps1"
$tokens = $null
$parseErrors = $null
$feedAst = [System.Management.Automation.Language.Parser]::ParseFile(
    (Resolve-Path $feedScriptPath).Path,
    [ref]$tokens,
    [ref]$parseErrors)
if ($parseErrors.Count -gt 0) {
    throw "Invalid PowerShell in ${feedScriptPath}: $($parseErrors[0].Message)"
}
$compareFunction = $feedAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
    $node.Name -eq "Compare-ReleaseVersion"
}, $true)
if ($null -eq $compareFunction) {
    throw "publish-channel-feed.ps1 is missing Compare-ReleaseVersion."
}
Invoke-Expression $compareFunction.Extent.Text
$orderingCases = @(
    @("0.9.1-nightly.20261225.658.1", "0.9.1-nightly.20261224.999.1", 1),
    @("0.9.1-dev.20261115.456.1", "0.9.1-dev.20261115.456.1", 0),
    @("1.0.0-rc.2", "1.0.0", -1),
    @("2.0.0", "1.99.0", 1)
)
foreach ($case in $orderingCases) {
    $actual = Compare-ReleaseVersion $case[0] $case[1]
    if ($actual -ne $case[2]) {
        throw "Release ordering mismatch for $($case[0]) and $($case[1]): expected $($case[2]), got $actual."
    }
}

Write-Host "Validated $validated PowerShell run blocks, CLI-safe rolling tags, and feed version ordering in $workflowPath."
