# Local Splitwise — Requirements Document (v1.1 — Finalized + Bulk Expense Editing)

**Status:** Approved Requirements Specification (v1.1)  
**Target Environment:** Windows 11 PC + Private Home LAN (Zero Internet Access)  
**Reference Architecture:** Aligned with [`HomeBudget`](https://github.com/jbass-vibe/HomeBudget) (Windows 11 IIS + ASP.NET Core `.NET 10` + SQLite WAL + Offline ES6 Frontend)  
**Repository:** `https://github.com/jbass-vibe/splitwise`  
**Implementation Plans:** [docs/implementation_plan.md](implementation_plan.md) (`CP-00`–`CP-13`, Completed) | [docs/implementation_plan_bulk_edit.md](implementation_plan_bulk_edit.md) (`CP-14`–`CP-18`, Bulk Expense Editing)

---

## 1. Executive Summary & Goals

**Local Splitwise** is a strictly local, offline recreation of Splitwise designed to run on a Windows 11 PC alongside the existing `HomeBudget` local web application and be accessible to phones/devices on the user's **private home Wi-Fi LAN** with **zero internet exposure**.

It enables:
- Creating and managing discrete **events** (trips, dinners, group outings) with per-event **guest visibility controls**.
- Maintaining a reusable **global database of attendees** with per-event **default participant** settings.
- Importing credit card CSV statements (**Chase, American Express, Citibank**) via an **event-first** workflow that makes removing unrelated charges effortless, while tracking **admin-only source account provenance**.
- Entering and editing manual expenses focused strictly on **attendees** (no bank/account clutter), defaulting to **equal splits** while supporting **unequal splits**.
- **Multi-currency support** with automatic exchange rate extraction from CSV imports, average-rate fallback, and manual rate entry.
- **Minimum-payment simplified debt calculations**, **per-event and global balances**, **recorded per-event and global settlements**, and one-click **copyable text summaries** for group texts.
- **Role-based access** featuring a password-protected **Admin** mode and a **frictionless Guest** mode.

---

## 2. Domain Terminology

| Term | Definition | Notes |
| :--- | :--- | :--- |
| **Event** | A discrete trip, outing, dinner, or gathering (e.g., *"Japan Trip 2026"*). | Has its own assigned attendees, default currency, guest visibility flag, expenses, settlements, and balance ledger. |
| **Attendee** | A person stored in the global directory who can participate in multiple events. | Can be archived without altering historical math. |
| **Default Event Attendee** | An attendee assigned to an event with `IsDefaultParticipant = true`. | Automatically pre-selected in the split for every new manual or CSV-imported expense in that event. |
| **Payer** *(replaces "Owner")* | The single attendee who paid the vendor / footed the bill. | Standard Splitwise terminology ("Paid by"). |
| **Participants** *(or "Split Among")* | The attendees sharing the cost of an expense. | Usually includes the Payer (whose own share nets out), but also supports paying *purely on behalf of others* (Payer excluded). |
| **Borrowers** *(or "Debtors")* | Participants other than the Payer who owe their split share to the Payer. | Derived as `(Participants \ {Payer})`. |
| **Settlement** | A recorded repayment from one attendee to another (e.g., Venmo/Zelle/cash). | Can be scoped to a **specific event** OR recorded as a **global cross-event settlement**. |
| **Base Currency (`USD`)** | Canonical settlement currency used for cross-event global roll-ups and USD balance reporting. | Foreign-currency expenses convert to `USD` via CSV-extracted, average, or manually entered exchange rates. |

---

## 3. Hosting, Offline Posture & Access Control

### 3.1 Co-Existence with `HomeBudget` on Windows 11 IIS

| Component | `HomeBudget` (Existing) | `Local Splitwise` |
| :--- | :--- | :--- |
| **Web Server** | Windows 11 IIS | Windows 11 IIS (separate Site & App Pool: `Splitwise`) |
| **Backend Runtime** | ASP.NET Core (`.NET 10`) | ASP.NET Core (`.NET 10`) |
| **Database** | SQLite (WAL mode) + Dapper | SQLite (WAL mode) + Dapper |
| **CSV Parsing** | `CsvHelper` (`33.x`) | `CsvHelper` (`33.x`) |
| **Frontend** | Vanilla HTML5 / CSS3 / ES6 Modules (zero CDN) | Vanilla HTML5 / CSS3 / ES6 Modules (zero CDN) |
| **Publish Path** | `C:\inetpub\HomeBudget` | `C:\inetpub\Splitwise` |
| **Data Path** | `C:\ProgramData\HomeBudget\budget.db` | `C:\ProgramData\Splitwise\splitwise.db` |
| **Backups Path** | `C:\ProgramData\HomeBudget\Backups` | `C:\ProgramData\Splitwise\Backups` |
| **DPAPI Keys Path** | `C:\ProgramData\HomeBudget\keys` | `C:\ProgramData\Splitwise\keys` |
| **Local Port** | `8080` (HTTP) / `8443` (HTTPS) | `8081` (HTTP) / `8444` (HTTPS via `mkcert`) |
| **Firewall Scope** | `Private` profile, `LocalSubnet` | `Private` profile, `LocalSubnet` (zero internet access) |

### 3.2 Zero-Internet Guarantee
- Zero external `<script>`, `<link>`, font, icon, or image URLs anywhere in `wwwroot/`.
- All SVG icons and system fonts are bundled locally.
- Strict Content Security Policy (`default-src 'self'; connect-src 'self'`).
- Responsive mobile-friendly UI + `manifest.json` for iOS/Android home-screen pinning on private Wi-Fi.

### 3.3 Authentication & Role-Based Access Control (Admin vs. Frictionless Guest)
1. **Frictionless Guest Mode (Default Entry — Zero Password):**
   - Anyone on the private home LAN opening the site immediately enters **Guest** mode with zero login screen or password friction (an explicit **"Admin Login"** button sits unobtrusively in the navigation bar).
   - **Guest Capabilities (Strictly Enforced Server-Side):**
     - View **only** events where `IsGuestVisible = 1`. Accessing any hidden event ID returns `404 Not Found` (preventing even existence disclosure).
     - View global attendees and **add new attendees** (and assign attendees to guest-visible events).
     - View, **add, and edit individual expenses** inside guest-visible events (care only about attendees, amount, currency, splits, payer, date, title, category, notes).
     - View per-event balances, simplified settlement plans, copyable text summaries, and **record per-event settlements** on guest-visible events.
     - View **Global Balances** computed strictly across `IsGuestVisible = 1` events (private admin events never leak into guest global totals!).
   - **Guest Privacy & Isolation Rules (Hard Backend Guarantees):**
     - All expense API responses served to Guests **omit / strip** `SourceInstitution`, `SourceAccountLabel`, `RawDescription`, `DedupHash`, `UploadBatchId`, and `SourceType`. Even inspecting network JSON payloads reveals zero credit card or bank account details.
     - Guests cannot access CSV upload/staging, event creation/deletion, event guest-visibility toggles, account profiles, backups/restore, or admin settings (`401`/`403` enforced server-side).
2. **Admin Mode (Password-Authenticated):**
   - Protected first-run Admin passphrase setup using a host-local bootstrap token (`C:\ProgramData\Splitwise\setup-token.txt`) and hardened passphrase storage (`PasswordHasher`, `12–128` chars, rate-limited login, lockout after 5 failures, `SecurityStamp` invalidation, DPAPI-encrypted cookie key ring, `HttpOnly` + `SameSite=Lax` cookie, `X-Splitwise-Request: 1` CSRF guard).
   - **Admin Capabilities:** Everything a Guest can do, PLUS:
     - View, create, edit, archive, and delete **all** events, and toggle **`IsGuestVisible`** per event.
     - Upload, filter, review, and commit **Chase, American Express, and Citibank CSV files**; manage saved import account labels; view admin-only credit card/account source badges and filter expenses by source account.
     - Delete expenses (with optional event-scoped or global CSV tombstone) and archive/delete attendees.
     - Record/manage **global cross-event settlements** and view full Global Balances across all events.
     - Manage SQLite backups, restores, and Admin security settings (passphrase change, session sign-out).

---

## 4. Functional Requirements

### FR-1: Global Attendee Database
- Create, edit, and search global attendees (`FullName`, optional `Nickname`, `AvatarColor`, optional `PaymentHandle` e.g. Venmo/Zelle handle, `Notes`, `IsSelf` flag, `IsArchived`).
- Both Admin and Guest can create new attendees and assign them to events; only Admin can archive or delete attendees (hard delete blocked if referenced by expenses/splits/settlements).

### FR-2: Event Management, Guest Visibility & Default Attendees
- Admin creates/edits/archives/deletes events with `Name`, `Description`, `StartDate`, `EndDate`, `Status` (`Active`, `Settled`, `Archived`), `DefaultCurrencyCode` (default `USD`), optional `DefaultExchangeRateToUsd`, and **`IsGuestVisible`** (`0` or `1`, configurable toggle).
- Assign global attendees to an event (with inline quick-add of a new global attendee).
- Each `(EventId, AttendeeId)` record carries **`IsDefaultParticipant`** (`1` by default, toggleable per attendee per event):
  - Pre-selects those attendees on every newly created manual expense and newly staged CSV row for that event.
  - Changing the flag affects future expenses only; historical splits remain untouched.

### FR-3: Credit Card CSV Import (Admin-Only, Event-First)
Adapted from `HomeBudget`'s `CsvParserService` and `IngestionStagingService`:
1. **Supported Institutions & Sign Normalization:**
   - **Chase Credit Card** (`Transaction Date,Post Date,Description,Category,Type,Amount,Memo`): `Type == Payment` or payment keywords → `CreditCardPayoff` (auto-excluded); `Amount < 0` → `Expense` (`+Abs`); `Amount > 0` → `Refund` (`-Abs`).
   - **American Express** (`Date,Description,Amount` or extended columns `Date,Description,Card Member,Account #,Amount,Extended Details,...`): payment keywords → `CreditCardPayoff` (auto-excluded); `Amount > 0` → `Expense` (`+Abs`); `Amount < 0` → `Refund` (`-Abs`).
   - **Citibank** (`Status,Date,Description,Debit,Credit` or single `Amount`): payment keywords → `CreditCardPayoff` (auto-excluded); positive `Debit`/`Amount` → `Expense` (`+Abs`); `Credit` or negative `Debit`/`Amount` → `Refund` (`-Abs`).
   - Auto-detection by header signature with manual override dropdown.
2. **Admin-Only Account Provenance Tracking:**
   - Each upload records `SourceInstitution` (`Chase`, `Amex`, `Citibank`) and an admin-defined `SourceAccountLabel` (e.g., `"Chase Sapphire Reserve"`, `"Citi Premier"`), with reusable saved account presets (`ImportAccounts` table linking account label → institution + default payer attendee) visible **only to Admin**.
3. **Event-First Staging with Effortless Unrelated-Expense Removal (`StagingSessions` in SQLite):**
   - Admin opens an Event → clicks **Import CSV** → selects Account Preset (or Institution + Account Label + Default Payer) and uploads one or more CSV files.
   - Staging session persists in SQLite (survives IIS recycles/refreshes; auto-pruned after 24h).
   - **Fast Removal of Unrelated Charges:**
     - `CreditCardPayoff` rows excluded by default.
     - One-click **Filter to Event Dates** (using `Event.StartDate`–`EndDate` ± configurable 2-day buffer) + **Remove All Outside Event Dates** button.
     - Single-click **`×` Remove** button on each row (with **Undo** / *"Show Removed"* drawer).
     - Bulk actions: **Check/Uncheck Visible**, **Remove Unchecked**, instant merchant/amount search.
     - Removing an unrelated personal row from *Event A* does **not** block it from *Event B* later; optional **"Always Ignore Globally"** tombstone available for recurring personal charges.
   - **Deduplication & Collision Handling:**
     - `BaseDedupHash = SHA256("{Institution}|{AccountLabel}|{PayerId}|{IsoDate}|{RawDescription.ToUpper()}|{AbsUsdAmount:F2}")[..24]`.
     - Same-day identical charges receive `_OCC_2`, `_OCC_3`, flagged `PotentialCollision`.
     - Rows already imported into the current event are flagged `AlreadyImported` and excluded; rows already imported into *another* event show an informational badge (*"Already in [Event Name]"*) to prevent accidental double-billing.
   - **Inline Staging Edits & Atomic Commit:** Adjust title, category, payer, participants (pre-filled with event defaults), currency/exchange rate, and notes per row before committing atomically in a single SQLite transaction (triggering a backup).

### FR-4: Manual Expense Entry, Editing & Bulk Expense Operations (Attendee-Focused)
1. **Single Expense Add & Edit:**
   - Both Admin and Guest (on guest-visible events) can add and edit individual expenses.
   - **No Bank/Account Fields:** Manual Add and Edit forms care **only about attendees** and expense details (`ExpenseDate`, `Title`, `Amount`, `CurrencyCode`, `ExchangeRateToUsd` if non-USD, `ExpenseType` (`Expense`/`Refund`), `Category`, `Notes`, `PayerAttendeeId`, and `Participants` + split configuration).
   - Editing a CSV-imported expense preserves its immutable `SourceInstitution`, `SourceAccountLabel`, `RawDescription`, and `DedupHash` metadata silently in the database.
   - Deleting an expense is Admin-only, with optional event/global tombstone when deleting a CSV-imported expense.
2. **Bulk Expense Selection & Bulk Edit (`v1.1`):**
   - In the Event Detail **Expenses** tab, every expense row includes a selection checkbox, paired with a header **Select All Visible** / **Clear Selection** toggle so users can filter expenses first (by search, payer, participant, category, date, or Admin source account) and act on the matching subset.
   - When one or more expenses are selected, a sticky **Bulk Action Bar** displays the selected count and total USD spend, exposing **Bulk Edit** (Guest + Admin on guest-visible events) and **Bulk Delete** (Admin-only).
   - **Bulk Edit (Opt-In Per Field, Atomic SQLite Transaction):**
     - Only explicitly enabled fields in the Bulk Edit modal are modified; unchecked fields remain untouched on each selected expense.
     - **Attendee-Focused Only:** Bulk Edit contains **zero** bank/credit-card/account inputs and silently preserves every CSV-imported expense's immutable provenance (`SourceType`, `SourceInstitution`, `SourceAccountLabel`, `RawDescription`, `DedupHash`, `UploadBatchId`).
     - Supported bulk mutations:
       - **Change Payer:** Set `PayerAttendeeId` across all selected expenses.
       - **Change Participants & Splits** (3 composable actions, all penny-exact across both `ShareOriginalMinor` and `ShareBaseUsdCents`):
         1. **Replace Split (`Replace`):** Replace participants and split mode (`Equal`, `Percent` summing to 100%, or `Shares` weights) on all selected expenses. *(Exact fixed-dollar splits remain single-expense because selected expenses can have different totals.)*
         2. **Add Attendee(s) (`AddAttendees`):** Add one or more event attendees to each selected expense's existing participant set and recalculate splits equally (or proportionally if already weighted).
         3. **Remove Attendee(s) (`RemoveAttendees`):** Remove one or more attendees from each selected expense's participant set and recalculate splits among remaining participants; atomically rejects the batch with a clear `400 Bad Request` naming any expense that would be left with zero participants.
       - **Change Category:** Set `Category` across all selected expenses.
       - **Change Expense Date:** Set `ExpenseDate` across all selected expenses.
       - **Change Expense Type:** Set `ExpenseType` (`Expense` or `Refund`), cleanly normalizing amount and split signs.
       - **Update Notes:** Replace, append, or clear `Notes` across all selected expenses.
     - Triggers one coalesced backup upon commit.
   - **Bulk Delete (`AdminOnly`, Atomic SQLite Transaction):**
     - Deletes all selected expenses in a single transaction after explicit confirmation showing the selected count.
     - If any selected expenses were CSV-imported, provides a **Tombstone Scope** choice (`None`, `This Event Only`, `Global — Always Ignore`) applied to all CSV-imported rows in the batch so re-uploading statements will not re-import them.
     - Triggers a major SQLite backup (`isMajorOperation: true`).

### FR-5: Multi-Currency & Exchange Rate Resolution
1. **Supported Currencies:** Standard offline `CurrencyCatalog` covering major world currencies (`USD`, `EUR`, `GBP`, `JPY`, `CAD`, `MXN`, `CHF`, `AUD`, `NZD`, `KRW`, `TWD`, `THB`, `SGD`, `HKD`, `INR`, `BRL`, `SEK`, `NOK`, `DKK`, `ISK`, `CZK`, `PLN`, `ZAR`, `TRY`, `AED`, plus custom 3-letter ISO code fallback), aware of minor-unit decimal places (`0` decimals for `JPY`/`KRW`, `2` decimals for `USD`/`EUR`/`GBP`, etc.).
2. **Exchange Rate Resolution Waterfall:**
   - **Priority 1 — CSV-Extracted Exact Rate (`RateSource = 'CsvExact'`):**
     - When parsing Chase/Amex/Citibank CSVs, extract foreign currency amount/code or explicit exchange rate from dedicated columns (`Foreign Spend Amount`, `Exchange Rate`, `Extended Details`, `Memo`, `Description`). Compute implied rate `Abs(BilledUsdAmount) / Abs(ForeignAmount)` and store both `OriginalCurrencyCode`, `OriginalAmountMinor`, `ExchangeRateToUsd`, and exact `BaseUsdCents`.
   - **Priority 2 — Event / Known Average Rate (`RateSource = 'CsvAverage'`):**
     - If a foreign-currency expense does not contain a rate (e.g., manual cash expense in `EUR`, or a CSV row without foreign-amount breakdown, or when rates fluctuate across a trip), automatically suggest/populate the **average exchange rate** calculated from existing confirmed `CsvExact` (or confirmed manual) expenses in that `(EventId, CurrencyCode)`. Clearly display `"Avg from N CSV charges"` and allow manual override.
   - **Priority 3 — Empty for Manual Entry (`RateSource = 'Pending'` / `'Manual'`):**
     - If no rate can be extracted or averaged, leave `ExchangeRateToUsd` **empty (`null`)** so the user can enter it manually now or later.
     - Expenses with `ExchangeRateToUsd == null` still save their original currency amount and original-currency split shares cleanly, are highlighted with a **"Pending Rate"** badge, and are excluded from USD balance math (with an explicit warning count) until a rate is supplied — at which point all USD shares recalculate automatically.
3. **Bulk Rate Helper:** Within an event's currency bar, show detected foreign currencies with their CSV min/max/average rate and a one-click **"Apply Rate to Pending [CUR] Expenses"** action.

### FR-6: Expense Splitting Engine (Equal Default + Unequal Splits)
- Default split mode is **Equal Split**, pre-populated with the event's `IsDefaultParticipant = 1` attendees.
- Full support for **Unequal Splits**:
  - **Exact Amounts** (validated to sum exactly to the expense total in the expense's currency).
  - **Percentages** (validated to sum to `100.00%`).
  - **Shares / Weights** (e.g., `2` shares for a couple, `1` share for a single attendee).
- **Penny-Exact Deterministic Rounding:**
  - All monetary shares stored as integer minor units (`ShareOriginalMinor` + `ShareBaseUsdCents`).
  - Largest-remainder method (tie-broken deterministically by `AttendeeId ASC`) guarantees:
    - `SUM(ShareOriginalMinor) == SignedOriginalAmountMinor`
    - `SUM(ShareBaseUsdCents) == SignedBaseUsdCents` (whenever `ExchangeRateToUsd` is present).

### FR-7: Balances, Optimal Minimum-Transfer Debt Simplification, Settlements & Text Summaries
1. **Per-Event Balances (in Base `USD`, with original-currency spend totals shown):**
   - For each attendee in the event: `TotalPaidUsdCents`, `TotalShareUsdCents`, `EventSettlementsSentUsdCents`, `EventSettlementsReceivedUsdCents`, and `NetBalanceUsdCents = (TotalPaid - TotalShare) + Sent - Received`.
   - Hard invariant: `SUM(NetBalanceUsdCents) == 0`.
2. **Minimum-Payment Simplified Debt Solver:**
   - Computes the strictly minimum number of payments required to settle all non-zero net balances:
     - **Exact Optimal Partition Solver** (for `<= 16` non-zero attendees): partitions non-zero balances into the maximum number of zero-sum subsets `k`, yielding strictly `M - k` transfers (guaranteed minimum possible payment count!).
     - **Exact-Pair + Greedy Fallback** (for `> 16` non-zero attendees): matches exact opposing pairs first, then largest debtor to largest creditor (`<= M - 1` transfers).
3. **Global Balances Across Multiple Events:**
   - Aggregates each attendee's net balance across all active/unsettled events **plus global cross-event settlements (`EventId IS NULL`)**:
     - `GlobalNetUsdCents = SUM(EventNetBalanceUsdCents across included events) + GlobalSettlementsSent - GlobalSettlementsReceived`.
   - For **Admin**: aggregates across all non-archived events (with optional filter to include/exclude specific events).
   - For **Guest**: aggregates **strictly** across `IsGuestVisible = 1` non-archived events.
   - Displays per-attendee drill-down by event AND runs the **Minimum-Payment Simplified Debt Solver** globally so cross-event debts net out automatically!
4. **Recording Settlements (Both Per-Event & Global):**
   - **Per-Event Settlement (`EventId = <id>`):** Recorded inside an event (pre-filled from any suggested transfer, editable for partial or full payments, supports currency + exchange rate, date, method such as Venmo/Zelle/Cash, notes). Updates both the event ledger and global ledger.
   - **Global Settlement (`EventId = NULL`):** Recorded from the Global Balances screen (Admin-only to prevent cross-event interference with hidden events) when settling combined balances across multiple events in one payment.
   - Edit or delete recorded settlements if entered in error.
5. **Copyable Text Summaries & CSV Export:**
   - One-click **Copy Summary** on both **Event Balances** and **Global Balances** generating a clean plain-text message suitable for iMessage/WhatsApp/SMS (showing event/global total spend, per-attendee net status, minimal "Who Pays Whom" transfers, and recipient `PaymentHandle` if configured).
   - One-click **Export Event CSV** (expenses + per-attendee split columns).

### FR-8: Data Integrity, Coalesced Backups & Administration
- SQLite WAL mode, `PRAGMA foreign_keys = ON;`, `PRAGMA busy_timeout = 5000;`.
- Coalesced + major-operation + manual atomic SQLite snapshots (`VACUUM INTO`) in `C:\ProgramData\Splitwise\Backups` (default 15 retained).
- Admin Backup & Restore panel (preserving Admin credentials and security audit logs across restores, matching `HomeBudget v2.9`).

---

## 5. Finalized Decision Summary

| # | Decision Area | Finalized Requirement |
| :--- | :--- | :--- |
| 1 | **Hosting & Network** | Windows 11 IIS + `.NET 10` + SQLite WAL, private home LAN (`LocalSubnet`, HTTPS `:8444` via `mkcert`), zero internet access. |
| 2 | **Access Control** | Password-protected **Admin** (CSV imports, account provenance, event creation/visibility, backups, global settlements) + **Frictionless Guest** (no password; view admin-selected guest-visible events, add attendees, add/edit expenses, record per-event settlements). |
| 3 | **Splitting** | **Equal Split** by default (pre-filled from event default attendees), plus **Unequal Splits** (Exact Amounts, Percentages, Shares/Weights), penny-exact integer math. |
| 4 | **Debt Simplification** | Strictly **Simplified Debts** minimizing total payments sent among attendees (exact optimal zero-sum subset partition solver). |
| 5 | **Settlements & Sharing** | Record actual **per-event** and **global** settlements + one-click **Copy Text Summary** for group texts. |
| 6 | **CSV Import** | **Event-first** workflow for Chase, Amex, Citibank with fast date filtering and effortless one-click/bulk removal of unrelated rows. |
| 7 | **Account Privacy** | Track upload source institution/account per CSV import (**Admin-only** visibility; stripped from Guest APIs). Manual entry and expense editing care **only about attendees**. |
| 8 | **Multi-Currency** | Full multi-currency support with USD base conversion: CSV-extracted rate → event average rate fallback → empty for manual entry. |
