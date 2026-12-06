using Dapper;
using Microsoft.Data.Sqlite;

namespace Splitwise.Web.Data;

public sealed class DatabaseInitializer
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<DatabaseInitializer> _logger;

    public DatabaseInitializer(
        SqliteConnectionFactory connectionFactory,
        IConfiguration configuration,
        ILogger<DatabaseInitializer> logger)
    {
        _connectionFactory = connectionFactory;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        SqliteTypeHandlers.Register();

        string schemaSql = await LoadSchemaSqlAsync(ct);

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        await conn.ExecuteAsync("BEGIN IMMEDIATE;");
        try
        {
            await ApplySchemaSqlAsync(conn, schemaSql, ct);
            await SeedDefaultSettingsAsync(conn, ct);
            await conn.ExecuteAsync("COMMIT;");
        }
        catch
        {
            try
            {
                await conn.ExecuteAsync("ROLLBACK;");
            }
            catch
            {
                // Ignore rollback failure if transaction already closed
            }
            throw;
        }

        _logger.LogInformation("SQLite database initialized at {DatabasePath}", _connectionFactory.DatabasePath);
    }

    public static async Task ApplySchemaSqlAsync(SqliteConnection conn, string? schemaSql = null, CancellationToken ct = default)
    {
        string sql = schemaSql ?? await LoadSchemaSqlAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task SeedDefaultSettingsAsync(SqliteConnection conn, CancellationToken ct)
    {
        int userCount = await conn.ExecuteScalarAsync<int>(
            new CommandDefinition("SELECT COUNT(*) FROM Users;", cancellationToken: ct));

        string authInitialized = userCount > 0 ? "1" : "0";
        string backupAutoMode = _configuration["Splitwise:BackupAutoMode"] ?? "Coalesced";
        string coalesceSeconds = _configuration["Splitwise:BackupCoalesceSeconds"] ?? "30";
        string minIntervalMinutes = _configuration["Splitwise:BackupMinIntervalMinutes"] ?? "10";
        string maxRetained = _configuration["Splitwise:MaxRetainedBackups"] ?? "15";

        var defaults = new (string Key, string Value)[]
        {
            ("AuthInitialized", authInitialized),
            ("BackupAutoMode", backupAutoMode),
            ("BackupCoalesceSeconds", coalesceSeconds),
            ("BackupMinIntervalMinutes", minIntervalMinutes),
            ("MaxRetainedBackups", maxRetained)
        };

        foreach ((string key, string value) in defaults)
        {
            await conn.ExecuteAsync(
                new CommandDefinition(
                    "INSERT OR IGNORE INTO Settings (Key, Value) VALUES (@Key, @Value);",
                    new { Key = key, Value = value },
                    cancellationToken: ct));
        }
    }

    public static async Task<string> LoadSchemaSqlAsync(CancellationToken ct = default)
    {
        string[] candidatePaths =
        [
            Path.Combine(AppContext.BaseDirectory, "schema.sql"),
            Path.Combine(AppContext.BaseDirectory, "deploy", "schema.sql"),
            Path.Combine(Directory.GetCurrentDirectory(), "deploy", "schema.sql")
        ];

        foreach (string path in candidatePaths)
        {
            if (File.Exists(path))
            {
                return await File.ReadAllTextAsync(path, ct);
            }
        }

        // Walk up from BaseDirectory in case tests run from bin/Debug/net10.0
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string probe = Path.Combine(dir.FullName, "deploy", "schema.sql");
            if (File.Exists(probe))
            {
                return await File.ReadAllTextAsync(probe, ct);
            }
            dir = dir.Parent;
        }

        throw new FileNotFoundException("Could not locate deploy/schema.sql in output or workspace directories.");
    }
}
