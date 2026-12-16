#Requires -Version 7
<#
.SYNOPSIS
    Sign NuGet packages, and the DLLs inside them, with the Certum certificate.

.DESCRIPTION
    For every .nupkg in a folder, Authenticode-signs its DLLs and then author-signs the package, in
    place. The DLLs go first because changing a package breaks its signature. Every signature is
    verified, and the script fails if one is not from the expected certificate.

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

$description = 'Tsabo.Data.Schema'
$descriptionUrl = 'https://github.com/Tsabo/Data.Schema'

# Newest x64 signtool from the Windows 10/11 SDK
function Find-SignTool {
    $kitsBin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $tool = Get-ChildItem -Path $kitsBin -Directory -Filter '10.*' -ErrorAction SilentlyContinue |
        Sort-Object { [version]$_.Name } -Descending |
        ForEach-Object { Join-Path $_.FullName 'x64\signtool.exe' } |
        Where-Object { Test-Path -LiteralPath $_ } |
        Select-Object -First 1
    if (-not $tool) { throw "signtool.exe not found under ${kitsBin}: install the Windows SDK" }
    return $tool
}

# The SimplySign session or the timestamp server occasionally refuses a request; one retry covers it
function Invoke-WithRetry([string]$Name, [scriptblock]$Command) {
    & $Command | Out-Host
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "Signing $Name failed (exit $LASTEXITCODE), retrying..."
        Start-Sleep -Seconds 5
        & $Command | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Signing $Name failed (exit $LASTEXITCODE)" }
    }
}

# Authenticode-signs the DLLs inside a package and writes them back to it
function Set-PackageDllSignature([System.IO.FileInfo]$Package) {
    $workDir = (New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid()))).FullName
    $zip = [IO.Compression.ZipFile]::Open($Package.FullName, 'Update')
    try {
        $entries = @($zip.Entries | Where-Object { $_.FullName -like '*.dll' })
        if ($entries.Count -eq 0) { throw "No DLLs found in $($Package.Name)" }

        foreach ($entry in $entries) {
            $entryName = $entry.FullName
            $dll = Join-Path $workDir $entry.Name
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $dll, $true)

            Invoke-WithRetry $entry.Name {
                & $signTool sign /sha1 $certificate.Thumbprint /fd sha256 /tr $TimestampUrl /td sha256 /d $description /du $descriptionUrl $dll
            }

            $signature = Get-AuthenticodeSignature -LiteralPath $dll
            if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $certificate.Thumbprint) {
                throw "$entryName in $($Package.Name) is not validly signed ($($signature.Status))"
            }

            $entry.Delete()
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $dll, $entryName)
        }

        # An earlier package signature no longer matches the contents
        $oldSignature = $zip.GetEntry('.signature.p7s')
        if ($oldSignature) { $oldSignature.Delete() }
    }
    finally {
        $zip.Dispose()
        Remove-Item -LiteralPath $workDir -Recurse -Force
    }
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

$signTool = Find-SignTool

foreach ($package in $packages) {
    Set-PackageDllSignature $package

    Invoke-WithRetry $package.Name {
        dotnet nuget sign $package.FullName --certificate-fingerprint $fingerprint --timestamper $TimestampUrl
    }

    # Fail loudly rather than publish a package that is unsigned or signed by another certificate
    dotnet nuget verify $package.FullName --all --certificate-fingerprint $fingerprint
    if ($LASTEXITCODE -ne 0) { throw "$($package.Name) is not validly signed (exit $LASTEXITCODE)" }
}

Write-Host "Signed $($packages.Count) package(s) and their DLLs as $($certificate.Subject)"
