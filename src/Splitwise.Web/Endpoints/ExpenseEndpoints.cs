using System.Security.Claims;
using Splitwise.Web.Models;
using Splitwise.Web.Services;

namespace Splitwise.Web.Endpoints;

public static class ExpenseEndpoints
{
    public static IEndpointRouteBuilder MapExpenseEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/events/{id:long}");

        group.MapGet("/expenses", async (
            long id,
            long? payerAttendeeId,
            long? participantAttendeeId,
            string? category,
            string? search,
            string? startDate,
            string? endDate,
            string? sourceAccount,
            ClaimsPrincipal principal,
            ExpenseService expenseService,
            CancellationToken ct) =>
        {
            bool isAdmin = AuthService.IsAdmin(principal);
            var filter = new ExpenseFilter
            {
                PayerAttendeeId = payerAttendeeId,
                ParticipantAttendeeId = participantAttendeeId,
                Category = category,
                Search = search,
                StartDate = startDate,
                EndDate = endDate,
                SourceAccount = sourceAccount
            };

            var expenses = await expenseService.GetEventExpensesAsync(id, isAdmin, filter, ct);
            return expenses is null
                ? Results.NotFound(new { error = $"Event {id} was not found." })
                : Results.Ok(expenses);
        }).AllowAnonymous();

        group.MapPost("/expenses", async (
            long id,
            CreateExpenseRequest req,
            ClaimsPrincipal principal,
            ExpenseService expenseService,
            CancellationToken ct) =>
        {
            try
            {
                bool isAdmin = AuthService.IsAdmin(principal);
                var created = await expenseService.CreateManualExpenseAsync(id, req, isAdmin, ct);
                return created is null
                    ? Results.NotFound(new { error = $"Event {id} was not found." })
                    : Results.Created($"/api/events/{id}/expenses/{created.ExpenseId}", created);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).AllowAnonymous();

        group.MapPut("/expenses/{eid:long}", async (
            long id,
            long eid,
            UpdateExpenseRequest req,
            ClaimsPrincipal principal,
            ExpenseService expenseService,
            CancellationToken ct) =>
        {
            try
            {
                bool isAdmin = AuthService.IsAdmin(principal);
                var updated = await expenseService.UpdateExpenseAsync(id, eid, req, isAdmin, ct);
                return updated is null
                    ? Results.NotFound(new { error = $"Expense {eid} in event {id} was not found." })
                    : Results.Ok(updated);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).AllowAnonymous();

        group.MapDelete("/expenses/{eid:long}", async (
            long id,
            long eid,
            string? tombstoneScope,
            ExpenseService expenseService,
            CancellationToken ct) =>
        {
            try
            {
                bool deleted = await expenseService.DeleteExpenseAsync(id, eid, tombstoneScope ?? "none", ct);
                return deleted
                    ? Results.Ok(new { deleted = true })
                    : Results.NotFound(new { error = $"Expense {eid} in event {id} was not found." });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireAuthorization("AdminOnly");

        group.MapPost("/expenses/bulk-update", async (
            long id,
            BulkUpdateExpensesRequest req,
            ClaimsPrincipal principal,
            ExpenseService expenseService,
            CancellationToken ct) =>
        {
            try
            {
                bool isAdmin = AuthService.IsAdmin(principal);
                var result = await expenseService.BulkUpdateExpensesAsync(id, req, isAdmin, ct);
                return result is null
                    ? Results.NotFound(new { error = $"Event {id} was not found." })
                    : Results.Ok(result);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).AllowAnonymous();

        group.MapPost("/expenses/bulk-delete", async (
            long id,
            BulkDeleteExpensesRequest req,
            ExpenseService expenseService,
            CancellationToken ct) =>
        {
            try
            {
                var result = await expenseService.BulkDeleteExpensesAsync(id, req, ct);
                return result is null
                    ? Results.NotFound(new { error = $"Event {id} was not found." })
                    : Results.Ok(result);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireAuthorization("AdminOnly");

        group.MapGet("/exchange-rates", async (
            long id,
            ClaimsPrincipal principal,
            EventService eventService,
            CurrencyService currencyService,
            CancellationToken ct) =>
        {
            bool isAdmin = AuthService.IsAdmin(principal);
            var ev = await eventService.GetEventDetailAsync(id, isAdmin, ct);
            if (ev is null)
            {
                return Results.NotFound(new { error = $"Event {id} was not found." });
            }

            var stats = await currencyService.GetEventExchangeRatesAsync(id, ct);
            return Results.Ok(stats);
        }).AllowAnonymous();

        group.MapPost("/exchange-rates/apply", async (
            long id,
            ApplyExchangeRateRequest req,
            ClaimsPrincipal principal,
            EventService eventService,
            CurrencyService currencyService,
            CancellationToken ct) =>
        {
            bool isAdmin = AuthService.IsAdmin(principal);
            var ev = await eventService.GetEventDetailAsync(id, isAdmin, ct);
            if (ev is null)
            {
                return Results.NotFound(new { error = $"Event {id} was not found." });
            }

            try
            {
                var result = await currencyService.ApplyExchangeRateAsync(id, req, ct);
                return Results.Ok(result);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).AllowAnonymous();

        return app;
    }
}
