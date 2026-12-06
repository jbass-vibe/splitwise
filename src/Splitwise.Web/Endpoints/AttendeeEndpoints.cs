using System.Security.Claims;
using System.Text.Json;
using Splitwise.Web.Models;
using Splitwise.Web.Services;

namespace Splitwise.Web.Endpoints;

public static class AttendeeEndpoints
{
    public static IEndpointRouteBuilder MapAttendeeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/currencies", () => Results.Ok(CurrencyCatalog.All))
            .AllowAnonymous();

        var group = app.MapGroup("/api/attendees");

        group.MapGet("/", async (
            bool? includeArchived,
            ClaimsPrincipal principal,
            AttendeeService attendeeService,
            CancellationToken ct) =>
        {
            bool isAdmin = AuthService.IsAdmin(principal);
            var attendees = await attendeeService.GetAllAsync(includeArchived ?? false, isAdmin, ct);
            return Results.Ok(attendees);
        }).AllowAnonymous();

        group.MapPost("/", async (
            CreateAttendeeRequest req,
            AttendeeService attendeeService,
            CancellationToken ct) =>
        {
            try
            {
                var created = await attendeeService.CreateAsync(req, ct);
                return Results.Created($"/api/attendees/{created.AttendeeId}", created);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        }).AllowAnonymous();

        group.MapPut("/{id:long}", async (
            long id,
            UpdateAttendeeRequest req,
            AttendeeService attendeeService,
            CancellationToken ct) =>
        {
            try
            {
                var updated = await attendeeService.UpdateAsync(id, req, ct);
                return updated is null
                    ? Results.NotFound(new { error = $"Attendee {id} was not found." })
                    : Results.Ok(updated);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        }).RequireAuthorization("AdminOnly");

        group.MapPost("/{id:long}/archive", async (
            long id,
            bool? isArchived,
            HttpRequest httpRequest,
            AttendeeService attendeeService,
            CancellationToken ct) =>
        {
            bool targetArchived = isArchived ?? true;
            if (!isArchived.HasValue && httpRequest.ContentLength is > 0)
            {
                try
                {
                    using var doc = await JsonDocument.ParseAsync(httpRequest.Body, cancellationToken: ct);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                        doc.RootElement.TryGetProperty("isArchived", out var prop) &&
                        (prop.ValueKind == JsonValueKind.True || prop.ValueKind == JsonValueKind.False))
                    {
                        targetArchived = prop.GetBoolean();
                    }
                }
                catch (JsonException)
                {
                    return Results.BadRequest(new { error = "Invalid JSON payload." });
                }
            }

            var updated = await attendeeService.SetArchivedAsync(id, targetArchived, ct);
            return updated is null
                ? Results.NotFound(new { error = $"Attendee {id} was not found." })
                : Results.Ok(updated);
        }).RequireAuthorization("AdminOnly");

        group.MapDelete("/{id:long}", async (
            long id,
            AttendeeService attendeeService,
            CancellationToken ct) =>
        {
            try
            {
                bool deleted = await attendeeService.DeleteAsync(id, ct);
                return deleted
                    ? Results.Ok(new { deleted = true })
                    : Results.NotFound(new { error = $"Attendee {id} was not found." });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        }).RequireAuthorization("AdminOnly");

        return app;
    }
}
