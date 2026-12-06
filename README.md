# Local Splitwise

A strictly local, offline event expense-splitting web application built to run on Windows 11 IIS alongside [`HomeBudget`](https://github.com/jbass-vibe/HomeBudget), with zero internet exposure.

## Current Project Status

- **Phase:** Requirements Definition (`Draft v0.1`)
- **Requirements Document:** [docs/requirements.md](docs/requirements.md)

## Planned Core Capabilities

1. **Event-Based Expense Tracking:** Create and manage separate events (trips, dinners, outings) with independent expense logs and ledgers.
2. **Global Attendee Database:** Maintain a reusable directory of people who can be assigned across multiple events, with per-event **Default Participant** flags.
3. **Credit Card CSV Import & Manual Entry:** Import and review transactions from **Chase**, **American Express**, and **Citibank** CSV statements (using SQLite-persisted staging, deduplication, and skip/tombstone safety inspired by `HomeBudget`) alongside manual expense entry.
4. **Flexible Fair Splitting:** Assign a **Payer** and **Participants** (pre-filled from event defaults) per expense with penny-exact accounting.
5. **Automated Calculations & Settlements:** Compute exact per-attendee totals (paid, fair share, net owed/owing) and clear "who pays whom" settlement plans.
