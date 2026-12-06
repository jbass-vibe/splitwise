using Dapper;
using Microsoft.Data.Sqlite;
using Splitwise.Web.Data;
using Splitwise.Web.Models;

namespace Splitwise.Web.Services;

public sealed record BackupPolicyConfig(
    string BackupAutoMode,
    int BackupCoalesceSeconds,
    int BackupMinIntervalMinutes,
    int MaxRetainedBackups);

public sealed record RestoreBackupResult(
    string RestoredFrom,
    string? PreRestoreBackupFile,
    bool IntegrityVerified,
    int PreservedUsersCount,
    int PreservedAuditLogsCount);

public sealed class BackupService : IDisposable
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly ILogger<BackupService> _logger;
    private readonly SemaphoreSlim _mutex = new(1, 1);
    private readonly object _scheduleLock = new();

    private readonly string _defaultAutoMode;
    private readonly int _defaultCoalesceSeconds;
    private readonly int _defaultMinIntervalMinutes;
    private readonly int _defaultMaxRetainedBackups;

    private BackupPolicyConfig? _cachedPolicy;
    private CancellationTokenSource? _debounceCts;
    private int _pendingChangesCount;
    private readonly HashSet<string> _pendingReasons = new(StringComparer.OrdinalIgnoreCase);
    private DateTime? _nextScheduledBackupUtc;
    private DateTime? _lastAutoBackupUtc;

    public string BackupDirectoryPath { get; }

    public BackupService(
        SqliteConnectionFactory connectionFactory,
        IConfiguration configuration,
        ILogger<BackupService> logger)
    {
        _connectionFactory = connectionFactory;
        _logger = logger;

        string? configuredBackupDir = configuration["Splitwise:BackupDirectoryPath"];
        if (string.IsNullOrWhiteSpace(configuredBackupDir)
            || (!OperatingSystem.IsWindows() && configuredBackupDir.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase)))
        {
            string dbDir = Path.GetDirectoryName(connectionFactory.DatabasePath) ?? AppContext.BaseDirectory;
            BackupDirectoryPath = OperatingSystem.IsWindows() && string.IsNullOrWhiteSpace(configuredBackupDir)
                ? @"C:\ProgramData\Splitwise\Backups"
                : Path.Combine(dbDir, "Backups");
        }
        else
        {
            BackupDirectoryPath = configuredBackupDir;
        }

        _defaultAutoMode = NormalizeAutoMode(configuration["Splitwise:BackupAutoMode"]);
        _defaultCoalesceSeconds = int.TryParse(configuration["Splitwise:BackupCoalesceSeconds"], out int deb) && deb >= 5
            ? Math.Clamp(deb, 5, 600)
            : 30;
        _defaultMinIntervalMinutes = int.TryParse(configuration["Splitwise:BackupMinIntervalMinutes"], out int minInt) && minInt >= 0
            ? Math.Clamp(minInt, 0, 1440)
            : 10;
        _defaultMaxRetainedBackups = int.TryParse(configuration["Splitwise:MaxRetainedBackups"], out int max) && max > 0
            ? Math.Clamp(max, 1, 200)
            : 15;

        Directory.CreateDirectory(BackupDirectoryPath);
    }

    public static string NormalizeAutoMode(string? mode)
    {
        return (mode ?? "Coalesced").Trim().ToLowerInvariant() switch
        {
            "majoronly" or "major_only" => "MajorOnly",
            "manualonly" or "manual_only" => "ManualOnly",
            "everychange" or "every_change" => "EveryChange",
            _ => "Coalesced"
        };
    }

    public async Task<BackupPolicyConfig> GetPolicyConfigAsync(CancellationToken ct = default)
    {
        if (_cachedPolicy is not null)
        {
            return _cachedPolicy;
        }

        try
        {
            await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
            var rows = await conn.QueryAsync<(string Key, string Value)>(
                new CommandDefinition(
                    "SELECT Key, Value FROM Settings WHERE Key IN ('BackupAutoMode', 'BackupCoalesceSeconds', 'BackupMinIntervalMinutes', 'MaxRetainedBackups');",
                    cancellationToken: ct));
            var dict = rows.ToDictionary(r => r.Key, r => r.Value, StringComparer.OrdinalIgnoreCase);

            var config = new BackupPolicyConfig(
                BackupAutoMode: dict.TryGetValue("BackupAutoMode", out string? m) ? NormalizeAutoMode(m) : _defaultAutoMode,
                BackupCoalesceSeconds: dict.TryGetValue("BackupCoalesceSeconds", out string? d) && int.TryParse(d, out int dv) ? Math.Clamp(dv, 5, 600) : _defaultCoalesceSeconds,
                BackupMinIntervalMinutes: dict.TryGetValue("BackupMinIntervalMinutes", out string? mi) && int.TryParse(mi, out int miv) ? Math.Clamp(miv, 0, 1440) : _defaultMinIntervalMinutes,
                MaxRetainedBackups: dict.TryGetValue("MaxRetainedBackups", out string? mr) && int.TryParse(mr, out int mrv) ? Math.Clamp(mrv, 1, 200) : _defaultMaxRetainedBackups);

            _cachedPolicy = config;
            return config;
        }
        catch
        {
            return new BackupPolicyConfig(
                _defaultAutoMode,
                _defaultCoalesceSeconds,
                _defaultMinIntervalMinutes,
                _defaultMaxRetainedBackups);
        }
    }

    public async Task<BackupPolicyConfig> UpdatePolicyConfigAsync(BackupPolicyConfig req, CancellationToken ct = default)
    {
        var normalized = new BackupPolicyConfig(
            BackupAutoMode: NormalizeAutoMode(req.BackupAutoMode),
            BackupCoalesceSeconds: Math.Clamp(req.BackupCoalesceSeconds, 5, 600),
            BackupMinIntervalMinutes: Math.Clamp(req.BackupMinIntervalMinutes, 0, 1440),
            MaxRetainedBackups: Math.Clamp(req.MaxRetainedBackups, 1, 200));

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        async Task UpsertSetting(string key, string val)
        {
            await conn.ExecuteAsync(
                "INSERT INTO Settings (Key, Value) VALUES (@Key, @Value) ON CONFLICT(Key) DO UPDATE SET Value = @Value;",
                new { Key = key, Value = val },
                tx);
        }

        await UpsertSetting("BackupAutoMode", normalized.BackupAutoMode);
        await UpsertSetting("BackupCoalesceSeconds", normalized.BackupCoalesceSeconds.ToString());
        await UpsertSetting("BackupMinIntervalMinutes", normalized.BackupMinIntervalMinutes.ToString());
        await UpsertSetting("MaxRetainedBackups", normalized.MaxRetainedBackups.ToString());

        await tx.CommitAsync(ct);

        _cachedPolicy = normalized;
        if (normalized.BackupAutoMode == "ManualOnly")
        {
            CancelPendingSchedule();
        }

        PruneOldBackups(normalized.MaxRetainedBackups);
        return normalized;
    }

    public async Task<string?> RequestBackupAsync(string reason, bool isMajorOperation = false, CancellationToken ct = default)
    {
        var policy = await GetPolicyConfigAsync(ct);

        if (policy.BackupAutoMode == "ManualOnly")
        {
            return "skipped_policy";
        }

        if (policy.BackupAutoMode == "EveryChange")
        {
            return await CreateSnapshotImmediateAsync(reason, ct);
        }

        if (policy.BackupAutoMode == "MajorOnly" && !isMajorOperation)
        {
            return "skipped_policy";
        }

        TimeSpan remainingCooldown = GetRemainingCooldown(policy.BackupMinIntervalMinutes);

        if (isMajorOperation && remainingCooldown <= TimeSpan.Zero)
        {
            CancelPendingSchedule();
            return await CreateSnapshotImmediateAsync(reason, ct);
        }

        ScheduleCoalescedSnapshot(reason, TimeSpan.FromSeconds(policy.BackupCoalesceSeconds), remainingCooldown);
        return "scheduled";
    }

    public async Task<string?> FlushPendingSnapshotAsync(string fallbackReason = "manual", CancellationToken ct = default)
    {
        int pendingCount;
        lock (_scheduleLock)
        {
            pendingCount = _pendingChangesCount;
            _debounceCts?.Cancel();
            _debounceCts = null;
            _pendingChangesCount = 0;
            _pendingReasons.Clear();
            _nextScheduledBackupUtc = null;
        }

        string effectiveReason = pendingCount > 0 && fallbackReason == "flush"
            ? $"coalesced_{pendingCount}changes"
            : fallbackReason;

        return await CreateSnapshotImmediateAsync(effectiveReason, ct);
    }

    public async Task<string?> CreateSnapshotImmediateAsync(string reason, CancellationToken ct = default)
    {
        var policy = await GetPolicyConfigAsync(ct);

        await _mutex.WaitAsync(ct);
        try
        {
            CancelPendingSchedule();

            Directory.CreateDirectory(BackupDirectoryPath);
            string safeReason = SanitizeReasonToken(reason);
            string timestamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff");
            string fileName = $"splitwise_{timestamp}_{safeReason}.db";
            string fullPath = Path.Combine(BackupDirectoryPath, fileName);

            // Ensure unique filename if two snapshots happen within the same millisecond
            if (File.Exists(fullPath))
            {
                fileName = $"splitwise_{timestamp}_{Guid.NewGuid().ToString("N")[..6]}_{safeReason}.db";
                fullPath = Path.Combine(BackupDirectoryPath, fileName);
            }

            await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
            string escapedPath = fullPath.Replace("'", "''");
            await conn.ExecuteAsync(new CommandDefinition($"VACUUM INTO '{escapedPath}';", cancellationToken: ct));

            var fileInfo = new FileInfo(fullPath);
            if (!fileInfo.Exists || fileInfo.Length == 0)
            {
                _logger.LogError("SQLite backup snapshot {FileName} was not created or is empty at {FullPath}", fileName, fullPath);
                return null;
            }

            _lastAutoBackupUtc = DateTime.UtcNow;
            PruneOldBackups(policy.MaxRetainedBackups);
            _logger.LogInformation("Created verified SQLite backup snapshot {FileName} ({SizeBytes} bytes)", fileName, fileInfo.Length);
            return fileName;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create SQLite backup snapshot for reason {Reason}", reason);
            return null;
        }
        finally
        {
            _mutex.Release();
        }
    }

    private void ScheduleCoalescedSnapshot(string reason, TimeSpan debounceWindow, TimeSpan remainingCooldown)
    {
        TimeSpan delay = debounceWindow > remainingCooldown ? debounceWindow : remainingCooldown;
        if (delay < TimeSpan.FromSeconds(2))
        {
            delay = TimeSpan.FromSeconds(2);
        }

        CancellationToken token;
        lock (_scheduleLock)
        {
            _pendingChangesCount++;
            if (!string.IsNullOrWhiteSpace(reason))
            {
                _pendingReasons.Add(reason.Trim());
            }

            _debounceCts?.Cancel();
            var cts = new CancellationTokenSource();
            _debounceCts = cts;
            token = cts.Token;
            _nextScheduledBackupUtc = DateTime.UtcNow.Add(delay);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token);
                int countSnapshot;
                lock (_scheduleLock)
                {
                    countSnapshot = Math.Max(1, _pendingChangesCount);
                }
                await CreateSnapshotImmediateAsync($"coalesced_{countSnapshot}changes", token);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private void CancelPendingSchedule()
    {
        lock (_scheduleLock)
        {
            _debounceCts?.Cancel();
            _debounceCts = null;
            _pendingChangesCount = 0;
            _pendingReasons.Clear();
            _nextScheduledBackupUtc = null;
        }
    }

    private TimeSpan GetRemainingCooldown(int minIntervalMinutes)
    {
        if (minIntervalMinutes <= 0 || !_lastAutoBackupUtc.HasValue)
        {
            return TimeSpan.Zero;
        }

        DateTime nextAllowed = _lastAutoBackupUtc.Value.AddMinutes(minIntervalMinutes);
        TimeSpan remaining = nextAllowed - DateTime.UtcNow;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    public List<BackupInfoDto> ListBackups()
    {
        if (!Directory.Exists(BackupDirectoryPath))
        {
            return [];
        }

        return new DirectoryInfo(BackupDirectoryPath)
            .GetFiles("*.db")
            .OrderByDescending(f => f.CreationTimeUtc)
            .ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => new BackupInfoDto(
                FileName: f.Name,
                SizeBytes: f.Length,
                CreatedUtc: f.CreationTimeUtc.ToString("O")))
            .ToList();
    }

    public bool DeleteBackup(string fileName)
    {
        string? fullPath = ResolveSafeBackupFilePath(fileName);
        if (fullPath is null || !File.Exists(fullPath))
        {
            return false;
        }

        File.Delete(fullPath);
        _logger.LogInformation("Deleted SQLite backup snapshot {FileName}", Path.GetFileName(fullPath));
        return true;
    }

    public int PruneBackupsToCount(int keepCount)
    {
        int safeKeep = Math.Max(0, keepCount);
        if (!Directory.Exists(BackupDirectoryPath))
        {
            return 0;
        }

        var filesToDelete = new DirectoryInfo(BackupDirectoryPath)
            .GetFiles("*.db")
            .OrderByDescending(f => f.CreationTimeUtc)
            .ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Skip(safeKeep)
            .ToList();

        int deleted = 0;
        foreach (var file in filesToDelete)
        {
            try
            {
                file.Delete();
                deleted++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete backup snapshot {FileName} during prune", file.Name);
            }
        }
        return deleted;
    }

    public async Task<RestoreBackupResult> RestoreSnapshotAsync(
        string fileName,
        bool createPreRestoreBackup = true,
        CancellationToken ct = default)
    {
        string? fullPath = ResolveSafeBackupFilePath(fileName);
        if (fullPath is null || !File.Exists(fullPath))
        {
            throw new InvalidOperationException($"Backup file '{fileName}' was not found.");
        }

        var fileInfo = new FileInfo(fullPath);
        if (fileInfo.Length == 0)
        {
            throw new InvalidOperationException($"Backup file '{fileInfo.Name}' is empty and cannot be restored.");
        }

        // 1. Verify SQLite integrity of the backup snapshot before touching the live DB
        var checkConnStr = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        try
        {
            await using var checkConn = new SqliteConnection(checkConnStr);
            await checkConn.OpenAsync(ct);
            string? integrity = await checkConn.ExecuteScalarAsync<string>(
                new CommandDefinition("PRAGMA integrity_check;", cancellationToken: ct));
            if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Backup file '{fileInfo.Name}' failed SQLite integrity check ({integrity}).");
            }
        }
        catch (SqliteException ex)
        {
            throw new InvalidOperationException($"File '{fileInfo.Name}' is not a valid SQLite database ({ex.Message}).");
        }

        // 2. Optionally create a safety backup of the current live database first
        string? preRestoreFile = null;
        if (createPreRestoreBackup && File.Exists(_connectionFactory.DatabasePath))
        {
            preRestoreFile = await CreateSnapshotImmediateAsync("pre_restore", ct);
            if (string.IsNullOrWhiteSpace(preRestoreFile))
            {
                throw new InvalidOperationException("Pre-restore safety backup creation failed. Aborting database restore to protect live data.");
            }
        }

        // 3. Perform staged restore + schema assurance + authoritative identity/settings/audit preservation inside mutex
        await _mutex.WaitAsync(ct);
        string stagedPath = Path.Combine(BackupDirectoryPath, $".restore_stage_{Guid.NewGuid():N}.tmp");
        try
        {
            CancelPendingSchedule();

            var liveUsers = new List<UserEntity>();
            var liveAuditLogs = new List<SecurityAuditLog>();
            var liveSettings = new List<SettingEntity>();

            if (File.Exists(_connectionFactory.DatabasePath))
            {
                await using var liveConn = await _connectionFactory.CreateOpenConnectionAsync(ct);

                int hasUsersTable = await liveConn.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Users';");
                if (hasUsersTable > 0)
                {
                    liveUsers = (await liveConn.QueryAsync<UserEntity>(
                        """
                        SELECT UserId, Username, PasswordHash, DisplayName, Role,
                               SecurityStamp, FailedLoginAttempts, LockoutEndUtc,
                               IsActive, LastLoginAt, CreatedAt, UpdatedAt
                        FROM Users
                        ORDER BY UserId;
                        """)).ToList();
                }

                int hasAuditTable = await liveConn.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'SecurityAuditLogs';");
                if (hasAuditTable > 0)
                {
                    liveAuditLogs = (await liveConn.QueryAsync<SecurityAuditLog>(
                        """
                        SELECT AuditLogId, TimestampUtc, EventType, Outcome,
                               ActorUsername, SourceIp, Details
                        FROM SecurityAuditLogs
                        ORDER BY AuditLogId;
                        """)).ToList();
                }

                int hasSettingsTable = await liveConn.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Settings';");
                if (hasSettingsTable > 0)
                {
                    liveSettings = (await liveConn.QueryAsync<SettingEntity>(
                        "SELECT Key, Value FROM Settings;")).ToList();
                }
            }

            var stagedConnStr = new SqliteConnectionStringBuilder
            {
                DataSource = stagedPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString();

            await using (var sourceConn = new SqliteConnection(checkConnStr))
            await using (var stagedConn = new SqliteConnection(stagedConnStr))
            {
                await sourceConn.OpenAsync(ct);
                await stagedConn.OpenAsync(ct);
                sourceConn.BackupDatabase(stagedConn);

                await DatabaseInitializer.ApplySchemaSqlAsync(stagedConn, ct: ct);

                await using var identityTx = await stagedConn.BeginTransactionAsync(ct);

                await stagedConn.ExecuteAsync("DELETE FROM Users;", transaction: identityTx);
                if (liveUsers.Count > 0)
                {
                    foreach (var u in liveUsers)
                    {
                        await stagedConn.ExecuteAsync(
                            """
                            INSERT INTO Users (
                                UserId, Username, PasswordHash, DisplayName, Role,
                                SecurityStamp, FailedLoginAttempts, LockoutEndUtc,
                                IsActive, LastLoginAt, CreatedAt, UpdatedAt
                            ) VALUES (
                                @UserId, @Username, @PasswordHash, @DisplayName, @Role,
                                @SecurityStamp, @FailedLoginAttempts, @LockoutEndUtc,
                                @IsActive, @LastLoginAt, @CreatedAt, @UpdatedAt
                            );
                            """,
                            u,
                            transaction: identityTx);
                    }

                    long maxUserId = liveUsers.Max(x => x.UserId);
                    await stagedConn.ExecuteAsync(
                        """
                        DELETE FROM sqlite_sequence WHERE name = 'Users';
                        INSERT INTO sqlite_sequence (name, seq) VALUES ('Users', @MaxId);
                        """,
                        new { MaxId = maxUserId },
                        transaction: identityTx);
                }

                await stagedConn.ExecuteAsync("DELETE FROM SecurityAuditLogs;", transaction: identityTx);
                if (liveAuditLogs.Count > 0)
                {
                    foreach (var log in liveAuditLogs)
                    {
                        await stagedConn.ExecuteAsync(
                            """
                            INSERT INTO SecurityAuditLogs (
                                AuditLogId, TimestampUtc, EventType, Outcome,
                                ActorUsername, SourceIp, Details
                            ) VALUES (
                                @AuditLogId, @TimestampUtc, @EventType, @Outcome,
                                @ActorUsername, @SourceIp, @Details
                            );
                            """,
                            log,
                            transaction: identityTx);
                    }

                    long maxAuditId = liveAuditLogs.Max(x => x.AuditLogId);
                    await stagedConn.ExecuteAsync(
                        """
                        DELETE FROM sqlite_sequence WHERE name = 'SecurityAuditLogs';
                        INSERT INTO sqlite_sequence (name, seq) VALUES ('SecurityAuditLogs', @MaxId);
                        """,
                        new { MaxId = maxAuditId },
                        transaction: identityTx);
                }

                foreach (var setting in liveSettings)
                {
                    await stagedConn.ExecuteAsync(
                        "INSERT INTO Settings (Key, Value) VALUES (@Key, @Value) ON CONFLICT(Key) DO UPDATE SET Value = @Value;",
                        setting,
                        transaction: identityTx);
                }

                if (liveUsers.Count > 0)
                {
                    await stagedConn.ExecuteAsync(
                        "INSERT INTO Settings (Key, Value) VALUES ('AuthInitialized', '1') ON CONFLICT(Key) DO UPDATE SET Value = '1';",
                        transaction: identityTx);
                }

                await identityTx.CommitAsync(ct);

                await using var destConn = await _connectionFactory.CreateOpenConnectionAsync(ct);
                stagedConn.BackupDatabase(destConn);
            }

            _cachedPolicy = null;
            _logger.LogInformation(
                "Restored live SQLite database from snapshot {FileName} preserving {UserCount} users and {AuditCount} audit logs",
                fileInfo.Name,
                liveUsers.Count,
                liveAuditLogs.Count);

            return new RestoreBackupResult(
                RestoredFrom: fileInfo.Name,
                PreRestoreBackupFile: preRestoreFile,
                IntegrityVerified: true,
                PreservedUsersCount: liveUsers.Count,
                PreservedAuditLogsCount: liveAuditLogs.Count);
        }
        finally
        {
            try
            {
                if (File.Exists(stagedPath))
                {
                    File.Delete(stagedPath);
                }
            }
            catch
            {
            }
            _mutex.Release();
        }
    }

    private string? ResolveSafeBackupFilePath(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }
        string safeName = Path.GetFileName(fileName.Trim());
        if (!safeName.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return Path.Combine(BackupDirectoryPath, safeName);
    }

    private static string SanitizeReasonToken(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return "snapshot";
        }
        char[] chars = reason.Trim().ToLowerInvariant()
            .Select(ch => char.IsLetterOrDigit(ch) ? ch : '_')
            .ToArray();
        string cleaned = new string(chars).Trim('_');
        return string.IsNullOrWhiteSpace(cleaned) ? "snapshot" : cleaned;
    }

    private void PruneOldBackups(int maxRetained)
    {
        try
        {
            PruneBackupsToCount(maxRetained);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error pruning old SQLite backups");
        }
    }

    public void Dispose()
    {
        CancelPendingSchedule();
        _mutex.Dispose();
    }
}
