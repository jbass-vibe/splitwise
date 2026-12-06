# Local Splitwise — Checkpointed, Swarm-Ready Implementation Plan (v1.0)

**Requirements Baseline:** [docs/requirements.md](requirements.md) (v1.0)  
**Checkpoint Tracker:** [docs/checkpoint_status.md](checkpoint_status.md)  
**Target Stack:** Windows 11 IIS + ASP.NET Core (`.NET 10` Minimal APIs) + SQLite (WAL mode) + Dapper + CsvHelper + Vanilla ES6 HTML/CSS/JS (Zero CDN)  
**Repository:** `https://github.com/jbass-vibe/splitwise`

---

## 1. Execution Model: Lightweight-Model Friendly, Swarm-Ready & Fault-Tolerant

This plan is decomposed into **14 small, self-contained checkpoints (`CP-00` through `CP-13`)** designed around three engineering guarantees:

1. **Small-Model Ready:** Every checkpoint owns only **2–6 small, focused files**, lists the minimal read-only context files to inspect, and references the exact DDL, DTOs, math formulas, and API contracts frozen in Section 2—eliminating guesswork and keeping prompt context compact.
2. **Swarm-Parallel Execution:** Checkpoints are organized into **Dependency Waves**. Every checkpoint inside the same parallel wave has a **100% disjoint file ownership set**, so multiple agents can run simultaneously without merge conflicts.
3. **Deterministic Resumability (Token Exhaustion / Crash Recovery):**
   - Every checkpoint ends with an **automated verification gate** (`dotnet test`, `node --check`, or `frontend_verification.mjs`), an **atomic git commit** tagged `[CP-XX]`, and an update to [docs/checkpoint_status.md](checkpoint_status.md).
   - **Resume Protocol (run by any new agent or coordinator after interruption):**
     1. Run `git status` and `git log --oneline -n 15` to identify the last committed `[CP-XX]` checkpoint.
     2. Read [docs/checkpoint_status.md](checkpoint_status.md) to identify any `IN_PROGRESS` or remaining `NOT_STARTED` checkpoints whose `Depends On` prerequisites are all `VERIFIED`.
     3. If the working tree contains half-finished, unverified edits from a failed agent, either inspect & finish that single checkpoint (running its Verification Gate) OR reset cleanly (`git checkout -- . && git clean -fd`) back to the last verified `[CP-XX]` commit and restart only that checkpoint.
     4. Never modify files outside the active checkpoint's **Strictly Owned Files** list.

### 1.1 Dependency Graph & Parallel Execution Waves

```mermaid
flowchart TD
    CP00["CP-00: Solution, Models & Schema DDL (Wave 0)"] --> CP01["CP-01: SQLite, Migrations & Backups (Wave 0)"]

    CP01 --> CP02["CP-02: Auth, Guest Mode & Security (Wave 1)"]
    CP01 --> CP03["CP-03: Split Engine & Multi-Currency (Wave 1)"]
    CP01 --> CP04["CP-04: Balances, Min-Transfer & Summaries (Wave 1)"]
    CP00 --> CP05["CP-05: Chase/Amex/Citi CSV Parser (Wave 1)"]

    CP03 --> CP06["CP-06: Attendees, Events & Expenses Services (Wave 2)"]
    CP01 --> CP06
    CP03 --> CP07["CP-07: Event-First CSV Staging Service (Wave 2)"]
    CP05 --> CP07

    CP02 --> CP08["CP-08: Modular API Endpoints & RBAC Tests (Wave 3)"]
    CP04 --> CP08
    CP06 --> CP08
    CP07 --> CP08

    CP08 --> CP09["CP-09: Offline Frontend Shell, CSS & API Client (Wave 4a)"]

    CP09 --> CP10["CP-10: Events, Visibility & Attendees UI (Wave 4b)"]
    CP09 --> CP11["CP-11: Expenses, Splits, Balances & Global UI (Wave 4b)"]
    CP09 --> CP12["CP-12: Admin CSV Staging & Admin Panel UI (Wave 4b)"]

    CP10 --> CP13["CP-13: E2E Verification, IIS Deploy & Runbooks (Wave 5)"]
    CP11 --> CP13
    CP12 --> CP13
```

### 1.2 Master Checkpoint Summary Table

| ID | Wave | Parallelizable With | Depends On | Primary Deliverable | Verification Gate |
| :--- | :---: | :--- | :--- | :--- | :--- |
| `CP-00` | 0 | — *(Foundation)* | — | Solution, `.csproj`, `appsettings.json`, `Models/*`, `deploy/schema.sql` | `dotnet build Splitwise.sln` |
| `CP-01` | 0 | — *(DB Foundation)* | `CP-00` | `SqliteConnectionFactory`, `DatabaseInitializer`, `BackupService` + tests | `dotnet test --filter DatabaseAndBackupTests` |
| `CP-02` | 1 | `CP-03`, `CP-04`, `CP-05` | `CP-01` | `AuthService` (Admin + Guest), `PasswordPolicyValidator`, CSRF/RateLimit + tests | `dotnet test --filter AuthServiceTests` |
| `CP-03` | 1 | `CP-02`, `CP-04`, `CP-05` | `CP-01` | `SplitCalculatorService`, `CurrencyService` (CSV/Avg/Pending rates) + tests | `dotnet test --filter SplitAndCurrencyTests` |
| `CP-04` | 1 | `CP-02`, `CP-03`, `CP-05` | `CP-01` | `DebtSimplifier` (optimal min-transfer), `BalanceAndSettlementService`, `SummaryExportService` + tests | `dotnet test --filter BalanceAndDebtTests` |
| `CP-05` | 1 | `CP-02`, `CP-03`, `CP-04` | `CP-00` | `CsvParserService` (Chase, Amex, Citi + foreign currency/rate extraction) + sample CSVs + tests | `dotnet test --filter CsvParserServiceTests` |
| `CP-06` | 2 | `CP-07` | `CP-01`, `CP-03` | `AttendeeService`, `EventService`, `ExpenseService` (Guest projection stripping) + tests | `dotnet test --filter DomainServicesIntegrationTests` |
| `CP-07` | 2 | `CP-06` | `CP-01`, `CP-03`, `CP-05` | `CsvStagingService` (event-first staging, fast removal, account presets, commit) + tests | `dotnet test --filter CsvStagingIntegrationTests` |
| `CP-08` | 3 | — *(API Wiring)* | `CP-02`, `CP-04`, `CP-06`, `CP-07` | `Program.cs`, `Endpoints/*.cs` (7 modular endpoint files) + API/RBAC/Privacy tests | `dotnet test Splitwise.sln` |
| `CP-09` | 4a | — *(UI Shell)* | `CP-08` | `index.html`, `manifest.json`, `styles.css`, `api.js`, `formatters.js`, `app.js`, modal/toast components | `node --check wwwroot/js/**/*.js` + build |
| `CP-10` | 4b | `CP-11`, `CP-12` | `CP-09` | `eventsView.js`, `attendeesView.js`, `eventModal.js` | `node --check` on owned JS files |
| `CP-11` | 4b | `CP-10`, `CP-12` | `CP-09` | `eventDetailView.js`, `expenseModal.js`, `settlementModal.js`, `globalBalancesView.js` | `node --check` on owned JS files |
| `CP-12` | 4b | `CP-10`, `CP-11` | `CP-09` | `csvImportView.js`, `adminView.js`, `adminLoginModal.js` | `node --check` on owned JS files |
| `CP-13` | 5 | — *(Final Gate)* | `CP-10`, `CP-11`, `CP-12` | `frontend_verification.mjs`, `Deploy-Splitwise.ps1`, HTTPS/deploy runbooks, live smoke test | Full `dotnet test` + `node tests/frontend_verification.mjs` |

---

## 2. Canonical Contracts (Single Source of Truth for All Checkpoints)

Every checkpoint **MUST** adhere strictly to the schemas, math rules, DTO projections, and routes defined in this section.

### 2.1 Canonical SQLite Schema (`deploy/schema.sql`)

All SQLite connections execute `PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;`.

```sql
-- 1. Security & Settings (Aligned with HomeBudget v2.9)
CREATE TABLE IF NOT EXISTS Users (
    UserId              INTEGER PRIMARY KEY AUTOINCREMENT,
    Username            TEXT    NOT NULL UNIQUE COLLATE NOCASE,
    PasswordHash        TEXT    NOT NULL,
    DisplayName         TEXT    NOT NULL DEFAULT 'Administrator',
    Role                TEXT    NOT NULL CHECK (Role IN ('Admin')),
    SecurityStamp       TEXT    NOT NULL,
    FailedLoginAttempts INTEGER NOT NULL DEFAULT 0,
    LockoutEndUtc       TEXT    NULL,
    IsActive            INTEGER NOT NULL DEFAULT 1,
    LastLoginAt         TEXT    NULL,
    CreatedAt           TEXT    NOT NULL DEFAULT (datetime('now')),
    UpdatedAt           TEXT    NOT NULL DEFAULT (datetime('now'))
);

CREATE TABLE IF NOT EXISTS SecurityAuditLogs (
    AuditLogId     INTEGER PRIMARY KEY AUTOINCREMENT,
    TimestampUtc   TEXT    NOT NULL DEFAULT (datetime('now')),
    EventType      TEXT    NOT NULL,
    Outcome        TEXT    NOT NULL,
    ActorUsername  TEXT    NULL,
    SourceIp       TEXT    NULL,
    Details        TEXT    NULL
);
CREATE INDEX IF NOT EXISTS IX_SecurityAuditLogs_Timestamp ON SecurityAuditLogs(TimestampUtc DESC);

CREATE TABLE IF NOT EXISTS Settings (
    Key   TEXT PRIMARY KEY,
    Value TEXT NOT NULL
);

-- 2. Global Attendees Directory
CREATE TABLE IF NOT EXISTS Attendees (
    AttendeeId    INTEGER PRIMARY KEY AUTOINCREMENT,
    FullName      TEXT    NOT NULL UNIQUE COLLATE NOCASE,
    Nickname      TEXT    NULL,
    AvatarColor   TEXT    NOT NULL DEFAULT '#2563EB',
    PaymentHandle TEXT    NULL,
    Notes         TEXT    NULL,
    IsSelf        INTEGER NOT NULL DEFAULT 0,
    IsArchived    INTEGER NOT NULL DEFAULT 0,
    CreatedAt     TEXT    NOT NULL DEFAULT (datetime('now')),
    UpdatedAt     TEXT    NOT NULL DEFAULT (datetime('now'))
);

-- 3. Events & Guest Visibility
CREATE TABLE IF NOT EXISTS Events (
    EventId                  INTEGER PRIMARY KEY AUTOINCREMENT,
    Name                     TEXT    NOT NULL,
    Description              TEXT    NULL,
    StartDate                TEXT    NULL, -- ISO YYYY-MM-DD
    EndDate                  TEXT    NULL, -- ISO YYYY-MM-DD
    Status                   TEXT    NOT NULL DEFAULT 'Active' CHECK (Status IN ('Active', 'Settled', 'Archived')),
    DefaultCurrencyCode      TEXT    NOT NULL DEFAULT 'USD',
    DefaultExchangeRateToUsd REAL    NULL CHECK (DefaultExchangeRateToUsd IS NULL OR DefaultExchangeRateToUsd > 0),
    IsGuestVisible           INTEGER NOT NULL DEFAULT 0,
    CreatedAt                TEXT    NOT NULL DEFAULT (datetime('now')),
    UpdatedAt                TEXT    NOT NULL DEFAULT (datetime('now'))
);
CREATE INDEX IF NOT EXISTS IX_Events_Status_Guest ON Events(Status, IsGuestVisible);

-- 4. Event-Attendee Membership & Default Participant Flag
CREATE TABLE IF NOT EXISTS EventAttendees (
    EventId              INTEGER NOT NULL REFERENCES Events(EventId) ON DELETE CASCADE,
    AttendeeId           INTEGER NOT NULL REFERENCES Attendees(AttendeeId) ON DELETE RESTRICT,
    IsDefaultParticipant INTEGER NOT NULL DEFAULT 1,
    AddedAt              TEXT    NOT NULL DEFAULT (datetime('now')),
    PRIMARY KEY (EventId, AttendeeId)
);

-- 5. Admin-Only Saved Credit Card / Import Account Presets
CREATE TABLE IF NOT EXISTS ImportAccounts (
    ImportAccountId       INTEGER PRIMARY KEY AUTOINCREMENT,
    AccountLabel          TEXT    NOT NULL UNIQUE COLLATE NOCASE, -- e.g. "Chase Sapphire Reserve"
    Institution           TEXT    NOT NULL CHECK (Institution IN ('Chase', 'Amex', 'Citibank')),
    DefaultPayerAttendeeId INTEGER NULL REFERENCES Attendees(AttendeeId) ON DELETE SET NULL,
    CreatedAt             TEXT    NOT NULL DEFAULT (datetime('now'))
);

-- 6. Expenses (Multi-Currency + Admin-Only Source Provenance)
CREATE TABLE IF NOT EXISTS Expenses (
    ExpenseId                 INTEGER PRIMARY KEY AUTOINCREMENT,
    EventId                   INTEGER NOT NULL REFERENCES Events(EventId) ON DELETE CASCADE,
    PayerAttendeeId           INTEGER NOT NULL REFERENCES Attendees(AttendeeId) ON DELETE RESTRICT,
    ExpenseDate               TEXT    NOT NULL, -- ISO YYYY-MM-DD
    Title                     TEXT    NOT NULL,
    Category                  TEXT    NOT NULL DEFAULT 'General',
    ExpenseType               TEXT    NOT NULL DEFAULT 'Expense' CHECK (ExpenseType IN ('Expense', 'Refund')),
    SplitMode                 TEXT    NOT NULL DEFAULT 'Equal' CHECK (SplitMode IN ('Equal', 'Exact', 'Percent', 'Shares')),
    OriginalCurrencyCode      TEXT    NOT NULL DEFAULT 'USD',
    SignedOriginalAmountMinor INTEGER NOT NULL, -- Positive for Expense, Negative for Refund; minor units of OriginalCurrencyCode
    ExchangeRateToUsd         REAL    NULL CHECK (ExchangeRateToUsd IS NULL OR ExchangeRateToUsd > 0), -- 1.0 for USD; NULL = Pending manual entry
    RateSource                TEXT    NOT NULL DEFAULT 'BaseUsd' CHECK (RateSource IN ('BaseUsd', 'CsvExact', 'CsvAverage', 'Manual', 'Pending')),
    SignedBaseUsdCents        INTEGER NULL,     -- Exact USD cents when ExchangeRateToUsd is known; NULL when RateSource='Pending'
    Notes                     TEXT    NULL,
    -- Admin-only provenance columns (NEVER serialized to Guest responses)
    SourceType                TEXT    NOT NULL DEFAULT 'Manual' CHECK (SourceType IN ('Manual', 'CsvImport')),
    SourceInstitution         TEXT    NULL CHECK (SourceInstitution IS NULL OR SourceInstitution IN ('Chase', 'Amex', 'Citibank')),
    SourceAccountLabel        TEXT    NULL,
    RawDescription            TEXT    NULL,
    DedupHash                 TEXT    NULL,
    UploadBatchId             TEXT    NULL,
    CreatedAt                 TEXT    NOT NULL DEFAULT (datetime('now')),
    UpdatedAt                 TEXT    NOT NULL DEFAULT (datetime('now'))
);
CREATE INDEX IF NOT EXISTS IX_Expenses_Event_Date ON Expenses(EventId, ExpenseDate DESC);
CREATE INDEX IF NOT EXISTS IX_Expenses_DedupHash ON Expenses(DedupHash) WHERE DedupHash IS NOT NULL;
CREATE INDEX IF NOT EXISTS IX_Expenses_Payer ON Expenses(PayerAttendeeId);

-- 7. Expense Splits (Dual Original + Base USD Integer Shares)
CREATE TABLE IF NOT EXISTS ExpenseSplits (
    ExpenseSplitId       INTEGER PRIMARY KEY AUTOINCREMENT,
    ExpenseId            INTEGER NOT NULL REFERENCES Expenses(ExpenseId) ON DELETE CASCADE,
    AttendeeId           INTEGER NOT NULL REFERENCES Attendees(AttendeeId) ON DELETE RESTRICT,
    ShareOriginalMinor   INTEGER NOT NULL, -- SUM == Expenses.SignedOriginalAmountMinor
    ShareBaseUsdCents    INTEGER NULL,     -- SUM == Expenses.SignedBaseUsdCents (when rate known)
    SplitInputValue      REAL    NULL,     -- Exact minor units, percentage (0-100), or share weight
    UNIQUE (ExpenseId, AttendeeId)
);
CREATE INDEX IF NOT EXISTS IX_ExpenseSplits_Attendee ON ExpenseSplits(AttendeeId);

-- 8. Settlements (EventId NOT NULL = Per-Event; EventId NULL = Global Cross-Event)
CREATE TABLE IF NOT EXISTS Settlements (
    SettlementId              INTEGER PRIMARY KEY AUTOINCREMENT,
    EventId                   INTEGER NULL REFERENCES Events(EventId) ON DELETE CASCADE,
    FromAttendeeId            INTEGER NOT NULL REFERENCES Attendees(AttendeeId) ON DELETE RESTRICT,
    ToAttendeeId              INTEGER NOT NULL REFERENCES Attendees(AttendeeId) ON DELETE RESTRICT,
    SettlementDate            TEXT    NOT NULL, -- ISO YYYY-MM-DD
    CurrencyCode              TEXT    NOT NULL DEFAULT 'USD',
    OriginalAmountMinor       INTEGER NOT NULL CHECK (OriginalAmountMinor > 0),
    ExchangeRateToUsd         REAL    NOT NULL DEFAULT 1.0 CHECK (ExchangeRateToUsd > 0),
    BaseUsdCents              INTEGER NOT NULL CHECK (BaseUsdCents > 0),
    PaymentMethod             TEXT    NULL, -- e.g. Venmo, Zelle, Cash
    Notes                     TEXT    NULL,
    CreatedAt                 TEXT    NOT NULL DEFAULT (datetime('now')),
    CHECK (FromAttendeeId <> ToAttendeeId)
);
CREATE INDEX IF NOT EXISTS IX_Settlements_Event ON Settlements(EventId);
CREATE INDEX IF NOT EXISTS IX_Settlements_Participants ON Settlements(FromAttendeeId, ToAttendeeId);

-- 9. Admin-Only SQLite-Persisted CSV Staging Sessions (Event-First)
CREATE TABLE IF NOT EXISTS StagingSessions (
    StagingSessionId       TEXT    PRIMARY KEY,
    EventId                INTEGER NOT NULL REFERENCES Events(EventId) ON DELETE CASCADE,
    Institution            TEXT    NOT NULL,
    AccountLabel           TEXT    NOT NULL,
    DefaultPayerAttendeeId INTEGER NOT NULL REFERENCES Attendees(AttendeeId) ON DELETE RESTRICT,
    FileNamesJson          TEXT    NOT NULL,
    CandidatesJson         TEXT    NOT NULL,
    CreatedAt              TEXT    NOT NULL DEFAULT (datetime('now'))
);

-- 10. Admin-Only CSV Tombstones (Event-Scoped when EventId IS NOT NULL; Global when EventId IS NULL)
CREATE TABLE IF NOT EXISTS DeletedTransactionHashes (
    TombstoneId     INTEGER PRIMARY KEY AUTOINCREMENT,
    DedupHash       TEXT    NOT NULL,
    EventId         INTEGER NULL REFERENCES Events(EventId) ON DELETE CASCADE,
    Institution     TEXT    NOT NULL,
    AccountLabel    TEXT    NULL,
    RawDescription  TEXT    NOT NULL,
    TransactionDate TEXT    NOT NULL,
    AmountUsdCents  INTEGER NOT NULL,
    DeletedAt       TEXT    NOT NULL DEFAULT (datetime('now')),
    UNIQUE (DedupHash, EventId)
);
CREATE INDEX IF NOT EXISTS IX_DeletedHashes_Lookup ON DeletedTransactionHashes(DedupHash);
```

---

### 2.2 Mathematical & Domain Invariants

#### A. Multi-Currency Minor Units & Conversion (`CurrencyCatalog` + `CurrencyService`)
- `CurrencyCatalog` maps 3-letter uppercase ISO currency codes to `{ Code, Symbol, DecimalPlaces }`:
  - `DecimalPlaces = 0` for `JPY`, `KRW`, `ISK`, `VND`, `CLP`.
  - `DecimalPlaces = 2` for `USD`, `EUR`, `GBP`, `CAD`, `MXN`, `CHF`, `AUD`, `NZD`, `TWD`, `THB`, `SGD`, `HKD`, `INR`, `BRL`, `SEK`, `NOK`, `DKK`, `CZK`, `PLN`, `ZAR`, `TRY`, `AED` (and any unknown 3-letter fallback).
- Conversion formula (`originalMajor = SignedOriginalAmountMinor / 10^DecimalPlaces`):
  - `USD`: `ExchangeRateToUsd = 1.0`, `RateSource = 'BaseUsd'`, `SignedBaseUsdCents = SignedOriginalAmountMinor`.
  - Non-`USD` with rate `R`: `SignedBaseUsdCents = (long)Math.Round(originalMajor * R * 100m, MidpointRounding.AwayFromZero)`.
- **Exchange Rate Resolution Waterfall:**
  1. **CSV Exact (`CsvExact`):** When CSV contains both foreign amount+currency and billed USD amount (or explicit rate), `ExchangeRateToUsd = Math.Round(Abs(UsdMajor) / Abs(ForeignMajor), 6)` and `SignedBaseUsdCents` uses the exact billed CSV USD cents directly (zero conversion rounding discrepancy!).
  2. **Event / Known Average (`CsvAverage`):** If non-USD and no exact rate is provided, query confirmed rates (`RateSource IN ('CsvExact', 'Manual') AND ExchangeRateToUsd IS NOT NULL`) for `(EventId, CurrencyCode)` → arithmetic mean rounded to 6 decimals. If none in that event, check `Events.DefaultExchangeRateToUsd` (if matching `DefaultCurrencyCode`). If still none, fall back to Priority 3.
  3. **Empty / Manual Pending (`Pending`):** Leave `ExchangeRateToUsd = NULL`, `SignedBaseUsdCents = NULL`, `RateSource = 'Pending'`. Expenses with `RateSource = 'Pending'` save their `ShareOriginalMinor` splits cleanly and are surfaced in an event warning banner (`pendingRateCount`) until a rate is entered manually or filled via the *"Apply Event Average / Manual Rate"* action (which atomically updates `ExchangeRateToUsd`, `SignedBaseUsdCents`, and all `ExpenseSplits.ShareBaseUsdCents`).

#### B. Penny-Exact Expense Splitting (`SplitCalculatorService`)
Given total signed integer `totalUnits` (positive for `Expense`, negative for `Refund`) and non-empty participant list ordered deterministically by `AttendeeId ASC`:
- Compute exact shares on `absTotal = Math.Abs(totalUnits)`, then restore sign (`sign = totalUnits < 0 ? -1 : 1`).
- **Equal:** `base = absTotal / N`, `rem = absTotal % N`. First `rem` participants (ordered by `AttendeeId ASC`) receive `base + 1`; remaining receive `base`.
- **Exact:** Validate every input `>= 0` and `SUM(inputs) == absTotal` (reject with `400 Bad Request` otherwise).
- **Percent:** Validate every input `>= 0` and `Math.Abs(SUM(percentages) - 100m) <= 0.01m`. Compute raw `exact_i = absTotal * (pct_i / 100m)`, assign `floor(exact_i)`, distribute remaining pennies `absTotal - SUM(floor)` to participants with highest fractional part `(exact_i - floor(exact_i))` (tie-break: `AttendeeId ASC`).
- **Shares:** Validate every weight `> 0`. Compute `exact_i = absTotal * (weight_i / SUM(weights))`, apply the same largest-remainder allocation (tie-break: `AttendeeId ASC`).
- **Dual Currency Splitting:** Run the allocator once for `SignedOriginalAmountMinor` → `ShareOriginalMinor`, and (when `SignedBaseUsdCents.HasValue`) run the allocator with the exact same mode/weights (or proportional to `ShareOriginalMinor` when `SplitMode == 'Exact'`) for `SignedBaseUsdCents` → `ShareBaseUsdCents`.
- **Hard Invariant:** `SUM(ShareOriginalMinor) == SignedOriginalAmountMinor` and (if non-null) `SUM(ShareBaseUsdCents) == SignedBaseUsdCents`.

#### C. Per-Event & Global Balance Math (`BalanceAndSettlementService`)
- **Per-Event Attendee Ledger (USD cents, excluding `RateSource = 'Pending'` expenses which are counted separately):**
  - `TotalPaidUsdCents(a)` = `SUM(Expenses.SignedBaseUsdCents WHERE EventId = E AND PayerAttendeeId = a)`
  - `TotalShareUsdCents(a)` = `SUM(ExpenseSplits.ShareBaseUsdCents WHERE Expense.EventId = E AND AttendeeId = a)`
  - `SettlementsSentUsdCents(a)` = `SUM(Settlements.BaseUsdCents WHERE EventId = E AND FromAttendeeId = a)`
  - `SettlementsReceivedUsdCents(a)` = `SUM(Settlements.BaseUsdCents WHERE EventId = E AND ToAttendeeId = a)`
  - `NetBalanceUsdCents(a)` = `(TotalPaid - TotalShare) + SettlementsSent - SettlementsReceived`
- **Global Attendee Ledger (across included non-archived events `E_set`, where `E_set` is filtered to `IsGuestVisible = 1` for Guests):**
  - `GlobalEventsNetUsdCents(a)` = `SUM_{e in E_set} EventNetBalanceUsdCents(e, a)`
  - If `includeGlobalSettlements` (`EventId IS NULL` settlements — included for Admin, and for Guest only when both attendees appear in visible events):
    - `GlobalSettlementsSent(a)` = `SUM(Settlements.BaseUsdCents WHERE EventId IS NULL AND FromAttendeeId = a)`
    - `GlobalSettlementsReceived(a)` = `SUM(Settlements.BaseUsdCents WHERE EventId IS NULL AND ToAttendeeId = a)`
  - `GlobalNetUsdCents(a)` = `GlobalEventsNetUsdCents(a) + GlobalSettlementsSent(a) - GlobalSettlementsReceived(a)`
- **Zero-Sum Invariant:** `SUM(NetBalanceUsdCents) == 0` always holds for both Event and Global ledgers.

#### D. Optimal Minimum-Transfer Debt Simplifier (`DebtSimplifier`)
Given non-zero balances `B = [(AttendeeId, NetUsdCents)]` where `SUM(NetUsdCents) == 0`:
1. Remove zero balances. If `B.Count == 0`, return `[]`.
2. **If `B.Count <= 16` (Exact Optimal Minimum-Transfer Partition Solver):**
   - Goal: partition `B` into the **maximum number `k` of disjoint non-empty zero-sum subsets**. Because any minimal zero-sum subset of size `s` settles in `s - 1` transfers, partitioning into `k` subsets yields strictly `M - k` transfers — the mathematical minimum!
   - Bitmask DP over `mask` in `1..(1 << M) - 1`:
     - Precompute `subsetSum[mask]`.
     - `dp[mask]` = maximum number of zero-sum subsets forming `mask` (`-1` if `subsetSum[mask] != 0`).
     - Base: for any `mask` with `subsetSum[mask] == 0`, `dp[mask] = 1` and `parentSubmask[mask] = mask`.
     - Transition: for each `mask` with `subsetSum[mask] == 0`, iterate non-empty proper submasks `sub = (mask - 1) & mask` where `subsetSum[sub] == 0` and `dp[mask ^ sub] > 0`: if `dp[sub] + dp[mask ^ sub] > dp[mask]`, update `dp[mask]` and `parentSubmask[mask] = sub`.
     - Reconstruct disjoint minimal zero-sum subsets from `parentSubmask[(1 << M) - 1]`.
     - Within each minimal zero-sum subset (size `s`), settle in exactly `s - 1` transfers via greedy largest-debtor-to-largest-creditor matching.
3. **If `B.Count > 16` (Exact-Pair + Greedy Fallback):**
   - First match exact equal-and-opposite `(debtor, creditor)` pairs (`-d == c`) for 1-transfer eliminations, then greedily match largest debtor with largest creditor until all balances reach 0.
4. Order resulting transfers deterministically by `AmountUsdCents DESC, FromAttendeeId ASC, ToAttendeeId ASC`.

---

### 2.3 Complete REST API Contract & Authorization Matrix

> **CSRF Rule:** Every mutating request (`POST`, `PUT`, `PATCH`, `DELETE`) MUST include header `X-Splitwise-Request: 1` and pass same-origin `Origin`/`Referer` validation via `CsrfAndOriginMiddleware`.  
> **Privacy Rule:** Any endpoint marked `Guest + Admin` checks `isAdmin = User.IsInRole("Admin")`. When `!isAdmin`:
> 1. Any `eventId` with `IsGuestVisible == 0` MUST return `404 Not Found`.
> 2. Expense DTOs MUST omit `sourceType`, `sourceInstitution`, `sourceAccountLabel`, `rawDescription`, `dedupHash`, and `uploadBatchId` (use a dedicated `GuestExpenseDto` or `JsonIgnoreCondition.WhenWritingNull` with nulling enforced in `ExpenseService`).

| Route | Method | Access | Summary / Behavior |
| :--- | :---: | :---: | :--- |
| `/api/auth/status` | `GET` | `AllowAnonymous` | Returns `{ isSetupRequired, isAdmin, role: "Admin"\|"Guest", displayName, requireHttps }`. |
| `/api/auth/setup` | `POST` | `AllowAnonymous` | One-time Admin setup using host `setup-token.txt` + passphrase (`12–128` chars). |
| `/api/auth/login` | `POST` | `AllowAnonymous` | Admin passphrase login (`RememberMe` cookie, rate-limited, lockout after 5 fails). |
| `/api/auth/logout` | `POST` | `AllowAnonymous` | Clears Admin cookie (returns client to Guest mode). |
| `/api/auth/change-password` | `POST` | `AdminOnly` | Rotates Admin passphrase + `SecurityStamp` + re-issues current session cookie. |
| `/api/currencies` | `GET` | `Guest + Admin` | Returns offline `CurrencyCatalog` list (`USD`, `EUR`, `JPY`, etc.). |
| `/api/attendees` | `GET` | `Guest + Admin` | Lists global attendees (optional `?includeArchived=true`, Admin-only archive visibility). |
| `/api/attendees` | `POST` | `Guest + Admin` | Creates a new global attendee (Guests & Admin can add attendees). |
| `/api/attendees/{id}` | `PUT` | `AdminOnly` | Edits global attendee details (`FullName`, `Nickname`, `PaymentHandle`, `AvatarColor`, `IsSelf`). |
| `/api/attendees/{id}/archive` | `POST` | `AdminOnly` | Archives/unarchives attendee. |
| `/api/attendees/{id}` | `DELETE` | `AdminOnly` | Hard-deletes attendee only if unreferenced; otherwise returns `409 Conflict`. |
| `/api/events` | `GET` | `Guest + Admin` | Lists events with summary totals. **Guest sees ONLY `IsGuestVisible = 1`**. |
| `/api/events` | `POST` | `AdminOnly` | Creates event (`Name`, dates, currency, `IsGuestVisible`, initial attendees + defaults). |
| `/api/events/{id}` | `GET` | `Guest + Admin` | Returns event details, attendees (with `isDefaultParticipant`), currency stats. (`404` if hidden & Guest). |
| `/api/events/{id}` | `PUT` | `AdminOnly` | Updates event metadata, status, currency, and `IsGuestVisible`. |
| `/api/events/{id}/visibility` | `PATCH` | `AdminOnly` | Quick toggle `{ isGuestVisible: bool }`. |
| `/api/events/{id}` | `DELETE` | `AdminOnly` | Deletes event + triggers pre-delete SQLite backup. |
| `/api/events/{id}/attendees` | `POST` | `Guest + Admin` | Assigns global attendee to event (or creates + assigns inline) with `isDefaultParticipant`. |
| `/api/events/{id}/attendees/{aid}` | `PATCH` | `Guest + Admin` | Toggles `isDefaultParticipant` for future expenses in this event. |
| `/api/events/{id}/attendees/{aid}` | `DELETE` | `AdminOnly` | Removes attendee from event if unreferenced in that event (`409` if referenced). |
| `/api/events/{id}/expenses` | `GET` | `Guest + Admin` | Lists event expenses (filter by payer, participant, category, search, date; Admin can also filter by `sourceAccount`). **Strips account/CSV fields for Guest**. |
| `/api/events/{id}/expenses` | `POST` | `Guest + Admin` | Creates manual expense (attendee-focused only; auto-resolves exchange rate if omitted). |
| `/api/events/{id}/expenses/{eid}` | `PUT` | `Guest + Admin` | Edits expense (attendee-focused only; silently preserves underlying CSV provenance). |
| `/api/events/{id}/expenses/{eid}` | `DELETE` | `AdminOnly` | Deletes expense (optional `?tombstoneScope=none\|event\|global` for CSV-imported rows). |
| `/api/events/{id}/exchange-rates` | `GET` | `Guest + Admin` | Returns detected foreign currencies in event, CSV min/max/avg rates, and pending count. |
| `/api/events/{id}/exchange-rates/apply` | `POST` | `Guest + Admin` | Applies a manual or CSV-average rate to pending expenses of a given currency in the event. |
| `/api/events/{id}/balances` | `GET` | `Guest + Admin` | Returns per-attendee paid/share/settlement/net totals + optimal min-transfer plan + `pendingRateCount`. |
| `/api/events/{id}/summary-text` | `GET` | `Guest + Admin` | Returns ready-to-paste plain-text group summary for the event. |
| `/api/events/{id}/export-csv` | `GET` | `Guest + Admin` | Downloads offline CSV of event expenses & per-attendee splits (omits account column for Guest). |
| `/api/events/{id}/settlements` | `GET` | `Guest + Admin` | Lists recorded per-event settlements. |
| `/api/events/{id}/settlements` | `POST` | `Guest + Admin` | Records a per-event settlement payment. |
| `/api/settlements/{sid}` | `PUT` | `AdminOnly` | Edits a recorded settlement (event or global). |
| `/api/settlements/{sid}` | `DELETE` | `AdminOnly` | Deletes a recorded settlement (event or global). |
| `/api/balances/global` | `GET` | `Guest + Admin` | Cross-event global balances per attendee + per-event drill-down + global min-transfer plan. (**Guest scoped to `IsGuestVisible = 1` events only**). |
| `/api/balances/global/summary-text` | `GET` | `Guest + Admin` | Returns ready-to-paste global cross-event plain-text summary. |
| `/api/settlements/global` | `GET` | `AdminOnly` | Lists recorded global cross-event settlements (`EventId IS NULL`). |
| `/api/settlements/global` | `POST` | `AdminOnly` | Records a global cross-event settlement (`EventId IS NULL`). |
| `/api/admin/import-accounts` | `GET/POST/DELETE` | `AdminOnly` | Manage saved Admin-only CSV card/account presets (`Chase`, `Amex`, `Citibank`). |
| `/api/events/{id}/csv/stage` | `POST` | `AdminOnly` | Multipart CSV upload → parses Chase/Amex/Citi, extracts foreign rates, dedups, persists `StagingSession`. |
| `/api/events/{id}/csv/staging/{sid}` | `GET` | `AdminOnly` | Reloads persisted staging session (survives refresh/recycle). |
| `/api/events/{id}/csv/staging/{sid}/commit` | `POST` | `AdminOnly` | Atomically commits kept staged rows + splits + optional tombstones; triggers backup. |
| `/api/admin/backups` | `GET/POST` | `AdminOnly` | List SQLite backups / trigger manual `VACUUM INTO` snapshot. |
| `/api/admin/backups/restore/{fileName}` | `POST` | `AdminOnly` | Restores snapshot (requires Admin passphrase step-up; preserves `Users` & `SecurityAuditLogs`). |
| `/api/admin/audit-logs` | `GET` | `AdminOnly` | Views recent security audit events. |

---

## 3. Detailed Checkpoint Specifications (`CP-00` → `CP-13`)

---

### `CP-00`: Solution Scaffolding, Project Files, Canonical Models & Schema DDL
- **Wave:** 0 (Sequential Foundation)
- **Depends On:** None
- **Read-Only Context:** [docs/requirements.md](requirements.md), Section 2.1 of this plan
- **Strictly Owned Files:**
  - `Splitwise.sln`
  - `src/Splitwise.Web/Splitwise.Web.csproj` (`.NET 10`, `CsvHelper 33.0.1`, `Dapper 2.1.35`, `Microsoft.Data.Sqlite 10.0.0`, `SQLitePCLRaw.lib.e_sqlite3 3.53.3`, links `deploy/schema.sql`)
  - `src/Splitwise.Web/appsettings.json` (`Splitwise` config section: `DatabasePath`, `BackupDirectoryPath`, `RequireHttps`, coalesced backup settings)
  - `src/Splitwise.Web/Models/DomainModels.cs` (DB entities: `UserEntity`, `Attendee`, `EventEntity`, `EventAttendee`, `ImportAccount`, `ExpenseEntity`, `ExpenseSplitEntity`, `SettlementEntity`, `StagingSessionEntity`, `SecurityAuditLog`)
  - `src/Splitwise.Web/Models/DtoModels.cs` (Request/Response DTOs, explicit `ExpenseResponseDto` with nullable Admin-only provenance fields, `EventBalanceDto`, `GlobalBalanceDto`, `SuggestedTransferDto`, `StagingSessionDto`, `StagingCandidateDto`, `CommitStagingRequest`)
  - `src/Splitwise.Web/Models/CurrencyCatalog.cs` (Immutable offline currency metadata + minor-unit formatting helpers)
  - `deploy/schema.sql` (Exact DDL from Section 2.1)
  - `tests/Splitwise.Tests/Splitwise.Tests.csproj` (xUnit, `Microsoft.AspNetCore.Mvc.Testing`)
- **Acceptance Criteria & Gate:**
  - `dotnet build Splitwise.sln` exits `0` with zero errors.
  - Commit message: `[CP-00] scaffold .NET 10 solution, canonical models, currency catalog, and SQLite schema`
  - Update [docs/checkpoint_status.md](checkpoint_status.md) marking `CP-00` = `VERIFIED`.

---

### `CP-01`: SQLite Connection Factory, Idempotent Initializer & Coalesced Backup Service
- **Wave:** 0 (Sequential Foundation)
- **Depends On:** `CP-00`
- **Read-Only Context:** `deploy/schema.sql`, `src/Splitwise.Web/Models/DomainModels.cs`, `HomeBudget/src/HomeBudget.Web/Services/BackupService.cs` (reference pattern)
- **Strictly Owned Files:**
  - `src/Splitwise.Web/Data/SqliteConnectionFactory.cs` (enforces `WAL`, `foreign_keys = ON`, `busy_timeout = 5000`, `synchronous = NORMAL`)
  - `src/Splitwise.Web/Data/SqliteTypeHandlers.cs` (Dapper `decimal`/`bool` handlers)
  - `src/Splitwise.Web/Data/DatabaseInitializer.cs` (runs `schema.sql` idempotently inside `BEGIN IMMEDIATE`, seeds default `Settings` like `AuthInitialized = '0'`, backup defaults)
  - `src/Splitwise.Web/Services/BackupService.cs` (coalesced + major + manual `VACUUM INTO` backups, pruning to `MaxRetainedBackups`, exclusive mutex for restore preserving `Users`, `Settings.AuthInitialized`, and `SecurityAuditLogs`)
  - `tests/Splitwise.Tests/DatabaseAndBackupTests.cs`
- **Acceptance Criteria & Gate:**
  - `dotnet test tests/Splitwise.Tests/Splitwise.Tests.csproj --filter FullyQualifiedName~DatabaseAndBackupTests` passes:
    - Schema initializes cleanly and idempotently on repeated startup.
    - Foreign keys and check constraints enforce referential integrity.
    - Manual and major `VACUUM INTO` snapshots produce readable SQLite files and prune old snapshots.
    - Restore preserves `Users` and `SecurityAuditLogs` while restoring domain tables.
  - Commit: `[CP-01] implement SQLite connection factory, initializer, and coalesced backup service`

---

### `CP-02`: Authentication, Frictionless Guest Context, RBAC & Security Middleware
- **Wave:** 1 *(Parallel with `CP-03`, `CP-04`, `CP-05`)*
- **Depends On:** `CP-01`
- **Read-Only Context:** `src/Splitwise.Web/Models/DomainModels.cs`, `src/Splitwise.Web/Data/SqliteConnectionFactory.cs`, `HomeBudget/src/HomeBudget.Web/Services/AuthService.cs` (reference pattern)
- **Strictly Owned Files:**
  - `src/Splitwise.Web/Services/PasswordPolicyValidator.cs` (12–128 UTF-8 chars, preserves whitespace, rejects common passwords)
  - `src/Splitwise.Web/Services/SecurityAuditService.cs` (logs auth/authz events with secret redaction)
  - `src/Splitwise.Web/Services/AuthService.cs` (generates 32-byte host-local `setup-token.txt` when `Users` empty; constant-time setup token verification; atomic first-run Admin creation; `PasswordHasher<UserEntity>` login with dummy-hash timing equalization, 5-failure 15-min lockout, `SecurityStamp` validation, password rotation, `IsAdmin(ClaimsPrincipal)` helper)
  - `src/Splitwise.Web/Security/CsrfAndOriginMiddleware.cs` (enforces `X-Splitwise-Request: 1` and same-origin `Origin`/`Referer` on all mutating `/api/*` requests)
  - `src/Splitwise.Web/Security/RateLimitingExtensions.cs` (partitioned IP/username rate limiter for `/api/auth/login` and `/api/auth/setup`)
  - `tests/Splitwise.Tests/AuthServiceTests.cs`
- **Acceptance Criteria & Gate:**
  - `dotnet test --filter FullyQualifiedName~AuthServiceTests` passes:
    - Bootstrap token creation, constant-time validation, single-use consumption.
    - Admin login success, wrong password lockout after 5 attempts, password change invalidating previous `SecurityStamp`.
    - Passphrase policy edge cases (length < 12 rejected, spaces preserved).
    - `IsAdmin` cleanly distinguishes Admin vs. unauthenticated Guest.
  - Commit: `[CP-02] implement Admin auth, frictionless Guest context, CSRF, and rate limiting`

---

### `CP-03`: Expense Splitting Engine & Multi-Currency Exchange Rate Service
- **Wave:** 1 *(Parallel with `CP-02`, `CP-04`, `CP-05`)*
- **Depends On:** `CP-01`
- **Read-Only Context:** `src/Splitwise.Web/Models/CurrencyCatalog.cs`, `src/Splitwise.Web/Models/DtoModels.cs`, Section 2.2A–B of this plan
- **Strictly Owned Files:**
  - `src/Splitwise.Web/Services/SplitCalculatorService.cs` (pure deterministic splitter for `Equal`, `Exact`, `Percent`, `Shares` + dual-currency `ShareOriginalMinor` & `ShareBaseUsdCents` allocation)
  - `src/Splitwise.Web/Services/CurrencyService.cs` (converts minor units ↔ USD cents, computes event-level CSV average exchange rates per currency, implements 3-tier `CsvExact` → `CsvAverage` → `Pending` waterfall, bulk-applies rates to pending event expenses + recalculates their `ShareBaseUsdCents` atomically)
  - `tests/Splitwise.Tests/SplitAndCurrencyTests.cs`
- **Acceptance Criteria & Gate:**
  - `dotnet test --filter FullyQualifiedName~SplitAndCurrencyTests` passes:
    - `$100.00 / 3` → `3334, 3333, 3333` (sum = `10000`, deterministic by `AttendeeId ASC`).
    - Negative refunds split symmetrically (`-$100.00 / 3` → `-3334, -3333, -3333`).
    - Exact, Percent (including `33.33 / 33.33 / 33.34`), and Shares (`2:1:1`) preserve exact integer sum invariants.
    - `JPY` (0 decimals) vs `EUR`/`USD` (2 decimals) convert accurately.
    - Waterfall resolves `CsvExact` → `CsvAverage` (average of CSV rows in same event) → `Pending` (`null`) when unavailable; applying a rate later updates `SignedBaseUsdCents` and `ExpenseSplits.ShareBaseUsdCents` with zero drift.
  - Commit: `[CP-03] implement penny-exact split engine and multi-currency exchange rate service`

---

### `CP-04`: Optimal Minimum-Transfer Debt Simplifier, Balance Ledger & Summary Export
- **Wave:** 1 *(Parallel with `CP-02`, `CP-03`, `CP-05`)*
- **Depends On:** `CP-01`
- **Read-Only Context:** `src/Splitwise.Web/Models/DomainModels.cs`, `src/Splitwise.Web/Models/DtoModels.cs`, Section 2.2C–D of this plan
- **Strictly Owned Files:**
  - `src/Splitwise.Web/Services/DebtSimplifier.cs` (exact bitmask zero-sum subset partition solver for `M <= 16` + exact-pair & greedy fallback for `M > 16`)
  - `src/Splitwise.Web/Services/BalanceAndSettlementService.cs` (per-event balances, cross-event global balances with `isAdmin` visibility scoping, CRUD for per-event and global settlements, zero-sum invariant verification)
  - `src/Splitwise.Web/Services/SummaryExportService.cs` (clean plain-text group summary formatter for Event & Global balances including recipient `PaymentHandle`, plus offline Event CSV export stripping Admin account columns when `!isAdmin`)
  - `tests/Splitwise.Tests/BalanceAndDebtTests.cs`
- **Acceptance Criteria & Gate:**
  - `dotnet test --filter FullyQualifiedName~BalanceAndDebtTests` passes:
    - Exact optimal solver proves strictly fewer transfers than naive greedy (e.g., `+40, +20, -40, -20` → **2 transfers**, not 3; `+10, +20, -5, -15, -10` → optimal partition).
    - Every transfer set settles every attendee's balance to exactly `0` cents.
    - Payer-included AND payer-excluded ("paid purely on behalf of others") expenses compute exact balances.
    - Per-event settlements reduce both event and global balances; global settlements (`EventId IS NULL`) net across multiple events cleanly.
    - Guest global balance calculation excludes `IsGuestVisible = 0` events completely.
    - Plain-text summary includes attendee names, formatted dollar amounts, transfers, and payment handles.
  - Commit: `[CP-04] implement optimal min-transfer debt simplifier, balances, settlements, and text summaries`

---

### `CP-05`: Credit Card CSV Parser (Chase, Amex, Citibank + Foreign Currency/Rate Extraction)
- **Wave:** 1 *(Parallel with `CP-02`, `CP-03`, `CP-04`)*
- **Depends On:** `CP-00`
- **Read-Only Context:** `src/Splitwise.Web/Models/CurrencyCatalog.cs`, `HomeBudget/src/HomeBudget.Web/Services/CsvParserService.cs` (reference sign rules & merchant cleaner)
- **Strictly Owned Files:**
  - `src/Splitwise.Web/Services/CsvParserService.cs` (auto-detects & parses Chase, Amex, Citibank; normalizes expenses/refunds/CC payoffs; cleans merchant names; extracts foreign currency code + foreign spend amount + implied exchange rate from Amex `Extended Details`/`Foreign Spend Amount`, Chase `Memo`/`Description`, Citi `Description` or explicit `Exchange Rate` columns; computes deterministic `BaseDedupHash`)
  - `sample_data/Chase_Trip_Sample.csv` (realistic mixed personal + trip charges + foreign transaction + refund + CC payment)
  - `sample_data/Amex_Trip_Sample.csv` (realistic mixed charges + Amex `Foreign Spend Amount` foreign charge + payment)
  - `sample_data/Citibank_Trip_Sample.csv` (realistic `Status,Date,Description,Debit,Credit` + payment + refund)
  - `tests/Splitwise.Tests/CsvParserServiceTests.cs`
- **Acceptance Criteria & Gate:**
  - `dotnet test --filter FullyQualifiedName~CsvParserServiceTests` passes:
    - Auto-detection accurately identifies Chase, Amex, and Citibank formats.
    - Sign conventions: Chase negative=Expense/positive=Refund, Amex positive=Expense/negative=Refund, Citi Debit=Expense/Credit=Refund; all payment variants classified `CreditCardPayoff`.
    - Foreign spend extraction computes accurate implied `ExchangeRateToUsd` (`RateSource = 'CsvExact'`), falls back gracefully when absent.
    - Merchant cleaner strips `#1234`/`*CODE` while preserving `RawDescription`.
  - Commit: `[CP-05] implement Chase, Amex, and Citibank CSV parser with foreign exchange rate extraction`

---

### `CP-06`: Global Attendees, Events & Expenses Domain Services (with Privacy Boundary)
- **Wave:** 2 *(Parallel with `CP-07`)*
- **Depends On:** `CP-01`, `CP-03`
- **Read-Only Context:** `src/Splitwise.Web/Data/SqliteConnectionFactory.cs`, `src/Splitwise.Web/Services/SplitCalculatorService.cs`, `src/Splitwise.Web/Services/CurrencyService.cs`, `src/Splitwise.Web/Services/BackupService.cs`
- **Strictly Owned Files:**
  - `src/Splitwise.Web/Services/AttendeeService.cs` (global attendee CRUD, archive/unarchive, safe delete check)
  - `src/Splitwise.Web/Services/EventService.cs` (event CRUD, `IsGuestVisible` enforcement returning `null`/`404` for hidden events when `!isAdmin`, event-attendee assignment & `IsDefaultParticipant` toggling, pre-delete backup)
  - `src/Splitwise.Web/Services/ExpenseService.cs` (attendee-focused manual create & edit — never touches bank/account fields on edit; auto-populates event default participants if omitted; delegates split & currency math to `CP-03`; **explicit Guest DTO projection stripping `SourceType`, `SourceInstitution`, `SourceAccountLabel`, `RawDescription`, `DedupHash`, `UploadBatchId` when `!isAdmin`**; Admin delete with optional event/global tombstone)
  - `tests/Splitwise.Tests/DomainServicesIntegrationTests.cs`
- **Acceptance Criteria & Gate:**
  - `dotnet test --filter FullyQualifiedName~DomainServicesIntegrationTests` passes:
    - Default participant toggle affects only newly added expenses, never existing ones.
    - Editing a CSV-imported expense preserves `SourceInstitution`, `SourceAccountLabel`, `RawDescription`, `DedupHash` intact.
    - Calling `GetEventExpensesAsync(..., isAdmin: false)` returns **null/omitted** for every CSV/account field while `isAdmin: true` returns them.
    - Guest queries against `IsGuestVisible = 0` events are rejected (`null` / unauthorized).
  - Commit: `[CP-06] implement Attendee, Event, and Expense services with Guest privacy projection`

---

### `CP-07`: Event-First CSV Staging, Account Profiles & Atomic Commit Service
- **Wave:** 2 *(Parallel with `CP-06`)*
- **Depends On:** `CP-01`, `CP-03`, `CP-05`
- **Read-Only Context:** `src/Splitwise.Web/Services/CsvParserService.cs`, `src/Splitwise.Web/Services/SplitCalculatorService.cs`, `src/Splitwise.Web/Services/CurrencyService.cs`, `src/Splitwise.Web/Services/BackupService.cs`
- **Strictly Owned Files:**
  - `src/Splitwise.Web/Services/CsvStagingService.cs`:
    - Manages `ImportAccounts` CRUD presets (Admin-only).
    - `StageFilesForEventAsync(eventId, institution, accountLabel, defaultPayerId, files)`: parses CSVs via `CsvParserService`, marks `CreditCardPayoff` as `ExcludedByDefault`, checks `AlreadyImported` (current event) + `ImportedInOtherEventName` badge + `SkippedDeleted` (event or global tombstones) + `_OCC_n` collisions, pre-fills participants from the event's `IsDefaultParticipant = 1` attendees, applies `CsvExact` → batch/event `CsvAverage` → `Pending` rate waterfall, flags `IsOutsideEventDates` using `Event.StartDate`/`EndDate` (±2 day buffer), persists session in `StagingSessions`.
    - `GetStagingSessionAsync(eventId, stagingSessionId)` for refresh-safe resume.
    - `CommitStagingSessionAsync(eventId, stagingSessionId, request)`: atomically inserts kept expenses + splits inside one SQLite transaction, records any requested `GlobalTombstone` or `EventTombstone` rows, deletes staging session, triggers major backup.
  - `tests/Splitwise.Tests/CsvStagingIntegrationTests.cs`
- **Acceptance Criteria & Gate:**
  - `dotnet test --filter FullyQualifiedName~CsvStagingIntegrationTests` passes:
    - Mixed Chase/Amex/Citi statements stage cleanly with `CreditCardPayoff` excluded and `IsOutsideEventDates` flagged.
    - Removing unrelated rows on commit leaves them absent from the event AND still importable into a *different* event later.
    - Re-uploading the same CSV to the same event flags committed rows as `AlreadyImported`; uploading to a second event shows `ImportedInOtherEventName` warning badge.
    - Foreign currency CSV rates populate `CsvExact` and feed the average fallback for subsequent rows without rates.
  - Commit: `[CP-07] implement event-first CSV staging, import account presets, and atomic commit service`

---

### `CP-08`: Modular Minimal API Endpoints (`Program.cs` + `Endpoints/*.cs`) & Full RBAC/Privacy Tests
- **Wave:** 3 (Sequential Backend Integration)
- **Depends On:** `CP-02`, `CP-04`, `CP-06`, `CP-07`
- **Read-Only Context:** Section 2.3 API Contract Matrix, all service public signatures from `CP-01`–`CP-07`
- **Strictly Owned Files:**
  - `src/Splitwise.Web/Program.cs` (slim DI wiring, DPAPI key ring, Cookie auth, `AdminOnly` policy, HTTPS gate, security headers/CSP, CSRF middleware, maps modular endpoint groups)
  - `src/Splitwise.Web/Endpoints/AuthEndpoints.cs`
  - `src/Splitwise.Web/Endpoints/AttendeeEndpoints.cs`
  - `src/Splitwise.Web/Endpoints/EventEndpoints.cs`
  - `src/Splitwise.Web/Endpoints/ExpenseEndpoints.cs`
  - `src/Splitwise.Web/Endpoints/BalanceEndpoints.cs`
  - `src/Splitwise.Web/Endpoints/CsvImportEndpoints.cs`
  - `src/Splitwise.Web/Endpoints/AdminEndpoints.cs`
  - `tests/Splitwise.Tests/ApiAndSecurityIntegrationTests.cs` (uses `WebApplicationFactory<Program>` testing full HTTP pipeline!)
- **Acceptance Criteria & Gate:**
  - `dotnet test Splitwise.sln` passes 100% of unit & HTTP integration tests, explicitly verifying:
    - Guest can view guest-visible events, add attendees, add/edit expenses, view balances/summary, and record per-event settlements with zero login.
    - Guest gets `404` on hidden events (`IsGuestVisible = 0`), `401/403` on CSV upload, event creation/visibility, global settlements, backups, and import accounts.
    - Raw JSON response string of `GET /api/events/{id}/expenses` for Guest does **NOT** contain `"sourceInstitution"`, `"sourceAccountLabel"`, `"rawDescription"`, `"Chase"`, `"Amex"`, or `"Citibank"`.
    - Mutating calls without `X-Splitwise-Request: 1` are rejected (`403`).
    - Admin login cookie unlocks all Admin routes; logout returns session cleanly to Guest.
  - Commit: `[CP-08] wire modular Minimal API endpoints and full HTTP RBAC/privacy integration tests`

---

### `CP-09`: Offline Frontend Shell, Design System CSS, API Client & Shared Components
- **Wave:** 4a (Frontend Foundation)
- **Depends On:** `CP-08`
- **Read-Only Context:** Section 2.3 API Contract, `HomeBudget/src/HomeBudget.Web/wwwroot/manifest.json`
- **Strictly Owned Files:**
  - `src/Splitwise.Web/wwwroot/index.html` (clean semantic SPA shell, zero external URLs, top nav bar with Events / Global Balances / Attendees / Admin tabs + Role pill & Admin Sign In / Sign Out trigger)
  - `src/Splitwise.Web/wwwroot/manifest.json` (local PWA manifest for iOS/Android home-screen launch)
  - `src/Splitwise.Web/wwwroot/css/styles.css` (modern, crisp, mobile-responsive CSS custom properties, card grids, balance color tokens green/red/neutral, chips, staging table styles, modals, toasts)
  - `src/Splitwise.Web/wwwroot/js/api.js` (`fetch` wrapper auto-attaching `X-Splitwise-Request: 1`, JSON/FormData helpers, consistent error parsing, currency list cache)
  - `src/Splitwise.Web/wwwroot/js/formatters.js` (integer minor-unit currency formatting for 0- and 2-decimal currencies, date formatting, XSS-safe DOM helper `el(tag, attrs, children)` & `escapeHtml`)
  - `src/Splitwise.Web/wwwroot/js/components/modal.js` (accessible reusable modal dialog controller)
  - `src/Splitwise.Web/wwwroot/js/components/toast.js` (non-blocking toast notifications)
  - `src/Splitwise.Web/wwwroot/js/app.js` (hash router `#/events`, `#/events/:id`, `#/events/:id/import`, `#/balances`, `#/attendees`, `#/admin`; global `appState` holding `{ auth, currencies }`; lazy view dispatch with clean module hooks so `CP-10`/`CP-11`/`CP-12` plug in seamlessly)
- **Acceptance Criteria & Gate:**
  - `node --check` passes on every `.js` file in `wwwroot/js/`.
  - `rg -n "https?://" src/Splitwise.Web/wwwroot` returns zero external CDN/script/font references.
  - `dotnet build Splitwise.sln` succeeds.
  - Commit: `[CP-09] create offline frontend shell, responsive CSS, API client, and router`

---

### `CP-10`: Frontend Views — Events Dashboard, Guest Visibility Controls & Global Attendees
- **Wave:** 4b *(Parallel with `CP-11`, `CP-12`)*
- **Depends On:** `CP-09`
- **Read-Only Context:** `wwwroot/js/api.js`, `wwwroot/js/formatters.js`, `wwwroot/js/components/modal.js`, `wwwroot/js/app.js`
- **Strictly Owned Files:**
  - `src/Splitwise.Web/wwwroot/js/views/eventsView.js` (Event cards grid showing dates, currency, spend total, attendee count, settled badge, Admin-only **Guest Visible** toggle switch + Create/Edit/Delete buttons; Guest sees only visible events with clean read/add affordances)
  - `src/Splitwise.Web/wwwroot/js/components/eventModal.js` (Admin Create/Edit Event modal: name, dates, default currency + optional rate, `IsGuestVisible` toggle, attendee checklist with per-attendee `Default` toggle + inline quick-add attendee)
  - `src/Splitwise.Web/wwwroot/js/views/attendeesView.js` (Global Attendees directory with search, avatar badge, `PaymentHandle`, event count, Add Attendee button for both Guest & Admin, Admin-only Edit/Archive/Delete controls)
- **Acceptance Criteria & Gate:**
  - `node --check` passes on all 3 owned files.
  - No raw `innerHTML` with unescaped user strings.
  - Commit: `[CP-10] implement Events Dashboard, Guest visibility controls, and Global Attendees UI`

---

### `CP-11`: Frontend Views — Event Detail, Manual/Edit Expense Modal, Balances, Settlements & Global Roll-Up
- **Wave:** 4b *(Parallel with `CP-10`, `CP-12`)*
- **Depends On:** `CP-09`
- **Read-Only Context:** `wwwroot/js/api.js`, `wwwroot/js/formatters.js`, `wwwroot/js/components/modal.js`, `wwwroot/js/app.js`
- **Strictly Owned Files:**
  - `src/Splitwise.Web/wwwroot/js/views/eventDetailView.js` (Event header with Admin-only **Import CSV** button + Guest-visible badge, Attendee roster strip with one-click `Default` toggle & `+ Add Attendee`, Multi-currency rate bar with pending-rate warning + one-click *"Apply Avg/Manual Rate"*, Expenses tab with search/filters + Admin-only source account badge/filter, Balances & Who Pays Whom tab with **Record Settlement** buttons + **Copy Text Summary** + **Export CSV**, Settlements history tab)
  - `src/Splitwise.Web/wwwroot/js/components/expenseModal.js` (Attendee-focused Add/Edit Expense modal — **zero credit card/account fields**: Title, Date, Amount, Currency dropdown, conditional Exchange Rate field pre-populated with event CSV average or left empty for manual entry, Expense/Refund toggle, Category, Notes, Payer dropdown, Participant chips pre-filled from event defaults with `Defaults`/`All`/`Clear` buttons, Split Mode tabs `Equal (Default)` / `Exact` / `Percent` / `Shares` with live penny-exact split preview and validation)
  - `src/Splitwise.Web/wwwroot/js/components/settlementModal.js` (Record Settlement modal supporting both Per-Event and Admin Global settlements, pre-filled from suggested transfer, currency/rate, date, payment method, notes)
  - `src/Splitwise.Web/wwwroot/js/views/globalBalancesView.js` (Global Cross-Event Balances per attendee with expandable per-event breakdown, Global Minimum-Transfer "Who Pays Whom" plan, **Copy Global Text Summary**, and Admin-only **Record Global Settlement** + history)
- **Acceptance Criteria & Gate:**
  - `node --check` passes on all 4 owned files.
  - Verify `expenseModal.js` contains zero bank/account inputs.
  - Commit: `[CP-11] implement Event Detail, multi-currency split modal, balances, settlements, and Global Balances UI`

---

### `CP-12`: Frontend Views — Admin CSV Import Staging UI & Admin Security/Backup Panel
- **Wave:** 4b *(Parallel with `CP-10`, `CP-11`)*
- **Depends On:** `CP-09`
- **Read-Only Context:** `wwwroot/js/api.js`, `wwwroot/js/formatters.js`, `wwwroot/js/components/modal.js`, `wwwroot/js/app.js`
- **Strictly Owned Files:**
  - `src/Splitwise.Web/wwwroot/js/views/csvImportView.js` (Admin-only Event-First CSV Import screen: Step 1 select saved Account Preset or Institution + Account Label + Default Payer + multi-file CSV dropzone; Step 2 high-speed staging review table with **Filter to Event Dates (±2d)** toggle, **Remove All Outside Event Dates** button, per-row one-click **`×` Remove** + Undo/Removed drawer, search/amount filter, status pills `New`/`Refund`/`Collision`/`Already Imported`/`In Other Event`, inline editable Title/Payer/Participants/Currency+Rate, optional *"Always Ignore"* tombstone, and **Commit Kept Expenses** button)
  - `src/Splitwise.Web/wwwroot/js/views/adminView.js` (Admin-only panel: Saved Import Account Presets CRUD, SQLite Backups list + **Create Snapshot Now** + **Restore** with passphrase step-up, Admin Passphrase Change form, Security Audit Log viewer)
  - `src/Splitwise.Web/wwwroot/js/components/adminLoginModal.js` (Handles both first-run Admin Setup with host `setup-token.txt` + passphrase AND normal Admin Sign-In with `Remember me on this device`)
- **Acceptance Criteria & Gate:**
  - `node --check` passes on all 3 owned files.
  - Commit: `[CP-12] implement Admin CSV staging UI, Admin backup/security panel, and login/setup modal`

---

### `CP-13`: Final Verification Suite, Windows 11 IIS Deployment Scripts & Runbooks
- **Wave:** 5 (Final Release Gate)
- **Depends On:** `CP-10`, `CP-11`, `CP-12`
- **Read-Only Context:** `HomeBudget/deploy/Deploy-HomeBudget.ps1`, `HomeBudget/docs/https_setup_runbook.md`, `HomeBudget/tests/frontend_verification.mjs`
- **Strictly Owned Files:**
  - `tests/frontend_verification.mjs` (verifies ES6 syntax across all `wwwroot/js/**/*.js`, zero external CDN/URLs, zero unsafe `innerHTML` regressions, and verifies Guest/Admin HTML structure)
  - `deploy/Deploy-Splitwise.ps1` (provisions IIS App Pool `Splitwise`, IIS Site on port `8081`/`8444`, NTFS ACLs on `C:\inetpub\Splitwise` and `C:\ProgramData\Splitwise`, Windows Firewall `LocalSubnet` Private-profile rule)
  - `docs/https_setup_runbook.md` (reusing existing `HomeBudget` `mkcert` Root CA to issue a SAN cert for `splitwise.local` + LAN IP on port `8444` — zero extra phone CA install needed!)
  - `docs/deployment_runbook.md` (build/publish/upgrade/backup/rollback steps alongside `HomeBudget`)
  - `README.md` (updated with quickstart, testing, IIS deployment, and feature overview)
- **Acceptance Criteria & Gate:**
  - `dotnet test Splitwise.sln` → 100% green.
  - `node tests/frontend_verification.mjs` → 100% green.
  - Start local server transiently against a temp SQLite DB and verify live HTTP smoke test (Guest landing → Admin setup/login → Create Guest-visible + Hidden events → Import sample Chase/Amex/Citi CSVs → Verify Guest cannot see Hidden event or Chase/Amex/Citi metadata → Verify simplified balances & text summary).
  - Commit: `[CP-13] add frontend verification suite, Windows 11 IIS deploy scripts, and runbooks`

---

## 4. Swarm Coordination & Token-Safety Guidelines

When executing this plan with a **swarm** (or lighter-weight worker model):
1. **Wave Discipline:** Launch Wave 1 (`CP-02`, `CP-03`, `CP-04`, `CP-05`) only after `CP-01` is `VERIFIED` and committed. Launch Wave 2 (`CP-06`, `CP-07`) after Wave 1 merges cleanly. Launch Wave 4b (`CP-10`, `CP-11`, `CP-12`) only after `CP-09` is `VERIFIED`.
2. **Strict File Boundaries:** Each worker prompt must explicitly quote its **Strictly Owned Files** list from Section 3 and forbid editing any other file.
3. **Checkpoint Commits:** Every completed checkpoint must pass its exact Verification Gate before updating [docs/checkpoint_status.md](checkpoint_status.md) and committing with `[CP-XX] ...` (and pushing to `origin/main` at the end of each wave so remote GitHub always holds the latest resumable state!).
4. **Recovery After Error / Token Limit:**
   - Check `git log --oneline -n 10` and [docs/checkpoint_status.md](checkpoint_status.md).
   - Any checkpoint with a `[CP-XX]` commit and `VERIFIED` status is **done** — do not re-do it.
   - Resume immediately from the next `NOT_STARTED` or failed `IN_PROGRESS` checkpoint whose `Depends On` set is satisfied.
