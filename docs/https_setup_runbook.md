# Local Splitwise HTTPS Setup Runbook (Windows 11 + Home LAN)

This runbook configures trusted LAN-only HTTPS for **Local Splitwise** on port **`8444`** by **reusing your existing `HomeBudget` `mkcert` Root CA**. Because the same local Root CA is reused, any iPhone/iPad/device that already trusts `HomeBudget` will trust `Splitwise` immediately with **zero extra phone CA installation**.

## 1. Prerequisites
- Windows 11 host on a private home LAN (e.g., `192.168.1.50` or `splitwise.local`).
- Administrator PowerShell on Windows 11.
- `mkcert` already installed and initialized from `HomeBudget` (`mkcert -CAROOT` points to the existing `rootCA.pem` and `rootCA-key.pem`).
- IIS provisioned via `deploy\Deploy-Splitwise.ps1` (site `Splitwise`, App Pool `Splitwise`, HTTP `:8081`).

## 2. Issue a SAN Certificate Using the Existing `mkcert` Root CA
1. Confirm the existing `mkcert` Root CA is present (do **not** regenerate it):
   ```powershell
   mkcert -CAROOT
   ```
2. Generate a PFX certificate for `splitwise.local`, `localhost`, `127.0.0.1`, and your host's LAN IP (valid ~825 days):
   ```powershell
   New-Item -ItemType Directory -Force -Path C:\ProgramData\Splitwise\certs | Out-Null
   cd C:\ProgramData\Splitwise\certs
   mkcert -pkcs12 -p12-file splitwise-lan.pfx localhost 127.0.0.1 192.168.1.50 splitwise.local
   ```
   *(Replace `192.168.1.50` with your Windows 11 host's actual static or DHCP-reserved LAN IP.)*

## 3. Import Certificate & Bind IIS HTTPS on Port `8444`
1. Import `C:\ProgramData\Splitwise\certs\splitwise-lan.pfx` into **Local Machine -> Personal -> Certificates** (`certlm.msc`), or via PowerShell:
   ```powershell
   $cert = Import-PfxCertificate -FilePath "C:\ProgramData\Splitwise\certs\splitwise-lan.pfx" `
       -CertStoreLocation Cert:\LocalMachine\My `
       -Password (ConvertTo-SecureString -String "changeit" -AsPlainText -Force)
   $cert.Thumbprint
   ```
   *(Default `mkcert -pkcs12` password is `changeit`.)*
2. Bind port **`8444`** to the `Splitwise` IIS site (or re-run `deploy\Deploy-Splitwise.ps1` which auto-detects the `splitwise.local` cert):
   ```powershell
   .\deploy\Deploy-Splitwise.ps1 -CertThumbprint $cert.Thumbprint
   ```
3. Enable `RequireHttps` in `C:\inetpub\Splitwise\appsettings.json` (or `appsettings.Production.json`):
   ```json
   "Splitwise": {
     "RequireHttps": true
   }
   ```
   Then recycle the `Splitwise` App Pool:
   ```powershell
   Restart-WebAppPool -Name "Splitwise"
   ```

## 4. Verify Windows Firewall (`LocalSubnet` Only)
`deploy\Deploy-Splitwise.ps1` creates `Splitwise-LAN-Port-8444` scoped strictly to `-Profile Private` and `-RemoteAddress LocalSubnet`. Confirm with:
```powershell
Get-NetFirewallRule -DisplayName "Splitwise-LAN-Port-*" | Format-Table DisplayName, Enabled, Profile, Action
```

## 5. Access from iPhone / Home LAN Devices
- **Existing `HomeBudget` iPhones:** Open Safari and navigate to `https://192.168.1.50:8444` (or `https://splitwise.local:8444`). The padlock icon appears immediately with no warning, and you can tap **Share -> Add to Home Screen** to install the offline PWA icon.
- **New Devices (if not yet trusting `HomeBudget` CA):**
  1. Copy `rootCA.pem` from `mkcert -CAROOT` to the iPhone (AirDrop / local share).
  2. Install the profile under **Settings -> General -> VPN & Device Management**.
  3. Enable full trust under **Settings -> General -> About -> Certificate Trust Settings**.

## 6. Certificate Renewal (~825 Days)
Re-run `mkcert -pkcs12 -p12-file splitwise-lan.pfx ...` in `C:\ProgramData\Splitwise\certs`, import into `Cert:\LocalMachine\My`, and run `.\deploy\Deploy-Splitwise.ps1 -CertThumbprint <new-thumbprint>`. Phones keep working with zero changes as long as the same `mkcert` Root CA is used.
