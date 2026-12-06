# Local Splitwise

A strictly local, offline event expense-splitting web application built to run on Windows 11 IIS alongside [`HomeBudget`](https://github.com/jbass-vibe/HomeBudget), accessible on your private home Wi-Fi LAN with zero internet exposure.

## Core Features

1. **Event-Based Tracking & Guest Visibility:** Create events with independent ledgers; Admin controls which events are visible to frictionless **Guest** users on the private home LAN (`IsGuestVisible`). Hidden events return `404` to Guests.
2. **Global Attendee Database & Defaults:** Reusable attendee directory with per-event **Default Participant** toggles (pre-selected on new expenses without mutating historical splits).
3. **Admin-Only Event-First Credit Card CSV Import:** Import and stage **Chase**, **American Express**, and **Citibank** statements (`CsvHelper`) with fast date filtering, one-click/bulk removal of unrelated charges, deduplication/tombstones, and Admin-only source account provenance (**completely stripped from Guest APIs**).
4. **Attendee-Focused Manual Entry & Editing:** Manual Add and Edit expense forms focus strictly on attendees (zero bank/card fields), defaulting to **Equal Split** while supporting **Exact**, **Percent**, and **Shares** with penny-exact deterministic integer math.
5. **Bulk Expense Editing & Admin-Only Bulk Delete:** Select multiple visible expenses in an event ledger for **Bulk Expense Editing** (opt-in multi-expense updates for payer, participants/splits, category, date, type, and notes) and **Admin-Only Bulk Delete** (with optional event/global CSV tombstone scopes).
6. **Multi-Currency & 3-Tier Rate Resolution:** Offline `CurrencyCatalog` (including 0-decimal currencies like `JPY`/`KRW`) with automatic `CsvExact` → event `CsvAverage` → `Pending` rate resolution and one-click bulk rate application.
7. **Optimal Minimum-Transfer Debt Simplifier & Summaries:** Exact bitmask zero-sum partition solver (`<= 16` non-zero attendees, greedy fallback above) for both **per-event** and **cross-event global balances**, recorded per-event/global settlements, CSV export, and one-click **Copy Text Summaries** for group texts.
8. **Hardened Admin vs. Frictionless Guest:** Host-local `setup-token.txt` bootstrap, `PasswordHasher` passphrases (12–128 chars), DPAPI-protected cookie key ring, CSRF (`X-Splitwise-Request: 1`) + same-origin guard, rate limiting, and coalesced `VACUUM INTO` SQLite backups.

---

## Quickstart (Local Development)

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/)
- [Node.js 20+](https://nodejs.org/) (for frontend verification)

### Run Locally
```bash
dotnet run --project src/Splitwise.Web/Splitwise.Web.csproj
```
- On non-Windows hosts, `Program.cs` automatically maps `C:\ProgramData\Splitwise\*` paths to a local `data/` directory under the build output folder.
- Open the printed localhost URL in your browser to enter **Guest Mode**, or click **Admin Setup** and paste the one-time token from `setup-token.txt`.

---

## Testing & Verification

```bash
# Run all unit & HTTP RBAC/privacy integration tests (76 tests)
dotnet test Splitwise.sln

# Run frontend ES6 syntax, zero-CDN, zero-XSS/CSP, and schema checks
node tests/frontend_verification.mjs
```

---

## Windows 11 IIS Deployment & HTTPS

- **Deploy Script:** [`deploy/Deploy-Splitwise.ps1`](deploy/Deploy-Splitwise.ps1) — provisions IIS App Pool `Splitwise`, Site on `:8081` (HTTP) / `:8444` (HTTPS), hardened NTFS ACLs, and `LocalSubnet` Private-profile firewall rules.
- **Deployment & Rollback Runbook:** [docs/deployment_runbook.md](docs/deployment_runbook.md)
- **HTTPS Setup Runbook (Reusing `HomeBudget` `mkcert` Root CA):** [docs/https_setup_runbook.md](docs/https_setup_runbook.md)

---

## Documentation
- [Requirements Specification (v1.0)](docs/requirements.md)
- [Implementation Plan (`CP-00`–`CP-13`)](docs/implementation_plan.md)
- [Bulk Expense Editing Plan (`CP-14`–`CP-18`)](docs/implementation_plan_bulk_edit.md)
- [Checkpoint Status Ledger](docs/checkpoint_status.md)
