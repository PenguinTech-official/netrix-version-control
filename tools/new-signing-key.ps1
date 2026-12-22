<#
.SYNOPSIS
  Creates the key that signs Netrix releases, and puts its public half in the app.

.DESCRIPTION
  Netrix installs an update only when it was signed with this key. The private key is saved in
  <your profile>\.netrix\release-signing.key, encrypted by Windows for your account on this PC. It is never
  put in the repo or on GitHub.

  If the key is lost (new PC, Windows reinstalled), run this again, build a release and install that one by
  hand (extract the zip): copies of Netrix with the old public key refuse updates signed with the new key.
#>
param([switch] $Replace)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Security
$root = Split-Path -Parent $PSScriptRoot
$keyFile = Join-Path $env:USERPROFILE '.netrix\release-signing.key'
if ((Test-Path $keyFile) -and -not $Replace) { throw "There is already a key: $keyFile. Use -Replace to make a new one (installed copies then need one update by hand)." }

$options = New-Object System.Security.Cryptography.CngKeyCreationParameters
$options.ExportPolicy = [System.Security.Cryptography.CngExportPolicies]::AllowPlaintextExport
$key = [System.Security.Cryptography.CngKey]::Create([System.Security.Cryptography.CngAlgorithm]::ECDsaP256, $null, $options)
$private = $key.Export([System.Security.Cryptography.CngKeyBlobFormat]::EccPrivateBlob)
$protected = [System.Security.Cryptography.ProtectedData]::Protect($private, $null, 'CurrentUser')
[Array]::Clear($private, 0, $private.Length)
New-Item -ItemType Directory -Force (Split-Path -Parent $keyFile) | Out-Null
if (Test-Path $keyFile) { Move-Item $keyFile "$keyFile.$(Get-Date -Format yyyyMMddHHmmss).old" }
[IO.File]::WriteAllBytes($keyFile, $protected)

# The public blob is an 8-byte header, then X and Y (32 bytes each).
$public = $key.Export([System.Security.Cryptography.CngKeyBlobFormat]::EccPublicBlob)
$hex = -join ($public[8..71] | ForEach-Object { $_.ToString('X2') })
$source = Join-Path $root 'src\Netrix.Core\Updates\UpdateSignature.cs'
$text = [IO.File]::ReadAllText($source)
$pattern = 'PublicKey = "[^"]*"'
if ($text -notmatch $pattern) { throw "Couldn't find PublicKey in $source. Put this in by hand: $hex" }
[IO.File]::WriteAllText($source, ($text -replace $pattern, "PublicKey = `"$hex`""))
Write-Host "Private key: $keyFile"
Write-Host "Public key written to $source. Commit that file."
