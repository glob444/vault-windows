<#
.SYNOPSIS
  Runs Vault's Windows test suites and prints one summary line per suite.

.DESCRIPTION
  1. The .NET test projects (windows\tests\*\*.csproj) with the user-local SDK
     (%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe); TRX results go to .build\test-results\.
  2. Every Tests\BrowserExtensionTests\*.test.cjs and Tests\TF2UtilityTests\*.test.cjs file, each as
     its own suite, with the private Node runtime (.build\tf2-runtime\node.exe, as README.md runs them
     on macOS). prepare-tf2.ps1 runs first, so the runtime and the helper's dependencies are current.
  3. With -Live, the browser smoke tests against Chrome for Testing (get-chrome-for-testing.ps1):
     chrome-smoke.cjs, brand-chrome-smoke.cjs, signup-chrome-smoke.cjs and password-chrome-smoke.cjs.
     The last two drive the compiled VaultBrowserBridge native messaging host (built here when
     missing; with -NoDotnet and no built bridge they are listed as SKIP). While they run they
     register the host local.vault.browser under HKCU and put back what was there. The password
     smoke test opens Chrome's toolbar popup and needs an interactive desktop.
  Every browser the smoke tests start uses a temporary profile; any Chrome for Testing process still
  running from this repository's .build\chrome-for-testing afterwards is ended.
  Exit code: 0 when no suite failed, 1 otherwise.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File windows\scripts\test.ps1
  powershell -NoProfile -ExecutionPolicy Bypass -File windows\scripts\test.ps1 -Live
#>
param(
    # Also run the Chrome for Testing smoke tests (downloads Chrome for Testing once, about 220 MB).
    [switch]$Live,
    # Skip the .NET test projects.
    [switch]$NoDotnet
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')

$repo = Get-VaultRepo
$results = New-Object System.Collections.Generic.List[object]
$resultsFolder = Join-Path $repo '.build\test-results'
New-Item -ItemType Directory -Force $resultsFolder | Out-Null
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

function Add-Result([string]$Suite, [string]$Status, [string]$Detail, [TimeSpan]$Time) {
    $results.Add([pscustomobject]@{ Suite = $Suite; Status = $Status; Detail = $Detail; Seconds = [Math]::Round($Time.TotalSeconds, 1) })
}

# Runs one suite, shows its output only when it fails, and records a result.
function Invoke-Suite([string]$Suite, [string]$FilePath, [string[]]$Arguments, [scriptblock]$Summarize) {
    Write-Host "== $Suite"
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $run = Invoke-VaultCapture $FilePath $Arguments
    $watch.Stop()
    $detail = & $Summarize $run.Output
    if ($run.Code -eq 0) {
        Add-Result $Suite 'PASS' $detail $watch.Elapsed
    } else {
        $run.Output | ForEach-Object { Write-Host "   $_" }
        Add-Result $Suite 'FAIL' ("exit $($run.Code); $detail").TrimEnd(' ', ';') $watch.Elapsed
    }
}

# node --test TAP summary: "# pass N" and "# fail N".
$tapSummary = {
    param($Output)
    $pass = ($Output | Where-Object { $_ -match '^# pass (\d+)$' } | ForEach-Object { $Matches[1] } | Select-Object -Last 1)
    $fail = ($Output | Where-Object { $_ -match '^# fail (\d+)$' } | ForEach-Object { $Matches[1] } | Select-Object -Last 1)
    if ($null -eq $pass) { return 'no TAP summary' }
    return "$pass passed, $fail failed"
}
# dotnet test summary line, e.g. "Passed!  - Failed: 0, Passed: 42, Skipped: 0, Total: 42".
$dotnetSummary = {
    param($Output)
    $line = $Output | Where-Object { $_ -match '(Passed|Failed)!\s+-\s+Failed:' } | Select-Object -Last 1
    if ($line) { return ($line -replace '^.*?(Failed:)', '$1').Trim() }
    $summary = $Output | Where-Object { $_ -match '^\s*(Test summary|total:|failed:|succeeded:|skipped:)' }
    if ($summary) { return (($summary | ForEach-Object { $_.Trim() }) -join ' ') }
    if ($Output | Where-Object { $_ -match '^No test is available' }) { return 'no tests in the project yet (0 run)' }
    $errors = $Output | Where-Object { $_ -match 'error [A-Z]+\d+' } | Select-Object -First 1
    if ($errors) { return "build error: $($errors.Trim())" }
    return ''
}
# A smoke test prints its own result; keep the error it threw, or else its last line.
$lastLine = {
    param($Output)
    $line = $Output | Where-Object { $_ -match '^\w*Error\b' } | Select-Object -First 1
    if (-not $line) { $line = $Output | Where-Object { $_.Trim() } | Select-Object -Last 1 }
    if ($line) { return $line.Trim() }
    return ''
}

try {
    # 1. .NET
    if (-not $NoDotnet) {
        $dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
        if (-not (Test-Path -LiteralPath $dotnet -PathType Leaf)) { throw "The .NET SDK is missing at $dotnet" }
        foreach ($project in @(Get-ChildItem -LiteralPath (Join-Path $repo 'windows\tests') -Recurse -Filter *.csproj | Sort-Object FullName)) {
            $trx = "$($project.BaseName).trx"
            Invoke-Suite $project.BaseName $dotnet @('test', $project.FullName, '-nologo', '-v', 'minimal',
                '--logger', "trx;LogFileName=$trx", '--results-directory', $resultsFolder) $dotnetSummary
        }
    }

    # 2. JavaScript, with the private runtime.
    & (Join-Path $PSScriptRoot 'prepare-tf2.ps1') | Out-Null
    $node = Get-VaultNode
    $env:VAULT_PYTHON = Find-VaultPython
    foreach ($folder in @('Tests\BrowserExtensionTests', 'Tests\TF2UtilityTests')) {
        foreach ($suite in @(Get-ChildItem -LiteralPath (Join-Path $repo $folder) -Filter *.test.cjs | Sort-Object Name)) {
            Invoke-Suite "$folder\$($suite.Name)" $node @('--test', '--test-reporter=tap', $suite.FullName) $tapSummary
        }
    }

    # 3. Live browser tests.
    $smokes = @(Get-ChildItem -LiteralPath (Join-Path $repo 'Tests\BrowserExtensionTests') -Filter '*chrome-smoke.cjs' | Sort-Object Name)
    if ($Live) {
        $chrome = @(& (Join-Path $PSScriptRoot 'get-chrome-for-testing.ps1'))[-1]
        if (-not (Test-Path -LiteralPath $chrome -PathType Leaf)) { throw "Chrome for Testing was not installed: $chrome" }
        $env:VAULT_TEST_CHROME = $chrome
        # The native messaging host for the signup and password smoke tests: the Debug build, which is
        # framework-dependent and so must be told where the user-local .NET is.
        $bridge = Join-Path $repo 'windows\src\Vault.BrowserBridge\bin\Debug\net10.0-windows\VaultBrowserBridge.exe'
        if (-not $NoDotnet) {
            $build = Invoke-VaultCapture $dotnet @('build', (Join-Path $repo 'windows\src\Vault.BrowserBridge\Vault.BrowserBridge.csproj'), '-nologo', '-v', 'quiet')
            if ($build.Code -ne 0) { $build.Output | ForEach-Object { Write-Host "   $_" }; throw 'VaultBrowserBridge did not build.' }
        }
        if (Test-Path -LiteralPath $bridge -PathType Leaf) {
            $env:VAULT_TEST_BRIDGE = $bridge
            $env:DOTNET_ROOT = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet'
        } else { $env:VAULT_TEST_BRIDGE = '' }
        foreach ($smoke in $smokes) {
            $suite = "Tests\BrowserExtensionTests\$($smoke.Name)"
            if ($smoke.Name -in @('signup-chrome-smoke.cjs', 'password-chrome-smoke.cjs') -and -not $env:VAULT_TEST_BRIDGE) {
                Add-Result $suite 'SKIP' 'needs the built VaultBrowserBridge native messaging host; run without -NoDotnet' ([TimeSpan]::Zero)
                continue
            }
            Invoke-Suite $suite $node @($smoke.FullName) $lastLine
        }
    } else {
        foreach ($smoke in $smokes) { Add-Result "Tests\BrowserExtensionTests\$($smoke.Name)" 'SKIP' 'live browser test; run with -Live' ([TimeSpan]::Zero) }
    }
} finally {
    # Never leave a browser running: end any Chrome for Testing still running from this repository.
    $chromeRoot = Join-Path $repo '.build\chrome-for-testing'
    $leftovers = @(Get-CimInstance Win32_Process -Filter "Name = 'chrome.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($chromeRoot + '\', [System.StringComparison]::OrdinalIgnoreCase) })
    foreach ($process in $leftovers) {
        Write-Host "Ending a Chrome for Testing process the tests left running (pid $($process.ProcessId))"
        Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue
    }
}

Write-Host ''
foreach ($result in $results) {
    Write-Host ('{0,-4}  {1,-54} {2,6}s  {3}' -f $result.Status, $result.Suite, $result.Seconds, $result.Detail)
}
$failed = @($results | Where-Object { $_.Status -eq 'FAIL' }).Count
Write-Host ''
Write-Host ("{0} suites: {1} passed, {2} failed, {3} skipped" -f $results.Count,
    @($results | Where-Object { $_.Status -eq 'PASS' }).Count, $failed, @($results | Where-Object { $_.Status -eq 'SKIP' }).Count)
if ($failed -gt 0) { exit 1 }
exit 0
