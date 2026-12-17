<#
.SYNOPSIS
  Packages the two Chrome extensions for the Windows build, exactly as Scripts/build-app.sh does on
  macOS: Resources\LoginAssist -> <Destination>\LoginAssist and Resources\BrowserBrand (worker plus
  brand.js) -> <Destination>\BrowserBrand, through Scripts\package-login-assist.py.

.DESCRIPTION
  The output must be byte for byte what macOS produces from the same commit, because the extension's
  fingerprint (worker file name and manifest version) is derived from the bytes. On Windows, git's
  core.autocrlf=true checks the sources out with CRLF line endings, which would change every
  fingerprint. So the script never packages the working tree directly: it first copies each source
  folder to a private temporary folder with git's stored bytes restored (CRLF -> LF for the files git
  stores as LF text, binary files untouched; see Copy-VaultSourceTree in common.ps1), and runs the
  Python script on that copy. The Python script itself writes the manifest with LF and UTF-8 on every
  system. Existing <Destination>\LoginAssist and <Destination>\BrowserBrand folders are replaced.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File windows\scripts\package-extensions.ps1 -Destination windows\dist\Vault\Resources
#>
param(
    # Folder that receives LoginAssist\ and BrowserBrand\ (the app's Resources folder).
    [Parameter(Mandatory = $true)][string]$Destination
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')

$repo = Get-VaultRepo
$python = Find-VaultPython
$packager = Join-Path $repo 'Scripts\package-login-assist.py'
New-Item -ItemType Directory -Force $Destination | Out-Null
$Destination = (Resolve-Path -LiteralPath $Destination).Path
# Never write into the sources: the destination folders are deleted first.
$resources = Join-Path $repo 'Resources'
if ($resources.StartsWith($Destination, [System.StringComparison]::OrdinalIgnoreCase) -or
    $Destination.StartsWith($resources, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Destination '$Destination' must be outside $resources."
}

$extensions = @(
    @{ Name = 'LoginAssist'; Files = @() },
    @{ Name = 'BrowserBrand'; Files = @('brand.js') }
)
$stage = Join-Path ([System.IO.Path]::GetTempPath()) ('vault-extensions-' + [guid]::NewGuid().ToString('N'))
try {
    foreach ($extension in $extensions) {
        $source = Join-Path $stage $extension.Name
        Copy-VaultSourceTree (Join-Path $resources $extension.Name) $source
        $output = Join-Path $Destination $extension.Name
        if (Test-Path -LiteralPath $output) { Remove-Item -LiteralPath $output -Recurse -Force }
        $arguments = @('-I', $packager, $source, $output) + $extension.Files
        $result = Invoke-VaultCapture $python $arguments
        if ($result.Code -ne 0) { throw "Packaging $($extension.Name) failed (exit $($result.Code)):`n$($result.Output -join "`n")" }
        $manifest = [System.IO.File]::ReadAllText((Join-Path $output 'manifest.json')) | ConvertFrom-Json
        Write-Host ("Packaged {0}: version {1}, worker {2}" -f $extension.Name, $manifest.version, $manifest.background.service_worker)
    }
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
