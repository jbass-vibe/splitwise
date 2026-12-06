# Local Splitwise — Bulk Expense Editing Implementation Plan (v1.1 / Wave 6)

**Requirements Baseline:** [docs/requirements.md](requirements.md) (v1.1 — FR-4.2)  
**Checkpoint Tracker:** [docs/checkpoint_status.md](checkpoint_status.md)  
**Base Commit:** `9c07e20` (All `CP-00`–`CP-13` verified)  
**Repository:** `https://github.com/jbass-vibe/splitwise`

---

## 1. Execution Overview: Checkpointed, Swarm-Ready & Fault-Tolerant

This add-on plan implements **Bulk Expense Selection, Bulk Edit (payer, participants/splits, category, date, type, notes), and Admin-Only Bulk Delete (with CSV tombstone options)** across **5 focused checkpoints (`CP-14` through `CP-18`)**.

- **Zero Schema Changes Required:** Uses the existing `Expenses`, `ExpenseSplits`, and `DeletedTransactionHashes` tables in `deploy/schema.sql`.
- **Small-Model & Swarm Friendly:** `CP-15` (backend API + HTTP tests) and `CP-16` (frontend API client + bulk modals) have **100% disjoint file ownership** and can execute in parallel during Wave 6b.
- **Resume Protocol:** Follow [docs/checkpoint_status.md](checkpoint_status.md). Each checkpoint ends with a verification gate and atomic `[CP-XX]` git commit.

### 1.1 Wave 6 Dependency Graph

```mermaid
flowchart TD
    CP13["CP-13 (Verified Baseline)"] --> CP14["CP-14: Bulk DTOs & ExpenseService Bulk Methods (Wave 6a)"]

    CP14 --> CP15["CP-15: Bulk API Endpoints & HTTP RBAC Tests (Wave 6b)"]
    CP14 --> CP16["CP-16: Frontend API Client & Bulk Edit/Delete Modals (Wave 6b)"]

    CP15 --> CP17["CP-17: EventDetail Selection UI, Sticky Action Bar & CSS (Wave 6c)"]
    CP16 --> CP17

    CP17 --> CP18["CP-18: Frontend Verification Extensions & Final Gate (Wave 6d)"]
```

### 1.2 Wave 6 Checkpoint Summary Table

| ID | Wave | Parallelizable With | Depends On | Primary Deliverable | Verification Gate |
| :--- | :---: | :--- | :--- | :--- | :--- |
| `CP-14` | 6a | — | `CP-13` | Bulk DTOs in `DtoModels.cs` + `ExpenseService.BulkUpdateExpensesAsync` / `BulkDeleteExpensesAsync` + unit tests | `dotnet test --filter BulkExpenseServiceTests` |
| `CP-15` | 6b | `CP-16` | `CP-14` | `POST /api/events/{id}/expenses/bulk-update` & `bulk-delete` in `ExpenseEndpoints.cs` + HTTP RBAC/privacy tests | `dotnet test --filter BulkExpenseApiTests` |
| `CP-16` | 6b | `CP-15` | `CP-14` | `api.js` bulk methods + `bulkEditExpenseModal.js` (opt-in Bulk Edit + Admin Bulk Delete modal) | `node --check` on owned JS files |
| `CP-17` | 6c | — | `CP-15`, `CP-16` | Checkboxes, Select All Visible, sticky Bulk Action Bar in `eventDetailView.js` + `styles.css` | `node --check` + `dotnet build Splitwise.sln` |
| `CP-18` | 6d | — | `CP-17` | Extend `tests/frontend_verification.mjs`, run full `dotnet test` + `frontend_verification.mjs`, update docs | Full `dotnet test Splitwise.sln` + `node tests/frontend_verification.mjs` |

---

## 2. Canonical Contracts for Bulk Operations

### 2.1 Request & Response DTOs (`src/Splitwise.Web/Models/DtoModels.cs`)

```csharp
public sealed record BulkSplitUpdateDto(
    string Action, // "Replace" | "AddAttendees" | "RemoveAttendees"
    string? SplitMode, // Required when Action == "Replace": "Equal" | "Percent" | "Shares" (reject "Exact")
    IReadOnlyList<SplitInputDto>? Splits, // Required for "Replace"
    IReadOnlyList<long>? AttendeeIds); // Required for "AddAttendees" or "RemoveAttendees"

public sealed record BulkUpdateExpensesRequest(
    IReadOnlyList<long> ExpenseIds,
    long? PayerAttendeeId = null,
    string? Category = null,
    string? ExpenseDate = null,
    string? ExpenseType = null, // "Expense" | "Refund"
    string? NotesMode = null,   // null | "Replace" | "Append" | "Clear"
    string? Notes = null,
    BulkSplitUpdateDto? SplitUpdate = null);

public sealed record BulkDeleteExpensesRequest(
    IReadOnlyList<long> ExpenseIds,
    string TombstoneScope = "none"); // "none" | "event" | "global"

public sealed record BulkUpdateExpensesResultDto(
    int UpdatedCount,
    IReadOnlyList<ExpenseResponseDto> Expenses);

public sealed record BulkDeleteExpensesResultDto(
    int DeletedCount,
    int TombstonedCount);
```

### 2.2 Service & Transaction Invariants (`ExpenseService`)

1. **Visibility & Ownership Validation:**
   - Verify `EventId` exists AND `(isAdmin || ev.IsGuestVisible)`. Return `null` (`404 Not Found`) otherwise.
   - Deduplicate `ExpenseIds`; reject empty list (`400 Bad Request`).
   - Verify every requested `ExpenseId` belongs to `EventId`; if any ID is missing or belongs to another event, reject the entire batch (`400 Bad Request`) with zero partial writes.
   - Require at least one mutation field to be specified (`PayerAttendeeId`, `Category`, `ExpenseDate`, `ExpenseType`, `NotesMode`, or `SplitUpdate`); otherwise reject (`400 Bad Request`).
2. **Atomic SQLite Transaction (`BEGIN IMMEDIATE`):**
   - All updates or deletes execute inside one transaction; any validation error rolls back cleanly.
3. **Split Recalculation Rules (`SplitUpdate`):**
   - **`Replace`:** Validate `SplitMode` is `Equal`, `Percent`, or `Shares` (explicitly reject `Exact` with a helpful error message). Ensure all referenced `AttendeeId`s are assigned to `EventId` (auto-assign with `IsDefaultParticipant = 0` or validate membership consistent with `UpdateExpenseAsync`). Recompute `ShareOriginalMinor` and (when `SignedBaseUsdCents.HasValue`) `ShareBaseUsdCents` via `SplitCalculatorService` for each expense.
   - **`AddAttendees`:** For each expense, take existing `ExpenseSplits` attendees, union with `AttendeeIds`. If the expense was `Equal`, recalculate equally; if it was `Shares`, add new attendees with weight `1` and recalculate; if it was `Exact` or `Percent`, switch `SplitMode` to `Equal` and recalculate equally so sums remain penny-exact.
   - **`RemoveAttendees`:** For each expense, remove `AttendeeIds` from existing participants. If **any** expense in the batch would have `0` remaining participants, abort and throw `ArgumentException` naming that expense's title/ID (zero partial writes). Otherwise recalculate remaining participants cleanly (preserving `Shares` weights if `Shares`, or `Equal` otherwise).
4. **ExpenseType Sign Flip (`Expense` ↔ `Refund`):**
   - If `ExpenseType` changes sign relative to the existing `SignedOriginalAmountMinor`, negate `SignedOriginalAmountMinor`, `SignedBaseUsdCents` (if non-null), and all split shares (or recompute via `SplitCalculatorService`), preserving exact sum invariants.
5. **Immutable Provenance & Guest Privacy:**
   - `BulkUpdateExpensesAsync` **NEVER** modifies `SourceType`, `SourceInstitution`, `SourceAccountLabel`, `RawDescription`, `DedupHash`, or `UploadBatchId`.
   - Returned `ExpenseResponseDto` list applies the existing `MapExpenseToDto(..., isAdmin)` so Guest callers receive zero CSV/account metadata.
6. **Bulk Delete & Tombstones (`BulkDeleteExpensesAsync`):**
   - `AdminOnly`. Validate `TombstoneScope` is `"none"`, `"event"`, or `"global"`.
   - For each deleted expense that has a non-empty `DedupHash` and `TombstoneScope != "none"`, insert into `DeletedTransactionHashes` (`EventId = eventId` for `"event"`, `EventId = NULL` for `"global"`) using `INSERT OR IGNORE`.
   - Trigger `_backupService.RequestBackupAsync("bulk_expense_delete", isMajorOperation: true, ct)` after commit.
   - For `BulkUpdateExpensesAsync`, trigger `_backupService.RequestBackupAsync("bulk_expense_update", isMajorOperation: false, ct)` after commit.

### 2.3 API Endpoints & Authorization (`ExpenseEndpoints.cs`)

| Route | Method | Access | Behavior |
| :--- | :---: | :---: | :--- |
| `/api/events/{id:long}/expenses/bulk-update` | `POST` | `AllowAnonymous` *(Guest + Admin)* | Checks `AuthService.IsAdmin(principal)`; returns `404` if hidden & Guest; `400` on validation error; `200 OK` with `BulkUpdateExpensesResultDto` (stripped of CSV fields for Guest). Protected by `CsrfAndOriginMiddleware`. |
| `/api/events/{id:long}/expenses/bulk-delete` | `POST` | `RequireAuthorization("AdminOnly")` | Deletes batch + writes optional tombstones; returns `200 OK` with `BulkDeleteExpensesResultDto`. |

---

## 3. Detailed Checkpoint Specifications (`CP-14` → `CP-18`)

### `CP-14`: Bulk DTOs & `ExpenseService` Bulk Update/Delete Methods + Unit Tests
- **Wave:** 6a (Sequential Foundation)
- **Depends On:** `CP-13`
- **Read-Only Context:** `src/Splitwise.Web/Models/DtoModels.cs`, `src/Splitwise.Web/Services/ExpenseService.cs`, `src/Splitwise.Web/Services/SplitCalculatorService.cs`, Section 2.1–2.2 of this plan
- **Strictly Owned Files:**
  - `src/Splitwise.Web/Models/DtoModels.cs` (add bulk DTO records from Section 2.1)
  - `src/Splitwise.Web/Services/ExpenseService.cs` (add `BulkUpdateExpensesAsync` and `BulkDeleteExpensesAsync`)
  - `tests/Splitwise.Tests/BulkExpenseServiceTests.cs` (new xUnit test class)
- **Acceptance Criteria & Gate:**
  - `dotnet test tests/Splitwise.Tests/Splitwise.Tests.csproj --filter FullyQualifiedName~BulkExpenseServiceTests` passes, covering:
    - Bulk change Payer, Category, Date, Notes (`Replace`/`Append`/`Clear`), and `ExpenseType` (`Expense` ↔ `Refund`) with exact sign flipping.
    - Bulk `Replace` splits (`Equal`, `Percent`, `Shares`) preserving penny-exact `SUM(ShareOriginalMinor)` and `SUM(ShareBaseUsdCents)` across multi-currency expenses; rejecting `Exact`.
    - Bulk `AddAttendees` and `RemoveAttendees` recalculating splits cleanly, and atomically rolling back when `RemoveAttendees` would leave any expense with 0 participants.
    - CSV provenance (`SourceInstitution`, `SourceAccountLabel`, `RawDescription`, `DedupHash`) remains unchanged after bulk edit; `isAdmin: false` strips all provenance fields and returns `null` for hidden events.
    - `BulkDeleteExpensesAsync` deletes atomically, writes `event` / `global` tombstones for CSV-imported rows, and ignores manual rows cleanly.
  - Commit: `[CP-14] add bulk expense DTOs, ExpenseService bulk update/delete, and unit tests`
  - Update [docs/checkpoint_status.md](checkpoint_status.md).

---

### `CP-15`: Bulk API Endpoints & HTTP RBAC/Privacy Integration Tests
- **Wave:** 6b *(Parallel with `CP-16`)*
- **Depends On:** `CP-14`
- **Read-Only Context:** `src/Splitwise.Web/Endpoints/ExpenseEndpoints.cs`, `tests/Splitwise.Tests/ApiAndSecurityIntegrationTests.cs`, Section 2.3 of this plan
- **Strictly Owned Files:**
  - `src/Splitwise.Web/Endpoints/ExpenseEndpoints.cs` (map `/expenses/bulk-update` and `/expenses/bulk-delete`)
  - `tests/Splitwise.Tests/BulkExpenseApiTests.cs` (new `WebApplicationFactory<Program>` HTTP integration tests)
- **Acceptance Criteria & Gate:**
  - `dotnet test tests/Splitwise.Tests/Splitwise.Tests.csproj --filter FullyQualifiedName~BulkExpenseApiTests` passes, verifying:
    - Guest can `POST /api/events/{id}/expenses/bulk-update` on a guest-visible event and response JSON contains **zero** `sourceInstitution`/`sourceAccountLabel`/`rawDescription`/`Chase`/`Amex`/`Citibank`.
    - Guest gets `404` on `bulk-update` for a hidden event (`IsGuestVisible = 0`).
    - Guest gets `401`/`403` on `POST /api/events/{id}/expenses/bulk-delete`.
    - Missing `X-Splitwise-Request: 1` header returns `403`.
    - Admin can run both `bulk-update` and `bulk-delete` (with `tombstoneScope: "event"`).
  - Commit: `[CP-15] wire bulk expense API endpoints and HTTP RBAC/privacy integration tests`
  - Update [docs/checkpoint_status.md](checkpoint_status.md).

---

### `CP-16`: Frontend API Client Methods & Bulk Edit / Bulk Delete Modals
- **Wave:** 6b *(Parallel with `CP-15`)*
- **Depends On:** `CP-14`
- **Read-Only Context:** `src/Splitwise.Web/wwwroot/js/api.js`, `src/Splitwise.Web/wwwroot/js/components/expenseModal.js`, `src/Splitwise.Web/wwwroot/js/components/modal.js`, `src/Splitwise.Web/wwwroot/js/formatters.js`
- **Strictly Owned Files:**
  - `src/Splitwise.Web/wwwroot/js/api.js` (add `bulkUpdateExpenses(eventId, payload)` and `bulkDeleteExpenses(eventId, payload)`)
  - `src/Splitwise.Web/wwwroot/js/components/bulkEditExpenseModal.js` (exports `openBulkEditExpenseModal({ event, selectedExpenses, onSaved })` and `openBulkDeleteExpensesModal({ event, selectedExpenses, isAdmin, onDeleted })`):
    - **Zero bank/card/account inputs.**
    - Opt-in toggle checkboxes per section: **Change Payer**, **Change Participants / Splits** (`Replace` with `Equal` / `Percent` / `Shares` + `Defaults`/`All`/`Clear` chips, OR `Add Attendees`, OR `Remove Attendees`), **Change Category**, **Change Date**, **Change Type (`Expense`/`Refund`)**, **Update Notes (`Replace`/`Append`/`Clear`)**.
    - Live client-side validation (at least 1 field checked, Percent sums to 100%, Shares > 0, at least 1 attendee selected).
    - `openBulkDeleteExpensesModal`: shows selected count, and if any selected expense has `sourceType === 'CsvImport'`, displays the **Tombstone Scope** selector (`None`, `This Event Only`, `Global — Always Ignore`).
- **Acceptance Criteria & Gate:**
  - `node --check src/Splitwise.Web/wwwroot/js/api.js src/Splitwise.Web/wwwroot/js/components/bulkEditExpenseModal.js` exits `0`.
  - Zero raw `innerHTML` with user data; zero bank/card/account inputs.
  - Commit: `[CP-16] add bulk expense API client methods and Bulk Edit/Delete modals`
  - Update [docs/checkpoint_status.md](checkpoint_status.md).

---

### `CP-17`: Event Detail Multi-Select UI, Sticky Bulk Action Bar & Responsive Styles
- **Wave:** 6c (Sequential Frontend Integration)
- **Depends On:** `CP-15`, `CP-16`
- **Read-Only Context:** `src/Splitwise.Web/wwwroot/js/views/eventDetailView.js`, `src/Splitwise.Web/wwwroot/js/components/bulkEditExpenseModal.js`, `src/Splitwise.Web/wwwroot/css/styles.css`
- **Strictly Owned Files:**
  - `src/Splitwise.Web/wwwroot/js/views/eventDetailView.js`:
    - Maintain `selectedExpenseIds = new Set()` scoped to the active filtered expense list (pruning IDs no longer in the filtered list when filters change).
    - Add a **Select All Visible** checkbox in the Expenses table header (with indeterminate state when partially selected) and a checkbox column on every expense row.
    - Render a sticky **Bulk Action Bar** above the table whenever `selectedExpenseIds.size > 0`: shows `"N selected"` + total selected USD amount, **Bulk Edit** button (opens `openBulkEditExpenseModal`), **Bulk Delete** button (Admin-only, opens `openBulkDeleteExpensesModal`), and **Clear** button.
    - Refresh expenses + balances + event summary cleanly and clear selection after bulk edit or bulk delete succeeds.
  - `src/Splitwise.Web/wwwroot/css/styles.css` (add clean, mobile-responsive `.bulk-action-bar`, `.expense-row-selected`, and `.bulk-section` styles)
- **Acceptance Criteria & Gate:**
  - `node --check src/Splitwise.Web/wwwroot/js/views/eventDetailView.js` exits `0`.
  - `dotnet build Splitwise.sln` exits `0`.
  - Commit: `[CP-17] integrate multi-select checkboxes and sticky bulk action bar into EventDetailView`
  - Update [docs/checkpoint_status.md](checkpoint_status.md).

---

### `CP-18`: Verification Suite Extensions, Full Test Gate & Docs Sync
- **Wave:** 6d (Final Release Gate)
- **Depends On:** `CP-17`
- **Read-Only Context:** `tests/frontend_verification.mjs`, `README.md`, `docs/checkpoint_status.md`
- **Strictly Owned Files:**
  - `tests/frontend_verification.mjs` (add explicit check that `bulkEditExpenseModal.js` exists, passes syntax/XSS checks, and contains zero bank/credit-card/account inputs)
  - `README.md` (mention bulk expense edit & bulk delete under Core Capabilities)
- **Acceptance Criteria & Gate:**
  - `dotnet test Splitwise.sln --verbosity normal` → 100% pass (0 failed, 0 warnings).
  - `node tests/frontend_verification.mjs` → exits `0`.
  - Commit: `[CP-18] extend frontend verification for bulk edit and finalize Wave 6`
  - Update [docs/checkpoint_status.md](checkpoint_status.md) marking `CP-14`–`CP-18` = `VERIFIED` and push `origin/main`.
