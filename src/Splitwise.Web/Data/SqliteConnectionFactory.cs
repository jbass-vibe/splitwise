using Dapper;
using Microsoft.Data.Sqlite;

namespace Splitwise.Web.Data;

public sealed class SqliteConnectionFactory
{
    public string DatabasePath { get; }

    public SqliteConnectionFactory(IConfiguration configuration)
    {
        string? configuredPath = configuration["Splitwise:DatabasePath"];

        if (string.IsNullOrWhiteSpace(configuredPath)
            || (!OperatingSystem.IsWindows() && configuredPath.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase)))
        {
            DatabasePath = OperatingSystem.IsWindows()
                ? @"C:\ProgramData\Splitwise\splitwise.db"
                : Path.Combine(AppContext.BaseDirectory, "data", "splitwise.db");
        }
        else
        {
            DatabasePath = configuredPath;
        }

        string? dir = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    public async Task<SqliteConnection> CreateOpenConnectionAsync(CancellationToken ct = default)
    {
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();

        var conn = new SqliteConnection(connStr);
        await conn.OpenAsync(ct);

        await conn.ExecuteAsync(
            "PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL;");

        return conn;
    }
}
