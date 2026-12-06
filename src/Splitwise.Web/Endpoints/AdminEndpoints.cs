using System.Security.Claims;
using Splitwise.Web.Models;
using Splitwise.Web.Services;

namespace Splitwise.Web.Endpoints;

public static class AdminEndpoints
{
    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/admin")
            .RequireAuthorization("AdminOnly");

        group.MapGet("/backups", (BackupService backupService) =>
        {
            return Results.Ok(backupService.ListBackups());
        });

        group.MapPost("/backups", async (
            BackupService backupService,
            CancellationToken ct) =>
        {
            string? fileName = await backupService.CreateSnapshotImmediateAsync("manual", ct);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return Results.Problem("Failed to create SQLite backup snapshot.", statusCode: StatusCodes.Status500InternalServerError);
            }

            return Results.Ok(new { fileName });
        });

        group.MapPost("/backups/restore/{fileName}", async (
            string fileName,
            RestoreBackupRequest req,
            ClaimsPrincipal principal,
            HttpContext httpContext,
            AuthService authService,
            BackupService backupService,
            SecurityAuditService auditService,
            CancellationToken ct) =>
        {
            long? userId = AuthService.GetUserId(principal);
            if (!userId.HasValue)
            {
                return Results.Json(new { error = "Authentication required." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            string? sourceIp = httpContext.Connection.RemoteIpAddress?.ToString();
            bool verified = await authService.VerifyStepUpPasswordAsync(
                userId.Value,
                req.AdminPassword,
                sourceIp,
                "backup_restore",
                ct);

            if (!verified)
            {
                return Results.Json(new { error = "Admin passphrase verification failed." }, statusCode: StatusCodes.Status403Forbidden);
            }

            try
            {
                var result = await backupService.RestoreSnapshotAsync(fileName, createPreRestoreBackup: true, ct);
                await auditService.LogEventAsync(
                    "BACKUP_RESTORED",
                    "Success",
                    actorUsername: principal.Identity?.Name,
                    sourceIp: sourceIp,
                    details: $"Restored snapshot {result.RestoredFrom}",
                    ct: ct);

                return Results.Ok(result);
            }
            catch (InvalidOperationException ex)
            {
                return ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase)
                    ? Results.NotFound(new { error = ex.Message })
                    : Results.BadRequest(new { error = ex.Message });
            }
        });

        group.MapGet("/audit-logs", async (
            int? limit,
            int? offset,
            string? eventType,
            SecurityAuditService auditService,
            CancellationToken ct) =>
        {
            var logs = await auditService.GetRecentLogsAsync(limit ?? 100, offset ?? 0, eventType, ct);
            return Results.Ok(logs);
        });

        return app;
    }
}
