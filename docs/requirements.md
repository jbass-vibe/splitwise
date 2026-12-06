# Local Splitwise — Requirements Document (Draft v0.1)

**Status:** Draft — Pending Requirements Refinement  
**Target Environment:** Windows 11 PC (Local-Only, Zero Internet Access)  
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
| **Network Scope** | LAN-Only (`LocalSubnet`) | Strictly `127.0.0.1` (localhost-only) OR LAN-Only (`LocalSubnet`) — *see Open Question #1* |

### No-Internet Guarantee
- No external `<script>`, `<link>`, font, icon, or image URLs anywhere in `wwwroot/`.
- All SVG icons and system font stacks are bundled locally.
- Windows Firewall rules (if LAN-accessible) restrict inbound traffic strictly to the `Private` profile and `LocalSubnet` (never `Public` or internet-routable), or bind strictly to `127.0.0.1` if localhost-only is selected.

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
3. **Two-Step SQLite-Persisted Staging Workflow (`StagingSessions`):**
   - Step 1 (**Upload & Configure**): Select CSV file(s), Institution (auto-detect or manual), **Cardholder / Default Payer** (from Global Attendees, defaulting to `IsSelf` if set), and Target Event (or Inbox multi-event mode — *see Open Question #4*).
   - Step 2 (**Review, Filter & Select**):
     - Staging session is persisted in SQLite so IIS App Pool recycles or browser refreshes never lose in-progress work (auto-pruned after 24 hours).
     - **Date-Range Quick Filter:** One-click filter to show only transactions falling within the event's `StartDate`–`EndDate` (with an adjustable ±2 day buffer for delayed card posting dates).
     - **Type Filter & Bulk Selection:** `CreditCardPayoff` rows are hidden/unchecked by default; `Expense` and `Refund` rows can be filtered, searched, and checked/unchecked individually or in bulk.
     - **Inline Pre-Commit Editing:** For any selected row, the user can edit `Title`, `Category`, `Payer`, `Notes`, and **Participants** (pre-filled with the event's default attendees) right in the staging table before committing.
     - **Deduplication & Collision Handling:**
       - Compute deterministic `BaseDedupHash = SHA256("{Institution}|{PayerId}|{IsoDate}|{RawDescription.ToUpper()}|{AbsAmount:F2}")[..24]`.
       - Multiple identical charges on the same day receive `_OCC_2`, `_OCC_3`, etc., and are flagged `PotentialCollision` for explicit review rather than silently dropped.
       - Rows already imported into the target event (or globally, depending on Q4) are marked `AlreadyImported` and unchecked by default.
       - Rows explicitly marked **Ignore Permanently** are recorded in `DeletedTransactionHashes` (tombstone) so re-uploading an overlapping statement skips them automatically.
     - **Refund / Credit Support:** When a merchant refund row is selected for import, it is committed as a negative expense (`Refund`) that credits the assigned participants proportionally against what they owe the Payer.
   - Step 3 (**Atomic Commit**): All selected rows are inserted in a single SQLite transaction along with their split allocations, triggering a coalesced/major database backup.

### FR-4: Manual Expense Entry & Expense Management
1. **Add Manual Expense:**
   - Required fields: `Event`, `ExpenseDate`, `Title / Description`, `Amount` (> \$0.00), `Payer` (any event attendee), and at least 1 `Participant`.
   - Optional fields: `ExpenseType` (`Expense` default, or `Refund/Credit`), `Category` (e.g., *Lodging, Food & Dining, Groceries, Drinks, Transport/Gas, Flights, Activities/Tickets, Supplies, Other*), `Notes`.
   - Participants automatically default to all attendees with `IsDefaultParticipant = true` in the selected event.
2. **Edit & Delete Expenses:**
   - Full inline/modal editing of date, title, amount, payer, category, notes, and split participants/amounts.
   - Editing an imported CSV expense preserves its original `RawDescription`, `SourceInstitution`, and `DedupHash` provenance.
   - Deleting an imported expense offers an optional checkbox: *"Remember as ignored for future CSV imports (tombstone)"*.
3. **Expense List Filtering & Search:**
   - Filter an event's expenses by Payer, Participant, Category, Source (`Manual` vs. `Chase`/`Amex`/`Citibank`), Expense Type (`Expense` vs. `Refund`), Date Range, and instant text search across title, raw description, and notes.
   - Sort by Date (newest/oldest), Amount (highest/lowest), Payer, or Title.

### FR-5: Expense Splitting Engine
1. **Per-Expense Attendee Assignment:**
   - Quick-select participant chips for every attendee in the event.
   - Convenience controls: **Defaults**, **Select All**, **Clear**.
   - Live split preview showing each participant's exact calculated share and each borrower's amount owed to the Payer before saving.
2. **Split Modes:**
   - **Equal Split (Core Requirement):** Divides `AmountCents` evenly among the `N` selected participants.
   - **Unequal Split Modes *(Pending Open Question #2)*:**
     - *Exact Amounts:* Enter exact dollar/cent amounts per participant (validated to equal `AmountCents` with live "Remaining: \$X.XX" indicator).
     - *Percentages:* Enter percentage per participant (validated to sum to 100.00%).
     - *Shares / Weights:* Assign integer/decimal weights (e.g., 2 shares for a couple, 1 share for a single attendee).
     - *Optional Proportional Tax & Tip:* Enter item subtotals per person + shared tax/tip distributed proportionally.
3. **Deterministic Penny-Rounding Invariant:**
   - Let `base = floor(AmountCents / N)` and `rem = AmountCents % N` (for positive expenses; mirrored symmetrically for refunds).
   - The `rem` extra pennies (always `< N`) are assigned +1¢ each in a deterministic, repeatable order (e.g., ordered by `AttendeeId ASC`, prioritizing non-payer participants or strict `AttendeeId ASC` — clearly displayed in the UI).
   - **Hard Database & Service Invariant:** For every expense, `SUM(ExpenseSplits.ShareCents) == Expenses.SignedAmountCents`.

### FR-6: Balance Calculations, Settlement & Export
1. **Event Summary Metrics:**
   - Total Event Spend (net of imported/manual refunds).
   - Total Expense Count & Unsettled Balance Total.
2. **Per-Attendee Balance Table:**
   For every attendee in the event, compute and display:
   - **Total Paid:** Sum of signed expense amounts where `PayerAttendeeId == attendee` (excludes settlements).
   - **Total Fair Share:** Sum of `ExpenseSplits.ShareCents` where `AttendeeId == attendee`.
   - **Settlements Sent / Received:** Recorded repayments paid or received by this attendee.
   - **Net Balance:** `(TotalPaid - TotalShare) + SettlementsSent - SettlementsReceived`
     - **Positive (`> $0.00`):** Highlighted in green — *"Is owed \$X.XX"*.
     - **Negative (`< $0.00`):** Highlighted in red/amber — *"Owes \$X.XX"*.
     - **Zero (`$0.00`):** Highlighted neutral — *"Settled up"*.
   - **Zero-Sum Invariant:** Across all attendees in an event, `SUM(NetBalanceCents) == 0` is verified on every calculation.
3. **Who Pays Whom (Settlement Plan):**
   - **Simplified Debt Plan (Greedy Minimum-Transfer Algorithm):** Matches largest debtor with largest creditor iteratively to produce the minimum number of transfers required to settle the entire event (at most `N - 1` transfers for `N` attendees).
   - **Direct Pairwise Breakdown *(Pending Open Question #3)*:** Shows exact direct obligations between each pair of attendees based on who paid whose expenses.
   - Clickable breakdown drill-down: clicking any attendee or transfer displays the exact list of expenses contributing to that balance.
4. **Recording Settlements *(Pending Open Question #3)*:**
   - One-click **"Record Settlement"** button next to any suggested transfer (pre-fills From, To, and exact Amount, editable for partial payments, with Date and Payment Method/Note such as Venmo/Zelle/Cash).
   - Edit or delete recorded settlements if entered in error.
5. **Offline Summary Export:**
   - **Copy Text Summary** button generating a clean, human-readable summary of event totals, per-person net balances, and who pays whom (ready to paste into iMessage/WhatsApp/email).
   - **Export Event CSV** (all expenses + per-attendee split matrix) for spreadsheet archival.
6. **Cross-Event Global Balances *(Pending Open Question #5)*:**
   - Optional Global Dashboard showing each attendee's net balance summed across all active events with per-event breakdown.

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
| **Security** | Parameterized SQL via Dapper everywhere; XSS-safe DOM rendering (textContent / strict escaping); CSV upload size limits and validation; authentication/HTTPS configured per *Open Question #1*. |
| **Usability** | Fast keyboard-friendly manual entry; clear visual distinction between Payer vs. Participants; clear color coding for Owed (green) vs. Owes (red); responsive desktop + mobile layout. |
| **Performance** | Event balance recalculation < 50ms for 1,000+ expenses and 50 attendees; CSV staging of 500+ rows < 500ms. |
| **Maintainability & Testing** | Full automated xUnit test suite covering Chase/Amex/Citi CSV parsers, deduplication/tombstones, penny-rounding invariants, balance calculations, debt simplification, and SQLite persistence, plus a PowerShell IIS deployment script modeled on `Deploy-HomeBudget.ps1`. |

---

## 6. Preliminary Conceptual Data Model (Draft v0.1)

> *Schema details (such as multi-currency columns, authentication tables, or cross-event inbox fields) will be finalized after resolving the 5 Open Questions below.*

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

## 7. Open Questions to Refine Requirements (Draft v0.1 → v1.0)

Before finalizing the requirements and writing the implementation plan and code, the following 5 decisions need user confirmation:

1. **Localhost-Only vs. Home LAN & Authentication:** Should the app be accessible strictly on your Windows 11 PC (`127.0.0.1` localhost-only, no login needed), or also from phones/devices on your private home Wi-Fi LAN (like `HomeBudget`, with Windows Firewall `LocalSubnet`, optional `mkcert` HTTPS, and optional password login)?
2. **Splitting Modes Beyond Equal Split:** Is **Equal Split** enough for v1, or should we include **Unequal Splits** (Exact Amounts, Percentages, Shares/Weights like 2x for a couple) and/or proportional **Tax & Tip** splitting right away?
3. **Debt Simplification & Settlement Tracking:** For "who owes whom", do you prefer **Simplified Debts** (minimizing total transfers across the group), **Direct Pairwise Debts** (exact person-to-person totals), or a **toggle between both**? And should the app support **recording settlement payments** (marking partial/full repayments) plus a copyable text summary?
4. **CSV Import Workflow for Mixed Monthly Statements:** Since a monthly credit card CSV mixes personal charges with event charges, do you prefer:
   - **Event-First:** Open an event → import CSV → filter by date range → check only rows for that event, OR
   - **Inbox-First:** Upload a monthly CSV once into a central staging inbox and assign different rows to *different* events in one pass?
5. **Cross-Event Balances & Currency:** Should balances stay **strictly per-event** (each event settles independently), or also include a **Global Balance roll-up** across all unsettled events per attendee? And is **USD-only** sufficient, or do you need **multi-currency** support for international trips?
