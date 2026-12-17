<#
.SYNOPSIS
  Downloads a pinned Chrome for Testing (Stable channel, win64) into .build\chrome-for-testing, for
  the live browser tests (Tests\BrowserExtensionTests\*chrome-smoke.cjs).

.DESCRIPTION
  Source: Google's official Chrome for Testing bucket, as listed by
  https://googlechromelabs.github.io/chrome-for-testing/last-known-good-versions-with-downloads.json
  Google publishes no checksum file for these builds, so the script checks everything that can be checked:
    - the exact size and the MD5 that Google's storage reports for the object (x-goog-hash),
    - a SHA-256 pinned here when the version was pinned (computed from a download whose size and MD5
      matched Google's),
    - the file version of chrome.exe, which must be the pinned version.
  Chrome for Testing binaries carry no Authenticode signature (Get-AuthenticodeSignature reports
  NotSigned for chrome.exe of this build), so there is no signature to check.
  Chrome runs its network service in a less-privileged AppContainer, which may read chrome.exe only
  when the folder grants ALL RESTRICTED APPLICATION PACKAGES (S-1-15-2-2) read access. Chrome's own
  installer sets that; an unzipped Chrome under the user profile lacks it, and then every page stays
  about:blank ("Sandbox cannot access executable ... Access is denied", "Network service crashed").
  So the browser folder gets that one read-and-execute grant, as Puppeteer does for the same builds.
  The download and the extraction use temporary names, removed on failure; the browser folder
  appears (by rename) only after every check passed. A second run does nothing.
  Prints the full path of chrome.exe as its last line.

  To move to a newer Stable: take the version and win64 chrome URL from the JSON above, read the
  object's size and x-goog-hash md5 (curl -I <url>), download it once, check both, and pin all four values.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File windows\scripts\get-chrome-for-testing.ps1
#>
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$Version = '159.0.8154.112'
$Url = "https://storage.googleapis.com/chrome-for-testing-public/$Version/win64/chrome-win64.zip"
$Size = 218390088
$Md5Base64 = 'n805TS5BR6/HGvExUs03qQ=='
$Sha256 = '15213afbf51b58d415731ad42d53fac7e2151b534c4325c2b14c5899e9ca9f31'

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$root = Join-Path $repo '.build\chrome-for-testing'
$final = Join-Path $root $Version
$chrome = Join-Path $final 'chrome-win64\chrome.exe'
$marker = Join-Path $final '.verified'
$curl = Join-Path $env:SystemRoot 'System32\curl.exe'
$tar = Join-Path $env:SystemRoot 'System32\tar.exe'
$icacls = Join-Path $env:SystemRoot 'System32\icacls.exe'
$sandboxSid = 'S-1-15-2-2'   # ALL RESTRICTED APPLICATION PACKAGES

function Test-SandboxAccess([string]$Folder) {
    $rules = (Get-Acl -LiteralPath $Folder).GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier])
    foreach ($rule in $rules) {
        if ($rule.IdentityReference.Value -eq $sandboxSid -and $rule.AccessControlType -eq 'Allow' -and
            ($rule.FileSystemRights -band [System.Security.AccessControl.FileSystemRights]::ReadAndExecute) -eq [System.Security.AccessControl.FileSystemRights]::ReadAndExecute -and
            ($rule.InheritanceFlags -band 3) -eq 3) { return $true }
    }
    return $false
}
function Grant-SandboxAccess([string]$Folder) {
    & $icacls $Folder /grant "*$($sandboxSid):(OI)(CI)(RX)" /Q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls failed ($LASTEXITCODE) on $Folder" }
}

if ((Test-Path -LiteralPath $marker -PathType Leaf) -and (Test-Path -LiteralPath $chrome -PathType Leaf)) {
    # A folder from an earlier version of this script may lack the grant.
    if (-not (Test-SandboxAccess $final)) { Grant-SandboxAccess $final; Write-Host 'Granted the Chrome sandbox read access.' }
    Write-Host "Chrome for Testing $Version already present."
    Write-Output $chrome
    exit 0
}

New-Item -ItemType Directory -Force $root | Out-Null
$token = [guid]::NewGuid().ToString('N')
$download = Join-Path $root "download-$token.zip.partial"
$staging = Join-Path $root "extract-$token"
try {
    Write-Host "Downloading Chrome for Testing $Version (win64, $([math]::Round($Size / 1MB)) MB)"
    & $curl --fail --location --silent --show-error --proto '=https' --tlsv1.2 $Url -o $download
    if ($LASTEXITCODE -ne 0) { throw "Chrome for Testing download failed (curl exit $LASTEXITCODE)" }
    $length = (Get-Item -LiteralPath $download).Length
    if ($length -ne $Size) { throw "Chrome for Testing download has $length bytes, expected $Size" }
    $md5 = [System.Security.Cryptography.MD5]::Create()
    $stream = [System.IO.File]::OpenRead($download)
    try { $actualMd5 = [Convert]::ToBase64String($md5.ComputeHash($stream)) } finally { $stream.Dispose(); $md5.Dispose() }
    if ($actualMd5 -ne $Md5Base64) { throw 'Chrome for Testing download does not match the MD5 Google reports for it' }
    $actualSha = (Get-FileHash -Algorithm SHA256 -LiteralPath $download).Hash.ToLowerInvariant()
    if ($actualSha -ne $Sha256) { throw 'Chrome for Testing checksum mismatch' }

    New-Item -ItemType Directory -Force $staging | Out-Null
    & $tar -xf $download -C $staging
    if ($LASTEXITCODE -ne 0) { throw "Chrome for Testing extraction failed (tar exit $LASTEXITCODE)" }
    $stagedChrome = Join-Path $staging 'chrome-win64\chrome.exe'
    if (-not (Test-Path -LiteralPath $stagedChrome -PathType Leaf)) { throw 'The archive has no chrome-win64\chrome.exe' }
    $fileVersion = (Get-Item -LiteralPath $stagedChrome).VersionInfo.ProductVersion
    if ($fileVersion -ne $Version) { throw "chrome.exe reports version $fileVersion, expected $Version" }
    Grant-SandboxAccess $staging
    New-Item -ItemType File (Join-Path $staging '.verified') | Out-Null

    if (Test-Path -LiteralPath $final) { Remove-Item -LiteralPath $final -Recurse -Force }
    Move-Item -LiteralPath $staging -Destination $final
} finally {
    if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download -Force }
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
}
Write-Host "Chrome for Testing $Version verified (size, Google MD5, pinned SHA-256, version)."
Write-Output $chrome
