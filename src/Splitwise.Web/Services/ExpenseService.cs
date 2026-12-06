using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;
using Splitwise.Web.Data;
using Splitwise.Web.Models;

namespace Splitwise.Web.Services;

public sealed class ExpenseFilter
{
    public long? PayerAttendeeId { get; set; }
    public long? ParticipantAttendeeId { get; set; }
    public string? Category { get; set; }
    public string? Search { get; set; }
    public string? StartDate { get; set; }
    public string? EndDate { get; set; }
    public string? SourceAccount { get; set; }
}

public sealed class ExpenseService
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SplitCalculatorService _splitCalculator;
    private readonly CurrencyService _currencyService;
    private readonly BackupService _backupService;
    private readonly ILogger<ExpenseService> _logger;

    public ExpenseService(
        SqliteConnectionFactory connectionFactory,
        SplitCalculatorService splitCalculator,
        CurrencyService currencyService,
        BackupService backupService,
        ILogger<ExpenseService> logger)
    {
        _connectionFactory = connectionFactory;
        _splitCalculator = splitCalculator;
        _currencyService = currencyService;
        _backupService = backupService;
        _logger = logger;
    }

    public async Task<IReadOnlyList<ExpenseResponseDto>?> GetEventExpensesAsync(
        long eventId,
        bool isAdmin,
        ExpenseFilter? filter = null,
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

        var sql = new StringBuilder(
            """
            SELECT
                e.ExpenseId,
                e.EventId,
                e.PayerAttendeeId,
                pa.FullName AS PayerName,
                e.ExpenseDate,
                e.Title,
                e.Category,
                e.ExpenseType,
                e.SplitMode,
                e.OriginalCurrencyCode,
                e.SignedOriginalAmountMinor,
                e.ExchangeRateToUsd,
                e.RateSource,
                e.SignedBaseUsdCents,
                e.Notes,
                e.SourceType,
                e.SourceInstitution,
                e.SourceAccountLabel,
                e.RawDescription,
                e.DedupHash,
                e.UploadBatchId,
                e.CreatedAt,
                e.UpdatedAt
            FROM Expenses e
            INNER JOIN Attendees pa ON pa.AttendeeId = e.PayerAttendeeId
            WHERE e.EventId = @EventId
            """);

        var parameters = new DynamicParameters();
        parameters.Add("EventId", eventId);

        if (filter is not null)
        {
            if (filter.PayerAttendeeId.HasValue)
            {
                sql.Append(" AND e.PayerAttendeeId = @PayerAttendeeId");
                parameters.Add("PayerAttendeeId", filter.PayerAttendeeId.Value);
            }

            if (filter.ParticipantAttendeeId.HasValue)
            {
                sql.Append(" AND EXISTS (SELECT 1 FROM ExpenseSplits esf WHERE esf.ExpenseId = e.ExpenseId AND esf.AttendeeId = @ParticipantAttendeeId)");
                parameters.Add("ParticipantAttendeeId", filter.ParticipantAttendeeId.Value);
            }

            if (!string.IsNullOrWhiteSpace(filter.Category))
            {
                sql.Append(" AND e.Category = @Category COLLATE NOCASE");
                parameters.Add("Category", filter.Category.Trim());
            }

            if (!string.IsNullOrWhiteSpace(filter.StartDate))
            {
                sql.Append(" AND e.ExpenseDate >= @StartDate");
                parameters.Add("StartDate", filter.StartDate.Trim());
            }

            if (!string.IsNullOrWhiteSpace(filter.EndDate))
            {
                sql.Append(" AND e.ExpenseDate <= @EndDate");
                parameters.Add("EndDate", filter.EndDate.Trim());
            }

            if (!string.IsNullOrWhiteSpace(filter.Search))
            {
                string likePattern = $"%{filter.Search.Trim()}%";
                if (isAdmin)
                {
                    sql.Append(" AND (e.Title LIKE @Search COLLATE NOCASE OR COALESCE(e.Notes, '') LIKE @Search COLLATE NOCASE OR COALESCE(e.RawDescription, '') LIKE @Search COLLATE NOCASE)");
                }
                else
                {
                    sql.Append(" AND (e.Title LIKE @Search COLLATE NOCASE OR COALESCE(e.Notes, '') LIKE @Search COLLATE NOCASE)");
                }
                parameters.Add("Search", likePattern);
            }

            if (isAdmin && !string.IsNullOrWhiteSpace(filter.SourceAccount))
            {
                sql.Append(" AND e.SourceAccountLabel = @SourceAccount COLLATE NOCASE");
                parameters.Add("SourceAccount", filter.SourceAccount.Trim());
            }
        }

        sql.Append(" ORDER BY e.ExpenseDate DESC, e.ExpenseId DESC;");

        var expenseRows = (await conn.QueryAsync<ExpenseRow>(
            new CommandDefinition(sql.ToString(), parameters, cancellationToken: ct))).ToList();

        if (expenseRows.Count == 0)
        {
            return [];
        }

        long[] expenseIds = expenseRows.Select(e => e.ExpenseId).ToArray();
        var splitRows = (await conn.QueryAsync<ExpenseSplitRow>(
            new CommandDefinition(
                """
                SELECT
                    es.ExpenseSplitId,
                    es.ExpenseId,
                    es.AttendeeId,
                    a.FullName AS AttendeeName,
                    a.AvatarColor,
                    es.ShareOriginalMinor,
                    es.ShareBaseUsdCents,
                    es.SplitInputValue
                FROM ExpenseSplits es
                INNER JOIN Attendees a ON a.AttendeeId = es.AttendeeId
                WHERE es.ExpenseId IN @ExpenseIds
                ORDER BY es.AttendeeId ASC;
                """,
                new { ExpenseIds = expenseIds },
                cancellationToken: ct))).ToList();

        var splitsByExpense = splitRows
            .GroupBy(s => s.ExpenseId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ExpenseSplitDto>)g.Select(MapSplitToDto).ToList());

        return expenseRows
            .Select(e => MapExpenseToDto(
                e,
                splitsByExpense.TryGetValue(e.ExpenseId, out var splits) ? splits : [],
                isAdmin))
            .ToList();
    }

    public async Task<ExpenseResponseDto?> GetExpenseByIdAsync(
        long eventId,
        long expenseId,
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

        var row = await conn.QuerySingleOrDefaultAsync<ExpenseRow>(
            new CommandDefinition(
                """
                SELECT
                    e.ExpenseId,
                    e.EventId,
                    e.PayerAttendeeId,
                    pa.FullName AS PayerName,
                    e.ExpenseDate,
                    e.Title,
                    e.Category,
                    e.ExpenseType,
                    e.SplitMode,
                    e.OriginalCurrencyCode,
                    e.SignedOriginalAmountMinor,
                    e.ExchangeRateToUsd,
                    e.RateSource,
                    e.SignedBaseUsdCents,
                    e.Notes,
                    e.SourceType,
                    e.SourceInstitution,
                    e.SourceAccountLabel,
                    e.RawDescription,
                    e.DedupHash,
                    e.UploadBatchId,
                    e.CreatedAt,
                    e.UpdatedAt
                FROM Expenses e
                INNER JOIN Attendees pa ON pa.AttendeeId = e.PayerAttendeeId
                WHERE e.ExpenseId = @ExpenseId AND e.EventId = @EventId;
                """,
                new { ExpenseId = expenseId, EventId = eventId },
                cancellationToken: ct));

        if (row is null)
        {
            return null;
        }

        var splits = (await conn.QueryAsync<ExpenseSplitRow>(
            new CommandDefinition(
                """
                SELECT
                    es.ExpenseSplitId,
                    es.ExpenseId,
                    es.AttendeeId,
                    a.FullName AS AttendeeName,
                    a.AvatarColor,
                    es.ShareOriginalMinor,
                    es.ShareBaseUsdCents,
                    es.SplitInputValue
                FROM ExpenseSplits es
                INNER JOIN Attendees a ON a.AttendeeId = es.AttendeeId
                WHERE es.ExpenseId = @ExpenseId
                ORDER BY es.AttendeeId ASC;
                """,
                new { ExpenseId = expenseId },
                cancellationToken: ct))).Select(MapSplitToDto).ToList();

        return MapExpenseToDto(row, splits, isAdmin);
    }

    public async Task<ExpenseResponseDto?> CreateManualExpenseAsync(
        long eventId,
        CreateExpenseRequest request,
        bool isAdmin,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string title = NormalizeRequiredTitle(request.Title);
        string expenseDate = NormalizeRequiredDate(request.ExpenseDate);
        string category = NormalizeCategory(request.Category);
        string expenseType = NormalizeExpenseType(request.ExpenseType);
        string splitMode = SplitCalculatorService.NormalizeSplitMode(request.SplitMode);
        string currencyCode = CurrencyCatalog.NormalizeCode(request.OriginalCurrencyCode);
        string? notes = NormalizeOptionalText(request.Notes);

        if (request.OriginalAmountMajor <= 0m)
        {
            throw new ArgumentException("OriginalAmountMajor must be greater than zero.", nameof(request));
        }

        long absMinor = CurrencyCatalog.ToMinorUnits(request.OriginalAmountMajor, currencyCode);
        if (absMinor <= 0)
        {
            throw new ArgumentException("OriginalAmountMajor must convert to at least 1 minor unit.", nameof(request));
        }

        long signedOriginalAmountMinor = expenseType == "Refund" ? -absMinor : absMinor;

        IReadOnlyList<SplitInputDto> splitInputs;
        await using (var preConn = await _connectionFactory.CreateOpenConnectionAsync(ct))
        {
            var ev = await preConn.QuerySingleOrDefaultAsync<EventVisibilityRow>(
                new CommandDefinition(
                    "SELECT EventId, IsGuestVisible FROM Events WHERE EventId = @EventId;",
                    new { EventId = eventId },
                    cancellationToken: ct));

            if (ev is null || (!isAdmin && !ev.IsGuestVisible))
            {
                return null;
            }

            await EnsureAttendeeExistsAsync(preConn, request.PayerAttendeeId, "PayerAttendeeId", ct);
            splitInputs = await ResolveSplitInputsAsync(preConn, eventId, request.Splits, ct);
            await EnsureAttendeesExistAsync(preConn, splitInputs.Select(s => s.AttendeeId).ToArray(), ct);
        }

        ResolvedExchangeRate resolvedRate = await _currencyService.ResolveRateAsync(
            eventId,
            currencyCode,
            signedOriginalAmountMinor,
            explicitExchangeRateToUsd: request.ExchangeRateToUsd,
            ct: ct);

        IReadOnlyList<CalculatedSplit> calculatedSplits = _splitCalculator.CalculateDualCurrencySplits(
            splitMode,
            signedOriginalAmountMinor,
            resolvedRate.SignedBaseUsdCents,
            splitInputs);

        long expenseId;
        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync(ct))
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            expenseId = await conn.ExecuteScalarAsync<long>(
                new CommandDefinition(
                    """
                    INSERT INTO Expenses (
                        EventId, PayerAttendeeId, ExpenseDate, Title, Category, ExpenseType, SplitMode,
                        OriginalCurrencyCode, SignedOriginalAmountMinor, ExchangeRateToUsd, RateSource,
                        SignedBaseUsdCents, Notes, SourceType
                    ) VALUES (
                        @EventId, @PayerAttendeeId, @ExpenseDate, @Title, @Category, @ExpenseType, @SplitMode,
                        @OriginalCurrencyCode, @SignedOriginalAmountMinor, @ExchangeRateToUsd, @RateSource,
                        @SignedBaseUsdCents, @Notes, 'Manual'
                    );
                    SELECT last_insert_rowid();
                    """,
                    new
                    {
                        EventId = eventId,
                        request.PayerAttendeeId,
                        ExpenseDate = expenseDate,
                        Title = title,
                        Category = category,
                        ExpenseType = expenseType,
                        SplitMode = splitMode,
                        OriginalCurrencyCode = currencyCode,
                        SignedOriginalAmountMinor = signedOriginalAmountMinor,
                        resolvedRate.ExchangeRateToUsd,
                        resolvedRate.RateSource,
                        resolvedRate.SignedBaseUsdCents,
                        Notes = notes
                    },
                    transaction: tx,
                    cancellationToken: ct));

            foreach (var split in calculatedSplits)
            {
                await conn.ExecuteAsync(
                    new CommandDefinition(
                        """
                        INSERT INTO ExpenseSplits (
                            ExpenseId, AttendeeId, ShareOriginalMinor, ShareBaseUsdCents, SplitInputValue
                        ) VALUES (
                            @ExpenseId, @AttendeeId, @ShareOriginalMinor, @ShareBaseUsdCents, @SplitInputValue
                        );
                        """,
                        new
                        {
                            ExpenseId = expenseId,
                            split.AttendeeId,
                            split.ShareOriginalMinor,
                            split.ShareBaseUsdCents,
                            split.SplitInputValue
                        },
                        transaction: tx,
                        cancellationToken: ct));
            }

            await tx.CommitAsync(ct);
        }

        _logger.LogInformation("Created manual expense {ExpenseId} in event {EventId}", expenseId, eventId);
        await _backupService.RequestBackupAsync("expense_create", isMajorOperation: false, ct);

        return await GetExpenseByIdAsync(eventId, expenseId, isAdmin, ct);
    }

    public async Task<ExpenseResponseDto?> UpdateExpenseAsync(
        long eventId,
        long expenseId,
        UpdateExpenseRequest request,
        bool isAdmin,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string title = NormalizeRequiredTitle(request.Title);
        string expenseDate = NormalizeRequiredDate(request.ExpenseDate);
        string category = NormalizeCategory(request.Category);
        string expenseType = NormalizeExpenseType(request.ExpenseType);
        string splitMode = SplitCalculatorService.NormalizeSplitMode(request.SplitMode);
        string currencyCode = CurrencyCatalog.NormalizeCode(request.OriginalCurrencyCode);
        string? notes = NormalizeOptionalText(request.Notes);

        if (request.OriginalAmountMajor <= 0m)
        {
            throw new ArgumentException("OriginalAmountMajor must be greater than zero.", nameof(request));
        }

        long absMinor = CurrencyCatalog.ToMinorUnits(request.OriginalAmountMajor, currencyCode);
        if (absMinor <= 0)
        {
            throw new ArgumentException("OriginalAmountMajor must convert to at least 1 minor unit.", nameof(request));
        }

        long signedOriginalAmountMinor = expenseType == "Refund" ? -absMinor : absMinor;

        ExpenseEntity existing;
        IReadOnlyList<SplitInputDto> splitInputs;

        await using (var preConn = await _connectionFactory.CreateOpenConnectionAsync(ct))
        {
            var ev = await preConn.QuerySingleOrDefaultAsync<EventVisibilityRow>(
                new CommandDefinition(
                    "SELECT EventId, IsGuestVisible FROM Events WHERE EventId = @EventId;",
                    new { EventId = eventId },
                    cancellationToken: ct));

            if (ev is null || (!isAdmin && !ev.IsGuestVisible))
            {
                return null;
            }

            var found = await preConn.QuerySingleOrDefaultAsync<ExpenseEntity>(
                new CommandDefinition(
                    "SELECT * FROM Expenses WHERE ExpenseId = @ExpenseId AND EventId = @EventId;",
                    new { ExpenseId = expenseId, EventId = eventId },
                    cancellationToken: ct));

            if (found is null)
            {
                return null;
            }

            existing = found;

            await EnsureAttendeeExistsAsync(preConn, request.PayerAttendeeId, "PayerAttendeeId", ct);
            splitInputs = await ResolveSplitInputsAsync(preConn, eventId, request.Splits, ct);
            await EnsureAttendeesExistAsync(preConn, splitInputs.Select(s => s.AttendeeId).ToArray(), ct);
        }

        ResolvedExchangeRate resolvedRate;
        if (!request.ExchangeRateToUsd.HasValue
            && string.Equals(existing.OriginalCurrencyCode, currencyCode, StringComparison.OrdinalIgnoreCase)
            && existing.SignedOriginalAmountMinor == signedOriginalAmountMinor
            && string.Equals(existing.RateSource, "CsvExact", StringComparison.Ordinal))
        {
            resolvedRate = new ResolvedExchangeRate(
                existing.ExchangeRateToUsd,
                existing.RateSource,
                existing.SignedBaseUsdCents);
        }
        else
        {
            resolvedRate = await _currencyService.ResolveRateAsync(
                eventId,
                currencyCode,
                signedOriginalAmountMinor,
                explicitExchangeRateToUsd: request.ExchangeRateToUsd,
                ct: ct);
        }

        IReadOnlyList<CalculatedSplit> calculatedSplits = _splitCalculator.CalculateDualCurrencySplits(
            splitMode,
            signedOriginalAmountMinor,
            resolvedRate.SignedBaseUsdCents,
            splitInputs);

        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync(ct))
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            // Attendee-focused fields ONLY: never touch SourceType, SourceInstitution,
            // SourceAccountLabel, RawDescription, DedupHash, or UploadBatchId on edit.
            await conn.ExecuteAsync(
                new CommandDefinition(
                    """
                    UPDATE Expenses
                    SET PayerAttendeeId = @PayerAttendeeId,
                        ExpenseDate = @ExpenseDate,
                        Title = @Title,
                        Category = @Category,
                        ExpenseType = @ExpenseType,
                        SplitMode = @SplitMode,
                        OriginalCurrencyCode = @OriginalCurrencyCode,
                        SignedOriginalAmountMinor = @SignedOriginalAmountMinor,
                        ExchangeRateToUsd = @ExchangeRateToUsd,
                        RateSource = @RateSource,
                        SignedBaseUsdCents = @SignedBaseUsdCents,
                        Notes = @Notes,
                        UpdatedAt = datetime('now')
                    WHERE ExpenseId = @ExpenseId AND EventId = @EventId;
                    """,
                    new
                    {
                        ExpenseId = expenseId,
                        EventId = eventId,
                        request.PayerAttendeeId,
                        ExpenseDate = expenseDate,
                        Title = title,
                        Category = category,
                        ExpenseType = expenseType,
                        SplitMode = splitMode,
                        OriginalCurrencyCode = currencyCode,
                        SignedOriginalAmountMinor = signedOriginalAmountMinor,
                        resolvedRate.ExchangeRateToUsd,
                        resolvedRate.RateSource,
                        resolvedRate.SignedBaseUsdCents,
                        Notes = notes
                    },
                    transaction: tx,
                    cancellationToken: ct));

            await conn.ExecuteAsync(
                new CommandDefinition(
                    "DELETE FROM ExpenseSplits WHERE ExpenseId = @ExpenseId;",
                    new { ExpenseId = expenseId },
                    transaction: tx,
                    cancellationToken: ct));

            foreach (var split in calculatedSplits)
            {
                await conn.ExecuteAsync(
                    new CommandDefinition(
                        """
                        INSERT INTO ExpenseSplits (
                            ExpenseId, AttendeeId, ShareOriginalMinor, ShareBaseUsdCents, SplitInputValue
                        ) VALUES (
                            @ExpenseId, @AttendeeId, @ShareOriginalMinor, @ShareBaseUsdCents, @SplitInputValue
                        );
                        """,
                        new
                        {
                            ExpenseId = expenseId,
                            split.AttendeeId,
                            split.ShareOriginalMinor,
                            split.ShareBaseUsdCents,
                            split.SplitInputValue
                        },
                        transaction: tx,
                        cancellationToken: ct));
            }

            await tx.CommitAsync(ct);
        }

        _logger.LogInformation("Updated expense {ExpenseId} in event {EventId}", expenseId, eventId);
        await _backupService.RequestBackupAsync("expense_update", isMajorOperation: false, ct);

        return await GetExpenseByIdAsync(eventId, expenseId, isAdmin, ct);
    }

    public async Task<bool> DeleteExpenseAsync(
        long eventId,
        long expenseId,
        string tombstoneScope = "none",
        CancellationToken ct = default)
    {
        string normalizedScope = NormalizeTombstoneScope(tombstoneScope);

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var existing = await conn.QuerySingleOrDefaultAsync<ExpenseEntity>(
            new CommandDefinition(
                "SELECT * FROM Expenses WHERE ExpenseId = @ExpenseId AND EventId = @EventId;",
                new { ExpenseId = expenseId, EventId = eventId },
                transaction: tx,
                cancellationToken: ct));

        if (existing is null)
        {
            return false;
        }

        if (normalizedScope != "none" && !string.IsNullOrWhiteSpace(existing.DedupHash))
        {
            long? tombstoneEventId = normalizedScope == "event" ? eventId : null;
            string institution = existing.SourceInstitution ?? "Manual";
            string rawDescription = existing.RawDescription ?? existing.Title;
            long amountUsdCents = existing.SignedBaseUsdCents ?? existing.SignedOriginalAmountMinor;

            if (tombstoneEventId.HasValue)
            {
                await conn.ExecuteAsync(
                    new CommandDefinition(
                        """
                        INSERT INTO DeletedTransactionHashes (
                            DedupHash, EventId, Institution, AccountLabel, RawDescription, TransactionDate, AmountUsdCents
                        ) VALUES (
                            @DedupHash, @EventId, @Institution, @AccountLabel, @RawDescription, @TransactionDate, @AmountUsdCents
                        )
                        ON CONFLICT(DedupHash, EventId) DO NOTHING;
                        """,
                        new
                        {
                            existing.DedupHash,
                            EventId = tombstoneEventId.Value,
                            Institution = institution,
                            AccountLabel = existing.SourceAccountLabel,
                            RawDescription = rawDescription,
                            TransactionDate = existing.ExpenseDate,
                            AmountUsdCents = amountUsdCents
                        },
                        transaction: tx,
                        cancellationToken: ct));
            }
            else
            {
                long existingGlobal = await conn.ExecuteScalarAsync<long>(
                    new CommandDefinition(
                        "SELECT COUNT(*) FROM DeletedTransactionHashes WHERE DedupHash = @DedupHash AND EventId IS NULL;",
                        new { existing.DedupHash },
                        transaction: tx,
                        cancellationToken: ct));

                if (existingGlobal == 0)
                {
                    await conn.ExecuteAsync(
                        new CommandDefinition(
                            """
                            INSERT INTO DeletedTransactionHashes (
                                DedupHash, EventId, Institution, AccountLabel, RawDescription, TransactionDate, AmountUsdCents
                            ) VALUES (
                                @DedupHash, NULL, @Institution, @AccountLabel, @RawDescription, @TransactionDate, @AmountUsdCents
                            );
                            """,
                            new
                            {
                                existing.DedupHash,
                                Institution = institution,
                                AccountLabel = existing.SourceAccountLabel,
                                RawDescription = rawDescription,
                                TransactionDate = existing.ExpenseDate,
                                AmountUsdCents = amountUsdCents
                            },
                            transaction: tx,
                            cancellationToken: ct));
                }
            }
        }

        await conn.ExecuteAsync(
            new CommandDefinition(
                "DELETE FROM Expenses WHERE ExpenseId = @ExpenseId AND EventId = @EventId;",
                new { ExpenseId = expenseId, EventId = eventId },
                transaction: tx,
                cancellationToken: ct));

        await tx.CommitAsync(ct);

        _logger.LogInformation(
            "Deleted expense {ExpenseId} in event {EventId} (tombstoneScope={Scope})",
            expenseId,
            eventId,
            normalizedScope);
        await _backupService.RequestBackupAsync("expense_delete", isMajorOperation: false, ct);

        return true;
    }

    private static async Task<IReadOnlyList<SplitInputDto>> ResolveSplitInputsAsync(
        SqliteConnection conn,
        long eventId,
        IReadOnlyList<SplitInputDto>? requestedSplits,
        CancellationToken ct)
    {
        if (requestedSplits is { Count: > 0 })
        {
            return requestedSplits;
        }

        var defaultIds = (await conn.QueryAsync<long>(
            new CommandDefinition(
                """
                SELECT AttendeeId
                FROM EventAttendees
                WHERE EventId = @EventId AND IsDefaultParticipant = 1
                ORDER BY AttendeeId ASC;
                """,
                new { EventId = eventId },
                cancellationToken: ct))).ToList();

        if (defaultIds.Count == 0)
        {
            throw new ArgumentException(
                "No split participants were provided and the event has no default participants.");
        }

        return defaultIds.Select(id => new SplitInputDto(id, null)).ToList();
    }

    private static async Task EnsureAttendeeExistsAsync(
        SqliteConnection conn,
        long attendeeId,
        string paramName,
        CancellationToken ct)
    {
        long exists = await conn.ExecuteScalarAsync<long>(
            new CommandDefinition(
                "SELECT COUNT(*) FROM Attendees WHERE AttendeeId = @AttendeeId;",
                new { AttendeeId = attendeeId },
                cancellationToken: ct));

        if (exists == 0)
        {
            throw new ArgumentException($"Attendee {attendeeId} does not exist.", paramName);
        }
    }

    private static async Task EnsureAttendeesExistAsync(
        SqliteConnection conn,
        long[] attendeeIds,
        CancellationToken ct)
    {
        long[] distinctIds = attendeeIds.Distinct().ToArray();
        if (distinctIds.Length == 0)
        {
            return;
        }

        long foundCount = await conn.ExecuteScalarAsync<long>(
            new CommandDefinition(
                "SELECT COUNT(*) FROM Attendees WHERE AttendeeId IN @Ids;",
                new { Ids = distinctIds },
                cancellationToken: ct));

        if (foundCount != distinctIds.Length)
        {
            throw new ArgumentException("One or more split participant AttendeeIds do not exist.");
        }
    }

    private static ExpenseSplitDto MapSplitToDto(ExpenseSplitRow row) => new(
        row.ExpenseSplitId,
        row.AttendeeId,
        row.AttendeeName,
        row.AvatarColor,
        row.ShareOriginalMinor,
        row.ShareBaseUsdCents,
        row.SplitInputValue);

    private static ExpenseResponseDto MapExpenseToDto(
        ExpenseRow row,
        IReadOnlyList<ExpenseSplitDto> splits,
        bool isAdmin)
    {
        return new ExpenseResponseDto
        {
            ExpenseId = row.ExpenseId,
            EventId = row.EventId,
            PayerAttendeeId = row.PayerAttendeeId,
            PayerName = row.PayerName,
            ExpenseDate = row.ExpenseDate,
            Title = row.Title,
            Category = row.Category,
            ExpenseType = row.ExpenseType,
            SplitMode = row.SplitMode,
            OriginalCurrencyCode = row.OriginalCurrencyCode,
            SignedOriginalAmountMinor = row.SignedOriginalAmountMinor,
            ExchangeRateToUsd = row.ExchangeRateToUsd,
            RateSource = row.RateSource,
            SignedBaseUsdCents = row.SignedBaseUsdCents,
            Notes = row.Notes,
            Splits = splits,
            CreatedAt = row.CreatedAt,
            UpdatedAt = row.UpdatedAt,
            // Explicit Guest privacy boundary: strip all bank/account/CSV provenance fields when !isAdmin
            SourceType = isAdmin ? row.SourceType : null,
            SourceInstitution = isAdmin ? row.SourceInstitution : null,
            SourceAccountLabel = isAdmin ? row.SourceAccountLabel : null,
            RawDescription = isAdmin ? row.RawDescription : null,
            DedupHash = isAdmin ? row.DedupHash : null,
            UploadBatchId = isAdmin ? row.UploadBatchId : null
        };
    }

    private static string NormalizeRequiredTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("Expense Title is required.", nameof(title));
        }

        string trimmed = title.Trim();
        if (trimmed.Length > 200)
        {
            throw new ArgumentException("Expense Title cannot exceed 200 characters.", nameof(title));
        }

        return trimmed;
    }

    private static string NormalizeRequiredDate(string? date)
    {
        if (string.IsNullOrWhiteSpace(date))
        {
            throw new ArgumentException("ExpenseDate is required.", nameof(date));
        }

        return date.Trim();
    }

    private static string NormalizeCategory(string? category)
    {
        return string.IsNullOrWhiteSpace(category) ? "General" : category.Trim();
    }

    private static string NormalizeExpenseType(string? expenseType)
    {
        if (string.IsNullOrWhiteSpace(expenseType))
        {
            return "Expense";
        }

        return expenseType.Trim().ToLowerInvariant() switch
        {
            "expense" => "Expense",
            "refund" => "Refund",
            _ => throw new ArgumentException($"Unsupported ExpenseType '{expenseType}'. Must be Expense or Refund.", nameof(expenseType))
        };
    }

    private static string NormalizeTombstoneScope(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope))
        {
            return "none";
        }

        return scope.Trim().ToLowerInvariant() switch
        {
            "none" => "none",
            "event" => "event",
            "global" => "global",
            _ => throw new ArgumentException($"Unsupported tombstoneScope '{scope}'. Must be none, event, or global.", nameof(scope))
        };
    }

    private static string? NormalizeOptionalText(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private sealed class EventVisibilityRow
    {
        public long EventId { get; set; }
        public bool IsGuestVisible { get; set; }
    }

    private sealed class ExpenseRow
    {
        public long ExpenseId { get; set; }
        public long EventId { get; set; }
        public long PayerAttendeeId { get; set; }
        public string PayerName { get; set; } = string.Empty;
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
        public string SourceType { get; set; } = "Manual";
        public string? SourceInstitution { get; set; }
        public string? SourceAccountLabel { get; set; }
        public string? RawDescription { get; set; }
        public string? DedupHash { get; set; }
        public string? UploadBatchId { get; set; }
        public string CreatedAt { get; set; } = string.Empty;
        public string UpdatedAt { get; set; } = string.Empty;
    }

    private sealed class ExpenseSplitRow
    {
        public long ExpenseSplitId { get; set; }
        public long ExpenseId { get; set; }
        public long AttendeeId { get; set; }
        public string AttendeeName { get; set; } = string.Empty;
        public string AvatarColor { get; set; } = "#2563EB";
        public long ShareOriginalMinor { get; set; }
        public long? ShareBaseUsdCents { get; set; }
        public decimal? SplitInputValue { get; set; }
    }
}
