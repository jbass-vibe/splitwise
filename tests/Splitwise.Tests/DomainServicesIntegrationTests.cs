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

public sealed class DomainServicesIntegrationTests : IDisposable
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

    public DomainServicesIntegrationTests()
    {
        _testRootDir = Path.Combine(AppContext.BaseDirectory, "test_runs", Guid.NewGuid().ToString("N"));
        string dbPath = Path.Combine(_testRootDir, "splitwise_cp06.db");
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
    public async Task DefaultParticipantToggle_AffectsOnlyNewExpenses_NeverExistingOnes()
    {
        await _initializer.InitializeAsync();

        var alice = await _attendeeService.CreateAsync(new CreateAttendeeRequest("Alice", null, null, null, null));
        var bob = await _attendeeService.CreateAsync(new CreateAttendeeRequest("Bob", null, null, null, null));
        var carol = await _attendeeService.CreateAsync(new CreateAttendeeRequest("Carol", null, null, null, null));

        var ev = await _eventService.CreateEventAsync(new CreateEventRequest(
            Name: "Tahoe Weekend",
            Description: null,
            StartDate: "2026-07-10",
            EndDate: "2026-07-12",
            DefaultCurrencyCode: "USD",
            DefaultExchangeRateToUsd: null,
            IsGuestVisible: true,
            InitialAttendees:
            [
                new AddEventAttendeeRequest(alice.AttendeeId, null, null, null, IsDefaultParticipant: true),
                new AddEventAttendeeRequest(bob.AttendeeId, null, null, null, IsDefaultParticipant: true)
            ]));

        // Expense 1 omits Splits -> auto-populates Alice & Bob
        var expense1 = await _expenseService.CreateManualExpenseAsync(
            ev.EventId,
            new CreateExpenseRequest(
                PayerAttendeeId: alice.AttendeeId,
                ExpenseDate: "2026-07-10",
                Title: "Cabin Deposit",
                Category: "Lodging",
                ExpenseType: "Expense",
                SplitMode: "Equal",
                OriginalCurrencyCode: "USD",
                OriginalAmountMajor: 100.00m,
                ExchangeRateToUsd: null,
                Notes: null,
                Splits: []),
            isAdmin: true);

        Assert.NotNull(expense1);
        Assert.Equal([alice.AttendeeId, bob.AttendeeId], expense1!.Splits.Select(s => s.AttendeeId).ToArray());

        // Add Carol as default participant and toggle Bob off as default participant
        await _eventService.AddAttendeeToEventAsync(
            ev.EventId,
            new AddEventAttendeeRequest(carol.AttendeeId, null, null, null, IsDefaultParticipant: true),
            isAdmin: true);
        var updatedBob = await _eventService.UpdateEventAttendeeDefaultAsync(
            ev.EventId,
            bob.AttendeeId,
            isDefaultParticipant: false,
            isAdmin: true);

        Assert.NotNull(updatedBob);
        Assert.False(updatedBob!.IsDefaultParticipant);

        // Verify Expense 1 is completely unchanged
        var reloadedExpense1 = await _expenseService.GetExpenseByIdAsync(ev.EventId, expense1.ExpenseId, isAdmin: true);
        Assert.NotNull(reloadedExpense1);
        Assert.Equal([alice.AttendeeId, bob.AttendeeId], reloadedExpense1!.Splits.Select(s => s.AttendeeId).ToArray());

        // Expense 2 omits Splits -> auto-populates Alice & Carol only
        var expense2 = await _expenseService.CreateManualExpenseAsync(
            ev.EventId,
            new CreateExpenseRequest(
                PayerAttendeeId: alice.AttendeeId,
                ExpenseDate: "2026-07-11",
                Title: "Groceries",
                Category: "Food",
                ExpenseType: "Expense",
                SplitMode: "Equal",
                OriginalCurrencyCode: "USD",
                OriginalAmountMajor: 60.00m,
                ExchangeRateToUsd: null,
                Notes: null,
                Splits: []),
            isAdmin: true);

        Assert.NotNull(expense2);
        Assert.Equal([alice.AttendeeId, carol.AttendeeId], expense2!.Splits.Select(s => s.AttendeeId).ToArray());
    }

    [Fact]
    public async Task EditingCsvImportedExpense_PreservesProvenanceFieldsIntact()
    {
        await _initializer.InitializeAsync();

        var alice = await _attendeeService.CreateAsync(new CreateAttendeeRequest("Alice", null, null, null, null));
        var bob = await _attendeeService.CreateAsync(new CreateAttendeeRequest("Bob", null, null, null, null));

        var ev = await _eventService.CreateEventAsync(new CreateEventRequest(
            Name: "NYC Trip",
            Description: null,
            StartDate: "2026-08-01",
            EndDate: "2026-08-03",
            DefaultCurrencyCode: "USD",
            DefaultExchangeRateToUsd: null,
            IsGuestVisible: true,
            InitialAttendees:
            [
                new AddEventAttendeeRequest(alice.AttendeeId, null, null, null, IsDefaultParticipant: true),
                new AddEventAttendeeRequest(bob.AttendeeId, null, null, null, IsDefaultParticipant: true)
            ]));

        long csvExpenseId;
        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync())
        {
            csvExpenseId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO Expenses (
                    EventId, PayerAttendeeId, ExpenseDate, Title, Category, ExpenseType, SplitMode,
                    OriginalCurrencyCode, SignedOriginalAmountMinor, ExchangeRateToUsd, RateSource,
                    SignedBaseUsdCents, Notes, SourceType, SourceInstitution, SourceAccountLabel,
                    RawDescription, DedupHash, UploadBatchId
                ) VALUES (
                    @EventId, @PayerAttendeeId, '2026-08-01', 'Uber', 'Transport', 'Expense', 'Equal',
                    'USD', 4250, 1.0, 'BaseUsd',
                    4250, NULL, 'CsvImport', 'Chase', 'Chase Sapphire Reserve',
                    'UBER   *TRIP 998811', 'hash_uber_998811', 'batch_001'
                );
                SELECT last_insert_rowid();
                """,
                new { ev.EventId, PayerAttendeeId = alice.AttendeeId });

            await conn.ExecuteAsync(
                """
                INSERT INTO ExpenseSplits (ExpenseId, AttendeeId, ShareOriginalMinor, ShareBaseUsdCents)
                VALUES (@ExpenseId, @AliceId, 2125, 2125), (@ExpenseId, @BobId, 2125, 2125);
                """,
                new { ExpenseId = csvExpenseId, AliceId = alice.AttendeeId, BobId = bob.AttendeeId });
        }

        // Guest edits title, amount, and payer
        var edited = await _expenseService.UpdateExpenseAsync(
            ev.EventId,
            csvExpenseId,
            new UpdateExpenseRequest(
                PayerAttendeeId: bob.AttendeeId,
                ExpenseDate: "2026-08-01",
                Title: "Airport Uber Ride",
                Category: "Transit",
                ExpenseType: "Expense",
                SplitMode: "Equal",
                OriginalCurrencyCode: "USD",
                OriginalAmountMajor: 50.00m,
                ExchangeRateToUsd: null,
                Notes: "Split evenly",
                Splits:
                [
                    new SplitInputDto(alice.AttendeeId, null),
                    new SplitInputDto(bob.AttendeeId, null)
                ]),
            isAdmin: false);

        Assert.NotNull(edited);
        Assert.Equal("Airport Uber Ride", edited!.Title);
        Assert.Equal(5000L, edited.SignedOriginalAmountMinor);
        Assert.Equal(bob.AttendeeId, edited.PayerAttendeeId);
        // Guest response must still strip provenance
        Assert.Null(edited.SourceType);
        Assert.Null(edited.SourceInstitution);
        Assert.Null(edited.SourceAccountLabel);
        Assert.Null(edited.RawDescription);
        Assert.Null(edited.DedupHash);
        Assert.Null(edited.UploadBatchId);

        // Admin view confirms all CSV provenance fields remained intact
        var adminView = await _expenseService.GetExpenseByIdAsync(ev.EventId, csvExpenseId, isAdmin: true);
        Assert.NotNull(adminView);
        Assert.Equal("CsvImport", adminView!.SourceType);
        Assert.Equal("Chase", adminView.SourceInstitution);
        Assert.Equal("Chase Sapphire Reserve", adminView.SourceAccountLabel);
        Assert.Equal("UBER   *TRIP 998811", adminView.RawDescription);
        Assert.Equal("hash_uber_998811", adminView.DedupHash);
        Assert.Equal("batch_001", adminView.UploadBatchId);
    }

    [Fact]
    public async Task GetEventExpensesAsync_StripsCsvAndAccountFieldsForGuest_ReturnsThemForAdmin()
    {
        await _initializer.InitializeAsync();

        var alice = await _attendeeService.CreateAsync(new CreateAttendeeRequest("Alice", null, null, null, null));
        var ev = await _eventService.CreateEventAsync(new CreateEventRequest(
            Name: "London Trip",
            Description: null,
            StartDate: "2026-09-01",
            EndDate: "2026-09-05",
            DefaultCurrencyCode: "GBP",
            DefaultExchangeRateToUsd: 1.25m,
            IsGuestVisible: true,
            InitialAttendees:
            [
                new AddEventAttendeeRequest(alice.AttendeeId, null, null, null, IsDefaultParticipant: true)
            ]));

        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync())
        {
            long expId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO Expenses (
                    EventId, PayerAttendeeId, ExpenseDate, Title, Category, ExpenseType, SplitMode,
                    OriginalCurrencyCode, SignedOriginalAmountMinor, ExchangeRateToUsd, RateSource,
                    SignedBaseUsdCents, SourceType, SourceInstitution, SourceAccountLabel,
                    RawDescription, DedupHash, UploadBatchId
                ) VALUES (
                    @EventId, @PayerAttendeeId, '2026-09-02', 'Heathrow Express', 'Transit', 'Expense', 'Equal',
                    'GBP', 2500, 1.25, 'CsvExact',
                    3125, 'CsvImport', 'Amex', 'Amex Platinum',
                    'HEATHROW EXPRESS ONLINE', 'hash_hex_01', 'batch_london'
                );
                SELECT last_insert_rowid();
                """,
                new { ev.EventId, PayerAttendeeId = alice.AttendeeId });

            await conn.ExecuteAsync(
                """
                INSERT INTO ExpenseSplits (ExpenseId, AttendeeId, ShareOriginalMinor, ShareBaseUsdCents)
                VALUES (@ExpenseId, @AliceId, 2500, 3125);
                """,
                new { ExpenseId = expId, AliceId = alice.AttendeeId });
        }

        IReadOnlyList<ExpenseResponseDto>? guestExpenses = await _expenseService.GetEventExpensesAsync(ev.EventId, isAdmin: false);
        Assert.NotNull(guestExpenses);
        Assert.Single(guestExpenses!);

        ExpenseResponseDto guestRow = guestExpenses[0];
        Assert.Null(guestRow.SourceType);
        Assert.Null(guestRow.SourceInstitution);
        Assert.Null(guestRow.SourceAccountLabel);
        Assert.Null(guestRow.RawDescription);
        Assert.Null(guestRow.DedupHash);
        Assert.Null(guestRow.UploadBatchId);

        string guestJson = JsonSerializer.Serialize(guestExpenses);
        Assert.DoesNotContain("SourceType", guestJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SourceInstitution", guestJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SourceAccountLabel", guestJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("RawDescription", guestJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DedupHash", guestJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UploadBatchId", guestJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Amex Platinum", guestJson, StringComparison.OrdinalIgnoreCase);

        IReadOnlyList<ExpenseResponseDto>? adminExpenses = await _expenseService.GetEventExpensesAsync(ev.EventId, isAdmin: true);
        Assert.NotNull(adminExpenses);
        Assert.Single(adminExpenses!);

        ExpenseResponseDto adminRow = adminExpenses[0];
        Assert.Equal("CsvImport", adminRow.SourceType);
        Assert.Equal("Amex", adminRow.SourceInstitution);
        Assert.Equal("Amex Platinum", adminRow.SourceAccountLabel);
        Assert.Equal("HEATHROW EXPRESS ONLINE", adminRow.RawDescription);
        Assert.Equal("hash_hex_01", adminRow.DedupHash);
        Assert.Equal("batch_london", adminRow.UploadBatchId);
    }

    [Fact]
    public async Task GuestQueriesAgainstHiddenEvent_ReturnNullOrEmpty()
    {
        await _initializer.InitializeAsync();

        var alice = await _attendeeService.CreateAsync(new CreateAttendeeRequest("Alice", null, null, null, null));

        var hiddenEvent = await _eventService.CreateEventAsync(new CreateEventRequest(
            Name: "Private Admin Event",
            Description: null,
            StartDate: null,
            EndDate: null,
            DefaultCurrencyCode: "USD",
            DefaultExchangeRateToUsd: null,
            IsGuestVisible: false,
            InitialAttendees:
            [
                new AddEventAttendeeRequest(alice.AttendeeId, null, null, null, IsDefaultParticipant: true)
            ]));

        var visibleEvent = await _eventService.CreateEventAsync(new CreateEventRequest(
            Name: "Shared Trip",
            Description: null,
            StartDate: null,
            EndDate: null,
            DefaultCurrencyCode: "USD",
            DefaultExchangeRateToUsd: null,
            IsGuestVisible: true,
            InitialAttendees: null));

        var adminExpense = await _expenseService.CreateManualExpenseAsync(
            hiddenEvent.EventId,
            new CreateExpenseRequest(
                alice.AttendeeId,
                "2026-10-01",
                "Secret Expense",
                "General",
                "Expense",
                "Equal",
                "USD",
                20.00m,
                null,
                null,
                []),
            isAdmin: true);
        Assert.NotNull(adminExpense);

        var guestList = await _eventService.GetEventsAsync(isAdmin: false);
        Assert.Single(guestList);
        Assert.Equal(visibleEvent.EventId, guestList[0].EventId);

        var adminList = await _eventService.GetEventsAsync(isAdmin: true);
        Assert.Equal(2, adminList.Count);

        Assert.Null(await _eventService.GetEventDetailAsync(hiddenEvent.EventId, isAdmin: false));
        Assert.Null(await _eventService.AddAttendeeToEventAsync(
            hiddenEvent.EventId,
            new AddEventAttendeeRequest(null, "Bob", null, null),
            isAdmin: false));
        Assert.Null(await _eventService.UpdateEventAttendeeDefaultAsync(
            hiddenEvent.EventId,
            alice.AttendeeId,
            isDefaultParticipant: false,
            isAdmin: false));
        Assert.Null(await _expenseService.GetEventExpensesAsync(hiddenEvent.EventId, isAdmin: false));
        Assert.Null(await _expenseService.GetExpenseByIdAsync(hiddenEvent.EventId, adminExpense!.ExpenseId, isAdmin: false));
        Assert.Null(await _expenseService.CreateManualExpenseAsync(
            hiddenEvent.EventId,
            new CreateExpenseRequest(
                alice.AttendeeId,
                "2026-10-02",
                "Attempt",
                "General",
                "Expense",
                "Equal",
                "USD",
                10.00m,
                null,
                null,
                [new SplitInputDto(alice.AttendeeId, null)]),
            isAdmin: false));
        Assert.Null(await _expenseService.UpdateExpenseAsync(
            hiddenEvent.EventId,
            adminExpense.ExpenseId,
            new UpdateExpenseRequest(
                alice.AttendeeId,
                "2026-10-02",
                "Attempt Edit",
                "General",
                "Expense",
                "Equal",
                "USD",
                10.00m,
                null,
                null,
                [new SplitInputDto(alice.AttendeeId, null)]),
            isAdmin: false));
    }

    [Fact]
    public async Task AttendeeSafeDelete_AndArchiveVisibility_EnforcedProperly()
    {
        await _initializer.InitializeAsync();

        var referenced = await _attendeeService.CreateAsync(new CreateAttendeeRequest("Referenced", null, null, null, null));
        var unreferenced = await _attendeeService.CreateAsync(new CreateAttendeeRequest("Unreferenced", null, null, null, null));

        await _eventService.CreateEventAsync(new CreateEventRequest(
            Name: "Test Event",
            Description: null,
            StartDate: null,
            EndDate: null,
            DefaultCurrencyCode: "USD",
            DefaultExchangeRateToUsd: null,
            IsGuestVisible: true,
            InitialAttendees:
            [
                new AddEventAttendeeRequest(referenced.AttendeeId, null, null, null, IsDefaultParticipant: true)
            ]));

        await Assert.ThrowsAsync<InvalidOperationException>(() => _attendeeService.DeleteAsync(referenced.AttendeeId));

        await _attendeeService.SetArchivedAsync(referenced.AttendeeId, isArchived: true);
        var guestAttendees = await _attendeeService.GetAllAsync(includeArchived: true, isAdmin: false);
        Assert.Single(guestAttendees);
        Assert.Equal(unreferenced.AttendeeId, guestAttendees[0].AttendeeId);

        var adminAttendees = await _attendeeService.GetAllAsync(includeArchived: true, isAdmin: true);
        Assert.Equal(2, adminAttendees.Count);

        Assert.True(await _attendeeService.DeleteAsync(unreferenced.AttendeeId));
        Assert.False(await _attendeeService.DeleteAsync(unreferenced.AttendeeId));
    }

    [Fact]
    public async Task EventDelete_CreatesPreDeleteBackup_AndTombstoneDeleteRecordsHash()
    {
        await _initializer.InitializeAsync();

        var alice = await _attendeeService.CreateAsync(new CreateAttendeeRequest("Alice", null, null, null, null));
        var ev = await _eventService.CreateEventAsync(new CreateEventRequest(
            Name: "Backup Test Event",
            Description: null,
            StartDate: null,
            EndDate: null,
            DefaultCurrencyCode: "USD",
            DefaultExchangeRateToUsd: null,
            IsGuestVisible: true,
            InitialAttendees:
            [
                new AddEventAttendeeRequest(alice.AttendeeId, null, null, null, IsDefaultParticipant: true)
            ]));

        long csvExpenseId;
        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync())
        {
            csvExpenseId = await conn.ExecuteScalarAsync<long>(
                """
                INSERT INTO Expenses (
                    EventId, PayerAttendeeId, ExpenseDate, Title, Category, ExpenseType, SplitMode,
                    OriginalCurrencyCode, SignedOriginalAmountMinor, ExchangeRateToUsd, RateSource,
                    SignedBaseUsdCents, SourceType, SourceInstitution, SourceAccountLabel,
                    RawDescription, DedupHash, UploadBatchId
                ) VALUES (
                    @EventId, @PayerAttendeeId, '2026-11-01', 'Flight', 'Travel', 'Expense', 'Equal',
                    'USD', 30000, 1.0, 'BaseUsd',
                    30000, 'CsvImport', 'Citibank', 'Citi Double Cash',
                    'DELTA AIR 001', 'hash_delta_001', 'batch_citi'
                );
                SELECT last_insert_rowid();
                """,
                new { ev.EventId, PayerAttendeeId = alice.AttendeeId });

            await conn.ExecuteAsync(
                "INSERT INTO ExpenseSplits (ExpenseId, AttendeeId, ShareOriginalMinor, ShareBaseUsdCents) VALUES (@ExpenseId, @AliceId, 30000, 30000);",
                new { ExpenseId = csvExpenseId, AliceId = alice.AttendeeId });
        }

        // Admin delete with global tombstone
        bool deletedExpense = await _expenseService.DeleteExpenseAsync(ev.EventId, csvExpenseId, tombstoneScope: "global");
        Assert.True(deletedExpense);

        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync())
        {
            long tombstoneCount = await conn.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM DeletedTransactionHashes WHERE DedupHash = 'hash_delta_001' AND EventId IS NULL;");
            Assert.Equal(1L, tombstoneCount);
        }

        // Event delete triggers pre-delete SQLite backup
        Assert.Empty(_backupService.ListBackups());
        bool deletedEvent = await _eventService.DeleteEventAsync(ev.EventId);
        Assert.True(deletedEvent);

        var backups = _backupService.ListBackups();
        Assert.Single(backups);
        Assert.Contains($"pre_delete_event_{ev.EventId}", backups[0].FileName, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        _backupService.Dispose();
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
