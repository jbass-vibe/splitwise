-- Local Splitwise Canonical SQLite Schema
-- Connection PRAGMAs enforced by SqliteConnectionFactory:
--   PRAGMA journal_mode = WAL;
--   PRAGMA foreign_keys = ON;
--   PRAGMA busy_timeout = 5000;
--   PRAGMA synchronous = NORMAL;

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
    ImportAccountId        INTEGER PRIMARY KEY AUTOINCREMENT,
    AccountLabel           TEXT    NOT NULL UNIQUE COLLATE NOCASE, -- e.g. "Chase Sapphire Reserve"
    Institution            TEXT    NOT NULL CHECK (Institution IN ('Chase', 'Amex', 'Citibank')),
    DefaultPayerAttendeeId INTEGER NULL REFERENCES Attendees(AttendeeId) ON DELETE SET NULL,
    CreatedAt              TEXT    NOT NULL DEFAULT (datetime('now'))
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
