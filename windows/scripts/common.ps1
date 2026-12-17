# Shared helpers for the Windows build scripts. Dot-source it: . (Join-Path $PSScriptRoot 'common.ps1')
# Windows PowerShell 5.1 compatible.

$script:VaultRepo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$script:Latin1 = [System.Text.Encoding]::GetEncoding(28591)   # maps every byte to one char and back

function Get-VaultRepo { return $script:VaultRepo }

# Runs a native command with stderr captured as text (Windows PowerShell turns redirected stderr
# into errors, which 'Stop' would make fatal). Returns @{ Code; Output }.
function Invoke-VaultCapture([string]$FilePath, [string[]]$Arguments) {
    $saved = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = @(& $FilePath @Arguments 2>&1 | ForEach-Object { "$_" })
        $code = $LASTEXITCODE
    } finally { $ErrorActionPreference = $saved }
    return @{ Code = $code; Output = $output }
}

# The private Node runtime prepared by prepare-tf2.ps1.
function Get-VaultNode {
    $node = Join-Path $script:VaultRepo '.build\tf2-runtime\node.exe'
    if (-not (Test-Path -LiteralPath $node -PathType Leaf)) { throw "The private Node runtime is missing. Run windows\scripts\prepare-tf2.ps1 first." }
    return $node
}

# A real Python 3.9 or newer (the WindowsApps python3.exe is a Store stub and is never used).
# Order: VAULT_PYTHON, the py launcher (3.13, then any 3.x), python.exe on PATH.
function Find-VaultPython {
    $candidates = New-Object System.Collections.Generic.List[string]
    if ($env:VAULT_PYTHON) { $candidates.Add($env:VAULT_PYTHON) }
    $launcher = Get-Command py.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($launcher) {
        foreach ($version in @('-3.13', '-3')) {
            $result = Invoke-VaultCapture $launcher.Source @($version, '-I', '-c', 'import sys; print(sys.executable)')
            if ($result.Code -eq 0 -and $result.Output.Count -gt 0) { $candidates.Add($result.Output[-1].Trim()) }
        }
    }
    foreach ($command in @(Get-Command python.exe -CommandType Application -All -ErrorAction SilentlyContinue)) {
        if ($command.Source -notlike '*\WindowsApps\*') { $candidates.Add($command.Source) }
    }
    foreach ($candidate in $candidates) {
        if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) { continue }
        $check = Invoke-VaultCapture $candidate @('-I', '-c', 'import sys; print(sys.version_info >= (3, 9))')
        if ($check.Code -eq 0 -and ($check.Output -contains 'True')) { return (Resolve-Path -LiteralPath $candidate).Path }
    }
    if ($env:VAULT_PYTHON) { throw "VAULT_PYTHON='$env:VAULT_PYTHON' is not a Python 3.9 or newer." }
    throw 'Python 3.9 or newer is required (python.org installer or the py launcher). Set VAULT_PYTHON to choose one.'
}

# Git's own text/binary decision for the tracked files under a folder, when the repository is a git
# checkout: path (relative to the folder, backslashes) -> $true when git stores the file as LF text.
function Get-VaultGitTextFiles([string]$Folder) {
    $git = Get-Command git.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $git) { return $null }
    $top = Invoke-VaultCapture $git.Source @('-C', $script:VaultRepo, 'rev-parse', '--show-toplevel')
    if ($top.Code -ne 0 -or $top.Output.Count -eq 0) { return $null }
    if ((Resolve-Path -LiteralPath $top.Output[-1].Trim()).Path -ne $script:VaultRepo) { return $null }
    $full = (Resolve-Path -LiteralPath $Folder).Path
    if (-not $full.StartsWith($script:VaultRepo + '\', [System.StringComparison]::OrdinalIgnoreCase)) { return $null }
    $relative = $full.Substring($script:VaultRepo.Length + 1).Replace('\', '/')
    $listing = Invoke-VaultCapture $git.Source @('-C', $script:VaultRepo, '-c', 'core.quotepath=off', 'ls-files', '--eol', '--', $relative)
    if ($listing.Code -ne 0) { throw "git ls-files failed for $relative" }
    $map = @{}
    foreach ($line in $listing.Output) {
        # "i/lf    w/crlf  attr/                 <TAB>path"
        $tab = $line.IndexOf("`t")
        if ($tab -lt 0) { continue }
        $path = $line.Substring($tab + 1)
        $index = ($line.Substring(0, $tab) -split '\s+')[0]
        $inner = $path.Substring($relative.Length).TrimStart('/').Replace('/', '\')
        $map[$inner] = ($index -eq 'i/lf')
    }
    return $map
}

# Git's binary heuristic, for files git does not know: a NUL in the first 8000 bytes, or a CR that is
# not part of CRLF, means binary.
function Test-VaultText([byte[]]$Bytes) {
    $limit = [Math]::Min($Bytes.Length, 8000)
    for ($i = 0; $i -lt $limit; $i++) { if ($Bytes[$i] -eq 0) { return $false } }
    $text = $script:Latin1.GetString($Bytes)
    return -not ($text.Replace("`r`n", '').Contains("`r"))
}

# Copies a source folder, restoring the bytes git stores: core.autocrlf=true checks text files out
# with CRLF, and the packaged files must be byte for byte what a macOS checkout (LF) holds. Text files
# (git's decision; git's heuristic for files git does not track) get CRLF turned back into LF; every
# other file is copied unchanged. -Exclude names top-level entries to leave out.
function Copy-VaultSourceTree([string]$From, [string]$To, [string[]]$Exclude = @()) {
    $source = (Resolve-Path -LiteralPath $From).Path
    $tracked = Get-VaultGitTextFiles $source
    New-Item -ItemType Directory -Force $To | Out-Null
    foreach ($file in @(Get-ChildItem -LiteralPath $source -Recurse -File -Force)) {
        $relative = $file.FullName.Substring($source.Length + 1)
        if ($Exclude -contains ($relative -split '\\')[0]) { continue }
        $bytes = [System.IO.File]::ReadAllBytes($file.FullName)
        $isText = if ($tracked -and $tracked.ContainsKey($relative)) { $tracked[$relative] } else { Test-VaultText $bytes }
        if ($isText) { $bytes = $script:Latin1.GetBytes($script:Latin1.GetString($bytes).Replace("`r`n", "`n")) }
        $target = Join-Path $To $relative
        New-Item -ItemType Directory -Force (Split-Path -Parent $target) | Out-Null
        [System.IO.File]::WriteAllBytes($target, $bytes)
    }
}

# robocopy without its chatter; exit codes 0-7 mean success.
function Copy-VaultTree([string]$From, [string]$To) {
    & (Join-Path $env:SystemRoot 'System32\robocopy.exe') $From $To /E /R:2 /W:1 /NFL /NDL /NJH /NJS /NP /XJ | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed ($LASTEXITCODE): $From -> $To" }
    $global:LASTEXITCODE = 0
}
