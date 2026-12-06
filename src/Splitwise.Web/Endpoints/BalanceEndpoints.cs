using System.Security.Claims;
using System.Text;
using Splitwise.Web.Models;
using Splitwise.Web.Services;

namespace Splitwise.Web.Endpoints;

public static class BalanceEndpoints
{
    public static IEndpointRouteBuilder MapBalanceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/events/{id:long}/balances", async (
            long id,
            ClaimsPrincipal principal,
            BalanceAndSettlementService balanceService,
            CancellationToken ct) =>
        {
            bool isAdmin = AuthService.IsAdmin(principal);
            var balances = await balanceService.GetEventBalancesAsync(id, isAdmin, ct);
            return balances is null
                ? Results.NotFound(new { error = $"Event {id} was not found." })
                : Results.Ok(balances);
        }).AllowAnonymous();

        app.MapGet("/api/events/{id:long}/summary-text", async (
            long id,
            ClaimsPrincipal principal,
            SummaryExportService exportService,
            CancellationToken ct) =>
        {
            bool isAdmin = AuthService.IsAdmin(principal);
            string? summary = await exportService.BuildEventSummaryTextAsync(id, isAdmin, ct);
            return summary is null
                ? Results.NotFound(new { error = $"Event {id} was not found." })
                : Results.Text(summary, "text/plain; charset=utf-8");
        }).AllowAnonymous();

        app.MapGet("/api/events/{id:long}/export-csv", async (
            long id,
            ClaimsPrincipal principal,
            SummaryExportService exportService,
            CancellationToken ct) =>
        {
            bool isAdmin = AuthService.IsAdmin(principal);
            string? csv = await exportService.ExportEventCsvAsync(id, isAdmin, ct);
            if (csv is null)
            {
                return Results.NotFound(new { error = $"Event {id} was not found." });
            }

            return Results.File(
                Encoding.UTF8.GetBytes(csv),
                "text/csv; charset=utf-8",
                $"event_{id}_expenses.csv");
        }).AllowAnonymous();

        app.MapGet("/api/events/{id:long}/settlements", async (
            long id,
            ClaimsPrincipal principal,
            BalanceAndSettlementService balanceService,
            CancellationToken ct) =>
        {
            bool isAdmin = AuthService.IsAdmin(principal);
            var settlements = await balanceService.GetEventSettlementsAsync(id, isAdmin, ct);
            return settlements is null
                ? Results.NotFound(new { error = $"Event {id} was not found." })
                : Results.Ok(settlements);
        }).AllowAnonymous();

        app.MapPost("/api/events/{id:long}/settlements", async (
            long id,
            CreateSettlementRequest req,
            ClaimsPrincipal principal,
            BalanceAndSettlementService balanceService,
            CancellationToken ct) =>
        {
            try
            {
                bool isAdmin = AuthService.IsAdmin(principal);
                var created = await balanceService.CreateEventSettlementAsync(id, req, isAdmin, ct);
                return Results.Created($"/api/settlements/{created.SettlementId}", created);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).AllowAnonymous();

        app.MapPut("/api/settlements/{sid:long}", async (
            long sid,
            UpdateSettlementRequest req,
            BalanceAndSettlementService balanceService,
            CancellationToken ct) =>
        {
            try
            {
                var updated = await balanceService.UpdateSettlementAsync(sid, req, ct);
                return updated is null
                    ? Results.NotFound(new { error = $"Settlement {sid} was not found." })
                    : Results.Ok(updated);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireAuthorization("AdminOnly");

        app.MapDelete("/api/settlements/{sid:long}", async (
            long sid,
            BalanceAndSettlementService balanceService,
            CancellationToken ct) =>
        {
            bool deleted = await balanceService.DeleteSettlementAsync(sid, ct);
            return deleted
                ? Results.Ok(new { deleted = true })
                : Results.NotFound(new { error = $"Settlement {sid} was not found." });
        }).RequireAuthorization("AdminOnly");

        app.MapGet("/api/balances/global", async (
            ClaimsPrincipal principal,
            BalanceAndSettlementService balanceService,
            CancellationToken ct) =>
        {
            bool isAdmin = AuthService.IsAdmin(principal);
            var global = await balanceService.GetGlobalBalancesAsync(isAdmin, ct);
            return Results.Ok(global);
        }).AllowAnonymous();

        app.MapGet("/api/balances/global/summary-text", async (
            ClaimsPrincipal principal,
            SummaryExportService exportService,
            CancellationToken ct) =>
        {
            bool isAdmin = AuthService.IsAdmin(principal);
            string summary = await exportService.BuildGlobalSummaryTextAsync(isAdmin, ct);
            return Results.Text(summary, "text/plain; charset=utf-8");
        }).AllowAnonymous();

        app.MapGet("/api/settlements/global", async (
            BalanceAndSettlementService balanceService,
            CancellationToken ct) =>
        {
            var settlements = await balanceService.GetGlobalSettlementsAsync(ct);
            return Results.Ok(settlements);
        }).RequireAuthorization("AdminOnly");

        app.MapPost("/api/settlements/global", async (
            CreateSettlementRequest req,
            BalanceAndSettlementService balanceService,
            CancellationToken ct) =>
        {
            try
            {
                var created = await balanceService.CreateGlobalSettlementAsync(req, ct);
                return Results.Created($"/api/settlements/{created.SettlementId}", created);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireAuthorization("AdminOnly");

        return app;
    }
}
