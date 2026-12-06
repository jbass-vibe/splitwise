using Dapper;
using Microsoft.Data.Sqlite;
using Splitwise.Web.Data;
using Splitwise.Web.Models;

namespace Splitwise.Web.Services;

public sealed class AttendeeService
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly BackupService _backupService;
    private readonly ILogger<AttendeeService> _logger;

    public AttendeeService(
        SqliteConnectionFactory connectionFactory,
        BackupService backupService,
        ILogger<AttendeeService> logger)
    {
        _connectionFactory = connectionFactory;
        _backupService = backupService;
        _logger = logger;
    }

    public async Task<IReadOnlyList<AttendeeDto>> GetAllAsync(
        bool includeArchived,
        bool isAdmin,
        CancellationToken ct = default)
    {
        bool effectiveIncludeArchived = isAdmin && includeArchived;

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        string sql = effectiveIncludeArchived
            ? """
              SELECT AttendeeId, FullName, Nickname, AvatarColor, PaymentHandle, Notes, IsSelf, IsArchived, CreatedAt, UpdatedAt
              FROM Attendees
              ORDER BY IsSelf DESC, FullName COLLATE NOCASE ASC, AttendeeId ASC;
              """
            : """
              SELECT AttendeeId, FullName, Nickname, AvatarColor, PaymentHandle, Notes, IsSelf, IsArchived, CreatedAt, UpdatedAt
              FROM Attendees
              WHERE IsArchived = 0
              ORDER BY IsSelf DESC, FullName COLLATE NOCASE ASC, AttendeeId ASC;
              """;

        var rows = (await conn.QueryAsync<Attendee>(new CommandDefinition(sql, cancellationToken: ct))).ToList();
        return rows.Select(MapToDto).ToList();
    }

    public async Task<AttendeeDto?> GetByIdAsync(long attendeeId, CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        var row = await conn.QuerySingleOrDefaultAsync<Attendee>(
            new CommandDefinition(
                """
                SELECT AttendeeId, FullName, Nickname, AvatarColor, PaymentHandle, Notes, IsSelf, IsArchived, CreatedAt, UpdatedAt
                FROM Attendees
                WHERE AttendeeId = @AttendeeId;
                """,
                new { AttendeeId = attendeeId },
                cancellationToken: ct));

        return row is null ? null : MapToDto(row);
    }

    public async Task<AttendeeDto> CreateAsync(CreateAttendeeRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string fullName = NormalizeRequiredName(request.FullName);
        string? nickname = NormalizeOptionalText(request.Nickname);
        string avatarColor = NormalizeAvatarColor(request.AvatarColor);
        string? paymentHandle = NormalizeOptionalText(request.PaymentHandle);
        string? notes = NormalizeOptionalText(request.Notes);

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        long existingCount = await conn.ExecuteScalarAsync<long>(
            new CommandDefinition(
                "SELECT COUNT(*) FROM Attendees WHERE FullName = @FullName COLLATE NOCASE;",
                new { FullName = fullName },
                transaction: tx,
                cancellationToken: ct));

        if (existingCount > 0)
        {
            throw new InvalidOperationException($"An attendee named '{fullName}' already exists.");
        }

        if (request.IsSelf)
        {
            await conn.ExecuteAsync(
                new CommandDefinition(
                    "UPDATE Attendees SET IsSelf = 0, UpdatedAt = datetime('now') WHERE IsSelf = 1;",
                    transaction: tx,
                    cancellationToken: ct));
        }

        long attendeeId = await conn.ExecuteScalarAsync<long>(
            new CommandDefinition(
                """
                INSERT INTO Attendees (FullName, Nickname, AvatarColor, PaymentHandle, Notes, IsSelf, IsArchived)
                VALUES (@FullName, @Nickname, @AvatarColor, @PaymentHandle, @Notes, @IsSelf, 0);
                SELECT last_insert_rowid();
                """,
                new
                {
                    FullName = fullName,
                    Nickname = nickname,
                    AvatarColor = avatarColor,
                    PaymentHandle = paymentHandle,
                    Notes = notes,
                    IsSelf = request.IsSelf ? 1 : 0
                },
                transaction: tx,
                cancellationToken: ct));

        var created = await conn.QuerySingleAsync<Attendee>(
            new CommandDefinition(
                """
                SELECT AttendeeId, FullName, Nickname, AvatarColor, PaymentHandle, Notes, IsSelf, IsArchived, CreatedAt, UpdatedAt
                FROM Attendees
                WHERE AttendeeId = @AttendeeId;
                """,
                new { AttendeeId = attendeeId },
                transaction: tx,
                cancellationToken: ct));

        await tx.CommitAsync(ct);

        _logger.LogInformation("Created attendee {AttendeeId} ({FullName})", attendeeId, fullName);
        await _backupService.RequestBackupAsync("attendee_create", isMajorOperation: false, ct);

        return MapToDto(created);
    }

    public async Task<AttendeeDto?> UpdateAsync(
        long attendeeId,
        UpdateAttendeeRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string fullName = NormalizeRequiredName(request.FullName);
        string? nickname = NormalizeOptionalText(request.Nickname);
        string avatarColor = NormalizeAvatarColor(request.AvatarColor);
        string? paymentHandle = NormalizeOptionalText(request.PaymentHandle);
        string? notes = NormalizeOptionalText(request.Notes);

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var existing = await conn.QuerySingleOrDefaultAsync<Attendee>(
            new CommandDefinition(
                "SELECT AttendeeId, FullName, Nickname, AvatarColor, PaymentHandle, Notes, IsSelf, IsArchived, CreatedAt, UpdatedAt FROM Attendees WHERE AttendeeId = @AttendeeId;",
                new { AttendeeId = attendeeId },
                transaction: tx,
                cancellationToken: ct));

        if (existing is null)
        {
            return null;
        }

        long duplicateCount = await conn.ExecuteScalarAsync<long>(
            new CommandDefinition(
                "SELECT COUNT(*) FROM Attendees WHERE FullName = @FullName COLLATE NOCASE AND AttendeeId <> @AttendeeId;",
                new { FullName = fullName, AttendeeId = attendeeId },
                transaction: tx,
                cancellationToken: ct));

        if (duplicateCount > 0)
        {
            throw new InvalidOperationException($"Another attendee named '{fullName}' already exists.");
        }

        if (request.IsSelf)
        {
            await conn.ExecuteAsync(
                new CommandDefinition(
                    "UPDATE Attendees SET IsSelf = 0, UpdatedAt = datetime('now') WHERE IsSelf = 1 AND AttendeeId <> @AttendeeId;",
                    new { AttendeeId = attendeeId },
                    transaction: tx,
                    cancellationToken: ct));
        }

        await conn.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE Attendees
                SET FullName = @FullName,
                    Nickname = @Nickname,
                    AvatarColor = @AvatarColor,
                    PaymentHandle = @PaymentHandle,
                    Notes = @Notes,
                    IsSelf = @IsSelf,
                    UpdatedAt = datetime('now')
                WHERE AttendeeId = @AttendeeId;
                """,
                new
                {
                    AttendeeId = attendeeId,
                    FullName = fullName,
                    Nickname = nickname,
                    AvatarColor = avatarColor,
                    PaymentHandle = paymentHandle,
                    Notes = notes,
                    IsSelf = request.IsSelf ? 1 : 0
                },
                transaction: tx,
                cancellationToken: ct));

        var updated = await conn.QuerySingleAsync<Attendee>(
            new CommandDefinition(
                """
                SELECT AttendeeId, FullName, Nickname, AvatarColor, PaymentHandle, Notes, IsSelf, IsArchived, CreatedAt, UpdatedAt
                FROM Attendees
                WHERE AttendeeId = @AttendeeId;
                """,
                new { AttendeeId = attendeeId },
                transaction: tx,
                cancellationToken: ct));

        await tx.CommitAsync(ct);

        _logger.LogInformation("Updated attendee {AttendeeId} ({FullName})", attendeeId, fullName);
        await _backupService.RequestBackupAsync("attendee_update", isMajorOperation: false, ct);

        return MapToDto(updated);
    }

    public async Task<AttendeeDto?> SetArchivedAsync(
        long attendeeId,
        bool isArchived,
        CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        int rowsAffected = await conn.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE Attendees
                SET IsArchived = @IsArchived,
                    UpdatedAt = datetime('now')
                WHERE AttendeeId = @AttendeeId;
                """,
                new { AttendeeId = attendeeId, IsArchived = isArchived ? 1 : 0 },
                cancellationToken: ct));

        if (rowsAffected == 0)
        {
            return null;
        }

        var updated = await conn.QuerySingleAsync<Attendee>(
            new CommandDefinition(
                """
                SELECT AttendeeId, FullName, Nickname, AvatarColor, PaymentHandle, Notes, IsSelf, IsArchived, CreatedAt, UpdatedAt
                FROM Attendees
                WHERE AttendeeId = @AttendeeId;
                """,
                new { AttendeeId = attendeeId },
                cancellationToken: ct));

        _logger.LogInformation("Set attendee {AttendeeId} IsArchived = {IsArchived}", attendeeId, isArchived);
        await _backupService.RequestBackupAsync("attendee_archive", isMajorOperation: false, ct);

        return MapToDto(updated);
    }

    public async Task<bool> DeleteAsync(long attendeeId, CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        long exists = await conn.ExecuteScalarAsync<long>(
            new CommandDefinition(
                "SELECT COUNT(*) FROM Attendees WHERE AttendeeId = @AttendeeId;",
                new { AttendeeId = attendeeId },
                transaction: tx,
                cancellationToken: ct));

        if (exists == 0)
        {
            return false;
        }

        var refCounts = await conn.QuerySingleAsync<AttendeeReferenceCountsRow>(
            new CommandDefinition(
                """
                SELECT
                    (SELECT COUNT(*) FROM EventAttendees WHERE AttendeeId = @AttendeeId) AS EventAttendeeCount,
                    (SELECT COUNT(*) FROM Expenses WHERE PayerAttendeeId = @AttendeeId) AS ExpensePayerCount,
                    (SELECT COUNT(*) FROM ExpenseSplits WHERE AttendeeId = @AttendeeId) AS ExpenseSplitCount,
                    (SELECT COUNT(*) FROM Settlements WHERE FromAttendeeId = @AttendeeId OR ToAttendeeId = @AttendeeId) AS SettlementCount,
                    (SELECT COUNT(*) FROM ImportAccounts WHERE DefaultPayerAttendeeId = @AttendeeId) AS ImportAccountCount,
                    (SELECT COUNT(*) FROM StagingSessions WHERE DefaultPayerAttendeeId = @AttendeeId) AS StagingSessionCount;
                """,
                new { AttendeeId = attendeeId },
                transaction: tx,
                cancellationToken: ct));

        var references = new List<string>();
        if (refCounts.EventAttendeeCount > 0) references.Add("events");
        if (refCounts.ExpensePayerCount > 0) references.Add("expenses");
        if (refCounts.ExpenseSplitCount > 0) references.Add("expense splits");
        if (refCounts.SettlementCount > 0) references.Add("settlements");
        if (refCounts.ImportAccountCount > 0) references.Add("import accounts");
        if (refCounts.StagingSessionCount > 0) references.Add("staging sessions");

        if (references.Count > 0)
        {
            throw new InvalidOperationException(
                $"Cannot delete attendee {attendeeId} because they are referenced in {string.Join(", ", references)}. Archive the attendee instead.");
        }

        await conn.ExecuteAsync(
            new CommandDefinition(
                "DELETE FROM Attendees WHERE AttendeeId = @AttendeeId;",
                new { AttendeeId = attendeeId },
                transaction: tx,
                cancellationToken: ct));

        await tx.CommitAsync(ct);

        _logger.LogInformation("Deleted unreferenced attendee {AttendeeId}", attendeeId);
        await _backupService.RequestBackupAsync("attendee_delete", isMajorOperation: false, ct);

        return true;
    }

    private static AttendeeDto MapToDto(Attendee entity) => new(
        entity.AttendeeId,
        entity.FullName,
        entity.Nickname,
        entity.AvatarColor,
        entity.PaymentHandle,
        entity.Notes,
        entity.IsSelf,
        entity.IsArchived,
        entity.CreatedAt,
        entity.UpdatedAt);

    private static string NormalizeRequiredName(string? fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName))
        {
            throw new ArgumentException("FullName is required.", nameof(fullName));
        }

        string trimmed = fullName.Trim();
        if (trimmed.Length > 120)
        {
            throw new ArgumentException("FullName cannot exceed 120 characters.", nameof(fullName));
        }

        return trimmed;
    }

    private static string? NormalizeOptionalText(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string NormalizeAvatarColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color))
        {
            return "#2563EB";
        }

        string trimmed = color.Trim();
        if (trimmed.Length > 32)
        {
            throw new ArgumentException("AvatarColor cannot exceed 32 characters.", nameof(color));
        }

        return trimmed;
    }

    private sealed class AttendeeReferenceCountsRow
    {
        public long EventAttendeeCount { get; set; }
        public long ExpensePayerCount { get; set; }
        public long ExpenseSplitCount { get; set; }
        public long SettlementCount { get; set; }
        public long ImportAccountCount { get; set; }
        public long StagingSessionCount { get; set; }
    }
}
