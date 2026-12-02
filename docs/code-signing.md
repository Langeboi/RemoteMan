# Code signing

## Why it matters

Windows 11 can refuse to load files it doesn't trust:

- **Smart App Control** (personal PCs, Windows Security > App & browser control) allows a file only if it is
  signed with a certificate from a trusted CA, or Microsoft's cloud already knows the exact file as good.
- **App Control for Business / WDAC** (work and school PCs) allows what the organization's policy allows,
  which is usually signed code from named publishers.

Every RemoteMan build changes every one of its DLLs, so an unsigned build never gets cloud reputation, and
Smart App Control checks each DLL as it loads, not just `RemoteMan.exe`. On those PCs an unsigned build fails at
start with:

```
System.IO.FileLoadException: Could not load file or assembly '...\RemoteMan\current\RemoteMan.Core.dll'.
An Application Control policy has blocked this file. (0x800711C7)
```

Since this change, RemoteMan recognizes that error and shows a plain explanation instead of the raw message.
The real fix is a signed build.

## What signs what

`build/pack.ps1` passes the certificate to `vpk pack`, which signs every `.exe` and `.dll` in the package
(RemoteMan's own DLLs, `Update.exe` and `Setup.exe`). Both workflows (`build.yml` for test builds and
`release.yml` for releases) pass the secrets below. With no secrets set, the build is unsigned and CI shows an
"Unsigned build" warning.

A self-signed certificate does **not** help: Smart App Control only trusts certificates from CAs in Microsoft's
root program.

## Option A: Azure Artifact Signing (formerly Trusted Signing), about $10 a month

Cheapest when you're eligible. Public trust is for organizations (US, Canada, EU, UK) and for individual
developers in the US and Canada only, so from Denmark it needs a registered business (CVR), not a private person.

1. In Azure, create an Artifact Signing account and a **Public Trust** certificate profile, after identity validation.
2. Create an app registration and give it the "Artifact Signing Certificate Profile Signer" (Trusted Signing
   Certificate Profile Signer) role on the account.
3. Add these repository secrets (Settings > Secrets and variables > Actions):
   `AZURE_SIGNING_ENDPOINT` (e.g. `https://weu.codesigning.azure.net`), `AZURE_SIGNING_ACCOUNT`,
   `AZURE_SIGNING_PROFILE`, `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, `AZURE_CLIENT_SECRET`.

## Option B: an OV code signing certificate as a .pfx

Since 2023, CAs ship new code signing keys only on hardware tokens or in their cloud HSM, so an exportable
.pfx is only possible with older certificates. If you have one, add `SIGN_PFX_BASE64` (the .pfx file, base64)
and `SIGN_PFX_PASSWORD`. For a cloud-HSM certificate (for example SSL.com eSigner or Certum SimplySign),
`pack.ps1` needs that vendor's signing tool in `--signParams`; ask for it when you have the certificate.

## Checking a build

```powershell
Get-ChildItem "$env:LOCALAPPDATA\RemoteMan\current" -Include *.exe,*.dll -Recurse |
  Get-AuthenticodeSignature | Where-Object Status -ne 'Valid' | Select-Object Path, Status
```

Event Viewer > Applications and Services Logs > Microsoft > Windows > CodeIntegrity > Operational lists each
block as event 3077 (enforced) or 3076 (audit), with the policy that blocked it.
