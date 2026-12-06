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

    public async Task<BulkUpdateExpensesResultDto?> BulkUpdateExpensesAsync(
        long eventId,
        BulkUpdateExpensesRequest request,
        bool isAdmin,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.ExpenseIds is null || request.ExpenseIds.Count == 0)
        {
            throw new ArgumentException("At least one ExpenseId is required.", nameof(request));
        }

        if (request.ExpenseIds.Any(id => id <= 0))
        {
            throw new ArgumentException("All ExpenseIds must be positive.", nameof(request));
        }

        long[] expenseIds = request.ExpenseIds.Distinct().ToArray();

        bool hasMutation = request.PayerAttendeeId.HasValue
            || request.Category is not null
            || request.ExpenseDate is not null
            || request.ExpenseType is not null
            || request.NotesMode is not null
            || request.SplitUpdate is not null;

        if (!hasMutation)
        {
            throw new ArgumentException("At least one field to update must be specified.", nameof(request));
        }

        string? normalizedCategory = request.Category is not null
            ? NormalizeCategory(request.Category)
            : null;
        string? normalizedExpenseDate = request.ExpenseDate is not null
            ? NormalizeRequiredDate(request.ExpenseDate)
            : null;
        string? normalizedExpenseType = request.ExpenseType is not null
            ? NormalizeRequiredExpenseType(request.ExpenseType)
            : null;
        string? normalizedNotesMode = request.NotesMode is not null
            ? NormalizeNotesMode(request.NotesMode)
            : null;
        string? normalizedNotes = normalizedNotesMode is "Replace" or "Append"
            ? NormalizeOptionalText(request.Notes)
            : null;

        if (normalizedNotesMode == "Append" && normalizedNotes is null)
        {
            throw new ArgumentException("Notes text is required when NotesMode is Append.", nameof(request));
        }

        string? splitAction = null;
        string? replaceSplitMode = null;
        long[]? targetAttendeeIds = null;

        if (request.SplitUpdate is not null)
        {
            splitAction = NormalizeBulkSplitAction(request.SplitUpdate.Action);

            if (splitAction == "Replace")
            {
                replaceSplitMode = SplitCalculatorService.NormalizeSplitMode(request.SplitUpdate.SplitMode);
                if (replaceSplitMode == "Exact")
                {
                    throw new ArgumentException(
                        "Bulk split Replace does not support Exact mode. Use Equal, Percent, or Shares.",
                        nameof(request));
                }

                if (request.SplitUpdate.Splits is null || request.SplitUpdate.Splits.Count == 0)
                {
                    throw new ArgumentException(
                        "Splits are required when SplitUpdate Action is Replace.",
                        nameof(request));
                }

                if (request.SplitUpdate.Splits.Any(s => s.AttendeeId <= 0))
                {
                    throw new ArgumentException("All split AttendeeIds must be positive.", nameof(request));
                }

                targetAttendeeIds = request.SplitUpdate.Splits.Select(s => s.AttendeeId).Distinct().ToArray();
                if (targetAttendeeIds.Length != request.SplitUpdate.Splits.Count)
                {
                    throw new ArgumentException("Duplicate AttendeeId found in Splits.", nameof(request));
                }
            }
            else
            {
                if (request.SplitUpdate.AttendeeIds is null || request.SplitUpdate.AttendeeIds.Count == 0)
                {
                    throw new ArgumentException(
                        $"AttendeeIds are required when SplitUpdate Action is {splitAction}.",
                        nameof(request));
                }

                if (request.SplitUpdate.AttendeeIds.Any(id => id <= 0))
                {
                    throw new ArgumentException("All AttendeeIds must be positive.", nameof(request));
                }

                targetAttendeeIds = request.SplitUpdate.AttendeeIds.Distinct().ToArray();
            }
        }

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition("BEGIN IMMEDIATE;", cancellationToken: ct));

        try
        {
            var ev = await conn.QuerySingleOrDefaultAsync<EventVisibilityRow>(
                new CommandDefinition(
                    "SELECT EventId, IsGuestVisible FROM Events WHERE EventId = @EventId;",
                    new { EventId = eventId },
                    cancellationToken: ct));

            if (ev is null || (!isAdmin && !ev.IsGuestVisible))
            {
                await conn.ExecuteAsync(new CommandDefinition("ROLLBACK;", cancellationToken: CancellationToken.None));
                return null;
            }

            if (request.PayerAttendeeId.HasValue)
            {
                await EnsureAttendeeExistsAsync(conn, request.PayerAttendeeId.Value, "PayerAttendeeId", ct);
                await EnsureEventAttendeesAssignedAsync(conn, eventId, [request.PayerAttendeeId.Value], ct);
            }

            if (splitAction is "Replace" or "AddAttendees")
            {
                await EnsureAttendeesExistAsync(conn, targetAttendeeIds!, ct);
                await EnsureEventAttendeesAssignedAsync(conn, eventId, targetAttendeeIds!, ct);
            }

            var loadedExpenses = (await conn.QueryAsync<ExpenseEntity>(
                new CommandDefinition(
                    "SELECT * FROM Expenses WHERE EventId = @EventId AND ExpenseId IN @ExpenseIds;",
                    new { EventId = eventId, ExpenseIds = expenseIds },
                    cancellationToken: ct))).ToList();

            if (loadedExpenses.Count != expenseIds.Length)
            {
                throw new ArgumentException("One or more ExpenseIds do not exist or do not belong to this event.");
            }

            var existingSplitRows = (await conn.QueryAsync<ExpenseSplitEntity>(
                new CommandDefinition(
                    "SELECT * FROM ExpenseSplits WHERE ExpenseId IN @ExpenseIds ORDER BY ExpenseId ASC, AttendeeId ASC;",
                    new { ExpenseIds = expenseIds },
                    cancellationToken: ct))).ToList();

            var splitsByExpense = existingSplitRows
                .GroupBy(s => s.ExpenseId)
                .ToDictionary(g => g.Key, g => g.ToList());

            var updates = new List<(
                long ExpenseId,
                long PayerAttendeeId,
                string ExpenseDate,
                string Category,
                string ExpenseType,
                string SplitMode,
                long SignedOriginalAmountMinor,
                long? SignedBaseUsdCents,
                string? Notes,
                IReadOnlyList<CalculatedSplit>? Splits)>(loadedExpenses.Count);

            foreach (var exp in loadedExpenses)
            {
                long newPayerId = request.PayerAttendeeId ?? exp.PayerAttendeeId;
                string newCategory = normalizedCategory ?? exp.Category;
                string newExpenseDate = normalizedExpenseDate ?? exp.ExpenseDate;
                string newExpenseType = normalizedExpenseType ?? exp.ExpenseType;

                long targetSign = newExpenseType == "Refund" ? -1L : 1L;
                long newSignedOriginal = Math.Abs(exp.SignedOriginalAmountMinor) * targetSign;
                long? newSignedBaseUsd = exp.SignedBaseUsdCents.HasValue
                    ? Math.Abs(exp.SignedBaseUsdCents.Value) * targetSign
                    : null;
                bool signFlipped = newSignedOriginal != exp.SignedOriginalAmountMinor;

                string? newNotes = normalizedNotesMode switch
                {
                    "Replace" => normalizedNotes,
                    "Clear" => null,
                    "Append" => string.IsNullOrWhiteSpace(exp.Notes)
                        ? normalizedNotes
                        : $"{exp.Notes}\n{normalizedNotes}",
                    _ => exp.Notes
                };

                var existingSplits = splitsByExpense.TryGetValue(exp.ExpenseId, out var list)
                    ? list
                    : [];

                string newSplitMode = exp.SplitMode;
                IReadOnlyList<CalculatedSplit>? calculatedSplits = null;

                if (splitAction == "Replace")
                {
                    newSplitMode = replaceSplitMode!;
                    calculatedSplits = _splitCalculator.CalculateDualCurrencySplits(
                        newSplitMode,
                        newSignedOriginal,
                        newSignedBaseUsd,
                        request.SplitUpdate!.Splits!);
                }
                else if (splitAction == "AddAttendees")
                {
                    var existingByAttendee = existingSplits.ToDictionary(s => s.AttendeeId);
                    var unionAttendeeIds = existingSplits
                        .Select(s => s.AttendeeId)
                        .Concat(targetAttendeeIds!)
                        .Distinct()
                        .OrderBy(id => id)
                        .ToList();

                    List<SplitInputDto> inputs;
                    if (string.Equals(exp.SplitMode, "Shares", StringComparison.Ordinal))
                    {
                        newSplitMode = "Shares";
                        inputs = unionAttendeeIds
                            .Select(id => new SplitInputDto(
                                id,
                                existingByAttendee.TryGetValue(id, out var existingSplit)
                                    ? existingSplit.SplitInputValue ?? 1m
                                    : 1m))
                            .ToList();
                    }
                    else
                    {
                        newSplitMode = "Equal";
                        inputs = unionAttendeeIds
                            .Select(id => new SplitInputDto(id, null))
                            .ToList();
                    }

                    calculatedSplits = _splitCalculator.CalculateDualCurrencySplits(
                        newSplitMode,
                        newSignedOriginal,
                        newSignedBaseUsd,
                        inputs);
                }
                else if (splitAction == "RemoveAttendees")
                {
                    var removeSet = targetAttendeeIds!.ToHashSet();
                    var remaining = existingSplits
                        .Where(s => !removeSet.Contains(s.AttendeeId))
                        .ToList();

                    if (remaining.Count == 0)
                    {
                        throw new ArgumentException(
                            $"Removing attendees would leave expense '{exp.Title}' (ID {exp.ExpenseId}) with 0 participants.");
                    }

                    List<SplitInputDto> inputs;
                    if (string.Equals(exp.SplitMode, "Shares", StringComparison.Ordinal))
                    {
                        newSplitMode = "Shares";
                        inputs = remaining
                            .Select(s => new SplitInputDto(s.AttendeeId, s.SplitInputValue ?? 1m))
                            .ToList();
                    }
                    else
                    {
                        newSplitMode = "Equal";
                        inputs = remaining
                            .Select(s => new SplitInputDto(s.AttendeeId, null))
                            .ToList();
                    }

                    calculatedSplits = _splitCalculator.CalculateDualCurrencySplits(
                        newSplitMode,
                        newSignedOriginal,
                        newSignedBaseUsd,
                        inputs);
                }
                else if (signFlipped)
                {
                    calculatedSplits = existingSplits
                        .Select(s => new CalculatedSplit(
                            s.AttendeeId,
                            -s.ShareOriginalMinor,
                            s.ShareBaseUsdCents.HasValue ? -s.ShareBaseUsdCents.Value : null,
                            s.SplitInputValue))
                        .ToList();
                }

                updates.Add((
                    exp.ExpenseId,
                    newPayerId,
                    newExpenseDate,
                    newCategory,
                    newExpenseType,
                    newSplitMode,
                    newSignedOriginal,
                    newSignedBaseUsd,
                    newNotes,
                    calculatedSplits));
            }

            foreach (var upd in updates)
            {
                // Attendee-focused fields ONLY: never touch SourceType, SourceInstitution,
                // SourceAccountLabel, RawDescription, DedupHash, or UploadBatchId on bulk edit.
                await conn.ExecuteAsync(
                    new CommandDefinition(
                        """
                        UPDATE Expenses
                        SET PayerAttendeeId = @PayerAttendeeId,
                            ExpenseDate = @ExpenseDate,
                            Category = @Category,
                            ExpenseType = @ExpenseType,
                            SplitMode = @SplitMode,
                            SignedOriginalAmountMinor = @SignedOriginalAmountMinor,
                            SignedBaseUsdCents = @SignedBaseUsdCents,
                            Notes = @Notes,
                            UpdatedAt = datetime('now')
                        WHERE ExpenseId = @ExpenseId AND EventId = @EventId;
                        """,
                        new
                        {
                            upd.ExpenseId,
                            EventId = eventId,
                            upd.PayerAttendeeId,
                            upd.ExpenseDate,
                            upd.Category,
                            upd.ExpenseType,
                            upd.SplitMode,
                            upd.SignedOriginalAmountMinor,
                            upd.SignedBaseUsdCents,
                            upd.Notes
                        },
                        cancellationToken: ct));

                if (upd.Splits is not null)
                {
                    await conn.ExecuteAsync(
                        new CommandDefinition(
                            "DELETE FROM ExpenseSplits WHERE ExpenseId = @ExpenseId;",
                            new { upd.ExpenseId },
                            cancellationToken: ct));

                    foreach (var split in upd.Splits)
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
                                    upd.ExpenseId,
                                    split.AttendeeId,
                                    split.ShareOriginalMinor,
                                    split.ShareBaseUsdCents,
                                    split.SplitInputValue
                                },
                                cancellationToken: ct));
                    }
                }
            }

            await conn.ExecuteAsync(new CommandDefinition("COMMIT;", cancellationToken: ct));
        }
        catch
        {
            try
            {
                await conn.ExecuteAsync(new CommandDefinition("ROLLBACK;", cancellationToken: CancellationToken.None));
            }
            catch
            {
                // Ignore rollback failure on already-aborted connection
            }

            throw;
        }

        _logger.LogInformation("Bulk updated {Count} expenses in event {EventId}", expenseIds.Length, eventId);
        await _backupService.RequestBackupAsync("bulk_expense_update", isMajorOperation: false, ct);

        var updatedRows = (await conn.QueryAsync<ExpenseRow>(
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
                WHERE e.EventId = @EventId AND e.ExpenseId IN @ExpenseIds
                ORDER BY e.ExpenseDate DESC, e.ExpenseId DESC;
                """,
                new { EventId = eventId, ExpenseIds = expenseIds },
                cancellationToken: ct))).ToList();

        var reloadedSplits = (await conn.QueryAsync<ExpenseSplitRow>(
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

        var reloadedSplitsByExpense = reloadedSplits
            .GroupBy(s => s.ExpenseId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ExpenseSplitDto>)g.Select(MapSplitToDto).ToList());

        var dtos = updatedRows
            .Select(e => MapExpenseToDto(
                e,
                reloadedSplitsByExpense.TryGetValue(e.ExpenseId, out var splits) ? splits : [],
                isAdmin))
            .ToList();

        return new BulkUpdateExpensesResultDto(dtos.Count, dtos);
    }

    public async Task<BulkDeleteExpensesResultDto?> BulkDeleteExpensesAsync(
        long eventId,
        BulkDeleteExpensesRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string normalizedScope = NormalizeTombstoneScope(request.TombstoneScope);

        if (request.ExpenseIds is null || request.ExpenseIds.Count == 0)
        {
            throw new ArgumentException("At least one ExpenseId is required.", nameof(request));
        }

        if (request.ExpenseIds.Any(id => id <= 0))
        {
            throw new ArgumentException("All ExpenseIds must be positive.", nameof(request));
        }

        long[] expenseIds = request.ExpenseIds.Distinct().ToArray();

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition("BEGIN IMMEDIATE;", cancellationToken: ct));

        int deletedCount;
        int tombstonedCount = 0;

        try
        {
            var ev = await conn.QuerySingleOrDefaultAsync<EventVisibilityRow>(
                new CommandDefinition(
                    "SELECT EventId, IsGuestVisible FROM Events WHERE EventId = @EventId;",
                    new { EventId = eventId },
                    cancellationToken: ct));

            if (ev is null)
            {
                await conn.ExecuteAsync(new CommandDefinition("ROLLBACK;", cancellationToken: CancellationToken.None));
                return null;
            }

            var loadedExpenses = (await conn.QueryAsync<ExpenseEntity>(
                new CommandDefinition(
                    "SELECT * FROM Expenses WHERE EventId = @EventId AND ExpenseId IN @ExpenseIds;",
                    new { EventId = eventId, ExpenseIds = expenseIds },
                    cancellationToken: ct))).ToList();

            if (loadedExpenses.Count != expenseIds.Length)
            {
                throw new ArgumentException("One or more ExpenseIds do not exist or do not belong to this event.");
            }

            if (normalizedScope != "none")
            {
                foreach (var existing in loadedExpenses)
                {
                    if (string.IsNullOrWhiteSpace(existing.DedupHash))
                    {
                        continue;
                    }

                    string institution = existing.SourceInstitution ?? "Manual";
                    string rawDescription = existing.RawDescription ?? existing.Title;
                    long amountUsdCents = existing.SignedBaseUsdCents ?? existing.SignedOriginalAmountMinor;

                    if (normalizedScope == "event")
                    {
                        int inserted = await conn.ExecuteAsync(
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
                                    EventId = eventId,
                                    Institution = institution,
                                    AccountLabel = existing.SourceAccountLabel,
                                    RawDescription = rawDescription,
                                    TransactionDate = existing.ExpenseDate,
                                    AmountUsdCents = amountUsdCents
                                },
                                cancellationToken: ct));

                        tombstonedCount += inserted;
                    }
                    else
                    {
                        long existingGlobal = await conn.ExecuteScalarAsync<long>(
                            new CommandDefinition(
                                "SELECT COUNT(*) FROM DeletedTransactionHashes WHERE DedupHash = @DedupHash AND EventId IS NULL;",
                                new { existing.DedupHash },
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
                                    cancellationToken: ct));

                            tombstonedCount++;
                        }
                    }
                }
            }

            deletedCount = await conn.ExecuteAsync(
                new CommandDefinition(
                    "DELETE FROM Expenses WHERE EventId = @EventId AND ExpenseId IN @ExpenseIds;",
                    new { EventId = eventId, ExpenseIds = expenseIds },
                    cancellationToken: ct));

            await conn.ExecuteAsync(new CommandDefinition("COMMIT;", cancellationToken: ct));
        }
        catch
        {
            try
            {
                await conn.ExecuteAsync(new CommandDefinition("ROLLBACK;", cancellationToken: CancellationToken.None));
            }
            catch
            {
                // Ignore rollback failure on already-aborted connection
            }

            throw;
        }

        _logger.LogInformation(
            "Bulk deleted {DeletedCount} expenses in event {EventId} (tombstoneScope={Scope}, tombstoned={TombstonedCount})",
            deletedCount,
            eventId,
            normalizedScope,
            tombstonedCount);
        await _backupService.RequestBackupAsync("bulk_expense_delete", isMajorOperation: true, ct);

        return new BulkDeleteExpensesResultDto(deletedCount, tombstonedCount);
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

    private static async Task EnsureEventAttendeesAssignedAsync(
        SqliteConnection conn,
        long eventId,
        long[] attendeeIds,
        CancellationToken ct)
    {
        foreach (long attendeeId in attendeeIds.Distinct())
        {
            await conn.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT OR IGNORE INTO EventAttendees (EventId, AttendeeId, IsDefaultParticipant)
                    VALUES (@EventId, @AttendeeId, 0);
                    """,
                    new { EventId = eventId, AttendeeId = attendeeId },
                    cancellationToken: ct));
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

    private static string NormalizeRequiredExpenseType(string? expenseType)
    {
        if (string.IsNullOrWhiteSpace(expenseType))
        {
            throw new ArgumentException("ExpenseType cannot be empty when specified.", nameof(expenseType));
        }

        return NormalizeExpenseType(expenseType);
    }

    private static string NormalizeNotesMode(string? notesMode)
    {
        if (string.IsNullOrWhiteSpace(notesMode))
        {
            throw new ArgumentException("NotesMode cannot be empty when specified.", nameof(notesMode));
        }

        return notesMode.Trim().ToLowerInvariant() switch
        {
            "replace" => "Replace",
            "append" => "Append",
            "clear" => "Clear",
            _ => throw new ArgumentException(
                $"Unsupported NotesMode '{notesMode}'. Must be Replace, Append, or Clear.",
                nameof(notesMode))
        };
    }

    private static string NormalizeBulkSplitAction(string? action)
    {
        if (string.IsNullOrWhiteSpace(action))
        {
            throw new ArgumentException("SplitUpdate Action is required.", nameof(action));
        }

        return action.Trim().ToLowerInvariant() switch
        {
            "replace" => "Replace",
            "addattendees" => "AddAttendees",
            "removeattendees" => "RemoveAttendees",
            _ => throw new ArgumentException(
                $"Unsupported SplitUpdate Action '{action}'. Must be Replace, AddAttendees, or RemoveAttendees.",
                nameof(action))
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
