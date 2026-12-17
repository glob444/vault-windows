<#
.SYNOPSIS
  Windows equivalent of Scripts/prepare-tf2.sh: a pinned, checksum-verified official Node runtime
  for the TF2 helper, isolated from any Node installed on this PC, and the helper's dependencies.

.DESCRIPTION
  - Downloads node-v<VERSION>-win-x64.zip (win-arm64.zip on an arm64 PC) from nodejs.org into
    .build\tf2-runtime, verifies it against the SHA-256 pinned below (taken from the official
    SHASUMS256.txt of that release), and extracts it there. The download and the extraction go to
    temporary names first, so an interrupted run never leaves a partial runtime behind.
  - Runs `npm ci --ignore-scripts --omit=dev --no-audit --no-fund` with that private runtime only
    (PATH holds the runtime and the Windows system folders, nothing else) into
    Resources\TF2Utility\node_modules, when the lock file changed since the last install. The
    stamp is .build\tf2-runtime\dependencies.sha256, as on macOS.
  - Leaves .build\tf2-runtime\node.exe and .build\tf2-runtime\NODE-LICENSE, as the macOS script
    leaves `node` and `NODE-LICENSE`.
  Idempotent: a second run downloads nothing, installs nothing and copies nothing.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File windows\scripts\prepare-tf2.ps1
#>
param(
    # Override the detected architecture (x64 or arm64). Normally left out.
    [ValidateSet('', 'x64', 'arm64')][string]$Architecture = ''
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# Same pinned version as Scripts/prepare-tf2.sh. Checksums from
# https://nodejs.org/dist/v24.20.0/SHASUMS256.txt (the darwin entries there match the macOS script).
$Version = '24.20.0'
$Pinned = @{
    'x64'   = '6cac9ffbca8f6a47091e4b5c772e0606049c3871cb67d900c0cedde630e545ba'
    'arm64' = '31c6799744de8a54601643098040c68c3697e56c94e407d61d0e5fa5f34191d7'
}

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $Architecture) {
    # The machine's native architecture, also when this PowerShell runs emulated.
    $native = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Environment').PROCESSOR_ARCHITECTURE
    switch ($native) {
        'AMD64' { $Architecture = 'x64' }
        'ARM64' { $Architecture = 'arm64' }
        default { throw "Unsupported Windows architecture '$native'" }
    }
}
$sha = $Pinned[$Architecture]
$dist = "node-v$Version-win-$Architecture"
$cache = Join-Path $repo '.build\tf2-runtime'
$runtime = Join-Path $cache $dist
$tar = Join-Path $env:SystemRoot 'System32\tar.exe'
$curl = Join-Path $env:SystemRoot 'System32\curl.exe'
New-Item -ItemType Directory -Force $cache | Out-Null

function Get-Sha256([string]$Path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

# 1. The runtime. Its folder appears (by rename) only once it is complete.
if (-not (Test-Path -LiteralPath (Join-Path $runtime 'node.exe') -PathType Leaf)) {
    $download = Join-Path $cache 'download.zip.partial'
    $staging = Join-Path $cache ('extract-' + [guid]::NewGuid().ToString('N'))
    try {
        if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download -Force }
        Write-Host "Downloading Node $Version ($Architecture)"
        & $curl --fail --location --silent --show-error --proto '=https' --tlsv1.2 "https://nodejs.org/dist/v$Version/$dist.zip" -o $download
        if ($LASTEXITCODE -ne 0) { throw "Node runtime download failed (curl exit $LASTEXITCODE)" }
        $actual = Get-Sha256 $download
        if ($actual -ne $sha) { throw 'Node runtime checksum mismatch' }
        New-Item -ItemType Directory -Force $staging | Out-Null
        & $tar -xf $download -C $staging
        if ($LASTEXITCODE -ne 0) { throw "Node runtime extraction failed (tar exit $LASTEXITCODE)" }
        $extracted = Join-Path $staging $dist
        if (-not (Test-Path -LiteralPath (Join-Path $extracted 'node.exe') -PathType Leaf)) { throw "The archive has no $dist\node.exe" }
        if (Test-Path -LiteralPath $runtime) { Remove-Item -LiteralPath $runtime -Recurse -Force }
        Move-Item -LiteralPath $extracted -Destination $runtime
    } finally {
        if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download -Force }
        if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
    }
}

# 2. The helper's dependencies, reinstalled whenever the lock file changes.
$utility = Join-Path $repo 'Resources\TF2Utility'
$stamp = Join-Path $cache 'dependencies.sha256'
$lock = Get-Sha256 (Join-Path $utility 'package-lock.json')
$installed = $null
if (Test-Path -LiteralPath $stamp -PathType Leaf) { $installed = ([System.IO.File]::ReadAllText($stamp)).Trim() }
if (-not (Test-Path -LiteralPath (Join-Path $utility 'node_modules') -PathType Container) -or $installed -ne $lock) {
    # Forget the old stamp first: npm ci removes node_modules before installing, so a failed
    # install must not look complete on the next run.
    if (Test-Path -LiteralPath $stamp) { Remove-Item -LiteralPath $stamp -Force }
    $savedPath = $env:PATH
    try {
        # Only the private runtime and the system folders: no other node.exe or npm can be picked up.
        $env:PATH = "$runtime;$env:SystemRoot\System32;$env:SystemRoot"
        & (Join-Path $runtime 'node.exe') (Join-Path $runtime 'node_modules\npm\bin\npm-cli.js') ci --ignore-scripts --omit=dev --no-audit --no-fund --prefix $utility
        if ($LASTEXITCODE -ne 0) { throw "npm ci failed (exit $LASTEXITCODE)" }
    } finally { $env:PATH = $savedPath }
    # LF and no BOM, like zsh's `print -r`.
    [System.IO.File]::WriteAllText($stamp, "$lock`n", (New-Object System.Text.UTF8Encoding($false)))
}

# 3. The runtime and its licence where build.ps1 picks them up. Copied only when they differ.
function Copy-IfChanged([string]$From, [string]$To) {
    if ((Test-Path -LiteralPath $To -PathType Leaf) -and
        (Get-Item -LiteralPath $To).Length -eq (Get-Item -LiteralPath $From).Length -and
        (Get-Sha256 $To) -eq (Get-Sha256 $From)) { return }
    $partial = "$To.partial"
    try {
        Copy-Item -LiteralPath $From -Destination $partial -Force
        Move-Item -LiteralPath $partial -Destination $To -Force
    } finally { if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial -Force } }
}
Copy-IfChanged (Join-Path $runtime 'node.exe') (Join-Path $cache 'node.exe')
Copy-IfChanged (Join-Path $runtime 'LICENSE') (Join-Path $cache 'NODE-LICENSE')
Write-Host "TF2 runtime ready: Node $Version win-$Architecture in $cache"
