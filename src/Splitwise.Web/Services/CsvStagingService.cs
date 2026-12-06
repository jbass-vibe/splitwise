using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Splitwise.Web.Data;
using Splitwise.Web.Models;

namespace Splitwise.Web.Services;

public sealed record CsvUploadFile(string FileName, string Content);

public sealed class CsvStagingService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly CsvParserService _csvParser;
    private readonly SplitCalculatorService _splitCalculator;
    private readonly CurrencyService _currencyService;
    private readonly BackupService _backupService;
    private readonly ILogger<CsvStagingService> _logger;

    public CsvStagingService(
        SqliteConnectionFactory connectionFactory,
        CsvParserService csvParser,
        SplitCalculatorService splitCalculator,
        CurrencyService currencyService,
        BackupService backupService,
        ILogger<CsvStagingService> logger)
    {
        _connectionFactory = connectionFactory;
        _csvParser = csvParser;
        _splitCalculator = splitCalculator;
        _currencyService = currencyService;
        _backupService = backupService;
        _logger = logger;
    }

    // --- Import Account Presets (Admin-Only) ---

    public async Task<IReadOnlyList<ImportAccountDto>> GetImportAccountsAsync(CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        var rows = await conn.QueryAsync<ImportAccountRow>(
            new CommandDefinition(
                """
                SELECT ia.ImportAccountId,
                       ia.AccountLabel,
                       ia.Institution,
                       ia.DefaultPayerAttendeeId,
                       a.FullName AS DefaultPayerName,
                       ia.CreatedAt
                FROM ImportAccounts ia
                LEFT JOIN Attendees a ON a.AttendeeId = ia.DefaultPayerAttendeeId
                ORDER BY ia.AccountLabel COLLATE NOCASE ASC;
                """,
                cancellationToken: ct));

        return rows.Select(r => new ImportAccountDto(
            r.ImportAccountId,
            r.AccountLabel,
            r.Institution,
            r.DefaultPayerAttendeeId,
            r.DefaultPayerName,
            r.CreatedAt)).ToList();
    }

    public async Task<ImportAccountDto> CreateImportAccountAsync(
        CreateImportAccountRequest request,
        CancellationToken ct = default)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        string label = request.AccountLabel?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(label))
        {
            throw new ArgumentException("AccountLabel is required.", nameof(request));
        }

        string institution = NormalizeInstitutionRequired(request.Institution);

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        if (request.DefaultPayerAttendeeId.HasValue)
        {
            int attendeeExists = await conn.ExecuteScalarAsync<int>(
                new CommandDefinition(
                    "SELECT COUNT(*) FROM Attendees WHERE AttendeeId = @AttendeeId;",
                    new { AttendeeId = request.DefaultPayerAttendeeId.Value },
                    cancellationToken: ct));

            if (attendeeExists == 0)
            {
                throw new KeyNotFoundException($"Attendee {request.DefaultPayerAttendeeId.Value} was not found.");
            }
        }

        long id;
        try
        {
            id = await conn.ExecuteScalarAsync<long>(
                new CommandDefinition(
                    """
                    INSERT INTO ImportAccounts (AccountLabel, Institution, DefaultPayerAttendeeId)
                    VALUES (@AccountLabel, @Institution, @DefaultPayerAttendeeId);
                    SELECT last_insert_rowid();
                    """,
                    new
                    {
                        AccountLabel = label,
                        Institution = institution,
                        request.DefaultPayerAttendeeId
                    },
                    cancellationToken: ct));
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            throw new InvalidOperationException($"An import account preset named '{label}' already exists.", ex);
        }

        var created = await conn.QuerySingleAsync<ImportAccountRow>(
            new CommandDefinition(
                """
                SELECT ia.ImportAccountId,
                       ia.AccountLabel,
                       ia.Institution,
                       ia.DefaultPayerAttendeeId,
                       a.FullName AS DefaultPayerName,
                       ia.CreatedAt
                FROM ImportAccounts ia
                LEFT JOIN Attendees a ON a.AttendeeId = ia.DefaultPayerAttendeeId
                WHERE ia.ImportAccountId = @ImportAccountId;
                """,
                new { ImportAccountId = id },
                cancellationToken: ct));

        return new ImportAccountDto(
            created.ImportAccountId,
            created.AccountLabel,
            created.Institution,
            created.DefaultPayerAttendeeId,
            created.DefaultPayerName,
            created.CreatedAt);
    }

    public async Task<bool> DeleteImportAccountAsync(long importAccountId, CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        int affected = await conn.ExecuteAsync(
            new CommandDefinition(
                "DELETE FROM ImportAccounts WHERE ImportAccountId = @ImportAccountId;",
                new { ImportAccountId = importAccountId },
                cancellationToken: ct));
        return affected > 0;
    }

    // --- Event-First CSV Staging ---

    public async Task<StagingSessionDto> StageFilesForEventAsync(
        long eventId,
        string? institution,
        string accountLabel,
        long defaultPayerAttendeeId,
        IReadOnlyList<CsvUploadFile> files,
        CancellationToken ct = default)
    {
        if (files is null || files.Count == 0)
        {
            throw new ArgumentException("At least one CSV file is required.", nameof(files));
        }

        string normalizedLabel = accountLabel?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalizedLabel))
        {
            throw new ArgumentException("AccountLabel is required.", nameof(accountLabel));
        }

        string? overrideInstitution = string.IsNullOrWhiteSpace(institution)
            || institution.Equals("Auto", StringComparison.OrdinalIgnoreCase)
            ? null
            : NormalizeInstitutionRequired(institution);

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        // Prune expired staging sessions (> 24 hours old)
        await conn.ExecuteAsync(
            new CommandDefinition(
                "DELETE FROM StagingSessions WHERE CreatedAt < datetime('now', '-24 hours');",
                cancellationToken: ct));

        var evt = await conn.QuerySingleOrDefaultAsync<EventRow>(
            new CommandDefinition(
                """
                SELECT EventId, Name, StartDate, EndDate, DefaultCurrencyCode, DefaultExchangeRateToUsd
                FROM Events
                WHERE EventId = @EventId;
                """,
                new { EventId = eventId },
                cancellationToken: ct));

        if (evt is null)
        {
            throw new KeyNotFoundException($"Event {eventId} was not found.");
        }

        int payerExists = await conn.ExecuteScalarAsync<int>(
            new CommandDefinition(
                "SELECT COUNT(*) FROM Attendees WHERE AttendeeId = @AttendeeId;",
                new { AttendeeId = defaultPayerAttendeeId },
                cancellationToken: ct));

        if (payerExists == 0)
        {
            throw new KeyNotFoundException($"Default payer attendee {defaultPayerAttendeeId} was not found.");
        }

        // Pre-fill participants from the event's IsDefaultParticipant = 1 attendees
        var defaultParticipantIds = (await conn.QueryAsync<long>(
            new CommandDefinition(
                """
                SELECT AttendeeId
                FROM EventAttendees
                WHERE EventId = @EventId AND IsDefaultParticipant = 1
                ORDER BY AttendeeId ASC;
                """,
                new { EventId = eventId },
                cancellationToken: ct))).ToList();

        if (defaultParticipantIds.Count == 0)
        {
            defaultParticipantIds = (await conn.QueryAsync<long>(
                new CommandDefinition(
                    """
                    SELECT AttendeeId
                    FROM EventAttendees
                    WHERE EventId = @EventId
                    ORDER BY AttendeeId ASC;
                    """,
                    new { EventId = eventId },
                    cancellationToken: ct))).ToList();
        }

        if (defaultParticipantIds.Count == 0)
        {
            defaultParticipantIds.Add(defaultPayerAttendeeId);
        }

        var defaultSplits = defaultParticipantIds
            .Select(id => new SplitInputDto(id, null))
            .ToList();

        var parsedRows = new List<ParsedCsvRow>();
        var fileNames = new List<string>(files.Count);

        foreach (var file in files)
        {
            string safeName = string.IsNullOrWhiteSpace(file.FileName) ? "upload.csv" : Path.GetFileName(file.FileName.Trim());
            fileNames.Add(safeName);

            var rows = _csvParser.ParseCsvContent(
                file.Content ?? string.Empty,
                normalizedLabel,
                defaultPayerAttendeeId,
                overrideInstitution);

            parsedRows.AddRange(rows);
        }

        string sessionInstitution = overrideInstitution
            ?? parsedRows.FirstOrDefault()?.Institution
            ?? CsvInstitutions.Chase;

        // Assign _OCC_n suffixes for same-day identical charges within the batch
        var occCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var stagedEntries = new List<(ParsedCsvRow Row, string EffectiveHash, bool IsPotentialCollision)>(parsedRows.Count);

        foreach (var row in parsedRows)
        {
            occCounts.TryGetValue(row.BaseDedupHash, out int prevCount);
            int currentCount = prevCount + 1;
            occCounts[row.BaseDedupHash] = currentCount;

            string effectiveHash = currentCount == 1
                ? row.BaseDedupHash
                : $"{row.BaseDedupHash}_OCC_{currentCount}";

            bool isPotentialCollision = currentCount > 1;
            stagedEntries.Add((row, effectiveHash, isPotentialCollision));
        }

        // Batch-query existing expenses and tombstones for all effective hashes
        var allHashes = stagedEntries.Select(e => e.EffectiveHash).Distinct(StringComparer.Ordinal).ToList();

        var existingExpensesByHash = new Dictionary<string, List<ExistingExpenseDedupRow>>(StringComparer.Ordinal);
        var tombstonedHashes = new HashSet<string>(StringComparer.Ordinal);

        if (allHashes.Count > 0)
        {
            var existingRows = await conn.QueryAsync<ExistingExpenseDedupRow>(
                new CommandDefinition(
                    """
                    SELECT ex.DedupHash,
                           ex.EventId,
                           ev.Name AS EventName
                    FROM Expenses ex
                    INNER JOIN Events ev ON ev.EventId = ex.EventId
                    WHERE ex.DedupHash IN @Hashes;
                    """,
                    new { Hashes = allHashes },
                    cancellationToken: ct));

            foreach (var er in existingRows)
            {
                if (!existingExpensesByHash.TryGetValue(er.DedupHash, out var list))
                {
                    list = [];
                    existingExpensesByHash[er.DedupHash] = list;
                }
                list.Add(er);
            }

            var tombstoneRows = await conn.QueryAsync<string>(
                new CommandDefinition(
                    """
                    SELECT DISTINCT DedupHash
                    FROM DeletedTransactionHashes
                    WHERE DedupHash IN @Hashes
                      AND (EventId IS NULL OR EventId = @EventId);
                    """,
                    new { Hashes = allHashes, EventId = eventId },
                    cancellationToken: ct));

            foreach (string h in tombstoneRows)
            {
                tombstonedHashes.Add(h);
            }
        }

        // Collect batch CsvExact rates by currency for intra-batch + event CsvAverage waterfall
        var batchExactRatesByCurrency = new Dictionary<string, List<decimal>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (row, _, _) in stagedEntries)
        {
            if (!string.Equals(row.OriginalCurrencyCode, "USD", StringComparison.OrdinalIgnoreCase)
                && string.Equals(row.RateSource, CsvRateSources.CsvExact, StringComparison.Ordinal)
                && row.ExchangeRateToUsd is > 0m)
            {
                if (!batchExactRatesByCurrency.TryGetValue(row.OriginalCurrencyCode, out var rateList))
                {
                    rateList = [];
                    batchExactRatesByCurrency[row.OriginalCurrencyCode] = rateList;
                }
                rateList.Add(row.ExchangeRateToUsd.Value);
            }
        }

        var dbConfirmedRatesByCurrency = new Dictionary<string, List<decimal>>(StringComparer.OrdinalIgnoreCase);
        var foreignCurrenciesNeedingAverage = stagedEntries
            .Where(e => !string.Equals(e.Row.OriginalCurrencyCode, "USD", StringComparison.OrdinalIgnoreCase)
                        && (!e.Row.ExchangeRateToUsd.HasValue || string.Equals(e.Row.RateSource, CsvRateSources.Pending, StringComparison.Ordinal)))
            .Select(e => CurrencyCatalog.NormalizeCode(e.Row.OriginalCurrencyCode))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (string currency in foreignCurrenciesNeedingAverage)
        {
            var dbRates = (await conn.QueryAsync<decimal>(
                new CommandDefinition(
                    """
                    SELECT ExchangeRateToUsd
                    FROM Expenses
                    WHERE EventId = @EventId
                      AND OriginalCurrencyCode = @CurrencyCode
                      AND RateSource IN ('CsvExact', 'Manual')
                      AND ExchangeRateToUsd IS NOT NULL;
                    """,
                    new { EventId = eventId, CurrencyCode = currency },
                    cancellationToken: ct))).ToList();

            dbConfirmedRatesByCurrency[currency] = dbRates;
        }

        var candidates = new List<StagingCandidateDto>(stagedEntries.Count);
        for (int i = 0; i < stagedEntries.Count; i++)
        {
            var (row, effectiveHash, isPotentialCollision) = stagedEntries[i];

            bool isAlreadyImportedInCurrentEvent = false;
            string? alreadyImportedOtherEventName = null;

            if (existingExpensesByHash.TryGetValue(effectiveHash, out var matches))
            {
                if (matches.Any(m => m.EventId == eventId))
                {
                    isAlreadyImportedInCurrentEvent = true;
                }
                else
                {
                    alreadyImportedOtherEventName = matches.First().EventName;
                }
            }

            bool isTombstoned = tombstonedHashes.Contains(effectiveHash);
            bool isPayoff = string.Equals(row.Classification, CsvClassifications.CreditCardPayoff, StringComparison.OrdinalIgnoreCase);
            bool isIncludedByDefault = !isPayoff && !isAlreadyImportedInCurrentEvent && !isTombstoned;

            // Exchange rate waterfall: CsvExact -> batch/event CsvAverage -> Pending
            decimal? exchangeRateToUsd = row.ExchangeRateToUsd;
            string rateSource = row.RateSource;
            long? signedBaseUsdCents = row.SignedBaseUsdCents;

            string normalizedCurrency = CurrencyCatalog.NormalizeCode(row.OriginalCurrencyCode);
            if (normalizedCurrency == "USD")
            {
                exchangeRateToUsd = 1.0m;
                rateSource = CsvRateSources.BaseUsd;
                signedBaseUsdCents = row.SignedOriginalAmountMinor;
            }
            else if (!exchangeRateToUsd.HasValue || string.Equals(rateSource, CsvRateSources.Pending, StringComparison.Ordinal))
            {
                var combinedRates = new List<decimal>();
                if (dbConfirmedRatesByCurrency.TryGetValue(normalizedCurrency, out var dbRates))
                {
                    combinedRates.AddRange(dbRates);
                }
                if (batchExactRatesByCurrency.TryGetValue(normalizedCurrency, out var batchRates))
                {
                    combinedRates.AddRange(batchRates);
                }

                if (combinedRates.Count > 0)
                {
                    decimal avgRate = Math.Round(combinedRates.Average(), 6, MidpointRounding.AwayFromZero);
                    exchangeRateToUsd = avgRate;
                    rateSource = CsvRateSources.CsvAverage;
                    signedBaseUsdCents = _currencyService.ConvertToBaseUsdCents(
                        row.SignedOriginalAmountMinor,
                        normalizedCurrency,
                        avgRate);
                }
                else if (string.Equals(evt.DefaultCurrencyCode, normalizedCurrency, StringComparison.OrdinalIgnoreCase)
                         && evt.DefaultExchangeRateToUsd is > 0m)
                {
                    decimal defaultRate = Math.Round(evt.DefaultExchangeRateToUsd.Value, 6, MidpointRounding.AwayFromZero);
                    exchangeRateToUsd = defaultRate;
                    rateSource = CsvRateSources.CsvAverage;
                    signedBaseUsdCents = _currencyService.ConvertToBaseUsdCents(
                        row.SignedOriginalAmountMinor,
                        normalizedCurrency,
                        defaultRate);
                }
                else
                {
                    exchangeRateToUsd = null;
                    rateSource = CsvRateSources.Pending;
                    signedBaseUsdCents = null;
                }
            }

            candidates.Add(new StagingCandidateDto(
                CandidateId: $"cand_{i + 1:D4}",
                TransactionDate: row.TransactionDate,
                RawDescription: row.RawDescription,
                CleanedTitle: row.CleanMerchantName,
                Category: row.Category,
                Classification: row.Classification,
                OriginalCurrencyCode: normalizedCurrency,
                SignedOriginalAmountMinor: row.SignedOriginalAmountMinor,
                ExchangeRateToUsd: exchangeRateToUsd,
                RateSource: rateSource,
                SignedBaseUsdCents: signedBaseUsdCents,
                DedupHash: effectiveHash,
                IsAlreadyImportedInCurrentEvent: isAlreadyImportedInCurrentEvent,
                AlreadyImportedOtherEventName: alreadyImportedOtherEventName,
                IsTombstoned: isTombstoned,
                IsPotentialCollision: isPotentialCollision,
                IsIncludedByDefault: isIncludedByDefault,
                PayerAttendeeId: defaultPayerAttendeeId,
                SplitMode: "Equal",
                Splits: defaultSplits));
        }

        string stagingSessionId = Guid.NewGuid().ToString("N");
        string createdAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        string fileNamesJson = JsonSerializer.Serialize(fileNames, JsonOptions);
        string candidatesJson = JsonSerializer.Serialize(candidates, JsonOptions);

        await conn.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO StagingSessions (
                    StagingSessionId, EventId, Institution, AccountLabel,
                    DefaultPayerAttendeeId, FileNamesJson, CandidatesJson, CreatedAt
                ) VALUES (
                    @StagingSessionId, @EventId, @Institution, @AccountLabel,
                    @DefaultPayerAttendeeId, @FileNamesJson, @CandidatesJson, @CreatedAt
                );
                """,
                new
                {
                    StagingSessionId = stagingSessionId,
                    EventId = eventId,
                    Institution = sessionInstitution,
                    AccountLabel = normalizedLabel,
                    DefaultPayerAttendeeId = defaultPayerAttendeeId,
                    FileNamesJson = fileNamesJson,
                    CandidatesJson = candidatesJson,
                    CreatedAt = createdAt
                },
                cancellationToken: ct));

        _logger.LogInformation(
            "Staged {CandidateCount} CSV rows across {FileCount} file(s) for EventId {EventId} in session {StagingSessionId}",
            candidates.Count,
            fileNames.Count,
            eventId,
            stagingSessionId);

        return new StagingSessionDto(
            StagingSessionId: stagingSessionId,
            EventId: eventId,
            Institution: sessionInstitution,
            AccountLabel: normalizedLabel,
            DefaultPayerAttendeeId: defaultPayerAttendeeId,
            FileNames: fileNames,
            Candidates: candidates,
            CreatedAt: createdAt);
    }

    public async Task<StagingSessionDto?> GetStagingSessionAsync(
        long eventId,
        string stagingSessionId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stagingSessionId))
        {
            return null;
        }

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        await conn.ExecuteAsync(
            new CommandDefinition(
                "DELETE FROM StagingSessions WHERE CreatedAt < datetime('now', '-24 hours');",
                cancellationToken: ct));

        var row = await conn.QuerySingleOrDefaultAsync<StagingSessionRow>(
            new CommandDefinition(
                """
                SELECT StagingSessionId, EventId, Institution, AccountLabel,
                       DefaultPayerAttendeeId, FileNamesJson, CandidatesJson, CreatedAt
                FROM StagingSessions
                WHERE StagingSessionId = @StagingSessionId
                  AND EventId = @EventId;
                """,
                new { StagingSessionId = stagingSessionId.Trim(), EventId = eventId },
                cancellationToken: ct));

        if (row is null)
        {
            return null;
        }

        var fileNames = JsonSerializer.Deserialize<List<string>>(row.FileNamesJson, JsonOptions) ?? [];
        var candidates = JsonSerializer.Deserialize<List<StagingCandidateDto>>(row.CandidatesJson, JsonOptions) ?? [];

        return new StagingSessionDto(
            row.StagingSessionId,
            row.EventId,
            row.Institution,
            row.AccountLabel,
            row.DefaultPayerAttendeeId,
            fileNames,
            candidates,
            row.CreatedAt);
    }

    public async Task<IReadOnlyDictionary<string, bool>> GetOutsideEventDateFlagsAsync(
        long eventId,
        IEnumerable<StagingCandidateDto> candidates,
        int bufferDays = 2,
        CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        var evt = await conn.QuerySingleOrDefaultAsync<EventRow>(
            new CommandDefinition(
                """
                SELECT EventId, Name, StartDate, EndDate, DefaultCurrencyCode, DefaultExchangeRateToUsd
                FROM Events
                WHERE EventId = @EventId;
                """,
                new { EventId = eventId },
                cancellationToken: ct));

        if (evt is null)
        {
            throw new KeyNotFoundException($"Event {eventId} was not found.");
        }

        var result = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            result[candidate.CandidateId] = IsOutsideEventDates(
                candidate.TransactionDate,
                evt.StartDate,
                evt.EndDate,
                bufferDays);
        }

        return result;
    }

    public static bool IsOutsideEventDates(
        string transactionDate,
        string? eventStartDate,
        string? eventEndDate,
        int bufferDays = 2)
    {
        if (string.IsNullOrWhiteSpace(eventStartDate) && string.IsNullOrWhiteSpace(eventEndDate))
        {
            return false;
        }

        if (!DateOnly.TryParseExact(transactionDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var txDate))
        {
            return false;
        }

        int safeBuffer = Math.Max(0, bufferDays);

        if (!string.IsNullOrWhiteSpace(eventStartDate)
            && DateOnly.TryParseExact(eventStartDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            && txDate < start.AddDays(-safeBuffer))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(eventEndDate)
            && DateOnly.TryParseExact(eventEndDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
            && txDate > end.AddDays(safeBuffer))
        {
            return true;
        }

        return false;
    }

    // --- Atomic Commit ---

    public async Task<CommitStagingResponseDto> CommitStagingSessionAsync(
        long eventId,
        string stagingSessionId,
        CommitStagingRequest request,
        CancellationToken ct = default)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (string.IsNullOrWhiteSpace(stagingSessionId))
        {
            throw new ArgumentException("StagingSessionId is required.", nameof(stagingSessionId));
        }

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        var session = await conn.QuerySingleOrDefaultAsync<StagingSessionRow>(
            new CommandDefinition(
                """
                SELECT StagingSessionId, EventId, Institution, AccountLabel,
                       DefaultPayerAttendeeId, FileNamesJson, CandidatesJson, CreatedAt
                FROM StagingSessions
                WHERE StagingSessionId = @StagingSessionId
                  AND EventId = @EventId;
                """,
                new { StagingSessionId = stagingSessionId.Trim(), EventId = eventId },
                cancellationToken: ct));

        if (session is null)
        {
            throw new KeyNotFoundException($"Staging session '{stagingSessionId}' for event {eventId} was not found.");
        }

        var candidates = JsonSerializer.Deserialize<List<StagingCandidateDto>>(session.CandidatesJson, JsonOptions) ?? [];
        var itemById = (request.Items ?? [])
            .ToDictionary(i => i.CandidateId, StringComparer.Ordinal);

        string uploadBatchId = Guid.NewGuid().ToString("N")[..16];
        int importedCount = 0;
        int skippedCount = 0;
        int tombstonedCount = 0;

        await using var tx = await conn.BeginTransactionAsync(ct);

        foreach (var candidate in candidates)
        {
            if (!itemById.TryGetValue(candidate.CandidateId, out var item))
            {
                skippedCount++;
                continue;
            }

            if (!item.Keep)
            {
                skippedCount++;
                if (item.TombstoneGlobally)
                {
                    int exists = await conn.ExecuteScalarAsync<int>(
                        new CommandDefinition(
                            """
                            SELECT COUNT(*)
                            FROM DeletedTransactionHashes
                            WHERE DedupHash = @DedupHash
                              AND EventId IS NULL;
                            """,
                            new { candidate.DedupHash },
                            transaction: tx,
                            cancellationToken: ct));

                    if (exists == 0)
                    {
                        await conn.ExecuteAsync(
                            new CommandDefinition(
                                """
                                INSERT INTO DeletedTransactionHashes (
                                    DedupHash, EventId, Institution, AccountLabel,
                                    RawDescription, TransactionDate, AmountUsdCents
                                ) VALUES (
                                    @DedupHash, NULL, @Institution, @AccountLabel,
                                    @RawDescription, @TransactionDate, @AmountUsdCents
                                );
                                """,
                                new
                                {
                                    candidate.DedupHash,
                                    session.Institution,
                                    session.AccountLabel,
                                    candidate.RawDescription,
                                    candidate.TransactionDate,
                                    AmountUsdCents = Math.Abs(candidate.SignedBaseUsdCents ?? candidate.SignedOriginalAmountMinor)
                                },
                                transaction: tx,
                                cancellationToken: ct));
                        tombstonedCount++;
                    }
                }
                continue;
            }

            string title = !string.IsNullOrWhiteSpace(item.Title)
                ? item.Title.Trim()
                : candidate.CleanedTitle;

            string category = !string.IsNullOrWhiteSpace(item.Category)
                ? item.Category.Trim()
                : candidate.Category;

            string? notes = string.IsNullOrWhiteSpace(item.Notes)
                ? null
                : item.Notes.Trim();

            long payerAttendeeId = item.PayerAttendeeId ?? candidate.PayerAttendeeId;
            string splitMode = SplitCalculatorService.NormalizeSplitMode(item.SplitMode ?? candidate.SplitMode);
            string currencyCode = CurrencyCatalog.NormalizeCode(item.OriginalCurrencyCode ?? candidate.OriginalCurrencyCode);
            string expenseType = string.Equals(candidate.Classification, CsvClassifications.Refund, StringComparison.OrdinalIgnoreCase)
                ? "Refund"
                : "Expense";

            decimal? exchangeRateToUsd;
            string rateSource;
            long? signedBaseUsdCents;

            if (currencyCode == "USD")
            {
                exchangeRateToUsd = 1.0m;
                rateSource = CsvRateSources.BaseUsd;
                signedBaseUsdCents = candidate.SignedOriginalAmountMinor;
            }
            else if (item.ExchangeRateToUsd.HasValue)
            {
                if (item.ExchangeRateToUsd.Value <= 0m)
                {
                    throw new ArgumentException($"ExchangeRateToUsd must be greater than zero for candidate '{candidate.CandidateId}'.");
                }

                exchangeRateToUsd = Math.Round(item.ExchangeRateToUsd.Value, 6, MidpointRounding.AwayFromZero);
                rateSource = CsvRateSources.Manual;
                signedBaseUsdCents = _currencyService.ConvertToBaseUsdCents(
                    candidate.SignedOriginalAmountMinor,
                    currencyCode,
                    exchangeRateToUsd.Value);
            }
            else
            {
                exchangeRateToUsd = candidate.ExchangeRateToUsd;
                rateSource = candidate.RateSource;
                signedBaseUsdCents = candidate.SignedBaseUsdCents;
            }

            IReadOnlyList<SplitInputDto> splitInputs = item.Splits is { Count: > 0 }
                ? item.Splits
                : candidate.Splits;

            IReadOnlyList<CalculatedSplit> calculatedSplits = _splitCalculator.CalculateDualCurrencySplits(
                splitMode,
                candidate.SignedOriginalAmountMinor,
                signedBaseUsdCents,
                splitInputs);

            long expenseId = await conn.ExecuteScalarAsync<long>(
                new CommandDefinition(
                    """
                    INSERT INTO Expenses (
                        EventId, PayerAttendeeId, ExpenseDate, Title, Category,
                        ExpenseType, SplitMode, OriginalCurrencyCode, SignedOriginalAmountMinor,
                        ExchangeRateToUsd, RateSource, SignedBaseUsdCents, Notes,
                        SourceType, SourceInstitution, SourceAccountLabel, RawDescription,
                        DedupHash, UploadBatchId
                    ) VALUES (
                        @EventId, @PayerAttendeeId, @ExpenseDate, @Title, @Category,
                        @ExpenseType, @SplitMode, @OriginalCurrencyCode, @SignedOriginalAmountMinor,
                        @ExchangeRateToUsd, @RateSource, @SignedBaseUsdCents, @Notes,
                        'CsvImport', @SourceInstitution, @SourceAccountLabel, @RawDescription,
                        @DedupHash, @UploadBatchId
                    );
                    SELECT last_insert_rowid();
                    """,
                    new
                    {
                        EventId = eventId,
                        PayerAttendeeId = payerAttendeeId,
                        ExpenseDate = candidate.TransactionDate,
                        Title = title,
                        Category = category,
                        ExpenseType = expenseType,
                        SplitMode = splitMode,
                        OriginalCurrencyCode = currencyCode,
                        candidate.SignedOriginalAmountMinor,
                        ExchangeRateToUsd = exchangeRateToUsd,
                        RateSource = rateSource,
                        SignedBaseUsdCents = signedBaseUsdCents,
                        Notes = notes,
                        SourceInstitution = session.Institution,
                        SourceAccountLabel = session.AccountLabel,
                        candidate.RawDescription,
                        candidate.DedupHash,
                        UploadBatchId = uploadBatchId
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

            importedCount++;
        }

        await conn.ExecuteAsync(
            new CommandDefinition(
                """
                DELETE FROM StagingSessions
                WHERE StagingSessionId = @StagingSessionId
                  AND EventId = @EventId;
                """,
                new { StagingSessionId = session.StagingSessionId, EventId = eventId },
                transaction: tx,
                cancellationToken: ct));

        await tx.CommitAsync(ct);

        _logger.LogInformation(
            "Committed staging session {StagingSessionId} for EventId {EventId}: imported={Imported}, skipped={Skipped}, tombstoned={Tombstoned}",
            stagingSessionId,
            eventId,
            importedCount,
            skippedCount,
            tombstonedCount);

        await _backupService.RequestBackupAsync("csv_import_commit", isMajorOperation: true, ct);

        return new CommitStagingResponseDto(
            ImportedCount: importedCount,
            SkippedCount: skippedCount,
            TombstonedCount: tombstonedCount,
            UploadBatchId: uploadBatchId);
    }

    private static string NormalizeInstitutionRequired(string? institution)
    {
        if (string.IsNullOrWhiteSpace(institution))
        {
            throw new ArgumentException("Institution is required.", nameof(institution));
        }

        string trimmed = institution.Trim();
        if (trimmed.Equals("Chase", StringComparison.OrdinalIgnoreCase))
            return CsvInstitutions.Chase;
        if (trimmed.Equals("Amex", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("AmericanExpress", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("American Express", StringComparison.OrdinalIgnoreCase))
            return CsvInstitutions.Amex;
        if (trimmed.Equals("Citibank", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Citi", StringComparison.OrdinalIgnoreCase))
            return CsvInstitutions.Citibank;

        throw new ArgumentException($"Unsupported institution '{institution}'. Must be Chase, Amex, or Citibank.", nameof(institution));
    }

    // Internal Dapper mapping classes (never positional records for SQLite Dapper compatibility)
    private sealed class ImportAccountRow
    {
        public long ImportAccountId { get; set; }
        public string AccountLabel { get; set; } = string.Empty;
        public string Institution { get; set; } = string.Empty;
        public long? DefaultPayerAttendeeId { get; set; }
        public string? DefaultPayerName { get; set; }
        public string CreatedAt { get; set; } = string.Empty;
    }

    private sealed class EventRow
    {
        public long EventId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? StartDate { get; set; }
        public string? EndDate { get; set; }
        public string DefaultCurrencyCode { get; set; } = "USD";
        public decimal? DefaultExchangeRateToUsd { get; set; }
    }

    private sealed class ExistingExpenseDedupRow
    {
        public string DedupHash { get; set; } = string.Empty;
        public long EventId { get; set; }
        public string EventName { get; set; } = string.Empty;
    }

    private sealed class StagingSessionRow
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
}
