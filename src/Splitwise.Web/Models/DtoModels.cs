using System.Text.Json.Serialization;

namespace Splitwise.Web.Models;

// --- Auth DTOs ---
public sealed record AuthStatusDto(
    bool IsSetupRequired,
    bool IsAdmin,
    string Role,
    string DisplayName,
    bool RequireHttps);

public sealed record SetupAdminRequest(
    string SetupToken,
    string Username,
    string Password,
    string? DisplayName);

public sealed record LoginRequest(
    string Username,
    string Password,
    bool RememberMe);

public sealed record ChangePasswordRequest(
    string CurrentPassword,
    string NewPassword);

// --- Attendee DTOs ---
public sealed record AttendeeDto(
    long AttendeeId,
    string FullName,
    string? Nickname,
    string AvatarColor,
    string? PaymentHandle,
    string? Notes,
    bool IsSelf,
    bool IsArchived,
    string CreatedAt,
    string UpdatedAt);

public sealed record CreateAttendeeRequest(
    string FullName,
    string? Nickname,
    string? AvatarColor,
    string? PaymentHandle,
    string? Notes,
    bool IsSelf = false);

public sealed record UpdateAttendeeRequest(
    string FullName,
    string? Nickname,
    string AvatarColor,
    string? PaymentHandle,
    string? Notes,
    bool IsSelf);

// --- Event DTOs ---
public sealed record EventAttendeeDto(
    long AttendeeId,
    string FullName,
    string? Nickname,
    string AvatarColor,
    string? PaymentHandle,
    bool IsDefaultParticipant,
    string AddedAt);

public sealed record EventSummaryDto(
    long EventId,
    string Name,
    string? Description,
    string? StartDate,
    string? EndDate,
    string Status,
    string DefaultCurrencyCode,
    decimal? DefaultExchangeRateToUsd,
    bool IsGuestVisible,
    int AttendeeCount,
    int ExpenseCount,
    long TotalSpendUsdCents,
    int PendingRateCount,
    string CreatedAt,
    string UpdatedAt);

public sealed record EventDetailDto(
    long EventId,
    string Name,
    string? Description,
    string? StartDate,
    string? EndDate,
    string Status,
    string DefaultCurrencyCode,
    decimal? DefaultExchangeRateToUsd,
    bool IsGuestVisible,
    IReadOnlyList<EventAttendeeDto> Attendees,
    int ExpenseCount,
    long TotalSpendUsdCents,
    int PendingRateCount,
    string CreatedAt,
    string UpdatedAt);

public sealed record CreateEventRequest(
    string Name,
    string? Description,
    string? StartDate,
    string? EndDate,
    string DefaultCurrencyCode,
    decimal? DefaultExchangeRateToUsd,
    bool IsGuestVisible,
    IReadOnlyList<AddEventAttendeeRequest>? InitialAttendees);

public sealed record UpdateEventRequest(
    string Name,
    string? Description,
    string? StartDate,
    string? EndDate,
    string Status,
    string DefaultCurrencyCode,
    decimal? DefaultExchangeRateToUsd,
    bool IsGuestVisible);

public sealed record UpdateEventVisibilityRequest(bool IsGuestVisible);

public sealed record AddEventAttendeeRequest(
    long? AttendeeId,
    string? NewAttendeeFullName,
    string? NewAttendeeNickname,
    string? NewAttendeePaymentHandle,
    bool IsDefaultParticipant = true);

public sealed record UpdateEventAttendeeDefaultRequest(bool IsDefaultParticipant);

// --- Expense & Split DTOs ---
public sealed record SplitInputDto(
    long AttendeeId,
    decimal? Value);

public sealed record ExpenseSplitDto(
    long ExpenseSplitId,
    long AttendeeId,
    string AttendeeName,
    string AvatarColor,
    long ShareOriginalMinor,
    long? ShareBaseUsdCents,
    decimal? SplitInputValue);

public sealed record CreateExpenseRequest(
    long PayerAttendeeId,
    string ExpenseDate,
    string Title,
    string Category,
    string ExpenseType,
    string SplitMode,
    string OriginalCurrencyCode,
    decimal OriginalAmountMajor,
    decimal? ExchangeRateToUsd,
    string? Notes,
    IReadOnlyList<SplitInputDto> Splits);

public sealed record UpdateExpenseRequest(
    long PayerAttendeeId,
    string ExpenseDate,
    string Title,
    string Category,
    string ExpenseType,
    string SplitMode,
    string OriginalCurrencyCode,
    decimal OriginalAmountMajor,
    decimal? ExchangeRateToUsd,
    string? Notes,
    IReadOnlyList<SplitInputDto> Splits);

public sealed class ExpenseResponseDto
{
    public long ExpenseId { get; init; }
    public long EventId { get; init; }
    public long PayerAttendeeId { get; init; }
    public string PayerName { get; init; } = string.Empty;
    public string ExpenseDate { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public string ExpenseType { get; init; } = "Expense";
    public string SplitMode { get; init; } = "Equal";
    public string OriginalCurrencyCode { get; init; } = "USD";
    public long SignedOriginalAmountMinor { get; init; }
    public decimal? ExchangeRateToUsd { get; init; }
    public string RateSource { get; init; } = "BaseUsd";
    public long? SignedBaseUsdCents { get; init; }
    public string? Notes { get; init; }
    public IReadOnlyList<ExpenseSplitDto> Splits { get; init; } = [];
    public string CreatedAt { get; init; } = string.Empty;
    public string UpdatedAt { get; init; } = string.Empty;

    // Admin-only provenance fields: MUST be null and omitted for Guest callers
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceType { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceInstitution { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceAccountLabel { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RawDescription { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DedupHash { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UploadBatchId { get; init; }
}

// --- Currency & Exchange Rate DTOs ---
public sealed record EventCurrencyStatsDto(
    string CurrencyCode,
    int TotalCount,
    int CsvExactCount,
    int PendingCount,
    decimal? MinRateToUsd,
    decimal? MaxRateToUsd,
    decimal? AverageRateToUsd);

public sealed record EventExchangeRatesResponseDto(
    long EventId,
    int TotalPendingCount,
    IReadOnlyList<EventCurrencyStatsDto> Currencies);

public sealed record ApplyExchangeRateRequest(
    string CurrencyCode,
    decimal? ExchangeRateToUsd,
    bool UseCsvAverage = false);

public sealed record ApplyExchangeRateResponseDto(
    string CurrencyCode,
    decimal AppliedRateToUsd,
    string RateSource,
    int UpdatedExpenseCount);

// --- Balance, Solver & Settlement DTOs ---
public sealed record AttendeeBalanceDto(
    long AttendeeId,
    string FullName,
    string? Nickname,
    string AvatarColor,
    string? PaymentHandle,
    long TotalPaidUsdCents,
    long TotalShareUsdCents,
    long SettlementsSentUsdCents,
    long SettlementsReceivedUsdCents,
    long NetBalanceUsdCents);

public sealed record SuggestedTransferDto(
    long FromAttendeeId,
    string FromAttendeeName,
    long ToAttendeeId,
    string ToAttendeeName,
    string? ToPaymentHandle,
    long AmountUsdCents);

public sealed record EventBalanceDto(
    long EventId,
    string EventName,
    long TotalSpendUsdCents,
    int PendingRateCount,
    IReadOnlyList<AttendeeBalanceDto> Balances,
    IReadOnlyList<SuggestedTransferDto> SuggestedTransfers);

public sealed record EventNetBreakdownDto(
    long EventId,
    string EventName,
    long NetBalanceUsdCents);

public sealed record GlobalAttendeeBalanceDto(
    long AttendeeId,
    string FullName,
    string? Nickname,
    string AvatarColor,
    string? PaymentHandle,
    long EventsNetUsdCents,
    long GlobalSettlementsSentUsdCents,
    long GlobalSettlementsReceivedUsdCents,
    long GlobalNetUsdCents,
    IReadOnlyList<EventNetBreakdownDto> EventBreakdown);

public sealed record GlobalBalanceDto(
    IReadOnlyList<long> IncludedEventIds,
    int TotalPendingRateCount,
    IReadOnlyList<GlobalAttendeeBalanceDto> Balances,
    IReadOnlyList<SuggestedTransferDto> SuggestedTransfers);

public sealed record SettlementDto(
    long SettlementId,
    long? EventId,
    string? EventName,
    long FromAttendeeId,
    string FromAttendeeName,
    long ToAttendeeId,
    string ToAttendeeName,
    string SettlementDate,
    string CurrencyCode,
    long OriginalAmountMinor,
    decimal ExchangeRateToUsd,
    long BaseUsdCents,
    string? PaymentMethod,
    string? Notes,
    string CreatedAt);

public sealed record CreateSettlementRequest(
    long FromAttendeeId,
    long ToAttendeeId,
    string SettlementDate,
    string CurrencyCode,
    decimal OriginalAmountMajor,
    decimal? ExchangeRateToUsd,
    string? PaymentMethod,
    string? Notes);

public sealed record UpdateSettlementRequest(
    long FromAttendeeId,
    long ToAttendeeId,
    string SettlementDate,
    string CurrencyCode,
    decimal OriginalAmountMajor,
    decimal? ExchangeRateToUsd,
    string? PaymentMethod,
    string? Notes);

// --- CSV Staging & Admin DTOs ---
public sealed record ImportAccountDto(
    long ImportAccountId,
    string AccountLabel,
    string Institution,
    long? DefaultPayerAttendeeId,
    string? DefaultPayerName,
    string CreatedAt);

public sealed record CreateImportAccountRequest(
    string AccountLabel,
    string Institution,
    long? DefaultPayerAttendeeId);

public sealed record StagingCandidateDto(
    string CandidateId,
    string TransactionDate,
    string RawDescription,
    string CleanedTitle,
    string Category,
    string Classification, // Expense, Refund, CreditCardPayoff
    string OriginalCurrencyCode,
    long SignedOriginalAmountMinor,
    decimal? ExchangeRateToUsd,
    string RateSource,
    long? SignedBaseUsdCents,
    string DedupHash,
    bool IsAlreadyImportedInCurrentEvent,
    string? AlreadyImportedOtherEventName,
    bool IsTombstoned,
    bool IsPotentialCollision,
    bool IsIncludedByDefault,
    long PayerAttendeeId,
    string SplitMode,
    IReadOnlyList<SplitInputDto> Splits);

public sealed record StagingSessionDto(
    string StagingSessionId,
    long EventId,
    string Institution,
    string AccountLabel,
    long DefaultPayerAttendeeId,
    IReadOnlyList<string> FileNames,
    IReadOnlyList<StagingCandidateDto> Candidates,
    string CreatedAt);

public sealed record CommitStagingItemDto(
    string CandidateId,
    bool Keep,
    bool TombstoneGlobally,
    string? Title,
    string? Category,
    string? Notes,
    long? PayerAttendeeId,
    string? SplitMode,
    string? OriginalCurrencyCode,
    decimal? ExchangeRateToUsd,
    IReadOnlyList<SplitInputDto>? Splits);

public sealed record CommitStagingRequest(
    IReadOnlyList<CommitStagingItemDto> Items);

public sealed record CommitStagingResponseDto(
    int ImportedCount,
    int SkippedCount,
    int TombstonedCount,
    string UploadBatchId);

public sealed record BackupInfoDto(
    string FileName,
    long SizeBytes,
    string CreatedUtc);

public sealed record RestoreBackupRequest(string AdminPassword);

public sealed record SecurityAuditLogDto(
    long AuditLogId,
    string TimestampUtc,
    string EventType,
    string Outcome,
    string? ActorUsername,
    string? SourceIp,
    string? Details);

// --- Bulk Expense DTOs ---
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
