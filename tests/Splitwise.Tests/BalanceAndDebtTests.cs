using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Splitwise.Web.Data;
using Splitwise.Web.Models;
using Splitwise.Web.Services;
using Xunit;

namespace Splitwise.Tests;

public sealed class BalanceAndDebtTests : IDisposable
{
    private readonly string _testRootDir;
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly DatabaseInitializer _initializer;
    private readonly DebtSimplifier _debtSimplifier;
    private readonly BalanceAndSettlementService _balanceService;
    private readonly SummaryExportService _summaryExportService;

    public BalanceAndDebtTests()
    {
        _testRootDir = Path.Combine(AppContext.BaseDirectory, "test_runs", Guid.NewGuid().ToString("N"));
        string dbPath = Path.Combine(_testRootDir, "splitwise.db");

        IConfiguration configuration = new ConfigurationBuilder()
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

        _debtSimplifier = new DebtSimplifier();
        _balanceService = new BalanceAndSettlementService(
            _connectionFactory,
            _debtSimplifier,
            NullLogger<BalanceAndSettlementService>.Instance);
        _summaryExportService = new SummaryExportService(_balanceService, _connectionFactory);
    }

    [Fact]
    public void Simplify_ZeroBalances_ReturnsEmpty()
    {
        var participants = new List<DebtParticipant>
        {
            new(1, "Alice", "@alice", 0),
            new(2, "Bob", "@bob", 0)
        };

        IReadOnlyList<SuggestedTransferDto> transfers = _debtSimplifier.Simplify(participants);
        Assert.Empty(transfers);
    }

    [Fact]
    public void Simplify_FourParticipants_FindsOptimalTwoTransfersInsteadOfThree()
    {
        // +40, +20, -40, -20 -> {+40, -40} and {+20, -20} = 2 transfers
        var participants = new List<DebtParticipant>
        {
            new(1, "Alice", "@alice", 4000),
            new(2, "Bob", "@bob", 2000),
            new(3, "Carol", "@carol", -4000),
            new(4, "Dave", "@dave", -2000)
        };

        IReadOnlyList<SuggestedTransferDto> transfers = _debtSimplifier.Simplify(participants);

        Assert.Equal(2, transfers.Count);
        AssertSettlesAllToZero(participants, transfers);
    }

    [Fact]
    public void Simplify_FiveParticipants_BeatsNaiveGreedyAndSettlesToZero()
    {
        // +15, +12, -10, -5, -12 -> {+15, -10, -5} and {+12, -12} = 3 transfers (naive greedy takes 4)
        var case1 = new List<DebtParticipant>
        {
            new(1, "Alice", "@alice", 1500),
            new(2, "Bob", "@bob", 1200),
            new(3, "Carol", "@carol", -1000),
            new(4, "Dave", "@dave", -500),
            new(5, "Eve", "@eve", -1200)
        };

        IReadOnlyList<SuggestedTransferDto> transfers1 = _debtSimplifier.Simplify(case1);
        Assert.Equal(3, transfers1.Count);
        AssertSettlesAllToZero(case1, transfers1);

        // +10, +20, -5, -15, -10 -> {+10, -10} and {+20, -5, -15} = 3 transfers
        var case2 = new List<DebtParticipant>
        {
            new(1, "Alice", "@alice", 1000),
            new(2, "Bob", "@bob", 2000),
            new(3, "Carol", "@carol", -500),
            new(4, "Dave", "@dave", -1500),
            new(5, "Eve", "@eve", -1000)
        };

        IReadOnlyList<SuggestedTransferDto> transfers2 = _debtSimplifier.Simplify(case2);
        Assert.Equal(3, transfers2.Count);
        AssertSettlesAllToZero(case2, transfers2);
    }

    [Fact]
    public void Simplify_MoreThanSixteenParticipants_UsesExactPairPlusGreedyFallback()
    {
        var participants = new List<DebtParticipant>();
        // 9 exact pairs = 18 participants (> 16 bitmask limit)
        for (int i = 1; i <= 9; i++)
        {
            long amount = i * 1000L;
            participants.Add(new DebtParticipant(i, $"Creditor {i}", $"@c{i}", amount));
            participants.Add(new DebtParticipant(i + 100, $"Debtor {i}", null, -amount));
        }

        IReadOnlyList<SuggestedTransferDto> transfers = _debtSimplifier.Simplify(participants);

        Assert.Equal(9, transfers.Count);
        AssertSettlesAllToZero(participants, transfers);

        // Verify deterministic ordering: AmountUsdCents DESC, FromAttendeeId ASC, ToAttendeeId ASC
        for (int i = 1; i < transfers.Count; i++)
        {
            Assert.True(transfers[i - 1].AmountUsdCents >= transfers[i].AmountUsdCents);
        }
    }

    [Fact]
    public void Simplify_NonZeroSum_ThrowsInvalidOperationException()
    {
        var invalid = new List<DebtParticipant>
        {
            new(1, "Alice", null, 1000),
            new(2, "Bob", null, -900)
        };

        Assert.Throws<InvalidOperationException>(() => _debtSimplifier.Simplify(invalid));
    }

    [Fact]
    public async Task EventBalances_PayerIncludedAndPayerExcluded_ComputesExactBalances()
    {
        await _initializer.InitializeAsync();
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync();

        long aliceId = await InsertAttendeeAsync(conn, "Alice", "@alice-venmo");
        long bobId = await InsertAttendeeAsync(conn, "Bob", "@bob-zelle");
        long carolId = await InsertAttendeeAsync(conn, "Carol", null);

        long eventId = await InsertEventAsync(conn, "Lake Tahoe", isGuestVisible: true);
        await AddEventAttendeeAsync(conn, eventId, aliceId);
        await AddEventAttendeeAsync(conn, eventId, bobId);
        await AddEventAttendeeAsync(conn, eventId, carolId);

        // Expense 1: Alice pays $60.00 purely on behalf of Bob and Carol (Alice NOT in splits)
        await InsertUsdExpenseAsync(conn, eventId, aliceId, "2026-06-01", "Groceries", 6000,
            [(bobId, 3000), (carolId, 3000)]);

        // Expense 2: Bob pays $30.00 split among Alice, Bob, Carol ($10 each)
        await InsertUsdExpenseAsync(conn, eventId, bobId, "2026-06-02", "Kayak Rental", 3000,
            [(aliceId, 1000), (bobId, 1000), (carolId, 1000)]);

        // Pending expense: excluded from USD totals, counted in PendingRateCount
        await InsertPendingForeignExpenseAsync(conn, eventId, carolId, "2026-06-03", "Tokyo Snacks", "JPY", 1500,
            [(aliceId, 750), (carolId, 750)]);

        EventBalanceDto? result = await _balanceService.GetEventBalancesAsync(eventId, isAdmin: false);
        Assert.NotNull(result);
        Assert.Equal(9000, result!.TotalSpendUsdCents);
        Assert.Equal(1, result.PendingRateCount);

        var byId = result.Balances.ToDictionary(b => b.AttendeeId);
        Assert.Equal(5000, byId[aliceId].NetBalanceUsdCents);   // paid 6000, share 1000 -> +5000
        Assert.Equal(-1000, byId[bobId].NetBalanceUsdCents);    // paid 3000, share 4000 -> -1000
        Assert.Equal(-4000, byId[carolId].NetBalanceUsdCents);  // paid 0,    share 4000 -> -4000

        Assert.Equal(0, result.Balances.Sum(b => b.NetBalanceUsdCents));
        Assert.Equal(2, result.SuggestedTransfers.Count);

        AssertSettlesAllToZero(
            result.Balances.Select(b => new DebtParticipant(b.AttendeeId, b.FullName, b.PaymentHandle, b.NetBalanceUsdCents)).ToList(),
            result.SuggestedTransfers);
    }

    [Fact]
    public async Task Settlements_PerEventAndGlobal_ReduceBalancesAndSupportCrud()
    {
        await _initializer.InitializeAsync();
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync();

        long aliceId = await InsertAttendeeAsync(conn, "Alice", "@alice-venmo");
        long bobId = await InsertAttendeeAsync(conn, "Bob", "@bob-venmo");

        long event1Id = await InsertEventAsync(conn, "Trip 1", isGuestVisible: true);
        long event2Id = await InsertEventAsync(conn, "Trip 2", isGuestVisible: true);
        await AddEventAttendeeAsync(conn, event1Id, aliceId);
        await AddEventAttendeeAsync(conn, event1Id, bobId);
        await AddEventAttendeeAsync(conn, event2Id, aliceId);
        await AddEventAttendeeAsync(conn, event2Id, bobId);

        // Event 1: Alice pays $100 split 50/50 -> Alice +50, Bob -50
        await InsertUsdExpenseAsync(conn, event1Id, aliceId, "2026-07-01", "Hotel", 10000,
            [(aliceId, 5000), (bobId, 5000)]);

        // Event 2: Bob pays $40 split 50/50 -> Alice -20, Bob +20
        await InsertUsdExpenseAsync(conn, event2Id, bobId, "2026-07-10", "Dinner", 4000,
            [(aliceId, 2000), (bobId, 2000)]);

        // Per-event settlement in Event 1: Bob pays Alice $10 -> Event 1 becomes Alice +40, Bob -40; Global becomes Alice +20, Bob -20
        SettlementDto evSettlement = await _balanceService.CreateEventSettlementAsync(
            event1Id,
            new CreateSettlementRequest(bobId, aliceId, "2026-07-02", "USD", 10m, null, "Venmo", "Partial"),
            isAdmin: false);

        EventBalanceDto? ev1After = await _balanceService.GetEventBalancesAsync(event1Id, isAdmin: false);
        Assert.NotNull(ev1After);
        Assert.Equal(4000, ev1After!.Balances.Single(b => b.AttendeeId == aliceId).NetBalanceUsdCents);
        Assert.Equal(-4000, ev1After.Balances.Single(b => b.AttendeeId == bobId).NetBalanceUsdCents);

        // Global settlement (EventId IS NULL): Bob pays Alice $20 -> Global becomes 0 for both!
        SettlementDto globalSettlement = await _balanceService.CreateGlobalSettlementAsync(
            new CreateSettlementRequest(bobId, aliceId, "2026-07-15", "USD", 20m, null, "Zelle", "Cross-trip settle"));

        Assert.Null(globalSettlement.EventId);

        GlobalBalanceDto globalAfter = await _balanceService.GetGlobalBalancesAsync(isAdmin: true);
        Assert.All(globalAfter.Balances, b => Assert.Equal(0, b.GlobalNetUsdCents));
        Assert.Empty(globalAfter.SuggestedTransfers);

        // Update global settlement to $15 -> Alice +5, Bob -5
        SettlementDto? updated = await _balanceService.UpdateSettlementAsync(
            globalSettlement.SettlementId,
            new UpdateSettlementRequest(bobId, aliceId, "2026-07-15", "USD", 15m, null, "Zelle", "Adjusted"));

        Assert.NotNull(updated);
        Assert.Equal(1500, updated!.BaseUsdCents);

        GlobalBalanceDto globalAfterUpdate = await _balanceService.GetGlobalBalancesAsync(isAdmin: true);
        Assert.Equal(500, globalAfterUpdate.Balances.Single(b => b.AttendeeId == aliceId).GlobalNetUsdCents);
        Assert.Equal(-500, globalAfterUpdate.Balances.Single(b => b.AttendeeId == bobId).GlobalNetUsdCents);

        // Delete per-event settlement -> Event 1 returns to +50 / -50
        Assert.True(await _balanceService.DeleteSettlementAsync(evSettlement.SettlementId));
        EventBalanceDto? ev1AfterDelete = await _balanceService.GetEventBalancesAsync(event1Id, isAdmin: false);
        Assert.Equal(5000, ev1AfterDelete!.Balances.Single(b => b.AttendeeId == aliceId).NetBalanceUsdCents);
    }

    [Fact]
    public async Task GuestVisibility_ExcludesHiddenEventsFromEventAndGlobalBalances()
    {
        await _initializer.InitializeAsync();
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync();

        long aliceId = await InsertAttendeeAsync(conn, "Alice", "@alice");
        long bobId = await InsertAttendeeAsync(conn, "Bob", "@bob");
        long charlieId = await InsertAttendeeAsync(conn, "Charlie", "@charlie");

        long visibleEventId = await InsertEventAsync(conn, "Public Beach Trip", isGuestVisible: true);
        long hiddenEventId = await InsertEventAsync(conn, "Private Admin Event", isGuestVisible: false);

        await AddEventAttendeeAsync(conn, visibleEventId, aliceId);
        await AddEventAttendeeAsync(conn, visibleEventId, bobId);
        await AddEventAttendeeAsync(conn, hiddenEventId, aliceId);
        await AddEventAttendeeAsync(conn, hiddenEventId, charlieId);

        // Visible event: Alice pays $40 split with Bob -> Alice +20, Bob -20
        await InsertUsdExpenseAsync(conn, visibleEventId, aliceId, "2026-08-01", "Lunch", 4000,
            [(aliceId, 2000), (bobId, 2000)]);

        // Hidden event: Charlie pays $100 split with Alice -> Charlie +50, Alice -50
        await InsertUsdExpenseAsync(conn, hiddenEventId, charlieId, "2026-08-02", "Flight", 10000,
            [(aliceId, 5000), (charlieId, 5000)]);

        // Global settlement involving Charlie (who is NOT in any guest-visible event)
        await _balanceService.CreateGlobalSettlementAsync(
            new CreateSettlementRequest(aliceId, charlieId, "2026-08-03", "USD", 10m, null, "Cash", null));

        // Guest cannot access hidden event balances
        Assert.Null(await _balanceService.GetEventBalancesAsync(hiddenEventId, isAdmin: false));
        Assert.NotNull(await _balanceService.GetEventBalancesAsync(hiddenEventId, isAdmin: true));

        // Guest global balances exclude hidden event and Charlie's global settlement
        GlobalBalanceDto guestGlobal = await _balanceService.GetGlobalBalancesAsync(isAdmin: false);
        Assert.Equal([visibleEventId], guestGlobal.IncludedEventIds);
        Assert.DoesNotContain(guestGlobal.Balances, b => b.AttendeeId == charlieId);
        Assert.Equal(2000, guestGlobal.Balances.Single(b => b.AttendeeId == aliceId).GlobalNetUsdCents);
        Assert.Equal(-2000, guestGlobal.Balances.Single(b => b.AttendeeId == bobId).GlobalNetUsdCents);

        // Admin global balances include both events and Charlie's settlement
        GlobalBalanceDto adminGlobal = await _balanceService.GetGlobalBalancesAsync(isAdmin: true);
        Assert.Equal(2, adminGlobal.IncludedEventIds.Count);
        Assert.Contains(adminGlobal.Balances, b => b.AttendeeId == charlieId);
        Assert.Equal(-2000, adminGlobal.Balances.Single(b => b.AttendeeId == aliceId).GlobalNetUsdCents); // +2000 - 5000 + 1000
        Assert.Equal(-2000, adminGlobal.Balances.Single(b => b.AttendeeId == bobId).GlobalNetUsdCents);
        Assert.Equal(4000, adminGlobal.Balances.Single(b => b.AttendeeId == charlieId).GlobalNetUsdCents); // +5000 - 1000
    }

    [Fact]
    public async Task SummaryExportService_ProducesFormattedTextAndGuestSafeCsv()
    {
        await _initializer.InitializeAsync();
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync();

        long aliceId = await InsertAttendeeAsync(conn, "Alice", "@alice-venmo");
        long bobId = await InsertAttendeeAsync(conn, "Bob", "@bob-zelle");

        long eventId = await InsertEventAsync(conn, "Ski Weekend", isGuestVisible: true);
        await AddEventAttendeeAsync(conn, eventId, aliceId);
        await AddEventAttendeeAsync(conn, eventId, bobId);

        await conn.ExecuteAsync(
            """
            INSERT INTO Expenses (
                EventId, PayerAttendeeId, ExpenseDate, Title, Category, ExpenseType, SplitMode,
                OriginalCurrencyCode, SignedOriginalAmountMinor, ExchangeRateToUsd, RateSource, SignedBaseUsdCents,
                SourceType, SourceInstitution, SourceAccountLabel, RawDescription
            )
            VALUES (
                @EventId, @PayerId, '2026-02-14', 'Lift Tickets', 'Activities', 'Expense', 'Equal',
                'USD', 8000, 1.0, 'BaseUsd', 8000,
                'CsvImport', 'Chase', 'Sapphire Reserve', 'VAIL RESORTS *1234'
            );
            """,
            new { EventId = eventId, PayerId = aliceId });

        long expenseId = await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid();");
        await conn.ExecuteAsync(
            """
            INSERT INTO ExpenseSplits (ExpenseId, AttendeeId, ShareOriginalMinor, ShareBaseUsdCents)
            VALUES (@ExpenseId, @AliceId, 4000, 4000), (@ExpenseId, @BobId, 4000, 4000);
            """,
            new { ExpenseId = expenseId, AliceId = aliceId, BobId = bobId });

        string? eventSummary = await _summaryExportService.BuildEventSummaryTextAsync(eventId, isAdmin: false);
        Assert.NotNull(eventSummary);
        Assert.Contains("Ski Weekend", eventSummary);
        Assert.Contains("Alice", eventSummary);
        Assert.Contains("Bob", eventSummary);
        Assert.Contains("$40.00", eventSummary);
        Assert.Contains("Bob -> Alice: $40.00", eventSummary);
        Assert.Contains("@alice-venmo", eventSummary);

        string globalSummary = await _summaryExportService.BuildGlobalSummaryTextAsync(isAdmin: false);
        Assert.Contains("Global Balances Summary", globalSummary);
        Assert.Contains("Bob -> Alice: $40.00", globalSummary);
        Assert.Contains("@alice-venmo", globalSummary);

        string? guestCsv = await _summaryExportService.ExportEventCsvAsync(eventId, isAdmin: false);
        Assert.NotNull(guestCsv);
        Assert.Contains("Lift Tickets", guestCsv);
        Assert.DoesNotContain("SourceAccountLabel", guestCsv);
        Assert.DoesNotContain("Sapphire Reserve", guestCsv);
        Assert.DoesNotContain("VAIL RESORTS *1234", guestCsv);

        string? adminCsv = await _summaryExportService.ExportEventCsvAsync(eventId, isAdmin: true);
        Assert.NotNull(adminCsv);
        Assert.Contains("SourceAccountLabel", adminCsv);
        Assert.Contains("Sapphire Reserve", adminCsv);
        Assert.Contains("VAIL RESORTS *1234", adminCsv);
    }

    private static void AssertSettlesAllToZero(
        IReadOnlyList<DebtParticipant> participants,
        IReadOnlyList<SuggestedTransferDto> transfers)
    {
        var netById = participants.ToDictionary(p => p.AttendeeId, p => p.NetUsdCents);

        foreach (var t in transfers)
        {
            Assert.True(t.AmountUsdCents > 0);
            Assert.NotEqual(t.FromAttendeeId, t.ToAttendeeId);
            netById[t.FromAttendeeId] += t.AmountUsdCents;
            netById[t.ToAttendeeId] -= t.AmountUsdCents;
        }

        Assert.All(netById.Values, remaining => Assert.Equal(0L, remaining));
    }

    private static async Task<long> InsertAttendeeAsync(
        Microsoft.Data.Sqlite.SqliteConnection conn,
        string fullName,
        string? paymentHandle)
    {
        await conn.ExecuteAsync(
            "INSERT INTO Attendees (FullName, PaymentHandle) VALUES (@FullName, @PaymentHandle);",
            new { FullName = fullName, PaymentHandle = paymentHandle });
        return await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid();");
    }

    private static async Task<long> InsertEventAsync(
        Microsoft.Data.Sqlite.SqliteConnection conn,
        string name,
        bool isGuestVisible)
    {
        await conn.ExecuteAsync(
            "INSERT INTO Events (Name, IsGuestVisible) VALUES (@Name, @IsGuestVisible);",
            new { Name = name, IsGuestVisible = isGuestVisible ? 1 : 0 });
        return await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid();");
    }

    private static async Task AddEventAttendeeAsync(
        Microsoft.Data.Sqlite.SqliteConnection conn,
        long eventId,
        long attendeeId)
    {
        await conn.ExecuteAsync(
            "INSERT INTO EventAttendees (EventId, AttendeeId, IsDefaultParticipant) VALUES (@EventId, @AttendeeId, 1);",
            new { EventId = eventId, AttendeeId = attendeeId });
    }

    private static async Task InsertUsdExpenseAsync(
        Microsoft.Data.Sqlite.SqliteConnection conn,
        long eventId,
        long payerId,
        string date,
        string title,
        long amountCents,
        (long AttendeeId, long ShareCents)[] splits)
    {
        await conn.ExecuteAsync(
            """
            INSERT INTO Expenses (
                EventId, PayerAttendeeId, ExpenseDate, Title, Category, ExpenseType, SplitMode,
                OriginalCurrencyCode, SignedOriginalAmountMinor, ExchangeRateToUsd, RateSource, SignedBaseUsdCents
            )
            VALUES (
                @EventId, @PayerId, @Date, @Title, 'General', 'Expense', 'Equal',
                'USD', @AmountCents, 1.0, 'BaseUsd', @AmountCents
            );
            """,
            new { EventId = eventId, PayerId = payerId, Date = date, Title = title, AmountCents = amountCents });

        long expenseId = await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid();");
        foreach ((long attendeeId, long shareCents) in splits)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO ExpenseSplits (ExpenseId, AttendeeId, ShareOriginalMinor, ShareBaseUsdCents)
                VALUES (@ExpenseId, @AttendeeId, @ShareCents, @ShareCents);
                """,
                new { ExpenseId = expenseId, AttendeeId = attendeeId, ShareCents = shareCents });
        }
    }

    private static async Task InsertPendingForeignExpenseAsync(
        Microsoft.Data.Sqlite.SqliteConnection conn,
        long eventId,
        long payerId,
        string date,
        string title,
        string currencyCode,
        long originalMinor,
        (long AttendeeId, long ShareMinor)[] splits)
    {
        await conn.ExecuteAsync(
            """
            INSERT INTO Expenses (
                EventId, PayerAttendeeId, ExpenseDate, Title, Category, ExpenseType, SplitMode,
                OriginalCurrencyCode, SignedOriginalAmountMinor, ExchangeRateToUsd, RateSource, SignedBaseUsdCents
            )
            VALUES (
                @EventId, @PayerId, @Date, @Title, 'General', 'Expense', 'Equal',
                @CurrencyCode, @OriginalMinor, NULL, 'Pending', NULL
            );
            """,
            new { EventId = eventId, PayerId = payerId, Date = date, Title = title, CurrencyCode = currencyCode, OriginalMinor = originalMinor });

        long expenseId = await conn.ExecuteScalarAsync<long>("SELECT last_insert_rowid();");
        foreach ((long attendeeId, long shareMinor) in splits)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO ExpenseSplits (ExpenseId, AttendeeId, ShareOriginalMinor, ShareBaseUsdCents)
                VALUES (@ExpenseId, @AttendeeId, @ShareMinor, NULL);
                """,
                new { ExpenseId = expenseId, AttendeeId = attendeeId, ShareMinor = shareMinor });
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_testRootDir))
        {
            try
            {
                Directory.Delete(_testRootDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup
            }
        }
    }
}
