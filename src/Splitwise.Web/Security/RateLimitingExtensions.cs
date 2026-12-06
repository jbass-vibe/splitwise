using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace Splitwise.Web.Security;

public static class RateLimitingExtensions
{
    public const string AuthPolicyName = "auth-limiter";

    public static IServiceCollection AddSplitwiseRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (ctx, ct) =>
            {
                if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter))
                {
                    ctx.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
                }

                ctx.HttpContext.Response.ContentType = "application/json";
                await ctx.HttpContext.Response.WriteAsJsonAsync(new
                {
                    error = "Too many authentication attempts. Please wait briefly before retrying."
                }, ct);
            };

            options.AddPolicy(AuthPolicyName, httpContext =>
            {
                string ipKey = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown-ip";
                string? usernameHint = httpContext.Request.Headers["X-Auth-Username"].FirstOrDefault();
                string partitionKey = string.IsNullOrWhiteSpace(usernameHint)
                    ? $"{ipKey}:{httpContext.Request.Path.Value?.ToLowerInvariant()}"
                    : $"{ipKey}:{usernameHint.Trim().ToLowerInvariant()}";

                return RateLimitPartition.GetSlidingWindowLimiter(partitionKey, _ => new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = 10,
                    Window = TimeSpan.FromMinutes(1),
                    SegmentsPerWindow = 4,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
            });
        });

        return services;
    }
}
