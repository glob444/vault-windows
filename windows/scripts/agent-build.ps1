<#
.SYNOPSIS
  Builds and tests one work package in a private snapshot, so that people working on other
  parts of the same checkout never break each other's builds.

.DESCRIPTION
  The snapshot is the last commit (HEAD) plus the files YOU own, taken from the working tree.
  Other people's uncommitted edits are not in it. Build output stays in the snapshot.

.EXAMPLE
  powershell -NoProfile -File windows\scripts\agent-build.ps1 -Name storage `
      -Own windows/src/Vault.Core/Storage,windows/tests/Vault.Core.Tests/Storage `
      -Test windows/tests/Vault.Core.Tests -Filter "FullyQualifiedName~VaultStore"
#>
param(
    # Your work package name. It names your snapshot folder; nobody else may use it.
    [Parameter(Mandatory = $true)][string]$Name,
    # Repo-relative folders and files you own. They are copied from the working tree over the commit.
    [string[]]$Own = @(),
    # Test project to build and run (repo-relative). Without it, -Build is built and nothing runs.
    [string]$Test = "",
    # dotnet test --filter expression, e.g. "FullyQualifiedName~ProxyTests".
    [string]$Filter = "",
    # What to build when -Test is not given.
    [string]$Build = "windows/Vault.sln",
    # Only prepare the snapshot and print its path.
    [switch]$PrepareOnly,
    # Take ALL of windows/src and windows/tests from the working tree, not only what you own: for work
    # that depends on code other people have not committed yet. Their half-written edits come along, so a
    # build error in a file you do not own usually means: try again in a few minutes.
    [switch]$WorkingTree
)
$ErrorActionPreference = 'Stop'
if ($Name -notmatch '^[A-Za-z0-9][A-Za-z0-9_-]{0,30}$') { throw "Bad -Name '$Name'." }
# Accept one comma-separated string as well as an array.
$Own = @($Own | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim().Replace('\', '/').TrimEnd('/') } | Where-Object { $_ })

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }
$base = Join-Path $env:TEMP 'vault-snap'
$heads = Join-Path $base '_head'
$snap = Join-Path $base $Name
New-Item -ItemType Directory -Force $heads | Out-Null

function Invoke-Robocopy([string]$From, [string]$To, [string[]]$More) {
    $arguments = @($From, $To, '/MIR', '/R:2', '/W:1', '/NFL', '/NDL', '/NJH', '/NJS', '/NP', '/XJ') + $More
    & robocopy @arguments | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed ($LASTEXITCODE): $From -> $To" }
    $global:LASTEXITCODE = 0
}

# 1. Export HEAD once per commit.
$sha = (& git -C $repo rev-parse HEAD).Trim()
$export = Join-Path $heads $sha
$mutex = New-Object System.Threading.Mutex($false, 'vault-snap-head-export')
[void]$mutex.WaitOne()
try {
    if (-not (Test-Path (Join-Path $export '.complete'))) {
        if (Test-Path $export) { Remove-Item -Recurse -Force $export }
        New-Item -ItemType Directory -Force $export | Out-Null
        $tar = Join-Path $heads "$sha.tar"
        & git -C $repo archive --format=tar -o $tar HEAD
        if ($LASTEXITCODE -ne 0) { throw 'git archive failed' }
        & "$env:SystemRoot\System32\tar.exe" -xf $tar -C $export
        if ($LASTEXITCODE -ne 0) { throw 'tar failed' }
        Remove-Item $tar
        New-Item -ItemType File (Join-Path $export '.complete') | Out-Null
        # Keep the three newest exports.
        Get-ChildItem $heads -Directory | Sort-Object LastWriteTime -Descending | Select-Object -Skip 3 |
            ForEach-Object { Remove-Item -Recurse -Force $_.FullName -ErrorAction SilentlyContinue }
    }
} finally { $mutex.ReleaseMutex() }

# 2. Refuse files that git would never commit: they would silently vanish from everyone else's snapshot.
foreach ($path in $Own) {
    $live = Join-Path $repo $path
    if (-not (Test-Path $live)) { continue }
    $files = if (Test-Path $live -PathType Container) {
        Get-ChildItem $live -Recurse -File | Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } | ForEach-Object { $_.FullName }
    } else { @($live) }
    if ($files) {
        # Without this, Windows PowerShell may put a byte-order mark in front of the first piped path.
        $OutputEncoding = New-Object System.Text.UTF8Encoding $false
        $ignored = @($files | & git -C $repo check-ignore --stdin 2>$null)
        if ($ignored.Count -gt 0) {
            throw "These files are ignored by .gitignore and can never be committed. Rename them or their folder:`n  " + ($ignored -join "`n  ")
        }
    }
}

if ($WorkingTree) {
    $Own = @('windows/src', 'windows/tests') + @($Own | Where-Object { $_ -notmatch '^windows/(src|tests)(/|$)' })
}

# 3. Snapshot = HEAD, minus what you own, plus your working-tree copy of it.
$excludeDirs = @('bin', 'obj', '.vs', 'TestResults', 'node_modules', '.build')
$excludeFiles = @('.complete')
foreach ($path in $Own) {
    $live = Join-Path $repo $path
    $target = Join-Path $snap $path
    if (Test-Path $live -PathType Container) { $excludeDirs += $target; $excludeDirs += (Join-Path $export $path) }
    else { $excludeFiles += $target; $excludeFiles += (Join-Path $export $path) }
}
Invoke-Robocopy $export $snap (@('/XD') + $excludeDirs + @('/XF') + $excludeFiles)
foreach ($path in $Own) {
    $live = Join-Path $repo $path
    $target = Join-Path $snap $path
    if (Test-Path $live -PathType Container) { Invoke-Robocopy $live $target @('/XD', 'bin', 'obj', '.vs', 'TestResults') }
    elseif (Test-Path $live) {
        New-Item -ItemType Directory -Force (Split-Path $target) | Out-Null
        Copy-Item -Force $live $target
    }
    elseif (Test-Path $target) { Remove-Item -Recurse -Force $target }
}
# Prepared, untracked dependencies (see windows/scripts/prepare-tf2.ps1) come along when present.
foreach ($asset in @('Resources\TF2Utility\node_modules', '.build\tf2-runtime')) {
    $live = Join-Path $repo $asset
    if (Test-Path $live) { Invoke-Robocopy $live (Join-Path $snap $asset) @() }
}

Write-Host "Snapshot: $snap  (HEAD $($sha.Substring(0, 8)) + $($Own.Count) owned path(s))"
if ($PrepareOnly) { exit 0 }

# From here on only native tools run. Windows PowerShell turns each of their stderr lines into an error
# record, which 'Stop' would treat as fatal and cut the test output short; exit codes are checked instead.
$ErrorActionPreference = 'Continue'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:MSBUILDDISABLENODEREUSE = '1'
$env:VAULT_LIVE_ROOT = $repo
$log = Join-Path $base "$Name.log"
$prefix = [regex]::Escape($snap + '\')

$target = if ($Test) { $Test } else { $Build }
& $dotnet build (Join-Path $snap $target) -nologo -v q -m:2 -nodeReuse:false "-clp:NoSummary" 2>&1 |
    ForEach-Object { "$_" -replace $prefix, '' -replace '\s*\[[^\]]*\.csproj(::[^\]]*)?\]\s*$', '' } |
    Tee-Object -FilePath $log | Where-Object { $_ -match '(error|warning) ' } | Sort-Object -Unique | Write-Host
if ($LASTEXITCODE -ne 0) { Write-Host "BUILD FAILED  (full log: $log)"; exit 1 }
Write-Host 'BUILD OK'
if (-not $Test) { exit 0 }

$arguments = @('test', (Join-Path $snap $Test), '--no-build', '-nologo', '--logger', 'console;verbosity=normal')
if ($Filter) { $arguments += @('--filter', $Filter) }
$arguments += @('--', 'RunConfiguration.TestSessionTimeout=900000')
& $dotnet @arguments 2>&1 | ForEach-Object { "$_" -replace $prefix, '' } | Tee-Object -FilePath $log |
    Where-Object { $_ -notmatch '^\s*(Passed|\[xUnit\.net [0-9:.]+\]\s+(Discover|Start|Finish|xUnit))' -and $_.Trim() } | Write-Host
$code = $LASTEXITCODE
if ($code -ne 0) { Write-Host "TESTS FAILED  (full log: $log)"; exit 1 }
Write-Host 'TESTS OK'
exit 0
