namespace Splitwise.Web.Models;

public sealed class UserEntity
{
    public long UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string DisplayName { get; set; } = "Administrator";
    public string Role { get; set; } = "Admin";
    public string SecurityStamp { get; set; } = string.Empty;
    public int FailedLoginAttempts { get; set; }
    public string? LockoutEndUtc { get; set; }
    public bool IsActive { get; set; } = true;
    public string? LastLoginAt { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
}

public sealed class SecurityAuditLog
{
    public long AuditLogId { get; set; }
    public string TimestampUtc { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string Outcome { get; set; } = string.Empty;
    public string? ActorUsername { get; set; }
    public string? SourceIp { get; set; }
    public string? Details { get; set; }
}

public sealed class SettingEntity
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

public sealed class Attendee
{
    public long AttendeeId { get; set; }
    public string FullName { get; set; } = string.Empty;
    public string? Nickname { get; set; }
    public string AvatarColor { get; set; } = "#2563EB";
    public string? PaymentHandle { get; set; }
    public string? Notes { get; set; }
    public bool IsSelf { get; set; }
    public bool IsArchived { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
}

public sealed class EventEntity
{
    public long EventId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? StartDate { get; set; }
    public string? EndDate { get; set; }
    public string Status { get; set; } = "Active";
    public string DefaultCurrencyCode { get; set; } = "USD";
    public decimal? DefaultExchangeRateToUsd { get; set; }
    public bool IsGuestVisible { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
}

public sealed class EventAttendee
{
    public long EventId { get; set; }
    public long AttendeeId { get; set; }
    public bool IsDefaultParticipant { get; set; } = true;
    public string AddedAt { get; set; } = string.Empty;
}

public sealed class ImportAccount
{
    public long ImportAccountId { get; set; }
    public string AccountLabel { get; set; } = string.Empty;
    public string Institution { get; set; } = string.Empty;
    public long? DefaultPayerAttendeeId { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
}

public sealed class ExpenseEntity
{
    public long ExpenseId { get; set; }
    public long EventId { get; set; }
    public long PayerAttendeeId { get; set; }
    public string ExpenseDate { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Category { get; set; } = "General";
    public string ExpenseType { get; set; } = "Expense";
    public string SplitMode { get; set; } = "Equal";
    public string OriginalCurrencyCode { get; set; } = "USD";
    public long SignedOriginalAmountMinor { get; set; }
    public decimal? ExchangeRateToUsd { get; set; }
    public string RateSource { get; set; } = "BaseUsd";
    public long? SignedBaseUsdCents { get; set; }
    public string? Notes { get; set; }

    // Admin-only provenance columns (NEVER serialized to Guest responses)
    public string SourceType { get; set; } = "Manual";
    public string? SourceInstitution { get; set; }
    public string? SourceAccountLabel { get; set; }
    public string? RawDescription { get; set; }
    public string? DedupHash { get; set; }
    public string? UploadBatchId { get; set; }

    public string CreatedAt { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
}

public sealed class ExpenseSplitEntity
{
    public long ExpenseSplitId { get; set; }
    public long ExpenseId { get; set; }
    public long AttendeeId { get; set; }
    public long ShareOriginalMinor { get; set; }
    public long? ShareBaseUsdCents { get; set; }
    public decimal? SplitInputValue { get; set; }
}

public sealed class SettlementEntity
{
    public long SettlementId { get; set; }
    public long? EventId { get; set; }
    public long FromAttendeeId { get; set; }
    public long ToAttendeeId { get; set; }
    public string SettlementDate { get; set; } = string.Empty;
    public string CurrencyCode { get; set; } = "USD";
    public long OriginalAmountMinor { get; set; }
    public decimal ExchangeRateToUsd { get; set; } = 1.0m;
    public long BaseUsdCents { get; set; }
    public string? PaymentMethod { get; set; }
    public string? Notes { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
}

public sealed class StagingSessionEntity
{
    public string StagingSessionId { get; set; } = string.Empty;
    public long EventId { get; set; }
    public string Institution { get; set; } = string.Empty;
    public string AccountLabel { get; set; } = string.Empty;
    public long DefaultPayerAttendeeId { get; set; }
    public string FileNamesJson { get; set; } = "[]";
    public string CandidatesJson { get; set; } = "[]";
    public string CreatedAt { get; set; } = string.Empty;
}

public sealed class DeletedTransactionHash
{
    public long TombstoneId { get; set; }
    public string DedupHash { get; set; } = string.Empty;
    public long? EventId { get; set; }
    public string Institution { get; set; } = string.Empty;
    public string? AccountLabel { get; set; }
    public string RawDescription { get; set; } = string.Empty;
    public string TransactionDate { get; set; } = string.Empty;
    public long AmountUsdCents { get; set; }
    public string DeletedAt { get; set; } = string.Empty;
}
