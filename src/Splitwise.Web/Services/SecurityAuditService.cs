using System.Text.RegularExpressions;
using Dapper;
using Splitwise.Web.Data;
using Splitwise.Web.Models;

namespace Splitwise.Web.Services;

public sealed partial class SecurityAuditService(
    SqliteConnectionFactory connectionFactory,
    ILogger<SecurityAuditService> logger)
{
    public const int MaxRetainedEntries = 10_000;
    public const int MaxRetainedDays = 365;

    [GeneratedRegex(@"(?i)(password|passphrase|token|secret|setuptoken|authorization)\s*[:=]\s*([^\s,;]+)", RegexOptions.Compiled)]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(@"(?i)\bBearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.Compiled)]
    private static partial Regex BearerSecretRegex();

    public async Task LogEventAsync(
        string eventType,
        string outcome,
        string? actorUsername = null,
        string? sourceIp = null,
        string? details = null,
        CancellationToken ct = default)
    {
        string safeEventType = string.IsNullOrWhiteSpace(eventType) ? "UNKNOWN" : eventType.Trim().ToUpperInvariant();
        string safeOutcome = string.IsNullOrWhiteSpace(outcome) ? "Info" : outcome.Trim();
        string? safeDetails = SanitizeDetails(details);

        try
        {
            await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
            await conn.ExecuteAsync(
                """
                INSERT INTO SecurityAuditLogs (
                    TimestampUtc, EventType, Outcome, ActorUsername, SourceIp, Details
                ) VALUES (
                    datetime('now'), @EventType, @Outcome, @ActorUsername, @SourceIp, @Details
                );
                """,
                new
                {
                    EventType = safeEventType,
                    Outcome = safeOutcome,
                    ActorUsername = actorUsername,
                    SourceIp = sourceIp,
                    Details = safeDetails
                });

            await conn.ExecuteAsync(
                """
                DELETE FROM SecurityAuditLogs
                WHERE TimestampUtc < datetime('now', @DaysModifier)
                   OR AuditLogId NOT IN (
                       SELECT AuditLogId FROM SecurityAuditLogs ORDER BY AuditLogId DESC LIMIT @MaxRows
                   );
                """,
                new
                {
                    DaysModifier = $"-{MaxRetainedDays} days",
                    MaxRows = MaxRetainedEntries
                });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to persist security audit log entry {EventType}", safeEventType);
        }

        logger.LogInformation(
            "SecurityAudit Event={EventType} Outcome={Outcome} Actor={Actor} Ip={Ip} Details={Details}",
            safeEventType,
            safeOutcome,
            actorUsername ?? "-",
            sourceIp ?? "-",
            safeDetails ?? "-");
    }

    public async Task<IReadOnlyList<SecurityAuditLogDto>> GetRecentLogsAsync(
        int limit = 100,
        int offset = 0,
        string? eventType = null,
        CancellationToken ct = default)
    {
        int safeLimit = Math.Clamp(limit, 1, 200);
        int safeOffset = Math.Max(0, offset);
        string? filterType = string.IsNullOrWhiteSpace(eventType) ? null : eventType.Trim().ToUpperInvariant();

        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        var items = await conn.QueryAsync<SecurityAuditLogDto>(
            """
            SELECT AuditLogId, TimestampUtc, EventType, Outcome, ActorUsername, SourceIp, Details
            FROM SecurityAuditLogs
            WHERE (@EventType IS NULL OR EventType = @EventType)
            ORDER BY AuditLogId DESC
            LIMIT @Limit OFFSET @Offset;
            """,
            new { EventType = filterType, Limit = safeLimit, Offset = safeOffset });

        return items.ToList();
    }

    public static string? SanitizeDetails(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        string cleaned = raw.Replace("\r", " ").Replace("\n", " ").Trim();
        cleaned = KeyValueSecretRegex().Replace(cleaned, "$1=[REDACTED]");
        cleaned = BearerSecretRegex().Replace(cleaned, "Bearer [REDACTED]");

        if (cleaned.Length > 240)
        {
            cleaned = cleaned[..240];
        }

        return cleaned;
    }
}
