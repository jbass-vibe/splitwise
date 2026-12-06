using System.Globalization;
using Dapper;
using Microsoft.Data.Sqlite;
using Splitwise.Web.Data;
using Splitwise.Web.Models;

namespace Splitwise.Web.Services;

public sealed class BalanceAndSettlementService
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly DebtSimplifier _debtSimplifier;
    private readonly ILogger<BalanceAndSettlementService> _logger;

    public BalanceAndSettlementService(
        SqliteConnectionFactory connectionFactory,
        DebtSimplifier debtSimplifier,
        ILogger<BalanceAndSettlementService> logger)
    {
        _connectionFactory = connectionFactory;
        _debtSimplifier = debtSimplifier;
        _logger = logger;
    }

    public async Task<EventBalanceDto?> GetEventBalancesAsync(
        long eventId,
        bool isAdmin,
        CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        var ev = await conn.QuerySingleOrDefaultAsync<EventHeaderRow>(
            new CommandDefinition(
                "SELECT EventId, Name, IsGuestVisible FROM Events WHERE EventId = @EventId;",
                new { EventId = eventId },
                cancellationToken: ct));

        if (ev is null || (!isAdmin && !ev.IsGuestVisible))
        {
            return null;
        }

        var stats = await conn.QuerySingleAsync<EventExpenseStatsRow>(
            new CommandDefinition(
                """
                SELECT
                    COALESCE(SUM(CASE WHEN RateSource <> 'Pending' AND SignedBaseUsdCents IS NOT NULL THEN SignedBaseUsdCents ELSE 0 END), 0) AS TotalSpendUsdCents,
                    COALESCE(SUM(CASE WHEN RateSource = 'Pending' THEN 1 ELSE 0 END), 0) AS PendingRateCount
                FROM Expenses
                WHERE EventId = @EventId;
                """,
                new { EventId = eventId },
                cancellationToken: ct));

        var attendeeRows = (await conn.QueryAsync<AttendeeHeaderRow>(
            new CommandDefinition(
                """
                SELECT DISTINCT a.AttendeeId, a.FullName, a.Nickname, a.AvatarColor, a.PaymentHandle
                FROM Attendees a
                WHERE a.AttendeeId IN (
                    SELECT AttendeeId FROM EventAttendees WHERE EventId = @EventId
                    UNION
                    SELECT PayerAttendeeId FROM Expenses WHERE EventId = @EventId
                    UNION
                    SELECT es.AttendeeId
                    FROM ExpenseSplits es
                    INNER JOIN Expenses e ON e.ExpenseId = es.ExpenseId
                    WHERE e.EventId = @EventId
                    UNION
                    SELECT FromAttendeeId FROM Settlements WHERE EventId = @EventId
                    UNION
                    SELECT ToAttendeeId FROM Settlements WHERE EventId = @EventId
                )
                ORDER BY a.FullName COLLATE NOCASE ASC, a.AttendeeId ASC;
                """,
                new { EventId = eventId },
                cancellationToken: ct))).ToList();

        var paidByAttendee = (await conn.QueryAsync<AttendeeAmountRow>(
            new CommandDefinition(
                """
                SELECT PayerAttendeeId AS AttendeeId, COALESCE(SUM(SignedBaseUsdCents), 0) AS Amount
                FROM Expenses
                WHERE EventId = @EventId
                  AND RateSource <> 'Pending'
                  AND SignedBaseUsdCents IS NOT NULL
                GROUP BY PayerAttendeeId;
                """,
                new { EventId = eventId },
                cancellationToken: ct))).ToDictionary(x => x.AttendeeId, x => x.Amount);

        var shareByAttendee = (await conn.QueryAsync<AttendeeAmountRow>(
            new CommandDefinition(
                """
                SELECT es.AttendeeId, COALESCE(SUM(es.ShareBaseUsdCents), 0) AS Amount
                FROM ExpenseSplits es
                INNER JOIN Expenses e ON e.ExpenseId = es.ExpenseId
                WHERE e.EventId = @EventId
                  AND e.RateSource <> 'Pending'
                  AND es.ShareBaseUsdCents IS NOT NULL
                GROUP BY es.AttendeeId;
                """,
                new { EventId = eventId },
                cancellationToken: ct))).ToDictionary(x => x.AttendeeId, x => x.Amount);

        var sentByAttendee = (await conn.QueryAsync<AttendeeAmountRow>(
            new CommandDefinition(
                """
                SELECT FromAttendeeId AS AttendeeId, COALESCE(SUM(BaseUsdCents), 0) AS Amount
                FROM Settlements
                WHERE EventId = @EventId
                GROUP BY FromAttendeeId;
                """,
                new { EventId = eventId },
                cancellationToken: ct))).ToDictionary(x => x.AttendeeId, x => x.Amount);

        var receivedByAttendee = (await conn.QueryAsync<AttendeeAmountRow>(
            new CommandDefinition(
                """
                SELECT ToAttendeeId AS AttendeeId, COALESCE(SUM(BaseUsdCents), 0) AS Amount
                FROM Settlements
                WHERE EventId = @EventId
                GROUP BY ToAttendeeId;
                """,
                new { EventId = eventId },
                cancellationToken: ct))).ToDictionary(x => x.AttendeeId, x => x.Amount);

        var balances = new List<AttendeeBalanceDto>(attendeeRows.Count);
        foreach (var att in attendeeRows)
        {
            long paid = paidByAttendee.GetValueOrDefault(att.AttendeeId, 0L);
            long share = shareByAttendee.GetValueOrDefault(att.AttendeeId, 0L);
            long sent = sentByAttendee.GetValueOrDefault(att.AttendeeId, 0L);
            long received = receivedByAttendee.GetValueOrDefault(att.AttendeeId, 0L);
            long net = (paid - share) + sent - received;

            balances.Add(new AttendeeBalanceDto(
                att.AttendeeId,
                att.FullName,
                att.Nickname,
                att.AvatarColor,
                att.PaymentHandle,
                paid,
                share,
                sent,
                received,
                net));
        }

        long zeroSum = balances.Sum(b => b.NetBalanceUsdCents);
        if (zeroSum != 0)
        {
            throw new InvalidOperationException(
                $"Event {eventId} balance ledger failed zero-sum invariant (sum = {zeroSum} cents).");
        }

        IReadOnlyList<SuggestedTransferDto> transfers = _debtSimplifier.Simplify(balances);

        return new EventBalanceDto(
            ev.EventId,
            ev.Name,
            stats.TotalSpendUsdCents,
            stats.PendingRateCount,
            balances,
            transfers);
    }

    public async Task<GlobalBalanceDto> GetGlobalBalancesAsync(
        bool isAdmin,
        CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        var includedEvents = (await conn.QueryAsync<EventHeaderRow>(
            new CommandDefinition(
                """
                SELECT EventId, Name, IsGuestVisible
                FROM Events
                WHERE Status <> 'Archived'
                  AND (@IsAdmin = 1 OR IsGuestVisible = 1)
                ORDER BY EventId ASC;
                """,
                new { IsAdmin = isAdmin ? 1 : 0 },
                cancellationToken: ct))).ToList();

        var includedEventIds = includedEvents.Select(e => e.EventId).ToList();
        var eventNameById = includedEvents.ToDictionary(e => e.EventId, e => e.Name);

        int totalPendingRateCount = 0;
        var eventParticipantSet = new HashSet<long>();
        var perEventNet = new Dictionary<(long EventId, long AttendeeId), long>();

        if (includedEventIds.Count > 0)
        {
            totalPendingRateCount = await conn.ExecuteScalarAsync<int>(
                new CommandDefinition(
                    """
                    SELECT COUNT(*)
                    FROM Expenses
                    WHERE EventId IN @EventIds AND RateSource = 'Pending';
                    """,
                    new { EventIds = includedEventIds },
                    cancellationToken: ct));

            var membershipRows = await conn.QueryAsync<EventAttendeePairRow>(
                new CommandDefinition(
                    """
                    SELECT EventId, AttendeeId FROM EventAttendees WHERE EventId IN @EventIds
                    UNION
                    SELECT EventId, PayerAttendeeId AS AttendeeId FROM Expenses WHERE EventId IN @EventIds
                    UNION
                    SELECT e.EventId, es.AttendeeId
                    FROM ExpenseSplits es
                    INNER JOIN Expenses e ON e.ExpenseId = es.ExpenseId
                    WHERE e.EventId IN @EventIds
                    UNION
                    SELECT EventId, FromAttendeeId AS AttendeeId FROM Settlements WHERE EventId IN @EventIds
                    UNION
                    SELECT EventId, ToAttendeeId AS AttendeeId FROM Settlements WHERE EventId IN @EventIds;
                    """,
                    new { EventIds = includedEventIds },
                    cancellationToken: ct));

            foreach (var row in membershipRows)
            {
                eventParticipantSet.Add(row.AttendeeId);
                perEventNet.TryAdd((row.EventId, row.AttendeeId), 0L);
            }

            var paidRows = await conn.QueryAsync<EventAttendeeAmountRow>(
                new CommandDefinition(
                    """
                    SELECT EventId, PayerAttendeeId AS AttendeeId, COALESCE(SUM(SignedBaseUsdCents), 0) AS Amount
                    FROM Expenses
                    WHERE EventId IN @EventIds
                      AND RateSource <> 'Pending'
                      AND SignedBaseUsdCents IS NOT NULL
                    GROUP BY EventId, PayerAttendeeId;
                    """,
                    new { EventIds = includedEventIds },
                    cancellationToken: ct));

            foreach (var row in paidRows)
            {
                var key = (row.EventId, row.AttendeeId);
                perEventNet[key] = perEventNet.GetValueOrDefault(key, 0L) + row.Amount;
            }

            var shareRows = await conn.QueryAsync<EventAttendeeAmountRow>(
                new CommandDefinition(
                    """
                    SELECT e.EventId, es.AttendeeId, COALESCE(SUM(es.ShareBaseUsdCents), 0) AS Amount
                    FROM ExpenseSplits es
                    INNER JOIN Expenses e ON e.ExpenseId = es.ExpenseId
                    WHERE e.EventId IN @EventIds
                      AND e.RateSource <> 'Pending'
                      AND es.ShareBaseUsdCents IS NOT NULL
                    GROUP BY e.EventId, es.AttendeeId;
                    """,
                    new { EventIds = includedEventIds },
                    cancellationToken: ct));

            foreach (var row in shareRows)
            {
                var key = (row.EventId, row.AttendeeId);
                perEventNet[key] = perEventNet.GetValueOrDefault(key, 0L) - row.Amount;
            }

            var sentRows = await conn.QueryAsync<EventAttendeeAmountRow>(
                new CommandDefinition(
                    """
                    SELECT EventId, FromAttendeeId AS AttendeeId, COALESCE(SUM(BaseUsdCents), 0) AS Amount
                    FROM Settlements
                    WHERE EventId IN @EventIds
                    GROUP BY EventId, FromAttendeeId;
                    """,
                    new { EventIds = includedEventIds },
                    cancellationToken: ct));

            foreach (var row in sentRows)
            {
                var key = (row.EventId, row.AttendeeId);
                perEventNet[key] = perEventNet.GetValueOrDefault(key, 0L) + row.Amount;
            }

            var receivedRows = await conn.QueryAsync<EventAttendeeAmountRow>(
                new CommandDefinition(
                    """
                    SELECT EventId, ToAttendeeId AS AttendeeId, COALESCE(SUM(BaseUsdCents), 0) AS Amount
                    FROM Settlements
                    WHERE EventId IN @EventIds
                    GROUP BY EventId, ToAttendeeId;
                    """,
                    new { EventIds = includedEventIds },
                    cancellationToken: ct));

            foreach (var row in receivedRows)
            {
                var key = (row.EventId, row.AttendeeId);
                perEventNet[key] = perEventNet.GetValueOrDefault(key, 0L) - row.Amount;
            }
        }

        // Global settlements (EventId IS NULL):
        // Included for Admin; for Guest only when both attendees appear in visible events.
        var allGlobalSettlements = (await conn.QueryAsync<GlobalSettlementRow>(
            new CommandDefinition(
                """
                SELECT FromAttendeeId, ToAttendeeId, BaseUsdCents
                FROM Settlements
                WHERE EventId IS NULL;
                """,
                cancellationToken: ct))).ToList();

        var includedGlobalSettlements = isAdmin
            ? allGlobalSettlements
            : allGlobalSettlements
                .Where(s => eventParticipantSet.Contains(s.FromAttendeeId)
                         && eventParticipantSet.Contains(s.ToAttendeeId))
                .ToList();

        var globalSentByAttendee = new Dictionary<long, long>();
        var globalReceivedByAttendee = new Dictionary<long, long>();
        var allAttendeeIds = new HashSet<long>(eventParticipantSet);

        foreach (var s in includedGlobalSettlements)
        {
            allAttendeeIds.Add(s.FromAttendeeId);
            allAttendeeIds.Add(s.ToAttendeeId);
            globalSentByAttendee[s.FromAttendeeId] =
                globalSentByAttendee.GetValueOrDefault(s.FromAttendeeId, 0L) + s.BaseUsdCents;
            globalReceivedByAttendee[s.ToAttendeeId] =
                globalReceivedByAttendee.GetValueOrDefault(s.ToAttendeeId, 0L) + s.BaseUsdCents;
        }

        if (allAttendeeIds.Count == 0)
        {
            return new GlobalBalanceDto(includedEventIds, totalPendingRateCount, [], []);
        }

        var attendees = (await conn.QueryAsync<AttendeeHeaderRow>(
            new CommandDefinition(
                """
                SELECT AttendeeId, FullName, Nickname, AvatarColor, PaymentHandle
                FROM Attendees
                WHERE AttendeeId IN @AttendeeIds
                ORDER BY FullName COLLATE NOCASE ASC, AttendeeId ASC;
                """,
                new { AttendeeIds = allAttendeeIds.ToArray() },
                cancellationToken: ct))).ToList();

        var breakdownByAttendee = perEventNet
            .GroupBy(kv => kv.Key.AttendeeId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<EventNetBreakdownDto>)g
                    .OrderBy(kv => kv.Key.EventId)
                    .Select(kv => new EventNetBreakdownDto(
                        kv.Key.EventId,
                        eventNameById[kv.Key.EventId],
                        kv.Value))
                    .ToList());

        var globalBalances = new List<GlobalAttendeeBalanceDto>(attendees.Count);
        foreach (var att in attendees)
        {
            IReadOnlyList<EventNetBreakdownDto> breakdown =
                breakdownByAttendee.GetValueOrDefault(att.AttendeeId) ?? [];

            long eventsNet = breakdown.Sum(b => b.NetBalanceUsdCents);
            long globalSent = globalSentByAttendee.GetValueOrDefault(att.AttendeeId, 0L);
            long globalReceived = globalReceivedByAttendee.GetValueOrDefault(att.AttendeeId, 0L);
            long globalNet = eventsNet + globalSent - globalReceived;

            globalBalances.Add(new GlobalAttendeeBalanceDto(
                att.AttendeeId,
                att.FullName,
                att.Nickname,
                att.AvatarColor,
                att.PaymentHandle,
                eventsNet,
                globalSent,
                globalReceived,
                globalNet,
                breakdown));
        }

        long zeroSum = globalBalances.Sum(b => b.GlobalNetUsdCents);
        if (zeroSum != 0)
        {
            throw new InvalidOperationException(
                $"Global balance ledger failed zero-sum invariant (sum = {zeroSum} cents).");
        }

        var debtParticipants = globalBalances
            .Select(b => new DebtParticipant(b.AttendeeId, b.FullName, b.PaymentHandle, b.GlobalNetUsdCents))
            .ToList();

        IReadOnlyList<SuggestedTransferDto> transfers = _debtSimplifier.Simplify(debtParticipants);

        return new GlobalBalanceDto(
            includedEventIds,
            totalPendingRateCount,
            globalBalances,
            transfers);
    }

    public async Task<IReadOnlyList<SettlementDto>?> GetEventSettlementsAsync(
        long eventId,
        bool isAdmin,
        CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        var ev = await conn.QuerySingleOrDefaultAsync<EventHeaderRow>(
            new CommandDefinition(
                "SELECT EventId, Name, IsGuestVisible FROM Events WHERE EventId = @EventId;",
                new { EventId = eventId },
                cancellationToken: ct));

        if (ev is null || (!isAdmin && !ev.IsGuestVisible))
        {
            return null;
        }

        var rows = await conn.QueryAsync<SettlementDto>(
            new CommandDefinition(
                """
                SELECT
                    s.SettlementId,
                    s.EventId,
                    e.Name AS EventName,
                    s.FromAttendeeId,
                    fa.FullName AS FromAttendeeName,
                    s.ToAttendeeId,
                    ta.FullName AS ToAttendeeName,
                    s.SettlementDate,
                    s.CurrencyCode,
                    s.OriginalAmountMinor,
                    s.ExchangeRateToUsd,
                    s.BaseUsdCents,
                    s.PaymentMethod,
                    s.Notes,
                    s.CreatedAt
                FROM Settlements s
                INNER JOIN Attendees fa ON fa.AttendeeId = s.FromAttendeeId
                INNER JOIN Attendees ta ON ta.AttendeeId = s.ToAttendeeId
                LEFT JOIN Events e ON e.EventId = s.EventId
                WHERE s.EventId = @EventId
                ORDER BY s.SettlementDate DESC, s.SettlementId DESC;
                """,
                new { EventId = eventId },
                cancellationToken: ct));

        return rows.ToList();
    }

    public async Task<IReadOnlyList<SettlementDto>> GetGlobalSettlementsAsync(CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        var rows = await conn.QueryAsync<SettlementDto>(
            new CommandDefinition(
                """
                SELECT
                    s.SettlementId,
                    s.EventId,
                    NULL AS EventName,
                    s.FromAttendeeId,
                    fa.FullName AS FromAttendeeName,
                    s.ToAttendeeId,
                    ta.FullName AS ToAttendeeName,
                    s.SettlementDate,
                    s.CurrencyCode,
                    s.OriginalAmountMinor,
                    s.ExchangeRateToUsd,
                    s.BaseUsdCents,
                    s.PaymentMethod,
                    s.Notes,
                    s.CreatedAt
                FROM Settlements s
                INNER JOIN Attendees fa ON fa.AttendeeId = s.FromAttendeeId
                INNER JOIN Attendees ta ON ta.AttendeeId = s.ToAttendeeId
                WHERE s.EventId IS NULL
                ORDER BY s.SettlementDate DESC, s.SettlementId DESC;
                """,
                cancellationToken: ct));

        return rows.ToList();
    }

    public async Task<SettlementDto> CreateEventSettlementAsync(
        long eventId,
        CreateSettlementRequest request,
        bool isAdmin,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        var ev = await conn.QuerySingleOrDefaultAsync<EventHeaderRow>(
            new CommandDefinition(
                "SELECT EventId, Name, IsGuestVisible FROM Events WHERE EventId = @EventId;",
                new { EventId = eventId },
                cancellationToken: ct));

        if (ev is null || (!isAdmin && !ev.IsGuestVisible))
        {
            throw new KeyNotFoundException($"Event {eventId} was not found.");
        }

        return await InsertSettlementAsync(conn, eventId, request, ct);
    }

    public async Task<SettlementDto> CreateGlobalSettlementAsync(
        CreateSettlementRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        return await InsertSettlementAsync(conn, null, request, ct);
    }

    public async Task<SettlementDto?> UpdateSettlementAsync(
        long settlementId,
        UpdateSettlementRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        ValidatedSettlementValues validated = ValidateAndComputeSettlement(
            request.FromAttendeeId,
            request.ToAttendeeId,
            request.SettlementDate,
            request.CurrencyCode,
            request.OriginalAmountMajor,
            request.ExchangeRateToUsd,
            request.PaymentMethod,
            request.Notes);

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        long? existingId = await conn.ExecuteScalarAsync<long?>(
            new CommandDefinition(
                "SELECT SettlementId FROM Settlements WHERE SettlementId = @SettlementId;",
                new { SettlementId = settlementId },
                cancellationToken: ct));

        if (existingId is null)
        {
            return null;
        }

        await EnsureAttendeesExistAsync(conn, validated.FromAttendeeId, validated.ToAttendeeId, ct);

        await conn.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE Settlements
                SET FromAttendeeId = @FromAttendeeId,
                    ToAttendeeId = @ToAttendeeId,
                    SettlementDate = @SettlementDate,
                    CurrencyCode = @CurrencyCode,
                    OriginalAmountMinor = @OriginalAmountMinor,
                    ExchangeRateToUsd = @ExchangeRateToUsd,
                    BaseUsdCents = @BaseUsdCents,
                    PaymentMethod = @PaymentMethod,
                    Notes = @Notes
                WHERE SettlementId = @SettlementId;
                """,
                new
                {
                    SettlementId = settlementId,
                    validated.FromAttendeeId,
                    validated.ToAttendeeId,
                    validated.SettlementDate,
                    validated.CurrencyCode,
                    validated.OriginalAmountMinor,
                    validated.ExchangeRateToUsd,
                    validated.BaseUsdCents,
                    validated.PaymentMethod,
                    validated.Notes
                },
                cancellationToken: ct));

        return await GetSettlementByIdAsync(conn, settlementId, ct);
    }

    public async Task<bool> DeleteSettlementAsync(long settlementId, CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        int affected = await conn.ExecuteAsync(
            new CommandDefinition(
                "DELETE FROM Settlements WHERE SettlementId = @SettlementId;",
                new { SettlementId = settlementId },
                cancellationToken: ct));

        if (affected > 0)
        {
            _logger.LogInformation("Deleted settlement {SettlementId}", settlementId);
            return true;
        }

        return false;
    }

    private async Task<SettlementDto> InsertSettlementAsync(
        SqliteConnection conn,
        long? eventId,
        CreateSettlementRequest request,
        CancellationToken ct)
    {
        ValidatedSettlementValues validated = ValidateAndComputeSettlement(
            request.FromAttendeeId,
            request.ToAttendeeId,
            request.SettlementDate,
            request.CurrencyCode,
            request.OriginalAmountMajor,
            request.ExchangeRateToUsd,
            request.PaymentMethod,
            request.Notes);

        await EnsureAttendeesExistAsync(conn, validated.FromAttendeeId, validated.ToAttendeeId, ct);

        long newId = await conn.ExecuteScalarAsync<long>(
            new CommandDefinition(
                """
                INSERT INTO Settlements (
                    EventId,
                    FromAttendeeId,
                    ToAttendeeId,
                    SettlementDate,
                    CurrencyCode,
                    OriginalAmountMinor,
                    ExchangeRateToUsd,
                    BaseUsdCents,
                    PaymentMethod,
                    Notes
                )
                VALUES (
                    @EventId,
                    @FromAttendeeId,
                    @ToAttendeeId,
                    @SettlementDate,
                    @CurrencyCode,
                    @OriginalAmountMinor,
                    @ExchangeRateToUsd,
                    @BaseUsdCents,
                    @PaymentMethod,
                    @Notes
                );
                SELECT last_insert_rowid();
                """,
                new
                {
                    EventId = eventId,
                    validated.FromAttendeeId,
                    validated.ToAttendeeId,
                    validated.SettlementDate,
                    validated.CurrencyCode,
                    validated.OriginalAmountMinor,
                    validated.ExchangeRateToUsd,
                    validated.BaseUsdCents,
                    validated.PaymentMethod,
                    validated.Notes
                },
                cancellationToken: ct));

        _logger.LogInformation(
            "Recorded settlement {SettlementId} (EventId={EventId}, From={From}, To={To}, BaseUsdCents={Cents})",
            newId,
            eventId,
            validated.FromAttendeeId,
            validated.ToAttendeeId,
            validated.BaseUsdCents);

        return (await GetSettlementByIdAsync(conn, newId, ct))!;
    }

    private static async Task<SettlementDto?> GetSettlementByIdAsync(
        SqliteConnection conn,
        long settlementId,
        CancellationToken ct)
    {
        return await conn.QuerySingleOrDefaultAsync<SettlementDto>(
            new CommandDefinition(
                """
                SELECT
                    s.SettlementId,
                    s.EventId,
                    e.Name AS EventName,
                    s.FromAttendeeId,
                    fa.FullName AS FromAttendeeName,
                    s.ToAttendeeId,
                    ta.FullName AS ToAttendeeName,
                    s.SettlementDate,
                    s.CurrencyCode,
                    s.OriginalAmountMinor,
                    s.ExchangeRateToUsd,
                    s.BaseUsdCents,
                    s.PaymentMethod,
                    s.Notes,
                    s.CreatedAt
                FROM Settlements s
                INNER JOIN Attendees fa ON fa.AttendeeId = s.FromAttendeeId
                INNER JOIN Attendees ta ON ta.AttendeeId = s.ToAttendeeId
                LEFT JOIN Events e ON e.EventId = s.EventId
                WHERE s.SettlementId = @SettlementId;
                """,
                new { SettlementId = settlementId },
                cancellationToken: ct));
    }

    private static async Task EnsureAttendeesExistAsync(
        SqliteConnection conn,
        long fromAttendeeId,
        long toAttendeeId,
        CancellationToken ct)
    {
        int count = await conn.ExecuteScalarAsync<int>(
            new CommandDefinition(
                "SELECT COUNT(*) FROM Attendees WHERE AttendeeId IN (@FromId, @ToId);",
                new { FromId = fromAttendeeId, ToId = toAttendeeId },
                cancellationToken: ct));

        if (count != 2)
        {
            throw new ArgumentException("Both FromAttendeeId and ToAttendeeId must reference existing attendees.");
        }
    }

    private static ValidatedSettlementValues ValidateAndComputeSettlement(
        long fromAttendeeId,
        long toAttendeeId,
        string settlementDate,
        string currencyCode,
        decimal originalAmountMajor,
        decimal? exchangeRateToUsd,
        string? paymentMethod,
        string? notes)
    {
        if (fromAttendeeId <= 0 || toAttendeeId <= 0)
        {
            throw new ArgumentException("Attendee IDs must be positive.");
        }

        if (fromAttendeeId == toAttendeeId)
        {
            throw new ArgumentException("FromAttendeeId and ToAttendeeId must be different attendees.");
        }

        if (string.IsNullOrWhiteSpace(settlementDate)
            || !DateOnly.TryParseExact(settlementDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            throw new ArgumentException("SettlementDate must be a valid ISO date (YYYY-MM-DD).", nameof(settlementDate));
        }

        string normalizedCurrency = CurrencyCatalog.NormalizeCode(currencyCode);
        if (originalAmountMajor <= 0m)
        {
            throw new ArgumentException("Settlement amount must be greater than zero.", nameof(originalAmountMajor));
        }

        long originalMinor = CurrencyCatalog.ToMinorUnits(originalAmountMajor, normalizedCurrency);
        if (originalMinor <= 0)
        {
            throw new ArgumentException("Settlement amount in minor units must be greater than zero.", nameof(originalAmountMajor));
        }

        decimal rate;
        long baseUsdCents;
        if (normalizedCurrency == "USD")
        {
            rate = 1.0m;
            baseUsdCents = originalMinor;
        }
        else
        {
            if (!exchangeRateToUsd.HasValue || exchangeRateToUsd.Value <= 0m)
            {
                throw new ArgumentException(
                    $"A positive ExchangeRateToUsd is required for non-USD currency '{normalizedCurrency}'.",
                    nameof(exchangeRateToUsd));
            }

            rate = exchangeRateToUsd.Value;
            decimal major = CurrencyCatalog.ToMajorUnits(originalMinor, normalizedCurrency);
            baseUsdCents = (long)Math.Round(major * rate * 100m, 0, MidpointRounding.AwayFromZero);
            if (baseUsdCents <= 0)
            {
                throw new ArgumentException("Converted USD amount must be at least 1 cent.");
            }
        }

        string? cleanMethod = string.IsNullOrWhiteSpace(paymentMethod) ? null : paymentMethod.Trim();
        string? cleanNotes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();

        return new ValidatedSettlementValues(
            fromAttendeeId,
            toAttendeeId,
            settlementDate.Trim(),
            normalizedCurrency,
            originalMinor,
            rate,
            baseUsdCents,
            cleanMethod,
            cleanNotes);
    }

    private sealed record ValidatedSettlementValues(
        long FromAttendeeId,
        long ToAttendeeId,
        string SettlementDate,
        string CurrencyCode,
        long OriginalAmountMinor,
        decimal ExchangeRateToUsd,
        long BaseUsdCents,
        string? PaymentMethod,
        string? Notes);

    private sealed class EventHeaderRow
    {
        public long EventId { get; set; }
        public string Name { get; set; } = string.Empty;
        public bool IsGuestVisible { get; set; }
    }

    private sealed class EventExpenseStatsRow
    {
        public long TotalSpendUsdCents { get; set; }
        public int PendingRateCount { get; set; }
    }

    private sealed class AttendeeHeaderRow
    {
        public long AttendeeId { get; set; }
        public string FullName { get; set; } = string.Empty;
        public string? Nickname { get; set; }
        public string AvatarColor { get; set; } = string.Empty;
        public string? PaymentHandle { get; set; }
    }

    private sealed class AttendeeAmountRow
    {
        public long AttendeeId { get; set; }
        public long Amount { get; set; }
    }

    private sealed class EventAttendeePairRow
    {
        public long EventId { get; set; }
        public long AttendeeId { get; set; }
    }

    private sealed class EventAttendeeAmountRow
    {
        public long EventId { get; set; }
        public long AttendeeId { get; set; }
        public long Amount { get; set; }
    }

    private sealed class GlobalSettlementRow
    {
        public long FromAttendeeId { get; set; }
        public long ToAttendeeId { get; set; }
        public long BaseUsdCents { get; set; }
    }
}
