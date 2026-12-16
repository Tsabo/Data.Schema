# Code Signing

Released NuGet packages are author-signed with the same Certum code signing certificate as ClipMate and Door Simulator (Jeremy Brown, issued by Certum Code Signing 2021 CA). The private key lives in Certum's cloud, so it is reached through **SimplySign Desktop**. Once SimplySign Desktop is logged in, the certificate appears in the Windows certificate store and `dotnet nuget sign` can use it.

The package IDs and contents are unchanged. The signature is added to each `.nupkg`, and nuget.org adds its own repository signature on top. The assemblies inside the packages are not Authenticode-signed.

Every signature uses SHA-256 and an RFC 3161 timestamp from `http://time.certum.pl`, so it stays valid after the certificate expires.

## Signing in GitHub Actions

`publish.yml` has two jobs:

1. `pack` builds, tests and packs on Linux, where the integration tests can run their database containers.
2. `publish` runs on Windows in the `signing` environment. It uses `dismine/windows-app-signing-setup-action` to log in to SimplySign Desktop, runs `scripts/sign-packages.ps1`, and pushes the packages to nuget.org.

The signing steps are skipped when `CERTUM_KEY_ID` is empty, so packages stay unsigned until the secrets exist.

### One-time setup

1. **Create the `signing` environment** under the repository's *Settings → Environments* and add these **environment secrets**. They are the same values ClipMate and Door Simulator use, but GitHub doesn't share environment secrets between repositories.

   | Secret | Value |
   |--------|-------|
   | `CERTUM_USERNAME` | SimplySign login e-mail |
   | `CERTUM_OTP_URI` | The `otpauth://totp/...?secret=...` URI saved when setting up ClipMate |
   | `CERTUM_KEY_ID` | `372659B4402149D52D013F4F3B1403A61534C17A` (certificate SHA1 thumbprint) |

2. **Register the certificate on nuget.org** under *Account settings → Certificates → Register new*. It needs the public certificate as a DER `.cer` file, which this exports while SimplySign Desktop is logged in:

   ```powershell
   Export-Certificate -Cert Cert:\CurrentUser\My\372659B4402149D52D013F4F3B1403A61534C17A -FilePath certum.cer
   ```

   While an account has a registered certificate, nuget.org requires **all** of its package submissions to be signed with a registered one. That includes packages from other repositories.

3. **Check the trusted publishing policy** on nuget.org. If it names a GitHub environment, it must be `signing`.

Do steps 1 and 2 together, before the next release tag. A signed package needs a registered certificate, and a registered certificate means unsigned packages are no longer accepted.

## Signing locally

Install [SimplySign Desktop](https://www.certum.eu/en/simplysign-desktop/), log in with the code from the SimplySign mobile app, then run from PowerShell 7:

```powershell
dotnet pack Source/Tsabo.Data.Schema.slnx --configuration Release --output ./nupkgs
$env:CERTUM_KEY_ID = '372659B4402149D52D013F4F3B1403A61534C17A'
./scripts/sign-packages.ps1 -Path ./nupkgs
```

## Verifying a package

```powershell
dotnet nuget verify Tsabo.Data.Schema.<version>.nupkg --all -v normal
```

## Renewing the certificate

The current certificate is valid until **1 February 2028**. After renewing:

1. Register the new certificate on nuget.org. Keep the old one registered until a release has gone out with the new one.
2. Update `CERTUM_KEY_ID` in the `signing` environment and in this document.
3. If Certum issues a new token, update `CERTUM_OTP_URI`.

To update SimplySign Desktop in CI, change `SIMPLYSIGN_URL` in `publish.yml`. The download is cached by that URL.
