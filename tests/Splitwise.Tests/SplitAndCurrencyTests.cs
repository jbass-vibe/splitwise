using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Splitwise.Web.Data;
using Splitwise.Web.Models;
using Splitwise.Web.Services;
using Xunit;

namespace Splitwise.Tests;

public sealed class SplitAndCurrencyTests : IDisposable
{
    private readonly string _testRootDir;
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly DatabaseInitializer _initializer;
    private readonly SplitCalculatorService _splitCalculator;
    private readonly CurrencyService _currencyService;

    public SplitAndCurrencyTests()
    {
        _testRootDir = Path.Combine(AppContext.BaseDirectory, "test_runs", Guid.NewGuid().ToString("N"));
        string dbPath = Path.Combine(_testRootDir, "splitwise_cp03.db");

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Splitwise:DatabasePath"] = dbPath,
                ["Splitwise:BackupDirectoryPath"] = Path.Combine(_testRootDir, "Backups")
            })
            .Build();

        _connectionFactory = new SqliteConnectionFactory(configuration);
        _initializer = new DatabaseInitializer(
            _connectionFactory,
            configuration,
            NullLogger<DatabaseInitializer>.Instance);

        _splitCalculator = new SplitCalculatorService();
        _currencyService = new CurrencyService(_connectionFactory, _splitCalculator);
    }

    [Fact]
    public void EqualSplit_100DollarsBy3_DistributesRemainderDeterministicallyByAttendeeIdAsc()
    {
        // Pass inputs out of order to verify deterministic AttendeeId ASC sorting
        var inputs = new List<SplitInputDto>
        {
            new(30, null),
            new(10, null),
            new(20, null)
        };

        var splits = _splitCalculator.CalculateDualCurrencySplits(
            "Equal",
            signedOriginalAmountMinor: 10000,
            signedBaseUsdCents: 10000,
            inputs);

        Assert.Equal(3, splits.Count);
        Assert.Equal([10L, 20L, 30L], splits.Select(s => s.AttendeeId).ToArray());
        Assert.Equal([3334L, 3333L, 3333L], splits.Select(s => s.ShareOriginalMinor).ToArray());
        Assert.Equal([3334L, 3333L, 3333L], splits.Select(s => s.ShareBaseUsdCents!.Value).ToArray());
        Assert.Equal(10000L, splits.Sum(s => s.ShareOriginalMinor));
        Assert.Equal(10000L, splits.Sum(s => s.ShareBaseUsdCents!.Value));
    }

    [Fact]
    public void EqualSplit_NegativeRefund100DollarsBy3_SplitsSymmetrically()
    {
        var inputs = new List<SplitInputDto>
        {
            new(1, null),
            new(2, null),
            new(3, null)
        };

        var splits = _splitCalculator.CalculateDualCurrencySplits(
            "Equal",
            signedOriginalAmountMinor: -10000,
            signedBaseUsdCents: -10000,
            inputs);

        Assert.Equal([-3334L, -3333L, -3333L], splits.Select(s => s.ShareOriginalMinor).ToArray());
        Assert.Equal([-3334L, -3333L, -3333L], splits.Select(s => s.ShareBaseUsdCents!.Value).ToArray());
        Assert.Equal(-10000L, splits.Sum(s => s.ShareOriginalMinor));
        Assert.Equal(-10000L, splits.Sum(s => s.ShareBaseUsdCents!.Value));
    }

    [Fact]
    public void ExactSplit_PreservesExactAndDualCurrencySumInvariants_IncludingZeroShareAndRefund()
    {
        var inputs = new List<SplitInputDto>
        {
            new(1, 5000m),
            new(2, 5000m),
            new(3, 0m)
        };

        // 100.00 EUR -> 108.51 USD (odd cent tests proportional remainder tie-breaking)
        var splits = _splitCalculator.CalculateDualCurrencySplits(
            "Exact",
            signedOriginalAmountMinor: 10000,
            signedBaseUsdCents: 10851,
            inputs);

        Assert.Equal([5000L, 5000L, 0L], splits.Select(s => s.ShareOriginalMinor).ToArray());
        Assert.Equal([5426L, 5425L, 0L], splits.Select(s => s.ShareBaseUsdCents!.Value).ToArray());
        Assert.Equal(10000L, splits.Sum(s => s.ShareOriginalMinor));
        Assert.Equal(10851L, splits.Sum(s => s.ShareBaseUsdCents!.Value));

        // Negative refund in Exact mode
        var refundSplits = _splitCalculator.CalculateDualCurrencySplits(
            "Exact",
            signedOriginalAmountMinor: -10000,
            signedBaseUsdCents: -10851,
            inputs);

        Assert.Equal([-5000L, -5000L, 0L], refundSplits.Select(s => s.ShareOriginalMinor).ToArray());
        Assert.Equal([-5426L, -5425L, 0L], refundSplits.Select(s => s.ShareBaseUsdCents!.Value).ToArray());
        Assert.Equal(-10000L, refundSplits.Sum(s => s.ShareOriginalMinor));
        Assert.Equal(-10851L, refundSplits.Sum(s => s.ShareBaseUsdCents!.Value));
    }

    [Fact]
    public void ExactSplit_InvalidSumOrNegativeInput_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => _splitCalculator.CalculateDualCurrencySplits(
            "Exact",
            10000,
            10000,
            [new(1, 5000m), new(2, 4999m)]));

        Assert.Throws<ArgumentException>(() => _splitCalculator.CalculateDualCurrencySplits(
            "Exact",
            10000,
            10000,
            [new(1, 10001m), new(2, -1m)]));

        Assert.Throws<ArgumentException>(() => _splitCalculator.CalculateDualCurrencySplits(
            "Exact",
            10000,
            10000,
            [new(1, 5000.5m), new(2, 4999.5m)]));
    }

    [Fact]
    public void PercentSplit_33_33_33_34_AndTieBreaking_PreservesExactSum()
    {
        var inputs = new List<SplitInputDto>
        {
            new(1, 33.33m),
            new(2, 33.33m),
            new(3, 33.34m)
        };

        var splits = _splitCalculator.CalculateDualCurrencySplits(
            "Percent",
            signedOriginalAmountMinor: 10000,
            signedBaseUsdCents: 10000,
            inputs);

        Assert.Equal([3333L, 3333L, 3334L], splits.Select(s => s.ShareOriginalMinor).ToArray());
        Assert.Equal(10000L, splits.Sum(s => s.ShareOriginalMinor));

        // 50 / 50 on odd cent (101) -> tie-break by AttendeeId ASC gives 51, 50
        var tieSplits = _splitCalculator.CalculateDualCurrencySplits(
            "Percent",
            signedOriginalAmountMinor: 101,
            signedBaseUsdCents: null,
            [new(5, 50m), new(2, 50m)]);

        Assert.Equal([2L, 5L], tieSplits.Select(s => s.AttendeeId).ToArray());
        Assert.Equal([51L, 50L], tieSplits.Select(s => s.ShareOriginalMinor).ToArray());
        Assert.All(tieSplits, s => Assert.Null(s.ShareBaseUsdCents));
    }

    [Fact]
    public void PercentSplit_OutsideTolerance_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => _splitCalculator.CalculateDualCurrencySplits(
            "Percent",
            10000,
            10000,
            [new(1, 50m), new(2, 49.90m)]));
    }

    [Fact]
    public void SharesSplit_2To1To1_And_1To1To1_PreservesExactSum()
    {
        var ratio211 = _splitCalculator.CalculateDualCurrencySplits(
            "Shares",
            10000,
            10000,
            [new(1, 2m), new(2, 1m), new(3, 1m)]);

        Assert.Equal([5000L, 2500L, 2500L], ratio211.Select(s => s.ShareOriginalMinor).ToArray());
        Assert.Equal(10000L, ratio211.Sum(s => s.ShareOriginalMinor));

        var ratio111 = _splitCalculator.CalculateDualCurrencySplits(
            "Shares",
            10000,
            10000,
            [new(1, 1m), new(2, 1m), new(3, 1m)]);

        Assert.Equal([3334L, 3333L, 3333L], ratio111.Select(s => s.ShareOriginalMinor).ToArray());
        Assert.Equal(10000L, ratio111.Sum(s => s.ShareOriginalMinor));

        Assert.Throws<ArgumentException>(() => _splitCalculator.CalculateDualCurrencySplits(
            "Shares",
            10000,
            10000,
            [new(1, 1m), new(2, 0m)]));
    }

    [Fact]
    public void CurrencyConversion_JpyZeroDecimalsVsEurAndUsdTwoDecimals_ConvertsAccurately()
    {
        // JPY has 0 decimal places: 10000 minor = ¥10,000
        long jpyToUsd = _currencyService.ConvertToBaseUsdCents(10000, "JPY", 0.0067m);
        Assert.Equal(6700L, jpyToUsd);

        long jpyRefundToUsd = _currencyService.ConvertToBaseUsdCents(-10000, "JPY", 0.0067m);
        Assert.Equal(-6700L, jpyRefundToUsd);

        // EUR has 2 decimal places: 10000 minor = €100.00
        long eurToUsd = _currencyService.ConvertToBaseUsdCents(10000, "EUR", 1.085m);
        Assert.Equal(10850L, eurToUsd);

        // USD always 1:1
        long usdToUsd = _currencyService.ConvertToBaseUsdCents(12345, "USD", 1.0m);
        Assert.Equal(12345L, usdToUsd);

        // Implied rate for JPY (¥10,000 billed at $67.25 = 6725 cents)
        decimal impliedJpyRate = _currencyService.ComputeImpliedRate(6725, 10000, "JPY");
        Assert.Equal(0.006725m, impliedJpyRate);
    }

    [Fact]
    public async Task WaterfallAndApplyRate_ResolvesCsvExactThenCsvAverageThenPending_AndUpdatesSplitsWithZeroDrift()
    {
        await _initializer.InitializeAsync();

        long eventId;
        long aliceId;
        long bobId;
        long charlieId;

        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync())
        {
            aliceId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO Attendees (FullName) VALUES ('Alice'); SELECT last_insert_rowid();");
            bobId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO Attendees (FullName) VALUES ('Bob'); SELECT last_insert_rowid();");
            charlieId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO Attendees (FullName) VALUES ('Charlie'); SELECT last_insert_rowid();");

            eventId = await conn.ExecuteScalarAsync<long>(
                "INSERT INTO Events (Name, DefaultCurrencyCode) VALUES ('Tokyo Trip', 'JPY'); SELECT last_insert_rowid();");
        }

        // 1. Before any confirmed rates exist, JPY resolves to Pending (null)
        ResolvedExchangeRate pendingResult = await _currencyService.ResolveRateAsync(
            eventId,
            "JPY",
            signedOriginalAmountMinor: 10000);

        Assert.Null(pendingResult.ExchangeRateToUsd);
        Assert.Equal("Pending", pendingResult.RateSource);
        Assert.Null(pendingResult.SignedBaseUsdCents);

        // Insert a Pending JPY expense and its splits (ShareBaseUsdCents = NULL)
        long pendingExpenseId;
        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync())
        {
            pendingExpenseId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO Expenses (
                    EventId, PayerAttendeeId, ExpenseDate, Title, ExpenseType, SplitMode,
                    OriginalCurrencyCode, SignedOriginalAmountMinor, ExchangeRateToUsd, RateSource, SignedBaseUsdCents)
                VALUES (
                    @EventId, @PayerId, '2026-05-01', 'Ramen', 'Expense', 'Equal',
                    'JPY', 10000, NULL, 'Pending', NULL);
                SELECT last_insert_rowid();
                """,
                new { EventId = eventId, PayerId = aliceId });

            var pendingSplits = _splitCalculator.CalculateDualCurrencySplits(
                "Equal",
                10000,
                null,
                [new(aliceId, null), new(bobId, null), new(charlieId, null)]);

            foreach (var split in pendingSplits)
            {
                await conn.ExecuteAsync(
                    """
                    INSERT INTO ExpenseSplits (ExpenseId, AttendeeId, ShareOriginalMinor, ShareBaseUsdCents, SplitInputValue)
                    VALUES (@ExpenseId, @AttendeeId, @ShareOriginalMinor, @ShareBaseUsdCents, @SplitInputValue);
                    """,
                    new
                    {
                        ExpenseId = pendingExpenseId,
                        split.AttendeeId,
                        split.ShareOriginalMinor,
                        split.ShareBaseUsdCents,
                        split.SplitInputValue
                    });
            }
        }

        // 2. CsvExact resolves exact billed USD cents and computes implied rate
        ResolvedExchangeRate csvExact = await _currencyService.ResolveRateAsync(
            eventId,
            "JPY",
            signedOriginalAmountMinor: 10000,
            csvExactBilledUsdCents: 6800);

        Assert.Equal("CsvExact", csvExact.RateSource);
        Assert.Equal(6800L, csvExact.SignedBaseUsdCents);
        Assert.Equal(0.0068m, csvExact.ExchangeRateToUsd);

        // Persist two CsvExact expenses (0.0068 and 0.0070 -> average = 0.0069)
        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync())
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO Expenses (
                    EventId, PayerAttendeeId, ExpenseDate, Title, ExpenseType, SplitMode,
                    OriginalCurrencyCode, SignedOriginalAmountMinor, ExchangeRateToUsd, RateSource, SignedBaseUsdCents)
                VALUES
                    (@EventId, @PayerId, '2026-05-02', 'Train', 'Expense', 'Equal', 'JPY', 10000, 0.0068, 'CsvExact', 6800),
                    (@EventId, @PayerId, '2026-05-03', 'Hotel', 'Expense', 'Equal', 'JPY', 10000, 0.0070, 'CsvExact', 7000);
                """,
                new { EventId = eventId, PayerId = aliceId });
        }

        // 3. Subsequent JPY lookup without explicit rate resolves to CsvAverage (0.0069)
        ResolvedExchangeRate csvAvg = await _currencyService.ResolveRateAsync(
            eventId,
            "JPY",
            signedOriginalAmountMinor: 10000);

        Assert.Equal("CsvAverage", csvAvg.RateSource);
        Assert.Equal(0.0069m, csvAvg.ExchangeRateToUsd);
        Assert.Equal(6900L, csvAvg.SignedBaseUsdCents);

        // 4. Event stats report 3 total JPY expenses (2 CsvExact, 1 Pending, min=0.0068, max=0.0070, avg=0.0069)
        EventExchangeRatesResponseDto stats = await _currencyService.GetEventExchangeRatesAsync(eventId);
        Assert.Equal(1, stats.TotalPendingCount);
        var jpyStats = Assert.Single(stats.Currencies);
        Assert.Equal("JPY", jpyStats.CurrencyCode);
        Assert.Equal(3, jpyStats.TotalCount);
        Assert.Equal(2, jpyStats.CsvExactCount);
        Assert.Equal(1, jpyStats.PendingCount);
        Assert.Equal(0.0068m, jpyStats.MinRateToUsd);
        Assert.Equal(0.0070m, jpyStats.MaxRateToUsd);
        Assert.Equal(0.0069m, jpyStats.AverageRateToUsd);

        // 5. Apply CSV average rate to the pending expense and verify zero drift in ExpenseSplits
        ApplyExchangeRateResponseDto applyResult = await _currencyService.ApplyExchangeRateAsync(
            eventId,
            new ApplyExchangeRateRequest("JPY", null, UseCsvAverage: true));

        Assert.Equal("JPY", applyResult.CurrencyCode);
        Assert.Equal(0.0069m, applyResult.AppliedRateToUsd);
        Assert.Equal("CsvAverage", applyResult.RateSource);
        Assert.Equal(1, applyResult.UpdatedExpenseCount);

        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync())
        {
            var updatedExpense = await conn.QuerySingleAsync<ExpenseEntity>(
                "SELECT * FROM Expenses WHERE ExpenseId = @ExpenseId;",
                new { ExpenseId = pendingExpenseId });

            Assert.Equal("CsvAverage", updatedExpense.RateSource);
            Assert.Equal(0.0069m, updatedExpense.ExchangeRateToUsd);
            Assert.Equal(6900L, updatedExpense.SignedBaseUsdCents);

            var updatedSplits = (await conn.QueryAsync<ExpenseSplitEntity>(
                "SELECT * FROM ExpenseSplits WHERE ExpenseId = @ExpenseId ORDER BY AttendeeId ASC;",
                new { ExpenseId = pendingExpenseId })).ToList();

            Assert.Equal(3, updatedSplits.Count);
            Assert.All(updatedSplits, s => Assert.Equal(2300L, s.ShareBaseUsdCents));
            Assert.Equal(updatedExpense.SignedBaseUsdCents, updatedSplits.Sum(s => s.ShareBaseUsdCents!.Value));
        }
    }

    [Fact]
    public async Task Waterfall_FallsBackToEventDefaultRateWhenNoConfirmedExpensesExist()
    {
        await _initializer.InitializeAsync();

        long eventId;
        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync())
        {
            eventId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO Events (Name, DefaultCurrencyCode, DefaultExchangeRateToUsd)
                VALUES ('Paris Trip', 'EUR', 1.10);
                SELECT last_insert_rowid();
                """);
        }

        ResolvedExchangeRate resolved = await _currencyService.ResolveRateAsync(
            eventId,
            "EUR",
            signedOriginalAmountMinor: 5000);

        Assert.Equal("CsvAverage", resolved.RateSource);
        Assert.Equal(1.10m, resolved.ExchangeRateToUsd);
        Assert.Equal(5500L, resolved.SignedBaseUsdCents);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_testRootDir))
            {
                Directory.Delete(_testRootDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}
