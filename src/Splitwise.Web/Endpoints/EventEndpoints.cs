using System.Security.Claims;
using Splitwise.Web.Models;
using Splitwise.Web.Services;

namespace Splitwise.Web.Endpoints;

public static class EventEndpoints
{
    public static IEndpointRouteBuilder MapEventEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/events");

        group.MapGet("/", async (
            ClaimsPrincipal principal,
            EventService eventService,
            CancellationToken ct) =>
        {
            bool isAdmin = AuthService.IsAdmin(principal);
            var events = await eventService.GetEventsAsync(isAdmin, ct);
            return Results.Ok(events);
        }).AllowAnonymous();

        group.MapPost("/", async (
            CreateEventRequest req,
            EventService eventService,
            CancellationToken ct) =>
        {
            try
            {
                var created = await eventService.CreateEventAsync(req, ct);
                return Results.Created($"/api/events/{created.EventId}", created);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
        }).RequireAuthorization("AdminOnly");

        group.MapGet("/{id:long}", async (
            long id,
            ClaimsPrincipal principal,
            EventService eventService,
            CancellationToken ct) =>
        {
            bool isAdmin = AuthService.IsAdmin(principal);
            var detail = await eventService.GetEventDetailAsync(id, isAdmin, ct);
            return detail is null
                ? Results.NotFound(new { error = $"Event {id} was not found." })
                : Results.Ok(detail);
        }).AllowAnonymous();

        group.MapPut("/{id:long}", async (
            long id,
            UpdateEventRequest req,
            EventService eventService,
            CancellationToken ct) =>
        {
            try
            {
                var updated = await eventService.UpdateEventAsync(id, req, ct);
                return updated is null
                    ? Results.NotFound(new { error = $"Event {id} was not found." })
                    : Results.Ok(updated);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireAuthorization("AdminOnly");

        group.MapPatch("/{id:long}/visibility", async (
            long id,
            UpdateEventVisibilityRequest req,
            EventService eventService,
            CancellationToken ct) =>
        {
            var updated = await eventService.SetVisibilityAsync(id, req.IsGuestVisible, ct);
            return updated is null
                ? Results.NotFound(new { error = $"Event {id} was not found." })
                : Results.Ok(updated);
        }).RequireAuthorization("AdminOnly");

        group.MapDelete("/{id:long}", async (
            long id,
            EventService eventService,
            CancellationToken ct) =>
        {
            try
            {
                bool deleted = await eventService.DeleteEventAsync(id, ct);
                return deleted
                    ? Results.Ok(new { deleted = true })
                    : Results.NotFound(new { error = $"Event {id} was not found." });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        }).RequireAuthorization("AdminOnly");

        group.MapPost("/{id:long}/attendees", async (
            long id,
            AddEventAttendeeRequest req,
            ClaimsPrincipal principal,
            EventService eventService,
            CancellationToken ct) =>
        {
            try
            {
                bool isAdmin = AuthService.IsAdmin(principal);
                var added = await eventService.AddAttendeeToEventAsync(id, req, isAdmin, ct);
                return added is null
                    ? Results.NotFound(new { error = $"Event {id} was not found." })
                    : Results.Ok(added);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
        }).AllowAnonymous();

        group.MapPatch("/{id:long}/attendees/{aid:long}", async (
            long id,
            long aid,
            UpdateEventAttendeeDefaultRequest req,
            ClaimsPrincipal principal,
            EventService eventService,
            CancellationToken ct) =>
        {
            bool isAdmin = AuthService.IsAdmin(principal);
            var updated = await eventService.UpdateEventAttendeeDefaultAsync(
                id,
                aid,
                req.IsDefaultParticipant,
                isAdmin,
                ct);

            return updated is null
                ? Results.NotFound(new { error = $"Attendee {aid} in event {id} was not found." })
                : Results.Ok(updated);
        }).AllowAnonymous();

        group.MapDelete("/{id:long}/attendees/{aid:long}", async (
            long id,
            long aid,
            EventService eventService,
            CancellationToken ct) =>
        {
            try
            {
                bool removed = await eventService.RemoveAttendeeFromEventAsync(id, aid, ct);
                return removed
                    ? Results.Ok(new { deleted = true })
                    : Results.NotFound(new { error = $"Attendee {aid} in event {id} was not found." });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        }).RequireAuthorization("AdminOnly");

        return app;
    }
}
