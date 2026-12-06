# Local Splitwise

A strictly local, offline event expense-splitting web application built to run on Windows 11 IIS alongside [`HomeBudget`](https://github.com/jbass-vibe/HomeBudget), accessible on your private home Wi-Fi LAN with zero internet exposure.

## Current Project Status

- **Phase:** Requirements Finalized (`v1.0`) & Implementation Plan Ready for Review (Pre-Code)
- **Requirements Document (v1.0):** [docs/requirements.md](docs/requirements.md)
- **Implementation Plan (Checkpointed & Swarm-Ready):** [docs/implementation_plan.md](docs/implementation_plan.md)
- **Checkpoint Status Ledger:** [docs/checkpoint_status.md](docs/checkpoint_status.md)

## Planned Core Capabilities

1. **Event-Based Tracking & Guest Visibility:** Create events with independent ledgers; Admin controls which events are visible to frictionless **Guest** users on the private home LAN.
2. **Global Attendee Database & Defaults:** Reusable attendee directory with per-event **Default Participant** toggles.
3. **Admin-Only Event-First Credit Card CSV Import:** Import and stage **Chase**, **American Express**, and **Citibank** statements with fast filtering/removal of unrelated charges, deduplication/tombstones, and Admin-only source account tracking (completely hidden from Guests; manual entry/edit cares only about attendees).
4. **Multi-Currency & Flexible Fair Splits:** Default equal splits plus exact/percent/share unequal splits in integer minor units, with automatic CSV exchange rate extraction, event average fallback, and manual rate entry.
5. **Minimum-Payment Simplified Debts & Settlements:** Exact minimum-transfer settlement solver for both **per-event** and **cross-event global balances**, recorded per-event/global settlements, and one-click **Copy Text Summaries** for group texts.
