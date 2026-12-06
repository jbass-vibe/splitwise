using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Splitwise.Web.Data;
using Splitwise.Web.Endpoints;
using Splitwise.Web.Security;
using Splitwise.Web.Services;

SqliteTypeHandlers.Register();

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<FormOptions>(o =>
{
    o.ValueCountLimit = int.MaxValue;
    o.MultipartBodyLengthLimit = 104_857_600;
});

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

string configuredDbPath = builder.Configuration["Splitwise:DatabasePath"] ?? @"C:\ProgramData\Splitwise\splitwise.db";
string effectiveDbDir = (!OperatingSystem.IsWindows() && configuredDbPath.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase))
    ? Path.Combine(AppContext.BaseDirectory, "data")
    : (Path.GetDirectoryName(configuredDbPath) ?? @"C:\ProgramData\Splitwise");

string? configuredKeysDir = builder.Configuration["Splitwise:KeysDirectoryPath"];
string keysDir = (string.IsNullOrWhiteSpace(configuredKeysDir)
    || (!OperatingSystem.IsWindows() && configuredKeysDir.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase)))
    ? Path.Combine(effectiveDbDir, "keys")
    : configuredKeysDir;
Directory.CreateDirectory(keysDir);

var dpBuilder = builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keysDir))
    .SetApplicationName("Splitwise")
    .SetDefaultKeyLifetime(TimeSpan.FromDays(90));

if (OperatingSystem.IsWindows())
{
    dpBuilder.ProtectKeysWithDpapi(protectToLocalMachine: true);
}

bool requireHttps = builder.Configuration.GetValue<bool>("Splitwise:RequireHttps");

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "Splitwise.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = requireHttps ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        options.Cookie.Path = "/";
        options.ExpireTimeSpan = TimeSpan.FromDays(90);
        options.SlidingExpiration = true;
        options.Events = new CookieAuthenticationEvents
        {
            OnRedirectToLogin = ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                ctx.Response.ContentType = "application/json";
                return ctx.Response.WriteAsJsonAsync(new { error = "Authentication required." });
            },
            OnRedirectToAccessDenied = async ctx =>
            {
                var audit = ctx.HttpContext.RequestServices.GetRequiredService<SecurityAuditService>();
                string? actorUsername = ctx.HttpContext.User?.Identity?.Name;
                await audit.LogEventAsync(
                    "AUTHZ_DENIED",
                    "Denied",
                    actorUsername: actorUsername,
                    sourceIp: ctx.HttpContext.Connection.RemoteIpAddress?.ToString(),
                    details: $"Forbidden access to {ctx.Request.Method} {ctx.Request.Path}",
                    ct: ctx.HttpContext.RequestAborted);

                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsJsonAsync(new { error = "Administrator privileges required." });
            },
            OnValidatePrincipal = async ctx =>
            {
                var authService = ctx.HttpContext.RequestServices.GetRequiredService<AuthService>();
                bool isValid = await authService.ValidatePrincipalSecurityStampAsync(
                    ctx.Principal,
                    ctx.HttpContext.RequestAborted);

                if (!isValid)
                {
                    ctx.RejectPrincipal();
                    await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                }
            }
        };
    });

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("AdminOnly", policy => policy.RequireRole("Admin"));

builder.Services.AddHsts(options =>
{
    options.MaxAge = TimeSpan.FromDays(365);
    options.IncludeSubDomains = true;
});

builder.Services.AddSplitwiseRateLimiting();

builder.Services.AddSingleton<SqliteConnectionFactory>();
builder.Services.AddSingleton<DatabaseInitializer>();
builder.Services.AddSingleton<BackupService>();
builder.Services.AddSingleton<SecurityAuditService>();
builder.Services.AddSingleton<AuthService>();
builder.Services.AddSingleton<SplitCalculatorService>();
builder.Services.AddSingleton<CurrencyService>();
builder.Services.AddSingleton<DebtSimplifier>();
builder.Services.AddSingleton<BalanceAndSettlementService>();
builder.Services.AddSingleton<SummaryExportService>();
builder.Services.AddSingleton<CsvParserService>();
builder.Services.AddSingleton<AttendeeService>();
builder.Services.AddSingleton<EventService>();
builder.Services.AddSingleton<ExpenseService>();
builder.Services.AddSingleton<CsvStagingService>();

var app = builder.Build();

await app.Services.GetRequiredService<DatabaseInitializer>().InitializeAsync();
await app.Services.GetRequiredService<AuthService>().EnsureBootstrapTokenIfNeededAsync();

app.Use(async (ctx, next) =>
{
    if (requireHttps && !ctx.Request.IsHttps)
    {
        if (ctx.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsJsonAsync(new { error = "HTTPS is required for Splitwise API access." });
            return;
        }
    }

    await next();
});

if (requireHttps)
{
    app.UseHsts();
}

app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["X-Frame-Options"] = "DENY";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    ctx.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    ctx.Response.Headers["Content-Security-Policy"] =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";

    if (ctx.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
    {
        ctx.Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        ctx.Response.Headers["Pragma"] = "no-cache";
    }

    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<CsrfAndOriginMiddleware>();

app.MapAuthEndpoints();
app.MapAttendeeEndpoints();
app.MapEventEndpoints();
app.MapExpenseEndpoints();
app.MapBalanceEndpoints();
app.MapCsvImportEndpoints();
app.MapAdminEndpoints();

string webRoot = app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot");
string indexHtmlPath = Path.Combine(webRoot, "index.html");
if (File.Exists(indexHtmlPath))
{
    app.MapFallback(async ctx =>
    {
        if (ctx.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsJsonAsync(new { error = "API endpoint not found." });
            return;
        }

        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.SendFileAsync(indexHtmlPath);
    });
}

app.Run();

public partial class Program { }
