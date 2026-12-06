using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Splitwise.Web.Data;
using Splitwise.Web.Models;
using Splitwise.Web.Services;
using Xunit;

namespace Splitwise.Tests;

public sealed class CsvStagingIntegrationTests : IDisposable
{
    private readonly string _testRootDir;
    private readonly string _backupDir;
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly DatabaseInitializer _initializer;
    private readonly SplitCalculatorService _splitCalculator;
    private readonly CurrencyService _currencyService;
    private readonly CsvParserService _csvParser;
    private readonly BackupService _backupService;
    private readonly CsvStagingService _stagingService;

    public CsvStagingIntegrationTests()
    {
        _testRootDir = Path.Combine(AppContext.BaseDirectory, "test_runs", Guid.NewGuid().ToString("N"));
        string dbPath = Path.Combine(_testRootDir, "splitwise_cp07.db");
        _backupDir = Path.Combine(_testRootDir, "Backups");

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Splitwise:DatabasePath"] = dbPath,
                ["Splitwise:BackupDirectoryPath"] = _backupDir,
                ["Splitwise:BackupAutoMode"] = "MajorOnly",
                ["Splitwise:BackupMinIntervalMinutes"] = "0",
                ["Splitwise:MaxRetainedBackups"] = "5"
            })
            .Build();

        _connectionFactory = new SqliteConnectionFactory(configuration);
        _initializer = new DatabaseInitializer(
            _connectionFactory,
            configuration,
            NullLogger<DatabaseInitializer>.Instance);

        _splitCalculator = new SplitCalculatorService();
        _currencyService = new CurrencyService(_connectionFactory, _splitCalculator);
        _csvParser = new CsvParserService();
        _backupService = new BackupService(_connectionFactory, configuration, NullLogger<BackupService>.Instance);
        _stagingService = new CsvStagingService(
            _connectionFactory,
            _csvParser,
            _splitCalculator,
            _currencyService,
            _backupService,
            NullLogger<CsvStagingService>.Instance);
    }

    [Fact]
    public async Task ImportAccounts_CreateListDelete_WorksAndRejectsDuplicates()
    {
        await _initializer.InitializeAsync();
        long aliceId = await InsertAttendeeAsync("Alice");

        var created = await _stagingService.CreateImportAccountAsync(
            new CreateImportAccountRequest("Chase Sapphire Reserve", "Chase", aliceId));

        Assert.True(created.ImportAccountId > 0);
        Assert.Equal("Chase Sapphire Reserve", created.AccountLabel);
        Assert.Equal("Chase", created.Institution);
        Assert.Equal(aliceId, created.DefaultPayerAttendeeId);
        Assert.Equal("Alice", created.DefaultPayerName);

        var accounts = await _stagingService.GetImportAccountsAsync();
        Assert.Single(accounts);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _stagingService.CreateImportAccountAsync(
                new CreateImportAccountRequest("chase sapphire reserve", "Chase", aliceId)));

        bool deleted = await _stagingService.DeleteImportAccountAsync(created.ImportAccountId);
        Assert.True(deleted);
        Assert.Empty(await _stagingService.GetImportAccountsAsync());
    }

    [Fact]
    public async Task StageFilesForEvent_MixedChaseAmexCiti_ExcludesPayoffsFlagsOutsideDatesAndPersistsSession()
    {
        await _initializer.InitializeAsync();
        long aliceId = await InsertAttendeeAsync("Alice");
        long bobId = await InsertAttendeeAsync("Bob");
        long charlieId = await InsertAttendeeAsync("Charlie");

        // Event dates: 2026-04-12 to 2026-04-17 (with +/- 2 day buffer: 2026-04-10 to 2026-04-19)
        long eventId = await InsertEventAsync("Tokyo Trip", "2026-04-12", "2026-04-17");
        await AddEventAttendeeAsync(eventId, aliceId, isDefaultParticipant: true);
        await AddEventAttendeeAsync(eventId, bobId, isDefaultParticipant: true);
        await AddEventAttendeeAsync(eventId, charlieId, isDefaultParticipant: false);

        string chaseCsv = """
            Transaction Date,Post Date,Description,Category,Type,Amount,Memo
            04/12/2026,04/13/2026,DELTA AIR LINES *99421,Travel,Sale,-540.00,Roundtrip Flight
            04/18/2026,04/18/2026,PAYMENT THANK YOU - WEB,,Payment,850.00,
            04/20/2026,04/21/2026,WHOLE FOODS MKT #1045,Groceries,Sale,-64.25,Personal groceries after trip
            """;

        string amexCsv = """
            Date,Description,Card Member,Account #,Amount,Extended Details,Category,Foreign Spend Amount
            04/14/2026,JR EAST TICKET TOKYO,ALICE,-11005,95.00,Shinkansen reserved seats,Travel,14250 JPY
            04/18/2026,ONLINE PAYMENT - THANK YOU,ALICE,-11005,-500.00,Payment received,Payment,
            """;

        string citiCsv = """
            Status,Date,Description,Debit,Credit
            Cleared,04/15/2026,LYFT *RIDE 9912,27.35,
            Cleared,04/18/2026,CITI AUTOPAY PAYMENT THANK YOU,,325.00
            Cleared,04/22/2026,PG&E UTILITY BILL,112.40,
            """;

        var session = await _stagingService.StageFilesForEventAsync(
            eventId,
            institution: "Auto",
            accountLabel: "Mixed Cards",
            defaultPayerAttendeeId: aliceId,
            files:
            [
                new CsvUploadFile("chase.csv", chaseCsv),
                new CsvUploadFile("amex.csv", amexCsv),
                new CsvUploadFile("citi.csv", citiCsv)
            ]);

        Assert.Equal(8, session.Candidates.Count);
        Assert.Equal(3, session.FileNames.Count);

        // CreditCardPayoff rows are excluded by default
        var payoffs = session.Candidates
            .Where(c => c.Classification == CsvClassifications.CreditCardPayoff)
            .ToList();
        Assert.Equal(3, payoffs.Count);
        Assert.All(payoffs, p => Assert.False(p.IsIncludedByDefault));

        // Non-payoff rows are included by default and pre-filled with IsDefaultParticipant=1 attendees (Alice & Bob only)
        var included = session.Candidates.Where(c => c.IsIncludedByDefault).ToList();
        Assert.Equal(5, included.Count);
        Assert.All(included, c =>
        {
            Assert.Equal([aliceId, bobId], c.Splits.Select(s => s.AttendeeId).ToArray());
        });

        // Outside event dates (+/- 2 days: 04/10 to 04/19) flags 04/20 and 04/22
        var dateFlags = await _stagingService.GetOutsideEventDateFlagsAsync(eventId, session.Candidates, bufferDays: 2);
        var wholeFoods = session.Candidates.Single(c => c.RawDescription.Contains("WHOLE FOODS"));
        var pge = session.Candidates.Single(c => c.RawDescription.Contains("PG&E"));
        var delta = session.Candidates.Single(c => c.RawDescription.Contains("DELTA"));
        Assert.True(dateFlags[wholeFoods.CandidateId]);
        Assert.True(dateFlags[pge.CandidateId]);
        Assert.False(dateFlags[delta.CandidateId]);

        // Refresh-safe resume from SQLite
        var resumed = await _stagingService.GetStagingSessionAsync(eventId, session.StagingSessionId);
        Assert.NotNull(resumed);
        Assert.Equal(session.StagingSessionId, resumed!.StagingSessionId);
        Assert.Equal(8, resumed.Candidates.Count);
    }

    [Fact]
    public async Task CommitStagingSession_RemovingUnrelatedRowLeavesItImportableInOtherEvent_ReuploadFlagsAlreadyImportedAndOtherEventBadge()
    {
        await _initializer.InitializeAsync();
        long aliceId = await InsertAttendeeAsync("Alice");
        long bobId = await InsertAttendeeAsync("Bob");

        long tokyoEventId = await InsertEventAsync("Tokyo Trip", "2026-04-12", "2026-04-17");
        await AddEventAttendeeAsync(tokyoEventId, aliceId, isDefaultParticipant: true);
        await AddEventAttendeeAsync(tokyoEventId, bobId, isDefaultParticipant: true);

        long seattleEventId = await InsertEventAsync("Seattle Weekend", "2026-04-18", "2026-04-21");
        await AddEventAttendeeAsync(seattleEventId, aliceId, isDefaultParticipant: true);
        await AddEventAttendeeAsync(seattleEventId, bobId, isDefaultParticipant: true);

        string chaseCsv = """
            Transaction Date,Post Date,Description,Category,Type,Amount,Memo
            04/14/2026,04/15/2026,RAMEN NISHIKI TOKYO,Food & Drink,Sale,-32.00,
            04/20/2026,04/21/2026,WHOLE FOODS MKT #1045,Groceries,Sale,-64.25,
            """;

        var session1 = await _stagingService.StageFilesForEventAsync(
            tokyoEventId,
            "Chase",
            "Chase Sapphire",
            aliceId,
            [new CsvUploadFile("chase.csv", chaseCsv)]);

        var ramen = session1.Candidates.Single(c => c.RawDescription.Contains("RAMEN"));
        var wholeFoods = session1.Candidates.Single(c => c.RawDescription.Contains("WHOLE FOODS"));

        // Keep Ramen in Tokyo Trip; remove Whole Foods WITHOUT global tombstone
        var commit1 = await _stagingService.CommitStagingSessionAsync(
            tokyoEventId,
            session1.StagingSessionId,
            new CommitStagingRequest(
            [
                new CommitStagingItemDto(ramen.CandidateId, Keep: true, TombstoneGlobally: false, null, null, null, null, null, null, null, null),
                new CommitStagingItemDto(wholeFoods.CandidateId, Keep: false, TombstoneGlobally: false, null, null, null, null, null, null, null, null)
            ]));

        Assert.Equal(1, commit1.ImportedCount);
        Assert.Equal(1, commit1.SkippedCount);
        Assert.Equal(0, commit1.TombstonedCount);

        // Staging session is deleted after commit and major backup is created
        Assert.Null(await _stagingService.GetStagingSessionAsync(tokyoEventId, session1.StagingSessionId));
        Assert.NotEmpty(_backupService.ListBackups());

        // Re-upload same CSV to Tokyo Trip -> Ramen is AlreadyImported, Whole Foods is still available
        var reuploadTokyo = await _stagingService.StageFilesForEventAsync(
            tokyoEventId,
            "Chase",
            "Chase Sapphire",
            aliceId,
            [new CsvUploadFile("chase.csv", chaseCsv)]);

        var ramenRe = reuploadTokyo.Candidates.Single(c => c.RawDescription.Contains("RAMEN"));
        var wholeFoodsRe = reuploadTokyo.Candidates.Single(c => c.RawDescription.Contains("WHOLE FOODS"));
        Assert.True(ramenRe.IsAlreadyImportedInCurrentEvent);
        Assert.False(ramenRe.IsIncludedByDefault);
        Assert.False(wholeFoodsRe.IsAlreadyImportedInCurrentEvent);
        Assert.True(wholeFoodsRe.IsIncludedByDefault);

        // Upload same CSV to Seattle Weekend -> Ramen shows AlreadyImportedOtherEventName = "Tokyo Trip",
        // while Whole Foods (removed from Tokyo without tombstone) is cleanly importable into Seattle!
        var uploadSeattle = await _stagingService.StageFilesForEventAsync(
            seattleEventId,
            "Chase",
            "Chase Sapphire",
            aliceId,
            [new CsvUploadFile("chase.csv", chaseCsv)]);

        var ramenSeattle = uploadSeattle.Candidates.Single(c => c.RawDescription.Contains("RAMEN"));
        var wholeFoodsSeattle = uploadSeattle.Candidates.Single(c => c.RawDescription.Contains("WHOLE FOODS"));

        Assert.False(ramenSeattle.IsAlreadyImportedInCurrentEvent);
        Assert.Equal("Tokyo Trip", ramenSeattle.AlreadyImportedOtherEventName);
        Assert.False(wholeFoodsSeattle.IsAlreadyImportedInCurrentEvent);
        Assert.Null(wholeFoodsSeattle.AlreadyImportedOtherEventName);
        Assert.False(wholeFoodsSeattle.IsTombstoned);
        Assert.True(wholeFoodsSeattle.IsIncludedByDefault);
    }

    [Fact]
    public async Task SameDayIdenticalCharges_AssignOccSuffixAndFlagPotentialCollision()
    {
        await _initializer.InitializeAsync();
        long aliceId = await InsertAttendeeAsync("Alice");
        long eventId = await InsertEventAsync("Coffee Run", "2026-04-10", "2026-04-12");
        await AddEventAttendeeAsync(eventId, aliceId, isDefaultParticipant: true);

        string csv = """
            Date,Description,Amount
            04/11/2026,BLUE BOTTLE COFFEE,6.50
            04/11/2026,BLUE BOTTLE COFFEE,6.50
            04/11/2026,BLUE BOTTLE COFFEE,6.50
            """;

        var session = await _stagingService.StageFilesForEventAsync(
            eventId,
            "Amex",
            "Amex Gold",
            aliceId,
            [new CsvUploadFile("coffee.csv", csv)]);

        Assert.Equal(3, session.Candidates.Count);
        Assert.False(session.Candidates[0].IsPotentialCollision);
        Assert.DoesNotContain("_OCC_", session.Candidates[0].DedupHash);

        Assert.True(session.Candidates[1].IsPotentialCollision);
        Assert.EndsWith("_OCC_2", session.Candidates[1].DedupHash);

        Assert.True(session.Candidates[2].IsPotentialCollision);
        Assert.EndsWith("_OCC_3", session.Candidates[2].DedupHash);
    }

    [Fact]
    public async Task ForeignCurrencyCsvRates_PopulateCsvExactAndFeedAverageFallback()
    {
        await _initializer.InitializeAsync();
        long aliceId = await InsertAttendeeAsync("Alice");
        long bobId = await InsertAttendeeAsync("Bob");

        long eventId = await InsertEventAsync("Japan Trip", "2026-04-12", "2026-04-18");
        await AddEventAttendeeAsync(eventId, aliceId, isDefaultParticipant: true);
        await AddEventAttendeeAsync(eventId, bobId, isDefaultParticipant: true);

        // 5000 JPY = $33.50 (rate = 0.006700), 10000 JPY = $66.00 (rate = 0.006600) -> Avg = 0.006650
        string chaseCsv = """
            Transaction Date,Post Date,Description,Category,Type,Amount,Memo
            04/14/2026,04/15/2026,SHIBUYA SKY TOKYO JP,Entertainment,Sale,-33.50,Foreign Spend Amount: 5000 JPY
            04/15/2026,04/16/2026,SHINKANSEN TOKYO,Travel,Sale,-66.00,Foreign Spend Amount: 10000 JPY
            """;

        var session = await _stagingService.StageFilesForEventAsync(
            eventId,
            "Chase",
            "Chase Sapphire",
            aliceId,
            [new CsvUploadFile("japan.csv", chaseCsv)]);

        Assert.Equal(2, session.Candidates.Count);
        Assert.All(session.Candidates, c =>
        {
            Assert.Equal("JPY", c.OriginalCurrencyCode);
            Assert.Equal(CsvRateSources.CsvExact, c.RateSource);
            Assert.NotNull(c.ExchangeRateToUsd);
        });

        var commitItems = session.Candidates
            .Select(c => new CommitStagingItemDto(c.CandidateId, Keep: true, TombstoneGlobally: false, null, null, null, null, null, null, null, null))
            .ToList();

        var commitResult = await _stagingService.CommitStagingSessionAsync(
            eventId,
            session.StagingSessionId,
            new CommitStagingRequest(commitItems));

        Assert.Equal(2, commitResult.ImportedCount);

        // Subsequent JPY expense without an explicit rate resolves via CsvAverage (0.006650)
        var resolved = await _currencyService.ResolveRateAsync(
            eventId,
            "JPY",
            signedOriginalAmountMinor: 2000);

        Assert.Equal(CsvRateSources.CsvAverage, resolved.RateSource);
        Assert.Equal(0.006650m, resolved.ExchangeRateToUsd);
        Assert.Equal(1330L, resolved.SignedBaseUsdCents); // 2000 * 0.006650 * 100 = 1330 cents
    }

    [Fact]
    public async Task GlobalTombstone_BlocksFutureStagingInAnyEvent()
    {
        await _initializer.InitializeAsync();
        long aliceId = await InsertAttendeeAsync("Alice");
        long eventA = await InsertEventAsync("Event A", "2026-04-01", "2026-04-05");
        long eventB = await InsertEventAsync("Event B", "2026-04-01", "2026-04-05");
        await AddEventAttendeeAsync(eventA, aliceId, isDefaultParticipant: true);
        await AddEventAttendeeAsync(eventB, aliceId, isDefaultParticipant: true);

        string csv = """
            Date,Description,Amount
            04/02/2026,NETFLIX.COM #4412,15.99
            """;

        var sessionA = await _stagingService.StageFilesForEventAsync(
            eventA,
            "Amex",
            "Amex Personal",
            aliceId,
            [new CsvUploadFile("amex.csv", csv)]);

        var netflix = Assert.Single(sessionA.Candidates);

        var commit = await _stagingService.CommitStagingSessionAsync(
            eventA,
            sessionA.StagingSessionId,
            new CommitStagingRequest(
            [
                new CommitStagingItemDto(netflix.CandidateId, Keep: false, TombstoneGlobally: true, null, null, null, null, null, null, null, null)
            ]));

        Assert.Equal(0, commit.ImportedCount);
        Assert.Equal(1, commit.SkippedCount);
        Assert.Equal(1, commit.TombstonedCount);

        var sessionB = await _stagingService.StageFilesForEventAsync(
            eventB,
            "Amex",
            "Amex Personal",
            aliceId,
            [new CsvUploadFile("amex.csv", csv)]);

        var netflixB = Assert.Single(sessionB.Candidates);
        Assert.True(netflixB.IsTombstoned);
        Assert.False(netflixB.IsIncludedByDefault);
    }

    private async Task<long> InsertAttendeeAsync(string fullName)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync();
        return await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO Attendees (FullName) VALUES (@FullName);
            SELECT last_insert_rowid();
            """,
            new { FullName = fullName });
    }

    private async Task<long> InsertEventAsync(string name, string startDate, string endDate)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync();
        return await conn.ExecuteScalarAsync<long>(
            """
            INSERT INTO Events (Name, StartDate, EndDate, IsGuestVisible)
            VALUES (@Name, @StartDate, @EndDate, 1);
            SELECT last_insert_rowid();
            """,
            new { Name = name, StartDate = startDate, EndDate = endDate });
    }

    private async Task AddEventAttendeeAsync(long eventId, long attendeeId, bool isDefaultParticipant)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync();
        await conn.ExecuteAsync(
            """
            INSERT INTO EventAttendees (EventId, AttendeeId, IsDefaultParticipant)
            VALUES (@EventId, @AttendeeId, @IsDefaultParticipant);
            """,
            new
            {
                EventId = eventId,
                AttendeeId = attendeeId,
                IsDefaultParticipant = isDefaultParticipant ? 1 : 0
            });
    }

    public void Dispose()
    {
        _backupService.Dispose();
        try
        {
            if (Directory.Exists(_testRootDir))
            {
                Directory.Delete(_testRootDir, recursive: true);
            }
        }
        catch
        {
        }
    }
}
