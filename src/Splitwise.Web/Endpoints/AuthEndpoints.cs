using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Splitwise.Web.Models;
using Splitwise.Web.Security;
using Splitwise.Web.Services;

namespace Splitwise.Web.Endpoints;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth");

        group.MapGet("/status", async (
            ClaimsPrincipal principal,
            AuthService authService,
            CancellationToken ct) =>
        {
            AuthStatusDto status = await authService.GetAuthStatusAsync(principal, ct);
            return Results.Ok(status);
        }).AllowAnonymous();

        group.MapPost("/setup", async (
            SetupAdminRequest req,
            HttpContext httpContext,
            AuthService authService,
            BackupService backupService,
            CancellationToken ct) =>
        {
            string? sourceIp = httpContext.Connection.RemoteIpAddress?.ToString();
            var (success, statusCode, error, user) = await authService.CompleteInitialSetupAsync(req, sourceIp, ct);
            if (!success || user is null)
            {
                return Results.Json(new { error }, statusCode: statusCode);
            }

            await backupService.RequestBackupAsync("initial_setup", isMajorOperation: true, ct);
            return Results.Ok(new
            {
                setupCompleted = true,
                username = user.Username,
                displayName = user.DisplayName
            });
        }).AllowAnonymous().RequireRateLimiting(RateLimitingExtensions.AuthPolicyName);

        group.MapPost("/login", async (
            LoginRequest req,
            HttpContext httpContext,
            AuthService authService,
            CancellationToken ct) =>
        {
            string? sourceIp = httpContext.Connection.RemoteIpAddress?.ToString();
            var (success, statusCode, error, user) = await authService.AuthenticateAsync(
                req.Username,
                req.Password,
                sourceIp,
                ct);

            if (!success || user is null)
            {
                return Results.Json(new { error }, statusCode: statusCode);
            }

            var principal = AuthService.BuildClaimsPrincipal(user, req.RememberMe);
            var authProps = new AuthenticationProperties
            {
                IsPersistent = req.RememberMe,
                AllowRefresh = true,
                ExpiresUtc = req.RememberMe
                    ? DateTimeOffset.UtcNow.AddDays(90)
                    : DateTimeOffset.UtcNow.AddHours(12)
            };

            await httpContext.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                principal,
                authProps);

            return Results.Ok(new
            {
                authenticated = true,
                isAdmin = true,
                role = user.Role,
                username = user.Username,
                displayName = user.DisplayName
            });
        }).AllowAnonymous().RequireRateLimiting(RateLimitingExtensions.AuthPolicyName);

        group.MapPost("/logout", async (HttpContext httpContext) =>
        {
            await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Ok(new
            {
                loggedOut = true,
                isAdmin = false,
                role = "Guest"
            });
        }).AllowAnonymous();

        group.MapPost("/change-password", async (
            ChangePasswordRequest req,
            ClaimsPrincipal principal,
            HttpContext httpContext,
            AuthService authService,
            CancellationToken ct) =>
        {
            long? userId = AuthService.GetUserId(principal);
            if (!userId.HasValue)
            {
                return Results.Json(new { error = "Authentication required." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            string? sourceIp = httpContext.Connection.RemoteIpAddress?.ToString();
            var (success, error, updatedUser) = await authService.ChangePasswordAsync(
                userId.Value,
                req.CurrentPassword,
                req.NewPassword,
                sourceIp,
                ct);

            if (!success || updatedUser is null)
            {
                return Results.BadRequest(new { error });
            }

            bool isPersistent = principal.FindFirstValue(AuthService.ClaimPersistent) == "1";
            var refreshedPrincipal = AuthService.BuildClaimsPrincipal(updatedUser, isPersistent);
            var authProps = new AuthenticationProperties
            {
                IsPersistent = isPersistent,
                AllowRefresh = true,
                ExpiresUtc = isPersistent
                    ? DateTimeOffset.UtcNow.AddDays(90)
                    : DateTimeOffset.UtcNow.AddHours(12)
            };

            await httpContext.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                refreshedPrincipal,
                authProps);

            return Results.Ok(new { passwordChanged = true });
        }).RequireAuthorization("AdminOnly");

        return app;
    }
}
