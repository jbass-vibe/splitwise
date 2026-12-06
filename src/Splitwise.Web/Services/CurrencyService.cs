using Dapper;
using Splitwise.Web.Data;
using Splitwise.Web.Models;

namespace Splitwise.Web.Services;

public sealed record ResolvedExchangeRate(
    decimal? ExchangeRateToUsd,
    string RateSource,
    long? SignedBaseUsdCents);

public sealed class CurrencyService
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SplitCalculatorService _splitCalculator;

    public CurrencyService(
        SqliteConnectionFactory connectionFactory,
        SplitCalculatorService splitCalculator)
    {
        _connectionFactory = connectionFactory;
        _splitCalculator = splitCalculator;
    }

    public long ConvertToBaseUsdCents(
        long signedOriginalAmountMinor,
        string currencyCode,
        decimal exchangeRateToUsd)
    {
        string normalizedCode = CurrencyCatalog.NormalizeCode(currencyCode);
        if (normalizedCode == "USD")
        {
            return signedOriginalAmountMinor;
        }

        if (exchangeRateToUsd <= 0m)
        {
            throw new ArgumentException("ExchangeRateToUsd must be greater than zero.", nameof(exchangeRateToUsd));
        }

        decimal originalMajor = CurrencyCatalog.ToMajorUnits(signedOriginalAmountMinor, normalizedCode);
        return (long)Math.Round(originalMajor * exchangeRateToUsd * 100m, 0, MidpointRounding.AwayFromZero);
    }

    public decimal ComputeImpliedRate(
        long absUsdCents,
        long absOriginalMinor,
        string currencyCode)
    {
        string normalizedCode = CurrencyCatalog.NormalizeCode(currencyCode);
        if (normalizedCode == "USD")
        {
            return 1.0m;
        }

        if (absOriginalMinor <= 0)
        {
            throw new ArgumentException("Original minor amount must be positive to compute an implied rate.", nameof(absOriginalMinor));
        }

        decimal usdMajor = absUsdCents / 100m;
        decimal foreignMajor = CurrencyCatalog.ToMajorUnits(absOriginalMinor, normalizedCode);
        return Math.Round(usdMajor / foreignMajor, 6, MidpointRounding.AwayFromZero);
    }

    public async Task<ResolvedExchangeRate> ResolveRateAsync(
        long eventId,
        string currencyCode,
        long signedOriginalAmountMinor,
        decimal? explicitExchangeRateToUsd = null,
        long? csvExactBilledUsdCents = null,
        bool isCsvExactRate = false,
        CancellationToken ct = default)
    {
        string normalizedCode = CurrencyCatalog.NormalizeCode(currencyCode);

        // Tier 0: Base USD
        if (normalizedCode == "USD")
        {
            return new ResolvedExchangeRate(1.0m, "BaseUsd", signedOriginalAmountMinor);
        }

        // Tier 1a: CSV Exact with billed USD cents (zero conversion rounding discrepancy)
        if (csvExactBilledUsdCents.HasValue)
        {
            decimal impliedRate = signedOriginalAmountMinor != 0
                ? ComputeImpliedRate(Math.Abs(csvExactBilledUsdCents.Value), Math.Abs(signedOriginalAmountMinor), normalizedCode)
                : (explicitExchangeRateToUsd is > 0m
                    ? Math.Round(explicitExchangeRateToUsd.Value, 6, MidpointRounding.AwayFromZero)
                    : 1.0m);

            return new ResolvedExchangeRate(impliedRate, "CsvExact", csvExactBilledUsdCents.Value);
        }

        // Tier 1b: Explicit rate (either CSV-provided rate or Manual entry)
        if (explicitExchangeRateToUsd.HasValue)
        {
            if (explicitExchangeRateToUsd.Value <= 0m)
            {
                throw new ArgumentException("ExchangeRateToUsd must be greater than zero.", nameof(explicitExchangeRateToUsd));
            }

            decimal roundedRate = Math.Round(explicitExchangeRateToUsd.Value, 6, MidpointRounding.AwayFromZero);
            long baseUsdCents = ConvertToBaseUsdCents(signedOriginalAmountMinor, normalizedCode, roundedRate);
            string source = isCsvExactRate ? "CsvExact" : "Manual";
            return new ResolvedExchangeRate(roundedRate, source, baseUsdCents);
        }

        // Tier 2: Event confirmed average or Event default rate
        decimal? eventAverageRate = await GetEventAverageRateAsync(eventId, normalizedCode, ct);
        if (eventAverageRate.HasValue)
        {
            long baseUsdCents = ConvertToBaseUsdCents(signedOriginalAmountMinor, normalizedCode, eventAverageRate.Value);
            return new ResolvedExchangeRate(eventAverageRate.Value, "CsvAverage", baseUsdCents);
        }

        // Tier 3: Pending manual entry
        return new ResolvedExchangeRate(null, "Pending", null);
    }

    public async Task<decimal?> GetEventAverageRateAsync(
        long eventId,
        string currencyCode,
        CancellationToken ct = default)
    {
        string normalizedCode = CurrencyCatalog.NormalizeCode(currencyCode);
        if (normalizedCode == "USD")
        {
            return 1.0m;
        }

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        var confirmedRates = (await conn.QueryAsync<decimal>(
            new CommandDefinition(
                """
                SELECT ExchangeRateToUsd
                FROM Expenses
                WHERE EventId = @EventId
                  AND OriginalCurrencyCode = @CurrencyCode
                  AND RateSource IN ('CsvExact', 'Manual')
                  AND ExchangeRateToUsd IS NOT NULL;
                """,
                new { EventId = eventId, CurrencyCode = normalizedCode },
                cancellationToken: ct))).ToList();

        if (confirmedRates.Count > 0)
        {
            return Math.Round(confirmedRates.Average(), 6, MidpointRounding.AwayFromZero);
        }

        var eventDefault = await conn.QuerySingleOrDefaultAsync<(string DefaultCurrencyCode, decimal? DefaultExchangeRateToUsd)?>(
            new CommandDefinition(
                """
                SELECT DefaultCurrencyCode, DefaultExchangeRateToUsd
                FROM Events
                WHERE EventId = @EventId;
                """,
                new { EventId = eventId },
                cancellationToken: ct));

        if (eventDefault is { } def
            && string.Equals(def.DefaultCurrencyCode, normalizedCode, StringComparison.OrdinalIgnoreCase)
            && def.DefaultExchangeRateToUsd is > 0m)
        {
            return Math.Round(def.DefaultExchangeRateToUsd.Value, 6, MidpointRounding.AwayFromZero);
        }

        return null;
    }

    public async Task<EventExchangeRatesResponseDto> GetEventExchangeRatesAsync(
        long eventId,
        CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        var rows = (await conn.QueryAsync<(string CurrencyCode, string RateSource, decimal? ExchangeRateToUsd)>(
            new CommandDefinition(
                """
                SELECT OriginalCurrencyCode AS CurrencyCode, RateSource, ExchangeRateToUsd
                FROM Expenses
                WHERE EventId = @EventId
                  AND OriginalCurrencyCode <> 'USD'
                ORDER BY OriginalCurrencyCode ASC;
                """,
                new { EventId = eventId },
                cancellationToken: ct))).ToList();

        var stats = new List<EventCurrencyStatsDto>();
        int totalPendingCount = 0;

        foreach (var group in rows.GroupBy(r => r.CurrencyCode, StringComparer.OrdinalIgnoreCase))
        {
            int totalCount = group.Count();
            int csvExactCount = group.Count(r => string.Equals(r.RateSource, "CsvExact", StringComparison.Ordinal));
            int pendingCount = group.Count(r => string.Equals(r.RateSource, "Pending", StringComparison.Ordinal));
            totalPendingCount += pendingCount;

            var confirmedRates = group
                .Where(r => r.ExchangeRateToUsd.HasValue &&
                            (string.Equals(r.RateSource, "CsvExact", StringComparison.Ordinal) ||
                             string.Equals(r.RateSource, "Manual", StringComparison.Ordinal)))
                .Select(r => r.ExchangeRateToUsd!.Value)
                .ToList();

            decimal? minRate = confirmedRates.Count > 0 ? confirmedRates.Min() : null;
            decimal? maxRate = confirmedRates.Count > 0 ? confirmedRates.Max() : null;
            decimal? avgRate = confirmedRates.Count > 0
                ? Math.Round(confirmedRates.Average(), 6, MidpointRounding.AwayFromZero)
                : null;

            stats.Add(new EventCurrencyStatsDto(
                group.Key,
                totalCount,
                csvExactCount,
                pendingCount,
                minRate,
                maxRate,
                avgRate));
        }

        return new EventExchangeRatesResponseDto(eventId, totalPendingCount, stats);
    }

    public async Task<ApplyExchangeRateResponseDto> ApplyExchangeRateAsync(
        long eventId,
        ApplyExchangeRateRequest request,
        CancellationToken ct = default)
    {
        string normalizedCode = CurrencyCatalog.NormalizeCode(request.CurrencyCode);
        if (normalizedCode == "USD")
        {
            throw new ArgumentException("USD does not require an exchange rate.", nameof(request));
        }

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        decimal appliedRate;
        string rateSource;

        if (request.UseCsvAverage)
        {
            var confirmedRates = (await conn.QueryAsync<decimal>(
                new CommandDefinition(
                    """
                    SELECT ExchangeRateToUsd
                    FROM Expenses
                    WHERE EventId = @EventId
                      AND OriginalCurrencyCode = @CurrencyCode
                      AND RateSource IN ('CsvExact', 'Manual')
                      AND ExchangeRateToUsd IS NOT NULL;
                    """,
                    new { EventId = eventId, CurrencyCode = normalizedCode },
                    transaction: tx,
                    cancellationToken: ct))).ToList();

            if (confirmedRates.Count > 0)
            {
                appliedRate = Math.Round(confirmedRates.Average(), 6, MidpointRounding.AwayFromZero);
            }
            else
            {
                var eventDefault = await conn.QuerySingleOrDefaultAsync<(string DefaultCurrencyCode, decimal? DefaultExchangeRateToUsd)?>(
                    new CommandDefinition(
                        """
                        SELECT DefaultCurrencyCode, DefaultExchangeRateToUsd
                        FROM Events
                        WHERE EventId = @EventId;
                        """,
                        new { EventId = eventId },
                        transaction: tx,
                        cancellationToken: ct));

                if (eventDefault is { } def
                    && string.Equals(def.DefaultCurrencyCode, normalizedCode, StringComparison.OrdinalIgnoreCase)
                    && def.DefaultExchangeRateToUsd is > 0m)
                {
                    appliedRate = Math.Round(def.DefaultExchangeRateToUsd.Value, 6, MidpointRounding.AwayFromZero);
                }
                else
                {
                    throw new InvalidOperationException(
                        $"No confirmed CSV or default exchange rate is available for {normalizedCode} in event {eventId}.");
                }
            }

            rateSource = "CsvAverage";
        }
        else
        {
            if (!request.ExchangeRateToUsd.HasValue || request.ExchangeRateToUsd.Value <= 0m)
            {
                throw new ArgumentException("ExchangeRateToUsd must be greater than zero when not using CSV average.", nameof(request));
            }

            appliedRate = Math.Round(request.ExchangeRateToUsd.Value, 6, MidpointRounding.AwayFromZero);
            rateSource = "Manual";
        }

        var pendingExpenses = (await conn.QueryAsync<ExpenseEntity>(
            new CommandDefinition(
                """
                SELECT *
                FROM Expenses
                WHERE EventId = @EventId
                  AND OriginalCurrencyCode = @CurrencyCode
                  AND RateSource = 'Pending';
                """,
                new { EventId = eventId, CurrencyCode = normalizedCode },
                transaction: tx,
                cancellationToken: ct))).ToList();

        foreach (var expense in pendingExpenses)
        {
            long newSignedBaseUsdCents = ConvertToBaseUsdCents(
                expense.SignedOriginalAmountMinor,
                normalizedCode,
                appliedRate);

            await conn.ExecuteAsync(
                new CommandDefinition(
                    """
                    UPDATE Expenses
                    SET ExchangeRateToUsd = @ExchangeRateToUsd,
                        RateSource = @RateSource,
                        SignedBaseUsdCents = @SignedBaseUsdCents,
                        UpdatedAt = datetime('now')
                    WHERE ExpenseId = @ExpenseId;
                    """,
                    new
                    {
                        ExchangeRateToUsd = appliedRate,
                        RateSource = rateSource,
                        SignedBaseUsdCents = newSignedBaseUsdCents,
                        expense.ExpenseId
                    },
                    transaction: tx,
                    cancellationToken: ct));

            var existingSplits = (await conn.QueryAsync<ExpenseSplitEntity>(
                new CommandDefinition(
                    """
                    SELECT *
                    FROM ExpenseSplits
                    WHERE ExpenseId = @ExpenseId
                    ORDER BY AttendeeId ASC;
                    """,
                    new { expense.ExpenseId },
                    transaction: tx,
                    cancellationToken: ct))).ToList();

            if (existingSplits.Count > 0)
            {
                IReadOnlyList<CalculatedSplit> recalculated = _splitCalculator.RecalculateBaseUsdSplits(
                    expense.SplitMode,
                    expense.SignedOriginalAmountMinor,
                    newSignedBaseUsdCents,
                    existingSplits);

                var byAttendee = recalculated.ToDictionary(s => s.AttendeeId, s => s.ShareBaseUsdCents);

                foreach (var split in existingSplits)
                {
                    await conn.ExecuteAsync(
                        new CommandDefinition(
                            """
                            UPDATE ExpenseSplits
                            SET ShareBaseUsdCents = @ShareBaseUsdCents
                            WHERE ExpenseSplitId = @ExpenseSplitId;
                            """,
                            new
                            {
                                ShareBaseUsdCents = byAttendee[split.AttendeeId],
                                split.ExpenseSplitId
                            },
                            transaction: tx,
                            cancellationToken: ct));
                }
            }
        }

        await tx.CommitAsync(ct);

        return new ApplyExchangeRateResponseDto(
            normalizedCode,
            appliedRate,
            rateSource,
            pendingExpenses.Count);
    }
}
