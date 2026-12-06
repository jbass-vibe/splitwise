# Local Splitwise — Requirements Document (Draft v0.2)

**Status:** Draft v0.2 — Updated with Round 1 Decisions; 3 Refinement Questions Remaining  
**Target Environment:** Windows 11 PC + Private Home LAN (Zero Internet Access)  
**Reference Architecture:** Aligned with [`HomeBudget`](https://github.com/jbass-vibe/HomeBudget) (Windows 11 IIS + ASP.NET Core `.NET 10` + SQLite WAL + Offline ES6 Frontend)  
**Repository:** `https://github.com/jbass-vibe/splitwise`

---

## 1. Executive Summary & Goals

This project is a strictly local, offline recreation of **Splitwise** designed to run on a Windows 11 PC alongside the existing `HomeBudget` local web application. It enables the user to track shared spending across discrete **events** (trips, dinners, group outings), manage a reusable **global database of attendees**, import credit card transactions from **Chase, American Express, and Citibank CSVs** or enter expenses manually, split costs fairly among attendees with event-level defaults, and automatically compute exact net balances and settlement instructions ("who owes whom").

### Primary Design Principles
1. **Strictly Offline / No Internet Exposure:** All backend APIs, database files, JavaScript, CSS, and icons are served locally with zero external CDNs, cloud dependencies, or outbound network calls.
2. **Co-Existence with `HomeBudget`:** Uses the same proven Windows 11 IIS + ASP.NET Core (`.NET 10`) + SQLite (WAL mode) stack so the user does not need to maintain a second runtime ecosystem, while remaining completely isolated in its own IIS Site, Application Pool, port, SQLite database, and backup directory.
3. **Penny-Exact Accounting:** All monetary amounts are stored and calculated in **integer cents** to eliminate floating-point drift, with deterministic remainder allocation guaranteeing exact zero-sum balances.
4. **Proven CSV Ingestion Safety:** Adapts `HomeBudget`'s two-step persistent SQLite staging, bank-specific sign normalization, merchant cleaning, deduplication hashing, and skip/tombstone protection to an event-splitting workflow.

---

## 2. Domain Terminology

To keep the UI, API, and database unambiguous (including refining "owner" vs. "borrowers"), the application uses the following canonical terms:

| Term | Definition | Notes |
| :--- | :--- | :--- |
| **Event** | A discrete trip, outing, dinner, or group activity (e.g., *"Tahoe Ski Trip 2026"*). | Contains its own assigned attendees, expenses, settlements, and balance ledger. |
| **Attendee** | A person stored in the global directory who can participate in multiple events. | Can be archived without breaking historical event math. |
| **Default Event Attendee** | An attendee assigned to an event with `IsDefaultParticipant = true`. | Automatically pre-selected in the split whenever a new expense is created or imported into that event. |
| **Payer** *(replaces "Owner")* | The single attendee who fronted the money / paid the merchant (e.g., the credit card holder or cash payer). | Industry-standard Splitwise terminology ("Paid by"). |
| **Participants** *(or "Split Among")* | The set of attendees sharing the cost of an expense. | Usually includes the **Payer** (whose own share cancels out), but also supports paying *purely on behalf of others* (Payer excluded from Participants). |
| **Borrowers** *(or "Debtors")* | Participants **other than the Payer** who owe their assigned split share of an expense to the Payer. | Derived directly from `(Participants \ {Payer})`. |
| **Settlement** | A recorded repayment from one attendee to another (e.g., Venmo/Zelle/cash transfer) to settle event balances. | Reduces the payer's debt and the recipient's credit toward \$0.00. |

> **Example:** Alice pays \$100.00 for dinner shared equally among Alice, Bob, Charlie, and Dave (4 Participants = \$25.00 each). Alice is the **Payer** (\$100.00 paid, \$25.00 own share → net **+\$75.00 owed to Alice**). Bob, Charlie, and Dave are the **Borrowers** (each owes Alice \$25.00 → net **-\$25.00** each). If Alice instead paid \$100.00 *only* for Bob and Charlie's lift tickets (Alice unchecked from Participants), Bob and Charlie each owe Alice \$50.00 (Alice net **+\$100.00**).

---

## 3. Target Runtime, Hosting & Offline Architecture

To align seamlessly with the existing `HomeBudget` deployment on Windows 11:

| Component | `HomeBudget` (Existing) | `Local Splitwise` (Proposed) |
| :--- | :--- | :--- |
| **Web Server** | Windows 11 IIS | Windows 11 IIS (separate Site & App Pool: `Splitwise`) |
| **Backend Runtime** | ASP.NET Core (`.NET 10`) | ASP.NET Core (`.NET 10`) |
| **Database** | SQLite (WAL mode) + Dapper | SQLite (WAL mode) + Dapper |
| **CSV Parsing** | `CsvHelper` (`33.x`) | `CsvHelper` (`33.x`) |
| **Frontend** | Vanilla HTML5 / CSS3 / ES6 Modules (zero CDN) | Vanilla HTML5 / CSS3 / ES6 Modules (zero CDN) |
| **Publish Path** | `C:\inetpub\HomeBudget` | `C:\inetpub\Splitwise` |
| **Data Path** | `C:\ProgramData\HomeBudget\budget.db` | `C:\ProgramData\Splitwise\splitwise.db` |
| **Backups Path** | `C:\ProgramData\HomeBudget\Backups` | `C:\ProgramData\Splitwise\Backups` |
| **Local Port** | `8080` (HTTP) / `8443` (HTTPS) | `8081` (HTTP) / `8444` (HTTPS) *(configurable)* |
| **Network Scope** | LAN-Only (`LocalSubnet`) | **Private Home LAN-Only (`LocalSubnet`)** — accessible from PC and phones/tablets on home Wi-Fi (auth/HTTPS pending *Question #6*) |

### No-Internet Guarantee & Private LAN Posture
- No external `<script>`, `<link>`, font, icon, or image URLs anywhere in `wwwroot/`.
- All SVG icons and system font stacks are bundled locally.
- Windows Defender Firewall rule restricts inbound traffic strictly to the `Private` network profile and `LocalSubnet` (never `Public` or internet-routable).
- Responsive mobile-friendly UI (including PWA manifest support for phone home-screen bookmarking, matching `HomeBudget`).

---

## 4. Functional Requirements

### FR-1: Global Attendee Database
1. **Create Attendee:** Add a person globally with:
   - `FullName` (required, unique case-insensitive display identity or disambiguated via nickname)
   - `Nickname` / `ShortName` (optional, compact label for split chips and tables)
   - `AvatarColor` (auto-assigned or customizable hex color for visual scanning)
   - `PaymentHandle` (optional free-text note, e.g., `@alice-venmo` or Zelle phone/email for convenience when settling up)
   - `Notes` (optional)
   - `IsSelf` flag (optional designation for the PC owner, used to pre-select default Payer on CSV uploads and manual entries)
2. **Edit Attendee:** Update any profile field; updates reflect across all events automatically.
3. **Archive / Unarchive Attendee:** Attendees referenced by historical expenses or settlements cannot be hard-deleted (to preserve ledger integrity); instead they can be archived so they no longer clutter new-event pickers while remaining intact on past events. Unreferenced attendees may be hard-deleted.
4. **Search & Sort:** Instant client/server search across global attendees, with summary counts of events attended and (optionally) net balance across active events.

### FR-2: Event Management & Attendee Assignment
1. **Create / Edit Event:**
   - `Name` (required, e.g., *"Napa Wine Weekend"*)
   - `Description` / `Notes` (optional)
   - `StartDate` and `EndDate` (optional ISO dates — also used to power quick date-range filtering during CSV imports)
   - `Status`: `Active`, `Settled`, or `Archived`
   - `CurrencyCode` (default `USD`; multi-currency behavior pending *Open Question #5*)
2. **Assign Global Attendees to an Event:**
   - Add one or more attendees from the global database to an event (and allow quick-creating a new global attendee inline from the event setup modal).
   - Remove an attendee from an event **only if** they have no expenses paid, split shares, or settlements in that event (otherwise prompt to reassign/edit those expenses first).
3. **Event-Level Default Attendees (`IsDefaultParticipant`):**
   - Each event-attendee link stores an `IsDefaultParticipant` boolean (default `true` when adding someone to an event, toggleable at any time).
   - Example use case: 6 friends attend a cabin weekend; 5 stay all 3 nights (`IsDefaultParticipant = true`), while 1 friend drops by for Saturday dinner only (`IsDefaultParticipant = false`).
   - Every new manual expense or newly staged CSV row for that event automatically pre-selects all attendees with `IsDefaultParticipant = true`.
   - Changing an attendee's default flag affects **future** expenses only and never silently alters existing historical expenses.
4. **Delete / Archive Event:** Archiving hides completed events from the default active view while keeping records queryable; deleting an event requires confirmation and triggers an automatic pre-delete SQLite backup.

### FR-3: Credit Card CSV Import (Chase, American Express, Citibank)
Adapted directly from `HomeBudget`'s `CsvParserService` and `IngestionStagingService`:

1. **Supported Institutions & Normalization Rules:**
   - **Chase Credit Card** (Headered CSV: `Transaction Date,Post Date,Description,Category,Type,Amount,Memo`):
     - `Type == "Payment"` OR payment description keywords (`PAYMENT THANK YOU`, `AUTOMATIC PAYMENT`, `ONLINE PAYMENT`, `AUTOPAY`) → `CreditCardPayoff` (auto-unchecked / skipped by default).
     - `Amount < 0` (non-payment) → `Expense`, stored as positive `Abs(Amount)`.
     - `Amount > 0` (non-payment) → `Refund`, stored as negative `-Abs(Amount)`.
   - **American Express** (Headered CSV: `Date,Description,Amount` or `Date,Description,Card Member,Account #,Amount`):
     - Payment keywords (`ONLINE PAYMENT`, `AUTOPAY PAYMENT`, `MOBILE PAYMENT`, `PAYMENT - THANK YOU`, `PAYMENT RECEIVED`) → `CreditCardPayoff` (auto-unchecked).
     - `Amount > 0` (non-payment) → `Expense`, stored as positive `Abs(Amount)`.
     - `Amount < 0` (non-payment) → `Refund`, stored as negative `-Abs(Amount)`.
   - **Citibank Credit Card** (Headered CSV: `Status,Date,Description,Debit,Credit` OR single `Amount` column):
     - Payment keywords (`CITI AUTOPAY`, `ONLINE PAYMENT`, `AUTOPAY`, `PAYMENT THANK YOU`) → `CreditCardPayoff` (auto-unchecked).
     - Positive `Debit` (or positive `Amount`) → `Expense`, stored as positive `Abs(Amount)`.
     - Populated `Credit` (or negative `Debit`/`Amount`, non-payment) → `Refund`, stored as negative `-Abs(Amount)`.
   - **Format Auto-Detection + Manual Override:** Auto-detect bank format from CSV headers (matching `HomeBudget` logic), while allowing the user to explicitly select Chase / Amex / Citibank before upload.
2. **Merchant Name Cleaning:**
   - Normalize noisy bank strings (stripping `#1234`, `*CODE`, redundant numeric IDs and spacing) into a clean default `Title / CleanMerchantName`, while preserving immutable `RawDescription` for auditability and deduplication.
3. **Event-First, SQLite-Persisted Staging Workflow (`StagingSessions`):**
   - **Event-First Flow:** The user opens a specific Event and clicks **Import Credit Card CSV** so every staged row is scoped directly to that event (pre-populated with that event's Default Attendees).
   - Step 1 (**Upload & Configure**): Select one or more CSV files, Institution (auto-detect or manual override for Chase / Amex / Citibank), and **Cardholder / Default Payer** (from Global Attendees, defaulting to `IsSelf` if set).
   - Step 2 (**Fast Filtering & Removal of Unrelated Expenses**):
     - Staging session is persisted in SQLite so IIS App Pool recycles or browser refreshes never lose in-progress work (auto-pruned after 24 hours).
     - **Date-Range Quick Filter:** Automatically offers a one-click filter matching the event's `StartDate`–`EndDate` (with adjustable ±2 day buffer for delayed posting dates), plus custom date-range pickers, to immediately isolate trip/event dates from a full monthly statement.
     - **Effortless Removal of Unrelated Rows:**
       - `CreditCardPayoff` rows are automatically excluded/hidden by default.
       - Single-click **Remove (`×`)** button per row to discard personal/unrelated charges from the staging list (with **Undo** / *"Show removed rows"* toggle in case of accidental click).
       - **Select All / Unselect All** and **Remove All Unselected** / **Remove Outside Event Dates** bulk actions for clearing dozens of personal charges in one click.
       - Instant search filter by merchant/description or min/max amount to quickly find specific event charges.
       - Removing an unrelated row from *Event A*'s staging does **not** block it from being imported into *Event B* later (event-scoped deduplication), while an explicit *"Always Ignore (e.g., recurring personal charge)"* option can tombstone it globally if desired.
     - **Inline Pre-Commit Editing:** For any kept row, the user can edit `Title`, `Category`, `Payer`, `Notes`, and **Participants** (pre-filled with the event's default attendees) before committing.
     - **Deduplication & Collision Handling:**
       - Compute deterministic `BaseDedupHash = SHA256("{Institution}|{PayerId}|{IsoDate}|{RawDescription.ToUpper()}|{AbsAmount:F2}")[..24]`.
       - Multiple identical charges on the same day receive `_OCC_2`, `_OCC_3`, etc., and are flagged `PotentialCollision` for explicit review rather than silently dropped.
       - Rows already imported into the current event are marked `AlreadyImported` and excluded by default; rows already imported into *another* event show an informational badge (e.g., *"Imported in Tahoe Trip"*) to prevent accidental double-billing across events.
     - **Refund / Credit Support:** When a merchant refund row is kept for import, it is committed as a negative expense (`Refund`) that credits the assigned participants proportionally against what they owe the Payer.
   - Step 3 (**Atomic Commit**): All kept rows are inserted in a single SQLite transaction along with their split allocations, triggering an automatic database backup.

### FR-4: Manual Expense Entry & Expense Management
1. **Add Manual Expense:**
   - Required fields: `Event`, `ExpenseDate`, `Title / Description`, `Amount` (> \$0.00), `Payer` (any event attendee), and at least 1 `Participant`.
   - Optional fields: `ExpenseType` (`Expense` default, or `Refund/Credit`), `Category` (e.g., *Lodging, Food & Dining, Groceries, Drinks, Transport/Gas, Flights, Activities/Tickets, Supplies, Other*), `Notes`.
   - Participants automatically default to all attendees with `IsDefaultParticipant = true` in the selected event.
2. **Edit & Delete Expenses:**
   - Full inline/modal editing of date, title, amount, payer, category, notes, and split participants/amounts.
   - Editing an imported CSV expense preserves its original `RawDescription`, `SourceInstitution`, and `DedupHash` provenance.
   - Deleting an imported expense offers an optional checkbox: *"Remember as ignored for this event in future CSV imports (tombstone)"*.
3. **Expense List Filtering & Search:**
   - Filter an event's expenses by Payer, Participant, Category, Source (`Manual` vs. `Chase`/`Amex`/`Citibank`), Expense Type (`Expense` vs. `Refund`), Date Range, and instant text search across title, raw description, and notes.
   - Sort by Date (newest/oldest), Amount (highest/lowest), Payer, or Title.

### FR-5: Expense Splitting Engine
1. **Per-Expense Attendee Assignment:**
   - Quick-select participant chips for every attendee in the event.
   - Convenience controls: **Defaults**, **Select All**, **Clear**.
   - Live split preview showing each participant's exact calculated share and each borrower's amount owed to the Payer before saving.
2. **Split Modes (Equal by Default + Unequal Splits Supported):**
   - **Equal Split *(Default)*:** Divides `AmountCents` evenly among the `N` selected participants.
   - **Unequal Split — Exact Amounts:** Enter exact dollar/cent amounts per participant, validated to sum exactly to `AmountCents` with a live *"Remaining: \$X.XX"* counter.
   - **Unequal Split — Percentages:** Enter percentages per participant, validated to sum to `100.00%`, converted cleanly to exact integer cents.
   - **Unequal Split — Shares / Weights:** Assign relative shares per participant (e.g., `2` shares for a couple, `1` share for a single attendee, or `1.5` shares), converted cleanly to exact integer cents.
   - **Unequal Split — Itemized + Shared Tax/Tip *(Optional helper within Exact Amounts)*:** Allow entering each participant's subtotal and distributing shared tax/tip proportionally.
3. **Deterministic Penny-Rounding Invariant:**
   - Let `base = floor(AmountCents / N)` and `rem = AmountCents % N` (for equal splits; largest-remainder method for percentages/shares; mirrored symmetrically for refunds).
   - Remainder pennies (always `< N`) are assigned +1¢ each deterministically (e.g., largest fractional remainder first, tie-broken by `AttendeeId ASC`) and clearly displayed in the preview.
   - **Hard Database & Service Invariant:** For every expense, `SUM(ExpenseSplits.ShareCents) == Expenses.SignedAmountCents`.

### FR-6: Balance Calculations, Minimum-Transfer Debt Simplification & Global Roll-Up
1. **Event Summary Metrics:**
   - Total Event Spend (net of imported/manual refunds).
   - Total Expense Count & Total Unsettled Amount.
2. **Per-Attendee Event Balance Table:**
   For every attendee in the event, compute and display:
   - **Total Paid:** Sum of signed expense amounts where `PayerAttendeeId == attendee` (excludes settlements).
   - **Total Fair Share:** Sum of `ExpenseSplits.ShareCents` where `AttendeeId == attendee`.
   - **Net Balance:** `(TotalPaid - TotalShare) + SettlementsSent - SettlementsReceived`
     - **Positive (`> $0.00`):** Highlighted in green — *"Is owed \$X.XX"*.
     - **Negative (`< $0.00`):** Highlighted in red/amber — *"Owes \$X.XX"*.
     - **Zero (`$0.00`):** Highlighted neutral — *"Settled up"*.
   - **Zero-Sum Invariant:** Across all attendees in an event, `SUM(NetBalanceCents) == 0` is verified on every calculation.
3. **Minimum-Payment Simplified Debt Algorithm ("Who Pays Whom"):**
   - **Goal:** Minimize the total number of payments sent among attendees to settle all net balances to \$0.00.
   - **Algorithm Specification:**
     - Filter out attendees with `NetBalanceCents == 0`.
     - **Exact-Subset / Optimal Min-Transfer Solver (for typical event sizes `<= 16` active non-zero attendees):** Partition non-zero balances into the maximum number of zero-sum subsets (using exact subset-sum dynamic programming / branch-and-bound), because `k` disjoint zero-sum subsets require exactly `M - k` payments (strictly minimizing total transfers—for example, if Alice is owed \$40, Bob is owed \$20, Charlie owes \$40, and Dave owes \$20, it pairs Charlie→Alice and Dave→Bob in 2 payments instead of 3!).
     - **Greedy Fallback (`> 16` active non-zero attendees):** Match exact equal-and-opposite pairs first, then iteratively match largest debtor with largest creditor (producing at most `M - 1` payments).
   - Clickable breakdown drill-down: clicking any attendee displays the exact list of expenses contributing to their paid/share totals.
4. **Cross-Event Global Balance per Attendee:**
   - Dedicated **Global Balances** view (and summary column in the Global Attendees directory) showing each attendee's net balance aggregated across all active/unsettled events.
   - Displays a per-attendee drill-down showing which specific events contribute to their global balance (e.g., *Tahoe Trip: -\$45.00*, *Vegas Weekend: +\$30.00* → **Global Net: -\$15.00**).
   - Computes global simplified transfers across unsettled events so an attendee who owes/is owed across multiple events sees the minimum combined payment(s) needed *(settlement scope pending Open Question #7)*.
5. **Recording Settlements & Offline Summary Export *(Pending Open Question #7)*:**
   - Optional recording of partial/full repayments (`FromAttendee`, `ToAttendee`, `Amount`, `Date`, `Method/Notes`).
   - One-click **Copy Text Summary** (human-readable event or global settlement breakdown) and **Export CSV**.

### FR-7: Data Integrity, Backups & Maintenance (Inspired by `HomeBudget`)
1. **SQLite WAL Mode & Foreign Keys:** All connections enforce `PRAGMA journal_mode = WAL;`, `PRAGMA foreign_keys = ON;`, and `PRAGMA busy_timeout = 5000;`.
2. **Automated Coalesced & Manual Backups:**
   - Uses `VACUUM INTO` atomic SQLite snapshots stored in `C:\ProgramData\Splitwise\Backups`.
   - Automatic backup triggered on major operations (CSV commit, event delete, restore) with configurable coalescing and retention limit (default: 15 retained snapshots).
   - Settings/Admin panel to create a manual backup on demand, view/download backups, and restore from a snapshot (creating an automatic pre-restore safety snapshot first).

---

## 5. Non-Functional Requirements

| Category | Requirement |
| :--- | :--- |
| **Offline / Zero Internet** | 100% functional with network adapter disconnected. Zero external HTTP requests from browser or server. |
| **Data Accuracy** | All currency values persisted as `INTEGER` cents (`long` in C#). Zero floating-point arithmetic in split or balance calculations. |
| **Security** | Parameterized SQL via Dapper everywhere; XSS-safe DOM rendering (textContent / strict escaping); CSV upload size limits and validation; LAN firewall restricted to `LocalSubnet`; authentication/HTTPS configured per *Open Question #6*. |
| **Usability** | Fast keyboard-friendly manual entry; one-click staging cleanup for unrelated CSV rows; clear visual distinction between Payer vs. Participants; color coding for Owed (green) vs. Owes (red); mobile-responsive LAN UI. |
| **Performance** | Event & global balance recalculation < 50ms for 1,000+ expenses and 50 attendees; optimal min-transfer solver < 50ms; CSV staging of 500+ rows < 500ms. |
| **Maintainability & Testing** | Full automated xUnit test suite covering Chase/Amex/Citi CSV parsers, deduplication/tombstones, equal & unequal penny-rounding invariants, balance calculations, optimal min-transfer debt simplification, global roll-ups, and SQLite persistence, plus a PowerShell IIS deployment script modeled on `Deploy-HomeBudget.ps1`. |

---

## 6. Preliminary Conceptual Data Model (Draft v0.2)

> *Schema details (such as authentication tables, currency columns, card profiles, and global vs. per-event settlement fields) will be finalized after resolving the 3 remaining Open Questions below.*

```mermaid
erDiagram
    Attendees ||--o{ EventAttendees : "attends"
    Events ||--o{ EventAttendees : "has"
    Events ||--o{ Expenses : "contains"
    Attendees ||--o{ Expenses : "pays (Payer)"
    Expenses ||--|{ ExpenseSplits : "divided into"
    Attendees ||--o{ ExpenseSplits : "participates in"
    Events ||--o{ Settlements : "settled via"
    Attendees ||--o{ Settlements : "pays (From)"
    Attendees ||--o{ Settlements : "receives (To)"
    Events ||--o{ StagingSessions : "stages CSV into"

    Attendees {
        int AttendeeId PK
        text FullName
        text Nickname
        text AvatarColor
        text PaymentHandle
        int IsSelf
        int IsArchived
        text CreatedAt
    }
    Events {
        int EventId PK
        text Name
        text Description
        text StartDate
        text EndDate
        text Status
        text CurrencyCode
        text CreatedAt
    }
    EventAttendees {
        int EventId PK,FK
        int AttendeeId PK,FK
        int IsDefaultParticipant
        text AddedAt
    }
    Expenses {
        int ExpenseId PK
        int EventId FK
        int PayerAttendeeId FK
        text ExpenseDate
        text Title
        text RawDescription
        int SignedAmountCents
        text ExpenseType
        text SplitMode
        text Category
        text SourceType
        text SourceInstitution
        text DedupHash
        text Notes
        text CreatedAt
        text UpdatedAt
    }
    ExpenseSplits {
        int ExpenseSplitId PK
        int ExpenseId FK
        int AttendeeId FK
        int ShareCents
        real SplitInputValue
    }
    Settlements {
        int SettlementId PK
        int EventId FK
        int FromAttendeeId FK
        int ToAttendeeId FK
        int AmountCents
        text SettlementDate
        text PaymentMethod
        text Notes
    }
```

Additional supporting tables (mirrored from `HomeBudget`):
- `StagingSessions` (`StagingSessionId`, `EventId`, `Institution`, `DefaultPayerAttendeeId`, `FileNamesJson`, `CandidatesJson`, `CreatedAt`)
- `DeletedTransactionHashes` (`DedupHash`, `EventId`, `Institution`, `RawDescription`, `TransactionDate`, `AmountCents`, `DeletedAt`)
- `Settings` (`Key`, `Value`)

---

## 7. Decision Log & Remaining Refinement Questions (Draft v0.2 → v1.0)

### Confirmed Decisions (Round 1)
1. **Private Home LAN Access:** Accessible from Windows 11 PC and phones/devices on private home LAN (`LocalSubnet` firewall scope, zero internet exposure).
2. **Splitting Modes:** Equal split by default, with full support for unequal splits (exact amounts, percentages, shares/weights).
3. **Debt Simplification:** Strictly **Simplified Debts** minimizing the total number of payments sent among attendees.
4. **CSV Import Workflow:** **Event-first** workflow with fast filtering and easy one-click/bulk removal of expenses unrelated to the event.
5. **Balances:** Both **per-event balances** and a **global balance per attendee** rolling up money owed across multiple events.

### 3 Remaining Questions to Finalize v1.0
6. **LAN Login & HTTPS Security:** On your private home LAN, do you want **no login** (instant frictionless access on your PC and phone over HTTP/LAN), OR **password login + `mkcert` HTTPS** (like `HomeBudget v2.9`, reusing your existing `mkcert` Root CA on your phone)?
7. **Settlement Recording & Global Netting Behavior:**
   - Do you want to **record actual repayments/settlements** (e.g., marking when Bob Venmos Alice \$40 partially or in full so balances tick down to \$0.00) plus a **Copy Text Summary** button for group texts?
   - When an attendee spans multiple events (e.g., Bob owes Alice \$30 in Trip A and Alice owes Bob \$20 in Trip B), should settlements be recorded **per-event only**, or also support recording a single **global settlement** (e.g., Bob pays Alice \$10 net across both trips)?
8. **Currency & Reusable Card Profiles:**
   - Is **USD-only** sufficient, or do you need **multi-currency support** (e.g., entering an exchange rate for an international trip/expense)?
   - During CSV import, do you want saved **Card Profiles** (e.g., *"My Chase Sapphire" → Chase + Payer: You*, *"Partner's Amex" → Amex + Payer: Partner*) so uploads automatically remember the bank and default payer, or just a simple Bank + Payer selector on each upload?

