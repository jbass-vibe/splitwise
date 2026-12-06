using Dapper;
using Microsoft.Data.Sqlite;
using Splitwise.Web.Data;
using Splitwise.Web.Models;

namespace Splitwise.Web.Services;

public sealed class EventService
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly BackupService _backupService;
    private readonly ILogger<EventService> _logger;

    public EventService(
        SqliteConnectionFactory connectionFactory,
        BackupService backupService,
        ILogger<EventService> logger)
    {
        _connectionFactory = connectionFactory;
        _backupService = backupService;
        _logger = logger;
    }

    public async Task<IReadOnlyList<EventSummaryDto>> GetEventsAsync(
        bool isAdmin,
        CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        string whereClause = isAdmin ? string.Empty : "WHERE e.IsGuestVisible = 1";

        var rows = (await conn.QueryAsync<EventSummaryRow>(
            new CommandDefinition(
                $"""
                SELECT
                    e.EventId,
                    e.Name,
                    e.Description,
                    e.StartDate,
                    e.EndDate,
                    e.Status,
                    e.DefaultCurrencyCode,
                    e.DefaultExchangeRateToUsd,
                    e.IsGuestVisible,
                    (SELECT COUNT(*) FROM EventAttendees ea WHERE ea.EventId = e.EventId) AS AttendeeCount,
                    (SELECT COUNT(*) FROM Expenses ex WHERE ex.EventId = e.EventId) AS ExpenseCount,
                    (SELECT COALESCE(SUM(CASE WHEN ex.RateSource <> 'Pending' AND ex.SignedBaseUsdCents IS NOT NULL THEN ex.SignedBaseUsdCents ELSE 0 END), 0)
                     FROM Expenses ex WHERE ex.EventId = e.EventId) AS TotalSpendUsdCents,
                    (SELECT COALESCE(SUM(CASE WHEN ex.RateSource = 'Pending' THEN 1 ELSE 0 END), 0)
                     FROM Expenses ex WHERE ex.EventId = e.EventId) AS PendingRateCount,
                    e.CreatedAt,
                    e.UpdatedAt
                FROM Events e
                {whereClause}
                ORDER BY
                    CASE e.Status WHEN 'Active' THEN 0 WHEN 'Settled' THEN 1 ELSE 2 END ASC,
                    COALESCE(e.StartDate, e.CreatedAt) DESC,
                    e.EventId DESC;
                """,
                cancellationToken: ct))).ToList();

        return rows.Select(r => new EventSummaryDto(
            r.EventId,
            r.Name,
            r.Description,
            r.StartDate,
            r.EndDate,
            r.Status,
            r.DefaultCurrencyCode,
            r.DefaultExchangeRateToUsd,
            r.IsGuestVisible,
            r.AttendeeCount,
            r.ExpenseCount,
            r.TotalSpendUsdCents,
            r.PendingRateCount,
            r.CreatedAt,
            r.UpdatedAt)).ToList();
    }

    public async Task<EventDetailDto?> GetEventDetailAsync(
        long eventId,
        bool isAdmin,
        CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        var ev = await conn.QuerySingleOrDefaultAsync<EventEntity>(
            new CommandDefinition(
                """
                SELECT EventId, Name, Description, StartDate, EndDate, Status,
                       DefaultCurrencyCode, DefaultExchangeRateToUsd, IsGuestVisible, CreatedAt, UpdatedAt
                FROM Events
                WHERE EventId = @EventId;
                """,
                new { EventId = eventId },
                cancellationToken: ct));

        if (ev is null || (!isAdmin && !ev.IsGuestVisible))
        {
            return null;
        }

        var attendees = (await conn.QueryAsync<EventAttendeeRow>(
            new CommandDefinition(
                """
                SELECT
                    a.AttendeeId,
                    a.FullName,
                    a.Nickname,
                    a.AvatarColor,
                    a.PaymentHandle,
                    ea.IsDefaultParticipant,
                    ea.AddedAt
                FROM EventAttendees ea
                INNER JOIN Attendees a ON a.AttendeeId = ea.AttendeeId
                WHERE ea.EventId = @EventId
                ORDER BY a.FullName COLLATE NOCASE ASC, a.AttendeeId ASC;
                """,
                new { EventId = eventId },
                cancellationToken: ct))).ToList();

        var stats = await conn.QuerySingleAsync<EventStatsRow>(
            new CommandDefinition(
                """
                SELECT
                    COUNT(*) AS ExpenseCount,
                    COALESCE(SUM(CASE WHEN RateSource <> 'Pending' AND SignedBaseUsdCents IS NOT NULL THEN SignedBaseUsdCents ELSE 0 END), 0) AS TotalSpendUsdCents,
                    COALESCE(SUM(CASE WHEN RateSource = 'Pending' THEN 1 ELSE 0 END), 0) AS PendingRateCount
                FROM Expenses
                WHERE EventId = @EventId;
                """,
                new { EventId = eventId },
                cancellationToken: ct));

        return new EventDetailDto(
            ev.EventId,
            ev.Name,
            ev.Description,
            ev.StartDate,
            ev.EndDate,
            ev.Status,
            ev.DefaultCurrencyCode,
            ev.DefaultExchangeRateToUsd,
            ev.IsGuestVisible,
            attendees.Select(MapAttendeeToDto).ToList(),
            stats.ExpenseCount,
            stats.TotalSpendUsdCents,
            stats.PendingRateCount,
            ev.CreatedAt,
            ev.UpdatedAt);
    }

    public async Task<EventDetailDto> CreateEventAsync(
        CreateEventRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string name = NormalizeRequiredName(request.Name);
        string? description = NormalizeOptionalText(request.Description);
        string? startDate = NormalizeOptionalText(request.StartDate);
        string? endDate = NormalizeOptionalText(request.EndDate);
        string currency = CurrencyCatalog.NormalizeCode(request.DefaultCurrencyCode);
        decimal? defaultRate = NormalizeDefaultRate(currency, request.DefaultExchangeRateToUsd);

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        long eventId = await conn.ExecuteScalarAsync<long>(
            new CommandDefinition(
                """
                INSERT INTO Events (
                    Name, Description, StartDate, EndDate, Status,
                    DefaultCurrencyCode, DefaultExchangeRateToUsd, IsGuestVisible
                ) VALUES (
                    @Name, @Description, @StartDate, @EndDate, 'Active',
                    @DefaultCurrencyCode, @DefaultExchangeRateToUsd, @IsGuestVisible
                );
                SELECT last_insert_rowid();
                """,
                new
                {
                    Name = name,
                    Description = description,
                    StartDate = startDate,
                    EndDate = endDate,
                    DefaultCurrencyCode = currency,
                    DefaultExchangeRateToUsd = defaultRate,
                    IsGuestVisible = request.IsGuestVisible ? 1 : 0
                },
                transaction: tx,
                cancellationToken: ct));

        if (request.InitialAttendees is { Count: > 0 })
        {
            foreach (var item in request.InitialAttendees)
            {
                await UpsertEventAttendeeInternalAsync(conn, tx, eventId, item, ct);
            }
        }

        await tx.CommitAsync(ct);

        _logger.LogInformation("Created event {EventId} ({Name})", eventId, name);
        await _backupService.RequestBackupAsync("event_create", isMajorOperation: false, ct);

        return (await GetEventDetailAsync(eventId, isAdmin: true, ct))!;
    }

    public async Task<EventDetailDto?> UpdateEventAsync(
        long eventId,
        UpdateEventRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string name = NormalizeRequiredName(request.Name);
        string? description = NormalizeOptionalText(request.Description);
        string? startDate = NormalizeOptionalText(request.StartDate);
        string? endDate = NormalizeOptionalText(request.EndDate);
        string status = NormalizeStatus(request.Status);
        string currency = CurrencyCatalog.NormalizeCode(request.DefaultCurrencyCode);
        decimal? defaultRate = NormalizeDefaultRate(currency, request.DefaultExchangeRateToUsd);

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        int rowsAffected = await conn.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE Events
                SET Name = @Name,
                    Description = @Description,
                    StartDate = @StartDate,
                    EndDate = @EndDate,
                    Status = @Status,
                    DefaultCurrencyCode = @DefaultCurrencyCode,
                    DefaultExchangeRateToUsd = @DefaultExchangeRateToUsd,
                    IsGuestVisible = @IsGuestVisible,
                    UpdatedAt = datetime('now')
                WHERE EventId = @EventId;
                """,
                new
                {
                    EventId = eventId,
                    Name = name,
                    Description = description,
                    StartDate = startDate,
                    EndDate = endDate,
                    Status = status,
                    DefaultCurrencyCode = currency,
                    DefaultExchangeRateToUsd = defaultRate,
                    IsGuestVisible = request.IsGuestVisible ? 1 : 0
                },
                cancellationToken: ct));

        if (rowsAffected == 0)
        {
            return null;
        }

        _logger.LogInformation("Updated event {EventId} ({Name})", eventId, name);
        await _backupService.RequestBackupAsync("event_update", isMajorOperation: false, ct);

        return await GetEventDetailAsync(eventId, isAdmin: true, ct);
    }

    public async Task<EventDetailDto?> SetVisibilityAsync(
        long eventId,
        bool isGuestVisible,
        CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        int rowsAffected = await conn.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE Events
                SET IsGuestVisible = @IsGuestVisible,
                    UpdatedAt = datetime('now')
                WHERE EventId = @EventId;
                """,
                new { EventId = eventId, IsGuestVisible = isGuestVisible ? 1 : 0 },
                cancellationToken: ct));

        if (rowsAffected == 0)
        {
            return null;
        }

        _logger.LogInformation("Updated event {EventId} IsGuestVisible = {IsGuestVisible}", eventId, isGuestVisible);
        await _backupService.RequestBackupAsync("event_visibility", isMajorOperation: false, ct);

        return await GetEventDetailAsync(eventId, isAdmin: true, ct);
    }

    public async Task<bool> DeleteEventAsync(long eventId, CancellationToken ct = default)
    {
        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync(ct))
        {
            long exists = await conn.ExecuteScalarAsync<long>(
                new CommandDefinition(
                    "SELECT COUNT(*) FROM Events WHERE EventId = @EventId;",
                    new { EventId = eventId },
                    cancellationToken: ct));

            if (exists == 0)
            {
                return false;
            }
        }

        string? snapshotFile = await _backupService.CreateSnapshotImmediateAsync($"pre_delete_event_{eventId}", ct);
        if (string.IsNullOrWhiteSpace(snapshotFile))
        {
            throw new InvalidOperationException($"Pre-delete SQLite backup failed for event {eventId}; aborting delete.");
        }

        await using var deleteConn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        int rowsAffected = await deleteConn.ExecuteAsync(
            new CommandDefinition(
                "DELETE FROM Events WHERE EventId = @EventId;",
                new { EventId = eventId },
                cancellationToken: ct));

        _logger.LogInformation("Deleted event {EventId} (pre-delete backup: {SnapshotFile})", eventId, snapshotFile);
        return rowsAffected > 0;
    }

    public async Task<EventAttendeeDto?> AddAttendeeToEventAsync(
        long eventId,
        AddEventAttendeeRequest request,
        bool isAdmin,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var ev = await conn.QuerySingleOrDefaultAsync<EventVisibilityRow>(
            new CommandDefinition(
                "SELECT EventId, IsGuestVisible FROM Events WHERE EventId = @EventId;",
                new { EventId = eventId },
                transaction: tx,
                cancellationToken: ct));

        if (ev is null || (!isAdmin && !ev.IsGuestVisible))
        {
            return null;
        }

        long attendeeId = await UpsertEventAttendeeInternalAsync(conn, tx, eventId, request, ct);

        var row = await conn.QuerySingleAsync<EventAttendeeRow>(
            new CommandDefinition(
                """
                SELECT
                    a.AttendeeId,
                    a.FullName,
                    a.Nickname,
                    a.AvatarColor,
                    a.PaymentHandle,
                    ea.IsDefaultParticipant,
                    ea.AddedAt
                FROM EventAttendees ea
                INNER JOIN Attendees a ON a.AttendeeId = ea.AttendeeId
                WHERE ea.EventId = @EventId AND ea.AttendeeId = @AttendeeId;
                """,
                new { EventId = eventId, AttendeeId = attendeeId },
                transaction: tx,
                cancellationToken: ct));

        await tx.CommitAsync(ct);

        await _backupService.RequestBackupAsync("event_add_attendee", isMajorOperation: false, ct);
        return MapAttendeeToDto(row);
    }

    public async Task<EventAttendeeDto?> UpdateEventAttendeeDefaultAsync(
        long eventId,
        long attendeeId,
        bool isDefaultParticipant,
        bool isAdmin,
        CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        var ev = await conn.QuerySingleOrDefaultAsync<EventVisibilityRow>(
            new CommandDefinition(
                "SELECT EventId, IsGuestVisible FROM Events WHERE EventId = @EventId;",
                new { EventId = eventId },
                cancellationToken: ct));

        if (ev is null || (!isAdmin && !ev.IsGuestVisible))
        {
            return null;
        }

        int rowsAffected = await conn.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE EventAttendees
                SET IsDefaultParticipant = @IsDefaultParticipant
                WHERE EventId = @EventId AND AttendeeId = @AttendeeId;
                """,
                new
                {
                    EventId = eventId,
                    AttendeeId = attendeeId,
                    IsDefaultParticipant = isDefaultParticipant ? 1 : 0
                },
                cancellationToken: ct));

        if (rowsAffected == 0)
        {
            return null;
        }

        var row = await conn.QuerySingleAsync<EventAttendeeRow>(
            new CommandDefinition(
                """
                SELECT
                    a.AttendeeId,
                    a.FullName,
                    a.Nickname,
                    a.AvatarColor,
                    a.PaymentHandle,
                    ea.IsDefaultParticipant,
                    ea.AddedAt
                FROM EventAttendees ea
                INNER JOIN Attendees a ON a.AttendeeId = ea.AttendeeId
                WHERE ea.EventId = @EventId AND ea.AttendeeId = @AttendeeId;
                """,
                new { EventId = eventId, AttendeeId = attendeeId },
                cancellationToken: ct));

        await _backupService.RequestBackupAsync("event_toggle_default_participant", isMajorOperation: false, ct);
        return MapAttendeeToDto(row);
    }

    public async Task<bool> RemoveAttendeeFromEventAsync(
        long eventId,
        long attendeeId,
        CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        long exists = await conn.ExecuteScalarAsync<long>(
            new CommandDefinition(
                "SELECT COUNT(*) FROM EventAttendees WHERE EventId = @EventId AND AttendeeId = @AttendeeId;",
                new { EventId = eventId, AttendeeId = attendeeId },
                transaction: tx,
                cancellationToken: ct));

        if (exists == 0)
        {
            return false;
        }

        var refCounts = await conn.QuerySingleAsync<EventAttendeeReferenceCountsRow>(
            new CommandDefinition(
                """
                SELECT
                    (SELECT COUNT(*) FROM Expenses WHERE EventId = @EventId AND PayerAttendeeId = @AttendeeId) AS PayerCount,
                    (SELECT COUNT(*)
                     FROM ExpenseSplits es
                     INNER JOIN Expenses e ON e.ExpenseId = es.ExpenseId
                     WHERE e.EventId = @EventId AND es.AttendeeId = @AttendeeId) AS SplitCount,
                    (SELECT COUNT(*) FROM Settlements WHERE EventId = @EventId AND (FromAttendeeId = @AttendeeId OR ToAttendeeId = @AttendeeId)) AS SettlementCount;
                """,
                new { EventId = eventId, AttendeeId = attendeeId },
                transaction: tx,
                cancellationToken: ct));

        if (refCounts.PayerCount > 0 || refCounts.SplitCount > 0 || refCounts.SettlementCount > 0)
        {
            throw new InvalidOperationException(
                $"Cannot remove attendee {attendeeId} from event {eventId} because they are referenced in event expenses, splits, or settlements.");
        }

        await conn.ExecuteAsync(
            new CommandDefinition(
                "DELETE FROM EventAttendees WHERE EventId = @EventId AND AttendeeId = @AttendeeId;",
                new { EventId = eventId, AttendeeId = attendeeId },
                transaction: tx,
                cancellationToken: ct));

        await tx.CommitAsync(ct);
        await _backupService.RequestBackupAsync("event_remove_attendee", isMajorOperation: false, ct);
        return true;
    }

    private static async Task<long> UpsertEventAttendeeInternalAsync(
        SqliteConnection conn,
        System.Data.Common.DbTransaction tx,
        long eventId,
        AddEventAttendeeRequest request,
        CancellationToken ct)
    {
        long attendeeId;

        if (request.AttendeeId.HasValue)
        {
            long? existingId = await conn.ExecuteScalarAsync<long?>(
                new CommandDefinition(
                    "SELECT AttendeeId FROM Attendees WHERE AttendeeId = @AttendeeId;",
                    new { AttendeeId = request.AttendeeId.Value },
                    transaction: tx,
                    cancellationToken: ct));

            if (!existingId.HasValue)
            {
                throw new KeyNotFoundException($"Attendee {request.AttendeeId.Value} was not found.");
            }

            attendeeId = existingId.Value;
        }
        else if (!string.IsNullOrWhiteSpace(request.NewAttendeeFullName))
        {
            string fullName = request.NewAttendeeFullName.Trim();
            if (fullName.Length > 120)
            {
                throw new ArgumentException("NewAttendeeFullName cannot exceed 120 characters.", nameof(request));
            }

            long? existingByName = await conn.ExecuteScalarAsync<long?>(
                new CommandDefinition(
                    "SELECT AttendeeId FROM Attendees WHERE FullName = @FullName COLLATE NOCASE;",
                    new { FullName = fullName },
                    transaction: tx,
                    cancellationToken: ct));

            if (existingByName.HasValue)
            {
                attendeeId = existingByName.Value;
            }
            else
            {
                attendeeId = await conn.ExecuteScalarAsync<long>(
                    new CommandDefinition(
                        """
                        INSERT INTO Attendees (FullName, Nickname, AvatarColor, PaymentHandle, IsSelf, IsArchived)
                        VALUES (@FullName, @Nickname, '#2563EB', @PaymentHandle, 0, 0);
                        SELECT last_insert_rowid();
                        """,
                        new
                        {
                            FullName = fullName,
                            Nickname = NormalizeOptionalText(request.NewAttendeeNickname),
                            PaymentHandle = NormalizeOptionalText(request.NewAttendeePaymentHandle)
                        },
                        transaction: tx,
                        cancellationToken: ct));
            }
        }
        else
        {
            throw new ArgumentException("Either AttendeeId or NewAttendeeFullName is required.", nameof(request));
        }

        await conn.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO EventAttendees (EventId, AttendeeId, IsDefaultParticipant)
                VALUES (@EventId, @AttendeeId, @IsDefaultParticipant)
                ON CONFLICT(EventId, AttendeeId) DO UPDATE
                SET IsDefaultParticipant = excluded.IsDefaultParticipant;
                """,
                new
                {
                    EventId = eventId,
                    AttendeeId = attendeeId,
                    IsDefaultParticipant = request.IsDefaultParticipant ? 1 : 0
                },
                transaction: tx,
                cancellationToken: ct));

        return attendeeId;
    }

    private static EventAttendeeDto MapAttendeeToDto(EventAttendeeRow row) => new(
        row.AttendeeId,
        row.FullName,
        row.Nickname,
        row.AvatarColor,
        row.PaymentHandle,
        row.IsDefaultParticipant,
        row.AddedAt);

    private static string NormalizeRequiredName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Event Name is required.", nameof(name));
        }

        string trimmed = name.Trim();
        if (trimmed.Length > 160)
        {
            throw new ArgumentException("Event Name cannot exceed 160 characters.", nameof(name));
        }

        return trimmed;
    }

    private static string? NormalizeOptionalText(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string NormalizeStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return "Active";
        }

        return status.Trim().ToLowerInvariant() switch
        {
            "active" => "Active",
            "settled" => "Settled",
            "archived" => "Archived",
            _ => throw new ArgumentException($"Unsupported event Status '{status}'. Must be Active, Settled, or Archived.", nameof(status))
        };
    }

    private static decimal? NormalizeDefaultRate(string currencyCode, decimal? rate)
    {
        if (currencyCode == "USD")
        {
            return null;
        }

        if (!rate.HasValue)
        {
            return null;
        }

        if (rate.Value <= 0m)
        {
            throw new ArgumentException("DefaultExchangeRateToUsd must be greater than zero.", nameof(rate));
        }

        return Math.Round(rate.Value, 6, MidpointRounding.AwayFromZero);
    }

    private sealed class EventVisibilityRow
    {
        public long EventId { get; set; }
        public bool IsGuestVisible { get; set; }
    }

    private sealed class EventSummaryRow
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
        public int AttendeeCount { get; set; }
        public int ExpenseCount { get; set; }
        public long TotalSpendUsdCents { get; set; }
        public int PendingRateCount { get; set; }
        public string CreatedAt { get; set; } = string.Empty;
        public string UpdatedAt { get; set; } = string.Empty;
    }

    private sealed class EventStatsRow
    {
        public int ExpenseCount { get; set; }
        public long TotalSpendUsdCents { get; set; }
        public int PendingRateCount { get; set; }
    }

    private sealed class EventAttendeeRow
    {
        public long AttendeeId { get; set; }
        public string FullName { get; set; } = string.Empty;
        public string? Nickname { get; set; }
        public string AvatarColor { get; set; } = "#2563EB";
        public string? PaymentHandle { get; set; }
        public bool IsDefaultParticipant { get; set; }
        public string AddedAt { get; set; } = string.Empty;
    }

    private sealed class EventAttendeeReferenceCountsRow
    {
        public long PayerCount { get; set; }
        public long SplitCount { get; set; }
        public long SettlementCount { get; set; }
    }
}
