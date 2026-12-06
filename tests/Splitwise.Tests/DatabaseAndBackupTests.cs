using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Splitwise.Web.Data;
using Splitwise.Web.Models;
using Splitwise.Web.Services;
using Xunit;

namespace Splitwise.Tests;

public sealed class DatabaseAndBackupTests : IDisposable
{
    private readonly string _testRootDir;
    private readonly string _dbPath;
    private readonly string _backupDir;
    private readonly IConfiguration _configuration;
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly DatabaseInitializer _initializer;

    public DatabaseAndBackupTests()
    {
        _testRootDir = Path.Combine(AppContext.BaseDirectory, "test_runs", Guid.NewGuid().ToString("N"));
        _dbPath = Path.Combine(_testRootDir, "splitwise.db");
        _backupDir = Path.Combine(_testRootDir, "Backups");

        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Splitwise:DatabasePath"] = _dbPath,
                ["Splitwise:BackupDirectoryPath"] = _backupDir,
                ["Splitwise:BackupAutoMode"] = "Coalesced",
                ["Splitwise:BackupCoalesceSeconds"] = "5",
                ["Splitwise:BackupMinIntervalMinutes"] = "0",
                ["Splitwise:MaxRetainedBackups"] = "3"
            })
            .Build();

        _connectionFactory = new SqliteConnectionFactory(_configuration);
        _initializer = new DatabaseInitializer(
            _connectionFactory,
            _configuration,
            NullLogger<DatabaseInitializer>.Instance);
    }

    [Fact]
    public async Task ConnectionFactory_EnforcesRequiredPragmas()
    {
        await _initializer.InitializeAsync();
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync();

        string? journalMode = await conn.ExecuteScalarAsync<string?>("PRAGMA journal_mode;");
        long foreignKeys = await conn.ExecuteScalarAsync<long>("PRAGMA foreign_keys;");
        long busyTimeout = await conn.ExecuteScalarAsync<long>("PRAGMA busy_timeout;");
        long synchronous = await conn.ExecuteScalarAsync<long>("PRAGMA synchronous;");

        Assert.Equal("wal", journalMode, ignoreCase: true);
        Assert.Equal(1, foreignKeys);
        Assert.Equal(5000, busyTimeout);
        Assert.Equal(1, synchronous); // NORMAL = 1
    }

    [Fact]
    public async Task InitializeAsync_CreatesAllTablesAndIsIdempotent()
    {
        await _initializer.InitializeAsync();

        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync())
        {
            var tables = (await conn.QueryAsync<string>(
                "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            string[] expectedTables =
            [
                "Users", "SecurityAuditLogs", "Settings", "Attendees", "Events",
                "EventAttendees", "ImportAccounts", "Expenses", "ExpenseSplits",
                "Settlements", "StagingSessions", "DeletedTransactionHashes"
            ];

            foreach (string table in expectedTables)
            {
                Assert.Contains(table, tables);
            }

            string? authInit = await conn.ExecuteScalarAsync<string?>(
                "SELECT Value FROM Settings WHERE Key = 'AuthInitialized';");
            Assert.Equal("0", authInit);

            // Simulate post-setup state before re-running initializer
            await conn.ExecuteAsync("UPDATE Settings SET Value = '1' WHERE Key = 'AuthInitialized';");
        }

        // Second initialization must succeed without error and preserve existing settings
        await _initializer.InitializeAsync();

        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync())
        {
            string? authInitAfter = await conn.ExecuteScalarAsync<string?>(
                "SELECT Value FROM Settings WHERE Key = 'AuthInitialized';");
            Assert.Equal("1", authInitAfter);
        }
    }

    [Fact]
    public async Task Schema_EnforcesForeignKeysAndCheckConstraints()
    {
        await _initializer.InitializeAsync();
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync();

        // 1. Foreign key violation: Expense referencing non-existent EventId
        await Assert.ThrowsAsync<SqliteException>(async () =>
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO Expenses (EventId, PayerAttendeeId, ExpenseDate, Title, SignedOriginalAmountMinor, SignedBaseUsdCents)
                VALUES (9999, 9999, '2026-01-01', 'Invalid FK', 1000, 1000);
                """);
        });

        // Create valid attendees & event
        long aliceId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO Attendees (FullName, IsSelf) VALUES ('Alice', 1); SELECT last_insert_rowid();");
        long eventId = await conn.ExecuteScalarAsync<long>(
            "INSERT INTO Events (Name, DefaultCurrencyCode, DefaultExchangeRateToUsd, IsGuestVisible) VALUES ('Ski Trip', 'EUR', 1.085, 1); SELECT last_insert_rowid();");

        // Verify Dapper decimal & bool type handlers round-trip cleanly
        var loadedEvent = await conn.QuerySingleAsync<EventEntity>(
            "SELECT * FROM Events WHERE EventId = @EventId;", new { EventId = eventId });
        Assert.Equal(1.085m, loadedEvent.DefaultExchangeRateToUsd);
        Assert.True(loadedEvent.IsGuestVisible);

        // 2. Check constraint violation: Settlement FromAttendeeId == ToAttendeeId
        await Assert.ThrowsAsync<SqliteException>(async () =>
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO Settlements (EventId, FromAttendeeId, ToAttendeeId, SettlementDate, OriginalAmountMinor, BaseUsdCents)
                VALUES (@EventId, @AliceId, @AliceId, '2026-01-02', 500, 500);
                """,
                new { EventId = eventId, AliceId = aliceId });
        });

        // 3. Check constraint violation: Invalid Event Status
        await Assert.ThrowsAsync<SqliteException>(async () =>
        {
            await conn.ExecuteAsync(
                "INSERT INTO Events (Name, Status) VALUES ('Bad Status', 'InvalidStatus');");
        });

        // 4. ON DELETE RESTRICT: Cannot delete Attendee referenced by an Expense
        await conn.ExecuteAsync(
            """
            INSERT INTO Expenses (EventId, PayerAttendeeId, ExpenseDate, Title, SignedOriginalAmountMinor, SignedBaseUsdCents)
            VALUES (@EventId, @AliceId, '2026-01-02', 'Lift Tickets', 15000, 15000);
            """,
            new { EventId = eventId, AliceId = aliceId });

        await Assert.ThrowsAsync<SqliteException>(async () =>
        {
            await conn.ExecuteAsync("DELETE FROM Attendees WHERE AttendeeId = @AliceId;", new { AliceId = aliceId });
        });
    }

    [Fact]
    public async Task BackupService_CreatesReadableSnapshotsAndPrunesToMaxRetained()
    {
        await _initializer.InitializeAsync();
        using var backupService = new BackupService(
            _connectionFactory,
            _configuration,
            NullLogger<BackupService>.Instance);

        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync())
        {
            await conn.ExecuteAsync("INSERT INTO Attendees (FullName) VALUES ('Bob');");
        }

        // Create 5 snapshots (MaxRetainedBackups is configured as 3)
        string? snap1 = await backupService.CreateSnapshotImmediateAsync("manual");
        Assert.NotNull(snap1);
        await Task.Delay(25);

        string? snap2 = await backupService.RequestBackupAsync("major_import", isMajorOperation: true);
        Assert.NotNull(snap2);
        Assert.NotEqual("skipped_policy", snap2);
        Assert.NotEqual("scheduled", snap2);
        await Task.Delay(25);

        string? snap3 = await backupService.CreateSnapshotImmediateAsync("manual");
        await Task.Delay(25);
        string? snap4 = await backupService.CreateSnapshotImmediateAsync("manual");
        await Task.Delay(25);
        string? snap5 = await backupService.CreateSnapshotImmediateAsync("manual");

        Assert.NotNull(snap3);
        Assert.NotNull(snap4);
        Assert.NotNull(snap5);

        var listed = backupService.ListBackups();
        Assert.Equal(3, listed.Count);

        // Verify newest snapshot is readable SQLite DB containing Bob
        string latestPath = Path.Combine(_backupDir, listed[0].FileName);
        var roConnStr = new SqliteConnectionStringBuilder
        {
            DataSource = latestPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        await using var roConn = new SqliteConnection(roConnStr);
        await roConn.OpenAsync();
        string? integrity = await roConn.ExecuteScalarAsync<string?>("PRAGMA integrity_check;");
        Assert.Equal("ok", integrity, ignoreCase: true);

        string? bob = await roConn.ExecuteScalarAsync<string?>("SELECT FullName FROM Attendees WHERE FullName = 'Bob';");
        Assert.Equal("Bob", bob);
    }

    [Fact]
    public async Task RestoreSnapshotAsync_RestoresDomainTablesWhilePreservingUsersSettingsAndAuditLogs()
    {
        await _initializer.InitializeAsync();
        using var backupService = new BackupService(
            _connectionFactory,
            _configuration,
            NullLogger<BackupService>.Instance);

        // Seed initial state: 1 user, 1 audit log, 1 event, 1 attendee, AuthInitialized = '1'
        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync())
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO Users (Username, PasswordHash, DisplayName, Role, SecurityStamp)
                VALUES ('admin', 'OLD_HASH_V1', 'Admin', 'Admin', 'STAMP_V1');

                INSERT INTO SecurityAuditLogs (EventType, Outcome, ActorUsername, Details)
                VALUES ('ADMIN_SETUP', 'Success', 'admin', 'Initial setup');

                UPDATE Settings SET Value = '1' WHERE Key = 'AuthInitialized';

                INSERT INTO Attendees (FullName) VALUES ('Alice');
                INSERT INTO Events (Name, IsGuestVisible) VALUES ('Tahoe Trip', 1);
                """);
        }

        string? snapshotName = await backupService.CreateSnapshotImmediateAsync("manual");
        Assert.NotNull(snapshotName);

        // Mutate live database after snapshot:
        // - Rotate admin password hash & security stamp
        // - Add a new audit log entry
        // - Modify domain tables (rename Tahoe Trip, add a new event & attendee)
        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync())
        {
            await conn.ExecuteAsync(
                """
                UPDATE Users
                SET PasswordHash = 'NEW_HASH_V2', SecurityStamp = 'STAMP_V2'
                WHERE Username = 'admin';

                INSERT INTO SecurityAuditLogs (EventType, Outcome, ActorUsername, Details)
                VALUES ('PASSWORD_CHANGED', 'Success', 'admin', 'Rotated passphrase');

                UPDATE Events SET Name = 'Mutated Trip' WHERE Name = 'Tahoe Trip';
                INSERT INTO Events (Name, IsGuestVisible) VALUES ('Post-Snapshot Event', 0);
                INSERT INTO Attendees (FullName) VALUES ('Charlie');
                """);
        }

        var result = await backupService.RestoreSnapshotAsync(snapshotName!, createPreRestoreBackup: true);

        Assert.True(result.IntegrityVerified);
        Assert.Equal(snapshotName, result.RestoredFrom);
        Assert.NotNull(result.PreRestoreBackupFile);
        Assert.Equal(1, result.PreservedUsersCount);
        Assert.Equal(2, result.PreservedAuditLogsCount);

        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync())
        {
            // Domain tables restored to snapshot state
            var eventNames = (await conn.QueryAsync<string>("SELECT Name FROM Events ORDER BY EventId;")).ToList();
            Assert.Single(eventNames);
            Assert.Equal("Tahoe Trip", eventNames[0]);

            var attendeeNames = (await conn.QueryAsync<string>("SELECT FullName FROM Attendees ORDER BY AttendeeId;")).ToList();
            Assert.Single(attendeeNames);
            Assert.Equal("Alice", attendeeNames[0]);

            // Authoritative Users preserved (live rotated password hash & stamp, NOT old snapshot)
            var admin = await conn.QuerySingleAsync<UserEntity>(
                "SELECT * FROM Users WHERE Username = 'admin';");
            Assert.Equal("NEW_HASH_V2", admin.PasswordHash);
            Assert.Equal("STAMP_V2", admin.SecurityStamp);

            // Authoritative SecurityAuditLogs preserved (both entries intact)
            var auditEvents = (await conn.QueryAsync<string>(
                "SELECT EventType FROM SecurityAuditLogs ORDER BY AuditLogId;")).ToList();
            Assert.Equal(["ADMIN_SETUP", "PASSWORD_CHANGED"], auditEvents);

            // Settings AuthInitialized preserved as '1'
            string? authInit = await conn.ExecuteScalarAsync<string?>(
                "SELECT Value FROM Settings WHERE Key = 'AuthInitialized';");
            Assert.Equal("1", authInit);
        }
    }

    [Fact]
    public async Task RestoreSnapshotAsync_RejectsMissingOrCorruptFile()
    {
        await _initializer.InitializeAsync();
        using var backupService = new BackupService(
            _connectionFactory,
            _configuration,
            NullLogger<BackupService>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            backupService.RestoreSnapshotAsync("does_not_exist.db"));

        string corruptPath = Path.Combine(_backupDir, "corrupt.db");
        await File.WriteAllTextAsync(corruptPath, "not a sqlite database");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            backupService.RestoreSnapshotAsync("corrupt.db"));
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
            // Best-effort cleanup of test directory
        }
    }
}
