#Requires -Version 7
<#
.SYNOPSIS
    Author-sign NuGet packages with the Certum certificate.

.DESCRIPTION
    Signs every .nupkg in a folder in place, then verifies each signature and fails if any package
    is not signed by the expected certificate.

    The certificate is selected by its SHA1 thumbprint from CERTUM_KEY_ID (or -Thumbprint). It lives
    in Certum's cloud, so SimplySign Desktop must be logged in for it to appear in the certificate
    store. See docs/CODE_SIGNING.md.

.EXAMPLE
    $env:CERTUM_KEY_ID = '<thumbprint>'
    ./scripts/sign-packages.ps1 -Path ./nupkgs
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Path,

    [string]$Thumbprint = $env:CERTUM_KEY_ID,

    [string]$TimestampUrl = 'http://time.certum.pl'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

if (-not $Thumbprint) {
    throw 'No certificate thumbprint: set CERTUM_KEY_ID or pass -Thumbprint.'
}

$packages = @(Get-ChildItem -Path $Path -Filter '*.nupkg' -File)
if ($packages.Count -eq 0) {
    throw "No .nupkg files found in $Path"
}

$certificate = Get-Item "Cert:\CurrentUser\My\$($Thumbprint.Trim())" -ErrorAction SilentlyContinue
if (-not $certificate) {
    throw 'The signing certificate is not in the CurrentUser\My store: is SimplySign Desktop logged in?'
}

# The .NET 10 SDK rejects SHA1 fingerprints (NU3043), so look up the SHA-256 one
$fingerprint = $certificate.GetCertHashString('SHA256')

foreach ($package in $packages) {
    $signArgs = @('nuget', 'sign', $package.FullName, '--certificate-fingerprint', $fingerprint,
        '--timestamper', $TimestampUrl, '--overwrite')

    dotnet @signArgs
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "Signing $($package.Name) failed (exit $LASTEXITCODE), retrying..."
        Start-Sleep -Seconds 5
        dotnet @signArgs
        if ($LASTEXITCODE -ne 0) { throw "Signing $($package.Name) failed (exit $LASTEXITCODE)" }
    }

    # Fail loudly rather than publish a package that is unsigned or signed by another certificate
    dotnet nuget verify $package.FullName --all --certificate-fingerprint $fingerprint
    if ($LASTEXITCODE -ne 0) { throw "$($package.Name) is not validly signed (exit $LASTEXITCODE)" }
}

Write-Host "Signed $($packages.Count) package(s) as $($certificate.Subject)"
