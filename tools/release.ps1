<#
.SYNOPSIS
  Builds a Netrix release package, and optionally publishes it as a GitHub release for in-app updates.

.DESCRIPTION
  1. Reads the version from Directory.Build.props (bump it there first).
  2. Publishes a win-x64 build that uses the installed .NET 9 Desktop Runtime (small download).
     -SelfContained bundles the runtime instead (about 70 MB more, no .NET needed on the PC).
  3. Leaves out ZKTeco's SDK (zksdk\) and debug symbols: the release repo is public.
  4. Writes artifacts\release\Netrix-<version>-win-x64.zip, with a .sha256 and a .sig file beside it.
     The signature needs the key from tools\new-signing-key.ps1; Netrix refuses unsigned updates.
  5. With -Publish, creates release v<version> on the update repo with all three files (needs gh, signed in).

.EXAMPLE
  .\tools\release.ps1
  .\tools\release.ps1 -Publish -Notes "Network map, dark theme"
#>
param(
    [switch] $Publish,
    [switch] $SelfContained,
    [string] $Repo = "PenguinTech-official/netrix-releases",
    [string] $Notes = ""
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
[xml] $props = Get-Content (Join-Path $root 'Directory.Build.props')
$version = ($props.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
if (-not $version) { throw 'No <Version> in Directory.Build.props.' }

$keyFile = Join-Path $env:USERPROFILE '.netrix\release-signing.key'
if (-not (Test-Path $keyFile)) { throw "No signing key at $keyFile. Run tools\new-signing-key.ps1 first." }

$publishDir = Join-Path $root "artifacts\publish\$version"
$releaseDir = Join-Path $root 'artifacts\release'
$zip = Join-Path $releaseDir "Netrix-$version-win-x64.zip"

Write-Host "Building Netrix $version..."
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
$project = Join-Path $root 'src\Netrix.App\Netrix.App.csproj'
if ($SelfContained) {
    dotnet publish $project -c Release -r win-x64 --self-contained true -o $publishDir -v q -nologo
} else {
    # No -r: a RID would also be pushed onto the 32-bit zkemkeeper helper. The app is x64-only anyway.
    dotnet publish $project -c Release --self-contained false -o $publishDir -v q -nologo
}
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

# Public release: no third-party SDK, no symbols.
Remove-Item (Join-Path $publishDir 'zksdk') -Recurse -Force -ErrorAction SilentlyContinue
Get-ChildItem $publishDir -Recurse -Filter *.pdb | Remove-Item -Force
if (-not (Test-Path (Join-Path $publishDir 'Netrix.exe'))) { throw 'Netrix.exe missing from the publish output.' }

New-Item -ItemType Directory -Force $releaseDir | Out-Null
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $zip -CompressionLevel Optimal
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path "$zip.sha256" -Value "$hash  $(Split-Path -Leaf $zip)" -Encoding ascii -NoNewline

# Must be the same text as UpdateSignature.Message in the app.
Add-Type -AssemblyName System.Security
$private = [System.Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($keyFile), $null, 'CurrentUser')
$key = [System.Security.Cryptography.CngKey]::Import($private, [System.Security.Cryptography.CngKeyBlobFormat]::EccPrivateBlob)
[Array]::Clear($private, 0, $private.Length)
$public = $key.Export([System.Security.Cryptography.CngKeyBlobFormat]::EccPublicBlob)
$hex = -join ($public[8..71] | ForEach-Object { $_.ToString('X2') })
if (-not (Select-String -Path (Join-Path $root 'src\Netrix.Core\Updates\UpdateSignature.cs') -SimpleMatch $hex -Quiet)) {
    throw 'The signing key on this PC does not match the public key in UpdateSignature.cs.'
}
$ecdsa = New-Object System.Security.Cryptography.ECDsaCng $key
$message = [Text.Encoding]::UTF8.GetBytes("Netrix update $version $hash")
$signature = [Convert]::ToBase64String($ecdsa.SignData($message, [System.Security.Cryptography.HashAlgorithmName]::SHA256))
Set-Content -Path "$zip.sig" -Value $signature -Encoding ascii -NoNewline

$size = [math]::Round((Get-Item $zip).Length / 1MB)
Write-Host "Package: $zip ($size MB)"
Write-Host "SHA-256: $hash"

if ($Publish) {
    if (-not $Notes) { $Notes = "Netrix $version" }
    gh release create "v$version" $zip "$zip.sha256" "$zip.sig" --repo $Repo --title "Netrix $version" --notes $Notes
    if ($LASTEXITCODE -ne 0) { throw "gh release create failed. Does $Repo exist and is gh signed in?" }
    Write-Host "Published v$version on $Repo. Netrix will offer it on the next check."
}
