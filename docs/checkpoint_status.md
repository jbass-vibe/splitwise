# Checkpoint Execution & Resumability Tracker

Use this ledger to track progress across implementation sessions, lightweight models, or parallel agent swarms.  
**Rule:** A checkpoint may only be marked `VERIFIED` after its Verification Gate exits `0` and its atomic `[CP-XX]` commit is created.

## Resume Protocol (After Token Limit or Agent Error)
1. Run `git status` and `git log --oneline -n 15`.
2. Compare committed `[CP-XX]` tags against the table below.
3. If uncommitted partial edits remain from an interrupted checkpoint, either complete that checkpoint and run its Verification Gate, or reset uncommitted changes (`git checkout -- . && git clean -fd`) and restart only that checkpoint.
4. Pick the next `NOT_STARTED` checkpoint(s) whose `Depends On` checkpoints are all `VERIFIED`.

---

## Checkpoint Status Table

| Checkpoint | Wave | Depends On | Status | Commit SHA | Verification Gate | Notes |
| :--- | :---: | :--- | :---: | :---: | :--- | :--- |
| `CP-00` Solution, Models & Schema DDL | 0 | — | `VERIFIED` | — | `dotnet build Splitwise.sln` | Scaffolded .NET 10 solution, models, CurrencyCatalog, schema.sql |
| `CP-01` SQLite Factory, Initializer & Backups | 0 | `CP-00` | `VERIFIED` | `pending` | `dotnet test --filter DatabaseAndBackupTests` | 6/6 tests pass; WAL/FK/PRAGMAs, idempotent schema, VACUUM INTO & identity-preserving restore |
| `CP-02` Auth, Guest Context, CSRF & RateLimit | 1 | `CP-01` | `VERIFIED` | `pending` | `dotnet test --filter AuthServiceTests` | 7/7 tests pass; Admin setup/login/lockout/rotation, Guest context, CSRF & rate limiting |
| `CP-03` Split Engine & Multi-Currency Service | 1 | `CP-01` | `VERIFIED` | `pending` | `dotnet test --filter SplitAndCurrencyTests` | 10/10 tests pass; penny-exact Equal/Exact/Percent/Shares & 3-tier currency rate waterfall |
| `CP-04` Min-Transfer Solver, Balances & Summaries | 1 | `CP-01` | `VERIFIED` | `pending` | `dotnet test --filter BalanceAndDebtTests` | 9/9 tests pass; exact bitmask min-transfer solver, event/global balances, settlements & text/CSV summaries |
| `CP-05` Chase/Amex/Citi CSV Parser & Rate Extract | 1 | `CP-00` | `VERIFIED` | `pending` | `dotnet test --filter CsvParserServiceTests` | 11/11 tests pass; Chase/Amex/Citi auto-detect, sign normalization, FX extraction & sample CSVs |
| `CP-06` Attendee, Event & Expense Services | 2 | `CP-01`, `CP-03` | `VERIFIED` | `ba7751d` | `dotnet test --filter DomainServicesIntegrationTests` | 6/6 tests pass; Attendee, Event & Expense services with Guest privacy projection |
| `CP-07` Event-First CSV Staging & Commit Service | 2 | `CP-01`, `CP-03`, `CP-05` | `VERIFIED` | `pending` | `dotnet test --filter CsvStagingIntegrationTests` | 6/6 tests pass; event-first CSV staging, import account presets & atomic commit |
| `CP-08` Modular API Endpoints & RBAC Tests | 3 | `CP-02`, `CP-04`, `CP-06`, `CP-07` | `VERIFIED` | `pending` | `dotnet test Splitwise.sln` | 61/61 tests pass (55 unit/domain + 6 HTTP RBAC/privacy/CSRF integration tests) |
| `CP-09` Offline Frontend Shell, CSS & API Client | 4a | `CP-08` | `VERIFIED` | `pending` | `node --check` + `dotnet build` | Offline SPA shell, manifest, responsive CSS, api.js, formatters.js, modal/toast, hash router |
| `CP-10` Events Dashboard & Global Attendees UI | 4b | `CP-09` | `VERIFIED` | `pending` | `node --check` (owned JS) | Events dashboard, Guest visibility toggle, eventModal, and Global Attendees directory verified |
| `CP-11` Event Detail, Splits, Balances & Global UI | 4b | `CP-09` | `VERIFIED` | `pending` | `node --check` (owned JS) | Event Detail, multi-currency expenseModal (zero bank/card inputs), settlementModal, and Global Balances UI verified |
| `CP-12` Admin CSV Staging & Admin Panel UI | 4b | `CP-09` | `VERIFIED` | `pending` | `node --check` (owned JS) | Admin CSV staging UI, Admin backup/security panel, and login/setup modal verified |
| `CP-13` E2E Verification, IIS Deploy & Runbooks | 5 | `CP-10`, `CP-11`, `CP-12` | `VERIFIED` | `9c07e20` | `dotnet test` + `node tests/frontend_verification.mjs` | 61/61 backend/integration tests pass; frontend_verification.mjs passes; live HTTP smoke test verified; IIS deploy script & runbooks added |
| `CP-14` Bulk DTOs & `ExpenseService` Bulk Methods | 6a | `CP-13` | `VERIFIED` | `2c2053d` | `dotnet test --filter BulkExpenseServiceTests` | 9/9 BulkExpenseServiceTests + 70/70 Splitwise.sln pass |
| `CP-15` Bulk API Endpoints & HTTP RBAC Tests | 6b | `CP-14` | `VERIFIED` | `e7ed9a9` | `dotnet test --filter BulkExpenseApiTests` | Parallel Wave 6b |
| `CP-16` Frontend API Client & Bulk Edit/Delete Modals | 6b | `CP-14` | `VERIFIED` | `f7e1c63` | `node --check` (owned JS) | Parallel Wave 6b |
| `CP-17` EventDetail Multi-Select & Sticky Action Bar | 6c | `CP-15`, `CP-16` | `VERIFIED` | `beb7f61` | `node --check` + `dotnet build` | Multi-select checkboxes, Select All, sticky bulk action bar, and responsive styling integrated into EventDetailView |
| `CP-18` Frontend Verification & Wave 6 Final Gate | 6d | `CP-17` | `VERIFIED` | `105d15c` | `dotnet test` + `node tests/frontend_verification.mjs` | 76/76 Splitwise.sln tests + frontend_verification.mjs pass; Wave 6 Final Release Gate |
