# Local Splitwise Deployment & Rollback Runbook (Windows 11 IIS)

This runbook covers building, publishing, securing, upgrading, backing up, and rolling back **Local Splitwise** alongside **HomeBudget** on Windows 11 IIS.

## 1. Side-by-Side Co-Existence Matrix

| Setting | `HomeBudget` (Existing) | `Local Splitwise` |
| :--- | :--- | :--- |
| IIS Site / App Pool | `HomeBudget` | `Splitwise` |
| Publish Directory | `C:\inetpub\HomeBudget` | `C:\inetpub\Splitwise` |
| Data Directory | `C:\ProgramData\HomeBudget` | `C:\ProgramData\Splitwise` |
| SQLite Database | `C:\ProgramData\HomeBudget\budget.db` | `C:\ProgramData\Splitwise\splitwise.db` |
| Backups Directory | `C:\ProgramData\HomeBudget\Backups` | `C:\ProgramData\Splitwise\Backups` |
| DPAPI Keys Directory | `C:\ProgramData\HomeBudget\keys` | `C:\ProgramData\Splitwise\keys` |
| HTTP / HTTPS Ports | `8080` / `8443` | `8081` / `8444` |
| Firewall Scope | `Private`, `LocalSubnet` | `Private`, `LocalSubnet` |

## 2. Prerequisites
- **.NET 10 SDK & ASP.NET Core Hosting Bundle** installed on Windows 11.
- **IIS** (`Web-Server` + `AspNetCoreModuleV2` from the Hosting Bundle).
- **Node.js 20+** (for running `tests/frontend_verification.mjs` during pre-deploy checks).

## 3. Initial Build, Publish & IIS Provisioning
Run from an **Administrator PowerShell** in the repository root:

```powershell
# 1. Run all backend & frontend verification gates before publishing
dotnet test Splitwise.sln
node tests/frontend_verification.mjs

# 2. Publish Release build to C:\inetpub\Splitwise
dotnet publish src/Splitwise.Web/Splitwise.Web.csproj -c Release -o C:\inetpub\Splitwise

# 3. Provision IIS App Pool, Site (:8081 / :8444), NTFS ACLs, and Firewall rules
.\deploy\Deploy-Splitwise.ps1
```

For LAN HTTPS (`:8444`), follow [docs/https_setup_runbook.md](https_setup_runbook.md) to issue `splitwise-lan.pfx` from your existing `HomeBudget` `mkcert` Root CA and re-run `.\deploy\Deploy-Splitwise.ps1`.

## 4. First-Run Admin Setup & Smoke Verification
1. On startup, `Splitwise.Web` initializes `C:\ProgramData\Splitwise\splitwise.db` (WAL mode) and writes a one-time 32-byte bootstrap token to `C:\ProgramData\Splitwise\setup-token.txt`.
2. **Guest Mode Check:** Open `https://splitwise.local:8444` (or `http://localhost:8081`). Confirm **Guest Mode** loads immediately with zero login prompt and `Admin` tab hidden.
3. **Admin Setup:** Click **Admin Setup**, paste the token from `C:\ProgramData\Splitwise\setup-token.txt`, and choose a strong Admin passphrase (`12–128` characters). Confirm `setup-token.txt` is automatically deleted upon completion.
4. **Privacy Check:** Create one Guest-visible event and one Hidden event (`IsGuestVisible = false`), import a sample CSV as Admin, then click **Sign Out** and verify Guest sees only the Guest-visible event with zero Chase/Amex/Citibank account metadata.

## 5. Upgrading an Existing Deployment
1. **Create a manual backup** in the Admin panel (**Admin -> Backups -> Create Snapshot Now**) or copy `C:\ProgramData\Splitwise\splitwise.db` to `C:\ProgramData\Splitwise\Backups\pre-upgrade.db`.
2. **Verify tests pass** on the new code:
   ```powershell
   dotnet test Splitwise.sln
   node tests/frontend_verification.mjs
   ```
3. **Stop the IIS App Pool** so SQLite file handles are released:
   ```powershell
   Stop-WebAppPool -Name "Splitwise"
   ```
4. **Publish updated binaries** (preserve `appsettings.Production.json` if customized):
   ```powershell
   dotnet publish src/Splitwise.Web/Splitwise.Web.csproj -c Release -o C:\inetpub\Splitwise
   ```
5. **Start the IIS App Pool**:
   ```powershell
   Start-WebAppPool -Name "Splitwise"
   ```

## 6. Backup & Restore
- **Automatic Coalesced Backups:** `BackupService` automatically writes atomic `VACUUM INTO` snapshots to `C:\ProgramData\Splitwise\Backups` (retaining 15 snapshots by default).
- **Restore via Admin UI:** Open **Admin -> Backups -> Restore** and enter your Admin passphrase (step-up verification). Restoring a snapshot preserves `Users`, `SecurityAuditLogs`, and `Settings.AuthInitialized` so Admin credentials are never lost.
- **Offline Manual Restore:** Stop `Splitwise` App Pool, copy the desired `.db` backup over `C:\ProgramData\Splitwise\splitwise.db` (removing any stale `-wal`/`-shm` files), and start `Splitwise` App Pool.

## 7. Rollback Procedure
1. Stop `Splitwise` App Pool (`Stop-WebAppPool -Name "Splitwise"`).
2. Restore the previous `C:\inetpub\Splitwise` binary folder (or check out the previous `[CP-XX]` commit and `dotnet publish -c Release -o C:\inetpub\Splitwise`).
3. If schema/data rollback is also needed, restore `C:\ProgramData\Splitwise\Backups\pre-upgrade.db` over `C:\ProgramData\Splitwise\splitwise.db`.
4. Start `Splitwise` App Pool (`Start-WebAppPool -Name "Splitwise"`).
