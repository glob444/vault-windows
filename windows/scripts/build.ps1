<#
.SYNOPSIS
  Builds windows\dist\Vault\ (or, with -Test, windows\dist\Vault Test\): the Windows equivalent of
  Scripts/build-app.sh (and Scripts/build-test-app.sh).

.DESCRIPTION
  1. prepare-tf2.ps1: pinned Node runtime and the TF2 helper's dependencies.
  2. dotnet publish of windows\src\Vault.App and windows\src\Vault.BrowserBridge, self-contained for
     win-x64, not single-file, not trimmed, with the user-local SDK
     (%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe). Release, or Debug with -Test (build-test-app.sh
     uses a debug `swift build`).
  3. Assembles the folder in a temporary sibling and swaps it in only when complete:
       Vault.exe (Vault Test.exe with -Test), VaultBrowserBridge.exe and the .NET runtime next to them,
       Info.json (Resources\Info.plist as JSON, with build-test-app.sh's changes for -Test),
       Resources\ holding what build-app.sh puts into Vault.app/Contents/Resources, same names:
         Fonts\, AppIcon.icns, LoginAssist\ and BrowserBrand\ (packaged by package-extensions.ps1),
         TF2Utility\ (with node_modules\), TF2Runtime\node.exe and TF2Runtime\NODE-LICENSE.
     The layout is described in windows\scripts\README.md.
  Not done on Windows: code signing (build-app.sh signs with an Apple identity; there is no Windows
  certificate yet) and installing a copy into a system folder (build-app.sh replaces /Applications/Vault.app).
  It builds in the working tree (bin\ and obj\ of the projects, .build\): only for the team lead. Other
  engineers run it in their snapshot (see windows\scripts\README.md).

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File windows\scripts\build.ps1
  powershell -NoProfile -ExecutionPolicy Bypass -File windows\scripts\build.ps1 -Test
#>
param(
    # Build "Vault Test": the separate, passwordless test app (bundle id local.vault.testing).
    [switch]$Test
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')

$repo = Get-VaultRepo
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet -PathType Leaf)) { throw "The .NET SDK is missing at $dotnet" }
$name = if ($Test) { 'Vault Test' } else { 'Vault' }
$configuration = if ($Test) { 'Debug' } else { 'Release' }
$dist = Join-Path $repo 'windows\dist'
$final = Join-Path $dist $name
$python = Find-VaultPython
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

# 1. Node runtime and helper dependencies.
& (Join-Path $PSScriptRoot 'prepare-tf2.ps1')

# 2. Publish both programs. Old output is removed first so no stale file is ever shipped.
$publishRoot = Join-Path $repo ".build\windows-publish\$configuration"
$projects = @(
    @{ Key = 'app'; Project = 'windows\src\Vault.App\Vault.App.csproj' },
    @{ Key = 'bridge'; Project = 'windows\src\Vault.BrowserBridge\Vault.BrowserBridge.csproj' }
)
foreach ($entry in $projects) {
    $output = Join-Path $publishRoot $entry.Key
    if (Test-Path -LiteralPath $output) { Remove-Item -LiteralPath $output -Recurse -Force }
    Write-Host "Publishing $($entry.Project) ($configuration, win-x64, self-contained)"
    & $dotnet publish (Join-Path $repo $entry.Project) -c $configuration -r win-x64 --self-contained true `
        -p:PublishSingleFile=false -p:PublishTrimmed=false -o $output -nologo -v minimal
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $($entry.Project) (exit $LASTEXITCODE)" }
}

# 3. Assemble next to the final folder, then swap.
New-Item -ItemType Directory -Force $dist | Out-Null
$stage = Join-Path $dist ('.partial-' + [guid]::NewGuid().ToString('N'))
try {
    Copy-VaultTree (Join-Path $publishRoot 'app') $stage
    # The bridge sits next to Vault.exe, as VaultBrowserBridge sits next to Vault in Contents/MacOS.
    # Both are self-contained on the same .NET runtime, so the files they share must be identical, with
    # one exception: a few assemblies (WindowsBase, System.Drawing, Microsoft.VisualBasic) exist in the
    # base runtime pack as small facades and in the WindowsDesktop pack as the full assemblies, which
    # also carry the facades' type forwards. The shared-framework host resolves the same overlap in
    # favour of WindowsDesktop, so the app's copy is kept, but only for files the deps.json files prove
    # come from exactly those two packs. Anything else that differs stops the build.
    $bridge = Join-Path $publishRoot 'bridge'
    $appDeps = Get-Content -LiteralPath (Join-Path $stage 'Vault.deps.json') -Raw | ConvertFrom-Json
    $bridgeDeps = Get-Content -LiteralPath (Join-Path $bridge 'VaultBrowserBridge.deps.json') -Raw | ConvertFrom-Json
    function Get-RuntimePack($Deps, [string]$Asset) {
        foreach ($target in $Deps.targets.PSObject.Properties) {
            foreach ($library in $target.Value.PSObject.Properties) {
                foreach ($kind in @('runtime', 'native')) {
                    $assets = $library.Value.$kind
                    if ($assets -and ($assets.PSObject.Properties.Name -contains $Asset)) { return ($library.Name -split '/')[0] }
                }
            }
        }
        return $null
    }
    foreach ($file in @(Get-ChildItem -LiteralPath $bridge -Recurse -File)) {
        $relative = $file.FullName.Substring($bridge.Length + 1)
        $target = Join-Path $stage $relative
        if (Test-Path -LiteralPath $target -PathType Leaf) {
            if ((Get-FileHash -LiteralPath $target).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
                $asset = $relative.Replace('\', '/')
                $appPack = Get-RuntimePack $appDeps $asset
                $bridgePack = Get-RuntimePack $bridgeDeps $asset
                if ($appPack -ne 'runtimepack.Microsoft.WindowsDesktop.App.Runtime.win-x64' -or $bridgePack -ne 'runtimepack.Microsoft.NETCore.App.Runtime.win-x64') {
                    throw "Vault.App and Vault.BrowserBridge publish different versions of $relative ($appPack, $bridgePack)"
                }
                Write-Host "Shared ${relative}: the WindowsDesktop assembly (superset of the base facade) is kept."
            }
            continue
        }
        New-Item -ItemType Directory -Force (Split-Path -Parent $target) | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $target
    }
    foreach ($required in @('Vault.exe', 'VaultBrowserBridge.exe')) {
        if (-not (Test-Path -LiteralPath (Join-Path $stage $required) -PathType Leaf)) { throw "The publish output has no $required" }
    }
    if ($Test) {
        # build-test-app.sh names the executable "Vault Test". The apphost finds Vault.dll by its
        # embedded name, so renaming the .exe is safe.
        Move-Item -LiteralPath (Join-Path $stage 'Vault.exe') -Destination (Join-Path $stage 'Vault Test.exe')
    }
    $infoArguments = @('-I', (Join-Path $PSScriptRoot 'info-json.py'), (Join-Path $repo 'Resources\Info.plist'), (Join-Path $stage 'Info.json'))
    if ($Test) { $infoArguments += 'test' }
    $result = Invoke-VaultCapture $python $infoArguments
    if ($result.Code -ne 0) { throw "info-json.py failed (exit $($result.Code)):`n$($result.Output -join "`n")" }

    # Resources, as in build-app.sh.
    $resources = Join-Path $stage 'Resources'
    New-Item -ItemType Directory -Force $resources | Out-Null
    Copy-VaultSourceTree (Join-Path $repo 'Resources\Fonts') (Join-Path $resources 'Fonts')
    Copy-Item -LiteralPath (Join-Path $repo 'Resources\AppIcon.icns') -Destination (Join-Path $resources 'AppIcon.icns')
    & (Join-Path $PSScriptRoot 'package-extensions.ps1') -Destination $resources
    $utility = Join-Path $repo 'Resources\TF2Utility'
    Copy-VaultSourceTree $utility (Join-Path $resources 'TF2Utility') -Exclude @('node_modules')
    Copy-VaultTree (Join-Path $utility 'node_modules') (Join-Path $resources 'TF2Utility\node_modules')
    $runtime = Join-Path $resources 'TF2Runtime'
    New-Item -ItemType Directory -Force $runtime | Out-Null
    foreach ($file in @('node.exe', 'NODE-LICENSE')) {
        Copy-Item -LiteralPath (Join-Path $repo ".build\tf2-runtime\$file") -Destination (Join-Path $runtime $file)
    }

    # Swap in the finished folder. The old one is renamed away first: that fails as a whole, and changes
    # nothing, while a file in it is in use, where deleting it in place could leave half a build.
    $old = $null
    if (Test-Path -LiteralPath $final) {
        $old = Join-Path $dist ('.old-' + [guid]::NewGuid().ToString('N'))
        try { Move-Item -LiteralPath $final -Destination $old }
        catch { throw "Cannot replace $final (is $name running?): $($_.Exception.Message)" }
    }
    Move-Item -LiteralPath $stage -Destination $final
    if ($old) { Remove-Item -LiteralPath $old -Recurse -Force }
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
$size = (Get-ChildItem -LiteralPath $final -Recurse -File | Measure-Object -Property Length -Sum).Sum
Write-Host ("built {0} ({1:N0} MB)" -f $final, ($size / 1MB))
