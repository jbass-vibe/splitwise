using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Splitwise.Web.Data;
using Splitwise.Web.Models;
using Splitwise.Web.Services;
using Xunit;

namespace Splitwise.Tests;

public sealed class BulkExpenseServiceTests : IDisposable
{
    private readonly string _testRootDir;
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly DatabaseInitializer _initializer;
    private readonly BackupService _backupService;
    private readonly SplitCalculatorService _splitCalculator;
    private readonly CurrencyService _currencyService;
    private readonly AttendeeService _attendeeService;
    private readonly EventService _eventService;
    private readonly ExpenseService _expenseService;

    public BulkExpenseServiceTests()
    {
        _testRootDir = Path.Combine(AppContext.BaseDirectory, "test_runs", Guid.NewGuid().ToString("N"));
        string dbPath = Path.Combine(_testRootDir, "splitwise_cp14.db");
        string backupDir = Path.Combine(_testRootDir, "Backups");

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Splitwise:DatabasePath"] = dbPath,
                ["Splitwise:BackupDirectoryPath"] = backupDir,
                ["Splitwise:BackupAutoMode"] = "ManualOnly"
            })
            .Build();

        _connectionFactory = new SqliteConnectionFactory(configuration);
        _initializer = new DatabaseInitializer(
            _connectionFactory,
            configuration,
            NullLogger<DatabaseInitializer>.Instance);
        _backupService = new BackupService(
            _connectionFactory,
            configuration,
            NullLogger<BackupService>.Instance);
        _splitCalculator = new SplitCalculatorService();
        _currencyService = new CurrencyService(_connectionFactory, _splitCalculator);
        _attendeeService = new AttendeeService(
            _connectionFactory,
            _backupService,
            NullLogger<AttendeeService>.Instance);
        _eventService = new EventService(
            _connectionFactory,
            _backupService,
            NullLogger<EventService>.Instance);
        _expenseService = new ExpenseService(
            _connectionFactory,
            _splitCalculator,
            _currencyService,
            _backupService,
            NullLogger<ExpenseService>.Instance);
    }

    [Fact]
    public async Task BulkUpdate_PayerCategoryDateAndNotesModes_UpdatesAtomically()
    {
        await _initializer.InitializeAsync();

        var alice = await CreateAttendeeAsync("Alice");
        var bob = await CreateAttendeeAsync("Bob");
        var ev = await CreateEventAsync("Tahoe Trip", isGuestVisible: true, (alice.AttendeeId, true), (bob.AttendeeId, true));

        var exp1 = await CreateManualExpenseAsync(
            ev.EventId,
            alice.AttendeeId,
            "Hotel",
            "General",
            "Expense",
            "Equal",
            "USD",
            120.00m,
            notes: "Initial note",
            splits: [new SplitInputDto(alice.AttendeeId, null), new SplitInputDto(bob.AttendeeId, null)]);

        var exp2 = await CreateManualExpenseAsync(
            ev.EventId,
            alice.AttendeeId,
            "Dinner",
            "Food",
            "Expense",
            "Equal",
            "USD",
            60.00m,
            notes: null,
            splits: [new SplitInputDto(alice.AttendeeId, null), new SplitInputDto(bob.AttendeeId, null)]);

        // 1. Replace payer, category, date, and notes
        var replaceResult = await _expenseService.BulkUpdateExpensesAsync(
            ev.EventId,
            new BulkUpdateExpensesRequest(
                ExpenseIds: [exp1.ExpenseId, exp2.ExpenseId],
                PayerAttendeeId: bob.AttendeeId,
                Category: "Lodging",
                ExpenseDate: "2026-08-05",
                NotesMode: "Replace",
                Notes: "Updated"),
            isAdmin: true);

        Assert.NotNull(replaceResult);
        Assert.Equal(2, replaceResult!.UpdatedCount);
        Assert.All(replaceResult.Expenses, e =>
        {
            Assert.Equal(bob.AttendeeId, e.PayerAttendeeId);
            Assert.Equal("Lodging", e.Category);
            Assert.Equal("2026-08-05", e.ExpenseDate);
            Assert.Equal("Updated", e.Notes);
        });

        // 2. Append to one expense with existing notes and one with null notes
        await _expenseService.BulkUpdateExpensesAsync(
            ev.EventId,
            new BulkUpdateExpensesRequest(
                ExpenseIds: [exp2.ExpenseId],
                NotesMode: "Clear"),
            isAdmin: true);

        var appendResult = await _expenseService.BulkUpdateExpensesAsync(
            ev.EventId,
            new BulkUpdateExpensesRequest(
                ExpenseIds: [exp1.ExpenseId, exp2.ExpenseId],
                NotesMode: "Append",
                Notes: "tag"),
            isAdmin: true);

        Assert.NotNull(appendResult);
        var updatedExp1 = appendResult!.Expenses.Single(e => e.ExpenseId == exp1.ExpenseId);
        var updatedExp2 = appendResult.Expenses.Single(e => e.ExpenseId == exp2.ExpenseId);
        Assert.Equal("Updated\ntag", updatedExp1.Notes);
        Assert.Equal("tag", updatedExp2.Notes);

        // 3. Clear notes
        var clearResult = await _expenseService.BulkUpdateExpensesAsync(
            ev.EventId,
            new BulkUpdateExpensesRequest(
                ExpenseIds: [exp1.ExpenseId, exp2.ExpenseId],
                NotesMode: "Clear"),
            isAdmin: true);

        Assert.NotNull(clearResult);
        Assert.All(clearResult!.Expenses, e => Assert.Null(e.Notes));
    }

    [Fact]
    public async Task BulkUpdate_ExpenseTypeSignFlip_NegatesAmountsAndSplitsExact()
    {
        await _initializer.InitializeAsync();

        var alice = await CreateAttendeeAsync("Alice");
        var bob = await CreateAttendeeAsync("Bob");
        var carol = await CreateAttendeeAsync("Carol");
        var ev = await CreateEventAsync(
            "Europe Trip",
            isGuestVisible: true,
            (alice.AttendeeId, true),
            (bob.AttendeeId, true),
            (carol.AttendeeId, true));

        // 100.00 EUR @ 1.0851 = 10851 USD cents, split 3-way Equal (remainders in both currencies)
        var eurExp = await CreateManualExpenseAsync(
            ev.EventId,
            alice.AttendeeId,
            "Train Tickets",
            "Transit",
            "Expense",
            "Equal",
            "EUR",
            100.00m,
            exchangeRateToUsd: 1.0851m,
            notes: null,
            splits:
            [
                new SplitInputDto(alice.AttendeeId, null),
                new SplitInputDto(bob.AttendeeId, null),
                new SplitInputDto(carol.AttendeeId, null)
            ]);

        var refundResult = await _expenseService.BulkUpdateExpensesAsync(
            ev.EventId,
            new BulkUpdateExpensesRequest(
                ExpenseIds: [eurExp.ExpenseId],
                ExpenseType: "Refund"),
            isAdmin: true);

        Assert.NotNull(refundResult);
        var flippedToRefund = refundResult!.Expenses.Single();
        Assert.Equal("Refund", flippedToRefund.ExpenseType);
        Assert.Equal(-10000L, flippedToRefund.SignedOriginalAmountMinor);
        Assert.Equal(-10851L, flippedToRefund.SignedBaseUsdCents);
        Assert.Equal(-10000L, flippedToRefund.Splits.Sum(s => s.ShareOriginalMinor));
        Assert.Equal(-10851L, flippedToRefund.Splits.Sum(s => s.ShareBaseUsdCents!.Value));
        Assert.All(flippedToRefund.Splits, s =>
        {
            Assert.True(s.ShareOriginalMinor < 0);
            Assert.True(s.ShareBaseUsdCents < 0);
        });

        // Flip back to Expense
        var expenseResult = await _expenseService.BulkUpdateExpensesAsync(
            ev.EventId,
            new BulkUpdateExpensesRequest(
                ExpenseIds: [eurExp.ExpenseId],
                ExpenseType: "Expense"),
            isAdmin: true);

        Assert.NotNull(expenseResult);
        var flippedBack = expenseResult!.Expenses.Single();
        Assert.Equal("Expense", flippedBack.ExpenseType);
        Assert.Equal(10000L, flippedBack.SignedOriginalAmountMinor);
        Assert.Equal(10851L, flippedBack.SignedBaseUsdCents);
        Assert.Equal(10000L, flippedBack.Splits.Sum(s => s.ShareOriginalMinor));
        Assert.Equal(10851L, flippedBack.Splits.Sum(s => s.ShareBaseUsdCents!.Value));
    }

    [Fact]
    public async Task BulkUpdate_SplitReplace_EqualPercentShares_MultiCurrencyPennyExact()
    {
        await _initializer.InitializeAsync();

        var alice = await CreateAttendeeAsync("Alice");
        var bob = await CreateAttendeeAsync("Bob");
        var carol = await CreateAttendeeAsync("Carol");
        // Only Alice and Bob initially in event; Carol is global attendee to verify auto-assignment
        var ev = await CreateEventAsync(
            "Multi-Currency",
            isGuestVisible: true,
            (alice.AttendeeId, true),
            (bob.AttendeeId, true));

        var usdExp = await CreateManualExpenseAsync(
            ev.EventId, alice.AttendeeId, "USD Meal", "Food", "Expense", "Equal", "USD", 100.00m,
            splits: [new SplitInputDto(alice.AttendeeId, null), new SplitInputDto(bob.AttendeeId, null)]);
        var eurExp = await CreateManualExpenseAsync(
            ev.EventId, alice.AttendeeId, "EUR Hotel", "Lodging", "Expense", "Equal", "EUR", 100.00m,
            exchangeRateToUsd: 1.0851m,
            splits: [new SplitInputDto(alice.AttendeeId, null), new SplitInputDto(bob.AttendeeId, null)]);
        var jpyPendingExp = await CreateManualExpenseAsync(
            ev.EventId, alice.AttendeeId, "JPY Train", "Transit", "Expense", "Equal", "JPY", 1000m,
            exchangeRateToUsd: null,
            splits: [new SplitInputDto(alice.AttendeeId, null), new SplitInputDto(bob.AttendeeId, null)]);

        long[] allIds = [usdExp.ExpenseId, eurExp.ExpenseId, jpyPendingExp.ExpenseId];

        // (a) Equal across 3 attendees (auto-assigns Carol)
        var equalRes = await _expenseService.BulkUpdateExpensesAsync(
            ev.EventId,
            new BulkUpdateExpensesRequest(
                ExpenseIds: allIds,
                SplitUpdate: new BulkSplitUpdateDto(
                    Action: "Replace",
                    SplitMode: "Equal",
                    Splits:
                    [
                        new SplitInputDto(alice.AttendeeId, null),
                        new SplitInputDto(bob.AttendeeId, null),
                        new SplitInputDto(carol.AttendeeId, null)
                    ],
                    AttendeeIds: null)),
            isAdmin: true);

        Assert.NotNull(equalRes);
        AssertSplitInvariants(equalRes!.Expenses);

        // Verify Carol was assigned to EventAttendees with IsDefaultParticipant = 0
        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync())
        {
            long? carolDefault = await conn.ExecuteScalarAsync<long?>(
                "SELECT IsDefaultParticipant FROM EventAttendees WHERE EventId = @EventId AND AttendeeId = @AttendeeId;",
                new { ev.EventId, carol.AttendeeId });
            Assert.Equal(0L, carolDefault);
        }

        // (b) Percent (50 / 30 / 20)
        var percentRes = await _expenseService.BulkUpdateExpensesAsync(
            ev.EventId,
            new BulkUpdateExpensesRequest(
                ExpenseIds: allIds,
                SplitUpdate: new BulkSplitUpdateDto(
                    Action: "Replace",
                    SplitMode: "Percent",
                    Splits:
                    [
                        new SplitInputDto(alice.AttendeeId, 50m),
                        new SplitInputDto(bob.AttendeeId, 30m),
                        new SplitInputDto(carol.AttendeeId, 20m)
                    ],
                    AttendeeIds: null)),
            isAdmin: true);

        Assert.NotNull(percentRes);
        AssertSplitInvariants(percentRes!.Expenses);
        Assert.All(percentRes.Expenses, e => Assert.Equal("Percent", e.SplitMode));

        // (c) Shares (2 / 1 / 1)
        var sharesRes = await _expenseService.BulkUpdateExpensesAsync(
            ev.EventId,
            new BulkUpdateExpensesRequest(
                ExpenseIds: allIds,
                SplitUpdate: new BulkSplitUpdateDto(
                    Action: "Replace",
                    SplitMode: "Shares",
                    Splits:
                    [
                        new SplitInputDto(alice.AttendeeId, 2m),
                        new SplitInputDto(bob.AttendeeId, 1m),
                        new SplitInputDto(carol.AttendeeId, 1m)
                    ],
                    AttendeeIds: null)),
            isAdmin: true);

        Assert.NotNull(sharesRes);
        AssertSplitInvariants(sharesRes!.Expenses);
        Assert.All(sharesRes.Expenses, e => Assert.Equal("Shares", e.SplitMode));
    }

    [Fact]
    public async Task BulkUpdate_SplitReplace_ExactMode_ThrowsArgumentExceptionAndRollsBack()
    {
        await _initializer.InitializeAsync();

        var alice = await CreateAttendeeAsync("Alice");
        var bob = await CreateAttendeeAsync("Bob");
        var ev = await CreateEventAsync("Exact Reject", true, (alice.AttendeeId, true), (bob.AttendeeId, true));

        var exp1 = await CreateManualExpenseAsync(
            ev.EventId, alice.AttendeeId, "Item 1", "Food", "Expense", "Equal", "USD", 50.00m,
            splits: [new SplitInputDto(alice.AttendeeId, null), new SplitInputDto(bob.AttendeeId, null)]);
        var exp2 = await CreateManualExpenseAsync(
            ev.EventId, alice.AttendeeId, "Item 2", "Food", "Expense", "Equal", "USD", 70.00m,
            splits: [new SplitInputDto(alice.AttendeeId, null), new SplitInputDto(bob.AttendeeId, null)]);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            _expenseService.BulkUpdateExpensesAsync(
                ev.EventId,
                new BulkUpdateExpensesRequest(
                    ExpenseIds: [exp1.ExpenseId, exp2.ExpenseId],
                    PayerAttendeeId: bob.AttendeeId,
                    SplitUpdate: new BulkSplitUpdateDto(
                        Action: "Replace",
                        SplitMode: "Exact",
                        Splits: [new SplitInputDto(alice.AttendeeId, 2500m), new SplitInputDto(bob.AttendeeId, 2500m)],
                        AttendeeIds: null)),
                isAdmin: true));

        Assert.Contains("Exact", ex.Message, StringComparison.OrdinalIgnoreCase);

        var reloaded = await _expenseService.GetEventExpensesAsync(ev.EventId, isAdmin: true);
        Assert.NotNull(reloaded);
        Assert.All(reloaded!, e => Assert.Equal(alice.AttendeeId, e.PayerAttendeeId));
    }

    [Fact]
    public async Task BulkUpdate_AddAttendees_HandlesEqualSharesExactAndPercentCleanly()
    {
        await _initializer.InitializeAsync();

        var alice = await CreateAttendeeAsync("Alice");
        var bob = await CreateAttendeeAsync("Bob");
        var carol = await CreateAttendeeAsync("Carol");
        var ev = await CreateEventAsync(
            "Add Attendees",
            isGuestVisible: true,
            (alice.AttendeeId, true),
            (bob.AttendeeId, true),
            (carol.AttendeeId, false));

        var equalExp = await CreateManualExpenseAsync(
            ev.EventId, alice.AttendeeId, "Equal Exp", "Food", "Expense", "Equal", "USD", 90.00m,
            splits: [new SplitInputDto(alice.AttendeeId, null), new SplitInputDto(bob.AttendeeId, null)]);

        var sharesExp = await CreateManualExpenseAsync(
            ev.EventId, alice.AttendeeId, "Shares Exp", "Food", "Expense", "Shares", "USD", 120.00m,
            splits: [new SplitInputDto(alice.AttendeeId, 2m), new SplitInputDto(bob.AttendeeId, 1m)]);

        var exactExp = await CreateManualExpenseAsync(
            ev.EventId, alice.AttendeeId, "Exact Exp", "Food", "Expense", "Exact", "USD", 100.00m,
            splits: [new SplitInputDto(alice.AttendeeId, 7000m), new SplitInputDto(bob.AttendeeId, 3000m)]);

        var percentExp = await CreateManualExpenseAsync(
            ev.EventId, alice.AttendeeId, "Percent Exp", "Food", "Expense", "Percent", "USD", 100.00m,
            splits: [new SplitInputDto(alice.AttendeeId, 60m), new SplitInputDto(bob.AttendeeId, 40m)]);

        var result = await _expenseService.BulkUpdateExpensesAsync(
            ev.EventId,
            new BulkUpdateExpensesRequest(
                ExpenseIds: [equalExp.ExpenseId, sharesExp.ExpenseId, exactExp.ExpenseId, percentExp.ExpenseId],
                SplitUpdate: new BulkSplitUpdateDto(
                    Action: "AddAttendees",
                    SplitMode: null,
                    Splits: null,
                    AttendeeIds: [carol.AttendeeId])),
            isAdmin: true);

        Assert.NotNull(result);
        Assert.Equal(4, result!.UpdatedCount);
        AssertSplitInvariants(result.Expenses);

        var equalAfter = result.Expenses.Single(e => e.ExpenseId == equalExp.ExpenseId);
        Assert.Equal("Equal", equalAfter.SplitMode);
        Assert.All(equalAfter.Splits, s => Assert.Equal(3000L, s.ShareOriginalMinor));

        var sharesAfter = result.Expenses.Single(e => e.ExpenseId == sharesExp.ExpenseId);
        Assert.Equal("Shares", sharesAfter.SplitMode);
        Assert.Equal(6000L, sharesAfter.Splits.Single(s => s.AttendeeId == alice.AttendeeId).ShareOriginalMinor);
        Assert.Equal(3000L, sharesAfter.Splits.Single(s => s.AttendeeId == bob.AttendeeId).ShareOriginalMinor);
        Assert.Equal(3000L, sharesAfter.Splits.Single(s => s.AttendeeId == carol.AttendeeId).ShareOriginalMinor);

        var exactAfter = result.Expenses.Single(e => e.ExpenseId == exactExp.ExpenseId);
        Assert.Equal("Equal", exactAfter.SplitMode);
        Assert.Equal(3, exactAfter.Splits.Count);

        var percentAfter = result.Expenses.Single(e => e.ExpenseId == percentExp.ExpenseId);
        Assert.Equal("Equal", percentAfter.SplitMode);
        Assert.Equal(3, percentAfter.Splits.Count);
    }

    [Fact]
    public async Task BulkUpdate_RemoveAttendees_RecalculatesValidAndRollsBackOnZeroParticipants()
    {
        await _initializer.InitializeAsync();

        var alice = await CreateAttendeeAsync("Alice");
        var bob = await CreateAttendeeAsync("Bob");
        var carol = await CreateAttendeeAsync("Carol");
        var ev = await CreateEventAsync(
            "Remove Attendees",
            isGuestVisible: true,
            (alice.AttendeeId, true),
            (bob.AttendeeId, true),
            (carol.AttendeeId, true));

        var expA = await CreateManualExpenseAsync(
            ev.EventId, alice.AttendeeId, "Shared Dinner", "Food", "Expense", "Shares", "USD", 120.00m,
            splits:
            [
                new SplitInputDto(alice.AttendeeId, 2m),
                new SplitInputDto(bob.AttendeeId, 1m),
                new SplitInputDto(carol.AttendeeId, 1m)
            ]);

        var expB = await CreateManualExpenseAsync(
            ev.EventId, bob.AttendeeId, "Solo Coffee", "Food", "Expense", "Equal", "USD", 10.00m,
            splits: [new SplitInputDto(bob.AttendeeId, null)]);

        // First: remove Carol from expA -> succeeds, preserves Shares 2:1 on [Alice, Bob]
        var removeCarol = await _expenseService.BulkUpdateExpensesAsync(
            ev.EventId,
            new BulkUpdateExpensesRequest(
                ExpenseIds: [expA.ExpenseId],
                SplitUpdate: new BulkSplitUpdateDto(
                    Action: "RemoveAttendees",
                    SplitMode: null,
                    Splits: null,
                    AttendeeIds: [carol.AttendeeId])),
            isAdmin: true);

        Assert.NotNull(removeCarol);
        var expAAfterCarol = removeCarol!.Expenses.Single();
        Assert.Equal("Shares", expAAfterCarol.SplitMode);
        Assert.Equal(8000L, expAAfterCarol.Splits.Single(s => s.AttendeeId == alice.AttendeeId).ShareOriginalMinor);
        Assert.Equal(4000L, expAAfterCarol.Splits.Single(s => s.AttendeeId == bob.AttendeeId).ShareOriginalMinor);

        // Second: batch [expA, expB] removing Bob -> expB would have 0 participants -> atomic rollback!
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            _expenseService.BulkUpdateExpensesAsync(
                ev.EventId,
                new BulkUpdateExpensesRequest(
                    ExpenseIds: [expA.ExpenseId, expB.ExpenseId],
                    Category: "RollbackTest",
                    SplitUpdate: new BulkSplitUpdateDto(
                        Action: "RemoveAttendees",
                        SplitMode: null,
                        Splits: null,
                        AttendeeIds: [bob.AttendeeId])),
                isAdmin: true));

        Assert.Contains("Solo Coffee", ex.Message, StringComparison.Ordinal);

        // Verify zero partial writes on expA
        var expAReloaded = await _expenseService.GetExpenseByIdAsync(ev.EventId, expA.ExpenseId, isAdmin: true);
        Assert.NotNull(expAReloaded);
        Assert.Equal("Food", expAReloaded!.Category);
        Assert.Equal(2, expAReloaded.Splits.Count);
        Assert.Contains(expAReloaded.Splits, s => s.AttendeeId == bob.AttendeeId);
    }

    [Fact]
    public async Task BulkUpdate_ValidationRejectsEmptyIdsCrossEventIdsAndNoOpMutation()
    {
        await _initializer.InitializeAsync();

        var alice = await CreateAttendeeAsync("Alice");
        var bob = await CreateAttendeeAsync("Bob");
        var ev1 = await CreateEventAsync("Event 1", true, (alice.AttendeeId, true), (bob.AttendeeId, true));
        var ev2 = await CreateEventAsync("Event 2", true, (alice.AttendeeId, true), (bob.AttendeeId, true));

        var e1 = await CreateManualExpenseAsync(
            ev1.EventId, alice.AttendeeId, "E1", "Food", "Expense", "Equal", "USD", 20.00m,
            splits: [new SplitInputDto(alice.AttendeeId, null), new SplitInputDto(bob.AttendeeId, null)]);
        var e2 = await CreateManualExpenseAsync(
            ev2.EventId, alice.AttendeeId, "E2", "Food", "Expense", "Equal", "USD", 30.00m,
            splits: [new SplitInputDto(alice.AttendeeId, null), new SplitInputDto(bob.AttendeeId, null)]);

        // (a) Empty ExpenseIds
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _expenseService.BulkUpdateExpensesAsync(
                ev1.EventId,
                new BulkUpdateExpensesRequest([], Category: "Travel"),
                isAdmin: true));

        // (b) Cross-event ExpenseId
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _expenseService.BulkUpdateExpensesAsync(
                ev1.EventId,
                new BulkUpdateExpensesRequest([e1.ExpenseId, e2.ExpenseId], Category: "Travel"),
                isAdmin: true));

        var e1AfterCrossEvent = await _expenseService.GetExpenseByIdAsync(ev1.EventId, e1.ExpenseId, isAdmin: true);
        Assert.Equal("Food", e1AfterCrossEvent!.Category);

        // (c) No-op mutation
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _expenseService.BulkUpdateExpensesAsync(
                ev1.EventId,
                new BulkUpdateExpensesRequest([e1.ExpenseId]),
                isAdmin: true));

        // (d) Duplicate ExpenseIds deduplicated cleanly
        var dedupResult = await _expenseService.BulkUpdateExpensesAsync(
            ev1.EventId,
            new BulkUpdateExpensesRequest([e1.ExpenseId, e1.ExpenseId], Category: "Travel"),
            isAdmin: true);

        Assert.NotNull(dedupResult);
        Assert.Equal(1, dedupResult!.UpdatedCount);
        Assert.Single(dedupResult.Expenses);
        Assert.Equal("Travel", dedupResult.Expenses[0].Category);
    }

    [Fact]
    public async Task BulkUpdate_CsvProvenanceImmutable_GuestPrivacyStripped_HiddenEventReturnsNull()
    {
        await _initializer.InitializeAsync();

        var alice = await CreateAttendeeAsync("Alice");
        var bob = await CreateAttendeeAsync("Bob");
        var visibleEv = await CreateEventAsync("Visible Trip", true, (alice.AttendeeId, true), (bob.AttendeeId, true));
        var hiddenEv = await CreateEventAsync("Hidden Trip", false, (alice.AttendeeId, true), (bob.AttendeeId, true));

        long csvId = await SeedCsvExpenseAsync(
            visibleEv.EventId,
            alice.AttendeeId,
            "Uber",
            4250L,
            "Chase",
            "Chase Sapphire Reserve",
            "UBER   *TRIP 998811",
            "hash_uber_998811",
            "batch_001",
            alice.AttendeeId,
            bob.AttendeeId);

        long hiddenExpId = await SeedCsvExpenseAsync(
            hiddenEv.EventId,
            alice.AttendeeId,
            "Secret Flight",
            50000L,
            "Amex",
            "Amex Platinum",
            "DELTA AIR",
            "hash_delta_1",
            "batch_002",
            alice.AttendeeId,
            bob.AttendeeId);

        // Guest updates category & notes on visible event
        var guestResult = await _expenseService.BulkUpdateExpensesAsync(
            visibleEv.EventId,
            new BulkUpdateExpensesRequest(
                ExpenseIds: [csvId],
                Category: "Transit",
                NotesMode: "Replace",
                Notes: "Airport ride"),
            isAdmin: false);

        Assert.NotNull(guestResult);
        var guestDto = guestResult!.Expenses.Single();
        Assert.Null(guestDto.SourceType);
        Assert.Null(guestDto.SourceInstitution);
        Assert.Null(guestDto.SourceAccountLabel);
        Assert.Null(guestDto.RawDescription);
        Assert.Null(guestDto.DedupHash);
        Assert.Null(guestDto.UploadBatchId);

        string json = JsonSerializer.Serialize(guestResult);
        Assert.DoesNotContain("Chase", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sourceInstitution", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sourceAccountLabel", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rawDescription", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("dedupHash", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("uploadBatchId", json, StringComparison.OrdinalIgnoreCase);

        // Admin still sees intact CSV provenance
        var adminView = await _expenseService.GetExpenseByIdAsync(visibleEv.EventId, csvId, isAdmin: true);
        Assert.NotNull(adminView);
        Assert.Equal("CsvImport", adminView!.SourceType);
        Assert.Equal("Chase", adminView.SourceInstitution);
        Assert.Equal("Chase Sapphire Reserve", adminView.SourceAccountLabel);
        Assert.Equal("UBER   *TRIP 998811", adminView.RawDescription);
        Assert.Equal("hash_uber_998811", adminView.DedupHash);
        Assert.Equal("batch_001", adminView.UploadBatchId);

        // Guest on hidden event returns null
        var hiddenGuestResult = await _expenseService.BulkUpdateExpensesAsync(
            hiddenEv.EventId,
            new BulkUpdateExpensesRequest([hiddenExpId], Category: "Flights"),
            isAdmin: false);

        Assert.Null(hiddenGuestResult);
    }

    [Fact]
    public async Task BulkDelete_DeletesAtomically_WritesEventAndGlobalTombstones_IgnoresManualRows()
    {
        await _initializer.InitializeAsync();

        var alice = await CreateAttendeeAsync("Alice");
        var bob = await CreateAttendeeAsync("Bob");
        var ev1 = await CreateEventAsync("Delete Event 1", true, (alice.AttendeeId, true), (bob.AttendeeId, true));
        var ev2 = await CreateEventAsync("Delete Event 2", true, (alice.AttendeeId, true), (bob.AttendeeId, true));

        long csv1 = await SeedCsvExpenseAsync(
            ev1.EventId, alice.AttendeeId, "Coffee", 550L, "Chase", "Chase Freedom", "STARBUCKS", "hash_csv_1", "b1",
            alice.AttendeeId, bob.AttendeeId);
        long csv2 = await SeedCsvExpenseAsync(
            ev1.EventId, alice.AttendeeId, "Lunch", 2200L, "Amex", "Amex Gold", "CHIPOTLE", "hash_csv_2", "b1",
            alice.AttendeeId, bob.AttendeeId);
        var manual = await CreateManualExpenseAsync(
            ev1.EventId, alice.AttendeeId, "Cash Tip", "General", "Expense", "Equal", "USD", 10.00m,
            splits: [new SplitInputDto(alice.AttendeeId, null), new SplitInputDto(bob.AttendeeId, null)]);
        var otherEventExp = await CreateManualExpenseAsync(
            ev2.EventId, alice.AttendeeId, "Other Event", "General", "Expense", "Equal", "USD", 15.00m,
            splits: [new SplitInputDto(alice.AttendeeId, null), new SplitInputDto(bob.AttendeeId, null)]);

        // Invalid tombstoneScope throws and deletes nothing
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _expenseService.BulkDeleteExpensesAsync(
                ev1.EventId,
                new BulkDeleteExpensesRequest([csv1], TombstoneScope: "invalid")));

        // Cross-event ID throws and deletes nothing
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _expenseService.BulkDeleteExpensesAsync(
                ev1.EventId,
                new BulkDeleteExpensesRequest([csv1, otherEventExp.ExpenseId], TombstoneScope: "event")));

        Assert.NotNull(await _expenseService.GetExpenseByIdAsync(ev1.EventId, csv1, isAdmin: true));

        // Delete [csv1, manual] with TombstoneScope = "event"
        var eventDel = await _expenseService.BulkDeleteExpensesAsync(
            ev1.EventId,
            new BulkDeleteExpensesRequest([csv1, manual.ExpenseId], TombstoneScope: "event"));

        Assert.NotNull(eventDel);
        Assert.Equal(2, eventDel!.DeletedCount);
        Assert.Equal(1, eventDel.TombstonedCount);

        // Delete [csv2] with TombstoneScope = "global"
        var globalDel = await _expenseService.BulkDeleteExpensesAsync(
            ev1.EventId,
            new BulkDeleteExpensesRequest([csv2], TombstoneScope: "global"));

        Assert.NotNull(globalDel);
        Assert.Equal(1, globalDel!.DeletedCount);
        Assert.Equal(1, globalDel.TombstonedCount);

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync();
        long remainingInEv1 = await conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM Expenses WHERE EventId = @EventId;",
            new { ev1.EventId });
        Assert.Equal(0L, remainingInEv1);

        long? ev1TombstoneEventId = await conn.ExecuteScalarAsync<long?>(
            "SELECT EventId FROM DeletedTransactionHashes WHERE DedupHash = 'hash_csv_1';");
        Assert.Equal(ev1.EventId, ev1TombstoneEventId);

        long globalCount = await conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM DeletedTransactionHashes WHERE DedupHash = 'hash_csv_2' AND EventId IS NULL;");
        Assert.Equal(1L, globalCount);

        // Non-existent event returns null
        var missingEventDel = await _expenseService.BulkDeleteExpensesAsync(
            999999L,
            new BulkDeleteExpensesRequest([otherEventExp.ExpenseId], TombstoneScope: "none"));
        Assert.Null(missingEventDel);
    }

    private async Task<AttendeeDto> CreateAttendeeAsync(string name)
        => await _attendeeService.CreateAsync(new CreateAttendeeRequest(name, null, null, null, null));

    private async Task<EventDetailDto> CreateEventAsync(
        string name,
        bool isGuestVisible,
        params (long AttendeeId, bool IsDefault)[] attendees)
    {
        return await _eventService.CreateEventAsync(new CreateEventRequest(
            Name: name,
            Description: null,
            StartDate: "2026-08-01",
            EndDate: "2026-08-05",
            DefaultCurrencyCode: "USD",
            DefaultExchangeRateToUsd: null,
            IsGuestVisible: isGuestVisible,
            InitialAttendees: attendees
                .Select(a => new AddEventAttendeeRequest(a.AttendeeId, null, null, null, a.IsDefault))
                .ToList()));
    }

    private async Task<ExpenseResponseDto> CreateManualExpenseAsync(
        long eventId,
        long payerAttendeeId,
        string title,
        string category,
        string expenseType,
        string splitMode,
        string currencyCode,
        decimal amountMajor,
        decimal? exchangeRateToUsd = null,
        string? notes = null,
        IReadOnlyList<SplitInputDto>? splits = null)
    {
        var created = await _expenseService.CreateManualExpenseAsync(
            eventId,
            new CreateExpenseRequest(
                PayerAttendeeId: payerAttendeeId,
                ExpenseDate: "2026-08-01",
                Title: title,
                Category: category,
                ExpenseType: expenseType,
                SplitMode: splitMode,
                OriginalCurrencyCode: currencyCode,
                OriginalAmountMajor: amountMajor,
                ExchangeRateToUsd: exchangeRateToUsd,
                Notes: notes,
                Splits: splits ?? []),
            isAdmin: true);

        Assert.NotNull(created);
        return created!;
    }

    private async Task<long> SeedCsvExpenseAsync(
        long eventId,
        long payerAttendeeId,
        string title,
        long signedAmountCents,
        string institution,
        string accountLabel,
        string rawDescription,
        string dedupHash,
        string uploadBatchId,
        params long[] splitAttendeeIds)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync();
        long expenseId = await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO Expenses (
                EventId, PayerAttendeeId, ExpenseDate, Title, Category, ExpenseType, SplitMode,
                OriginalCurrencyCode, SignedOriginalAmountMinor, ExchangeRateToUsd, RateSource,
                SignedBaseUsdCents, Notes, SourceType, SourceInstitution, SourceAccountLabel,
                RawDescription, DedupHash, UploadBatchId
            ) VALUES (
                @EventId, @PayerAttendeeId, '2026-08-01', @Title, 'Food', 'Expense', 'Equal',
                'USD', @SignedAmount, 1.0, 'BaseUsd',
                @SignedAmount, NULL, 'CsvImport', @Institution, @AccountLabel,
                @RawDescription, @DedupHash, @UploadBatchId
            );
            SELECT last_insert_rowid();
            """,
            new
            {
                EventId = eventId,
                PayerAttendeeId = payerAttendeeId,
                Title = title,
                SignedAmount = signedAmountCents,
                Institution = institution,
                AccountLabel = accountLabel,
                RawDescription = rawDescription,
                DedupHash = dedupHash,
                UploadBatchId = uploadBatchId
            });

        var calculated = _splitCalculator.CalculateDualCurrencySplits(
            "Equal",
            signedAmountCents,
            signedAmountCents,
            splitAttendeeIds.Select(id => new SplitInputDto(id, null)).ToList());

        foreach (var split in calculated)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO ExpenseSplits (ExpenseId, AttendeeId, ShareOriginalMinor, ShareBaseUsdCents, SplitInputValue)
                VALUES (@ExpenseId, @AttendeeId, @ShareOriginalMinor, @ShareBaseUsdCents, @SplitInputValue);
                """,
                new
                {
                    ExpenseId = expenseId,
                    split.AttendeeId,
                    split.ShareOriginalMinor,
                    split.ShareBaseUsdCents,
                    split.SplitInputValue
                });
        }

        return expenseId;
    }

    private static void AssertSplitInvariants(IReadOnlyList<ExpenseResponseDto> expenses)
    {
        foreach (var exp in expenses)
        {
            Assert.Equal(exp.SignedOriginalAmountMinor, exp.Splits.Sum(s => s.ShareOriginalMinor));
            if (exp.SignedBaseUsdCents.HasValue)
            {
                Assert.All(exp.Splits, s => Assert.NotNull(s.ShareBaseUsdCents));
                Assert.Equal(exp.SignedBaseUsdCents.Value, exp.Splits.Sum(s => s.ShareBaseUsdCents!.Value));
            }
            else
            {
                Assert.All(exp.Splits, s => Assert.Null(s.ShareBaseUsdCents));
            }
        }
    }

    public void Dispose()
    {
        _backupService.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_testRootDir))
        {
            try
            {
                Directory.Delete(_testRootDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup of temp SQLite directory
            }
        }
    }
}
