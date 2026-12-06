using System.Security.Claims;
using Dapper;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Splitwise.Web.Data;
using Splitwise.Web.Models;
using Splitwise.Web.Security;
using Splitwise.Web.Services;
using Xunit;

namespace Splitwise.Tests;

public sealed class AuthServiceTests : IDisposable
{
    private readonly string _testRootDir;
    private readonly string _dbPath;
    private readonly string _tokenPath;
    private readonly IConfiguration _configuration;
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly DatabaseInitializer _initializer;
    private readonly SecurityAuditService _auditService;
    private readonly AuthService _authService;

    public AuthServiceTests()
    {
        _testRootDir = Path.Combine(AppContext.BaseDirectory, "test_runs", Guid.NewGuid().ToString("N"));
        _dbPath = Path.Combine(_testRootDir, "splitwise.db");
        _tokenPath = Path.Combine(_testRootDir, "setup-token.txt");

        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Splitwise:DatabasePath"] = _dbPath,
                ["Splitwise:SetupTokenPath"] = _tokenPath,
                ["Splitwise:RequireHttps"] = "false"
            })
            .Build();

        _connectionFactory = new SqliteConnectionFactory(_configuration);
        _initializer = new DatabaseInitializer(
            _connectionFactory,
            _configuration,
            NullLogger<DatabaseInitializer>.Instance);
        _auditService = new SecurityAuditService(
            _connectionFactory,
            NullLogger<SecurityAuditService>.Instance);
        _authService = new AuthService(
            _connectionFactory,
            _auditService,
            _configuration,
            NullLogger<AuthService>.Instance);
    }

    private async Task InitializeAsync()
    {
        await _initializer.InitializeAsync();
        await _authService.EnsureBootstrapTokenIfNeededAsync();
    }

    [Fact]
    public async Task BootstrapToken_CreatedWhenUsersEmpty_ValidatedConstantTime_AndConsumedSingleUse()
    {
        await InitializeAsync();

        Assert.True(await _authService.IsSetupRequiredAsync());
        Assert.True(File.Exists(_tokenPath));

        string token = (await File.ReadAllTextAsync(_tokenPath)).Trim();
        Assert.True(token.Length >= 32);

        // Wrong token is rejected with 403
        var badResult = await _authService.CompleteInitialSetupAsync(
            new SetupAdminRequest("wrong-token-value", "admin", "Correct Horse Battery Staple!", "Admin"),
            "127.0.0.1");
        Assert.False(badResult.Success);
        Assert.Equal(StatusCodes.Status403Forbidden, badResult.StatusCode);
        Assert.True(File.Exists(_tokenPath));

        // Valid token succeeds, deletes token file, and marks AuthInitialized = '1'
        var okResult = await _authService.CompleteInitialSetupAsync(
            new SetupAdminRequest(token, "admin", "Correct Horse Battery Staple!", "Primary Admin"),
            "127.0.0.1");
        Assert.True(okResult.Success);
        Assert.Equal(StatusCodes.Status200OK, okResult.StatusCode);
        Assert.NotNull(okResult.User);
        Assert.Equal("Admin", okResult.User!.Role);
        Assert.False(File.Exists(_tokenPath));
        Assert.False(await _authService.IsSetupRequiredAsync());

        // Calling EnsureBootstrapTokenIfNeededAsync after setup does not recreate the file
        await _authService.EnsureBootstrapTokenIfNeededAsync();
        Assert.False(File.Exists(_tokenPath));

        // Re-attempting setup even if a rogue token file is placed returns 409 Conflict
        await File.WriteAllTextAsync(_tokenPath, "new-rogue-token");
        var secondResult = await _authService.CompleteInitialSetupAsync(
            new SetupAdminRequest("new-rogue-token", "admin2", "Another Strong Passphrase!", "Admin 2"),
            "127.0.0.1");
        Assert.False(secondResult.Success);
        Assert.Equal(StatusCodes.Status409Conflict, secondResult.StatusCode);
    }

    [Fact]
    public async Task AdminLogin_SuccessAndLockoutAfterFiveWrongAttempts()
    {
        await InitializeAsync();
        string token = (await File.ReadAllTextAsync(_tokenPath)).Trim();
        const string passphrase = "Correct Horse Battery Staple!";

        var setup = await _authService.CompleteInitialSetupAsync(
            new SetupAdminRequest(token, "admin", passphrase, "Admin"),
            "127.0.0.1");
        Assert.True(setup.Success);

        // Case-insensitive username login succeeds
        var loginOk = await _authService.AuthenticateAsync("ADMIN", passphrase, "127.0.0.1");
        Assert.True(loginOk.Success);
        Assert.Equal(StatusCodes.Status200OK, loginOk.StatusCode);
        Assert.NotNull(loginOk.User);

        // Unknown username returns 401
        var unknown = await _authService.AuthenticateAsync("nobody", passphrase, "127.0.0.1");
        Assert.False(unknown.Success);
        Assert.Equal(StatusCodes.Status401Unauthorized, unknown.StatusCode);

        // 4 failed attempts return 401
        for (int i = 1; i <= 4; i++)
        {
            var fail = await _authService.AuthenticateAsync("admin", "Wrong Passphrase Attempt!", "127.0.0.1");
            Assert.False(fail.Success);
            Assert.Equal(StatusCodes.Status401Unauthorized, fail.StatusCode);
        }

        // 5th failed attempt triggers 15-min lockout (429)
        var fifthFail = await _authService.AuthenticateAsync("admin", "Wrong Passphrase Attempt!", "127.0.0.1");
        Assert.False(fifthFail.Success);
        Assert.Equal(StatusCodes.Status429TooManyRequests, fifthFail.StatusCode);

        // Even the correct password is rejected while locked out
        var lockedOut = await _authService.AuthenticateAsync("admin", passphrase, "127.0.0.1");
        Assert.False(lockedOut.Success);
        Assert.Equal(StatusCodes.Status429TooManyRequests, lockedOut.StatusCode);
    }

    [Fact]
    public async Task ChangePassword_RotatesSecurityStamp_InvalidatingPreviousPrincipal()
    {
        await InitializeAsync();
        string token = (await File.ReadAllTextAsync(_tokenPath)).Trim();
        const string oldPass = "Old Strong Passphrase 2026!";
        const string newPass = "New Stronger Passphrase 2026!";

        var setup = await _authService.CompleteInitialSetupAsync(
            new SetupAdminRequest(token, "admin", oldPass, "Admin"),
            "127.0.0.1");
        Assert.True(setup.Success);

        var oldPrincipal = AuthService.BuildClaimsPrincipal(setup.User!, isPersistent: false);
        Assert.True(await _authService.ValidatePrincipalSecurityStampAsync(oldPrincipal));

        // Wrong current password fails
        var wrongChange = await _authService.ChangePasswordAsync(setup.User!.UserId, "incorrect-current-pass", newPass, "127.0.0.1");
        Assert.False(wrongChange.Success);
        Assert.True(await _authService.ValidatePrincipalSecurityStampAsync(oldPrincipal));

        // Valid password change rotates SecurityStamp
        var okChange = await _authService.ChangePasswordAsync(setup.User.UserId, oldPass, newPass, "127.0.0.1");
        Assert.True(okChange.Success);
        Assert.NotNull(okChange.UpdatedUser);
        Assert.NotEqual(setup.User.SecurityStamp, okChange.UpdatedUser!.SecurityStamp);

        // Old principal is now invalid
        Assert.False(await _authService.ValidatePrincipalSecurityStampAsync(oldPrincipal));

        // New principal built from updated user is valid
        var newPrincipal = AuthService.BuildClaimsPrincipal(okChange.UpdatedUser, isPersistent: true);
        Assert.True(await _authService.ValidatePrincipalSecurityStampAsync(newPrincipal));

        // Old password no longer authenticates; new password does
        var oldLogin = await _authService.AuthenticateAsync("admin", oldPass, "127.0.0.1");
        Assert.False(oldLogin.Success);
        var newLogin = await _authService.AuthenticateAsync("admin", newPass, "127.0.0.1");
        Assert.True(newLogin.Success);
    }

    [Fact]
    public async Task PasswordPolicy_EnforcesLengthCommonWeakAndPreservesWhitespace()
    {
        // Too short (< 12)
        var (shortValid, _) = PasswordPolicyValidator.Validate("short123456"); // 11 chars
        Assert.False(shortValid);

        // Too long (> 128)
        var (longValid, _) = PasswordPolicyValidator.Validate(new string('a', 127) + "bc"); // 129 chars
        Assert.False(longValid);

        // Repeated single character
        var (repeatValid, _) = PasswordPolicyValidator.Validate(new string('x', 16));
        Assert.False(repeatValid);

        // Common weak password
        var (commonValid, _) = PasswordPolicyValidator.Validate("password1234");
        Assert.False(commonValid);

        // Matches username
        var (userMatchValid, _) = PasswordPolicyValidator.Validate("administrator1", username: "administrator1");
        Assert.False(userMatchValid);

        // Spaces preserved (leading, trailing, internal)
        const string spacedPassphrase = "  spaces are   preserved  ";
        var (spacedValid, spacedErr) = PasswordPolicyValidator.Validate(spacedPassphrase, "admin", "Admin");
        Assert.True(spacedValid, spacedErr);

        await InitializeAsync();
        string token = (await File.ReadAllTextAsync(_tokenPath)).Trim();

        var setup = await _authService.CompleteInitialSetupAsync(
            new SetupAdminRequest(token, "admin", spacedPassphrase, "Admin"),
            "127.0.0.1");
        Assert.True(setup.Success);

        // Exact spaced passphrase logs in; trimmed version fails
        var exactLogin = await _authService.AuthenticateAsync("admin", spacedPassphrase, "127.0.0.1");
        Assert.True(exactLogin.Success);

        var trimmedLogin = await _authService.AuthenticateAsync("admin", spacedPassphrase.Trim(), "127.0.0.1");
        Assert.False(trimmedLogin.Success);
    }

    [Fact]
    public async Task IsAdmin_And_GetAuthStatus_DistinguishAdminFromGuest()
    {
        await InitializeAsync();

        // Unauthenticated Guest before setup
        var guestNull = AuthService.IsAdmin(null);
        Assert.False(guestNull);

        var preSetupStatus = await _authService.GetAuthStatusAsync(null);
        Assert.True(preSetupStatus.IsSetupRequired);
        Assert.False(preSetupStatus.IsAdmin);
        Assert.Equal("Guest", preSetupStatus.Role);
        Assert.Equal("Guest", preSetupStatus.DisplayName);

        // Complete setup
        string token = (await File.ReadAllTextAsync(_tokenPath)).Trim();
        var setup = await _authService.CompleteInitialSetupAsync(
            new SetupAdminRequest(token, "admin", "Strong Guest Test Pass!", "Trip Organizer"),
            "127.0.0.1");
        Assert.True(setup.Success);

        // Unauthenticated Guest after setup
        var guestStatus = await _authService.GetAuthStatusAsync(new ClaimsPrincipal(new ClaimsIdentity()));
        Assert.False(guestStatus.IsSetupRequired);
        Assert.False(guestStatus.IsAdmin);
        Assert.Equal("Guest", guestStatus.Role);

        // Non-Admin authenticated identity is still not Admin
        var nonAdminIdentity = new ClaimsIdentity([new Claim(ClaimTypes.Role, "Guest")], "TestAuth");
        Assert.False(AuthService.IsAdmin(new ClaimsPrincipal(nonAdminIdentity)));

        // Authenticated Admin
        var adminPrincipal = AuthService.BuildClaimsPrincipal(setup.User!, isPersistent: false);
        Assert.True(AuthService.IsAdmin(adminPrincipal));

        var adminStatus = await _authService.GetAuthStatusAsync(adminPrincipal);
        Assert.False(adminStatus.IsSetupRequired);
        Assert.True(adminStatus.IsAdmin);
        Assert.Equal("Admin", adminStatus.Role);
        Assert.Equal("Trip Organizer", adminStatus.DisplayName);
    }

    [Fact]
    public async Task SecurityAuditService_LogsEventsAndRedactsSecrets()
    {
        await InitializeAsync();

        await _auditService.LogEventAsync(
            "TEST_EVENT",
            "Denied",
            actorUsername: "admin",
            sourceIp: "127.0.0.1",
            details: "Rejected request with password=SuperSecret123 token=abc123xyz Bearer my-jwt-token");

        var logs = await _auditService.GetRecentLogsAsync(limit: 10, eventType: "TEST_EVENT");
        Assert.Single(logs);
        Assert.DoesNotContain("SuperSecret123", logs[0].Details);
        Assert.DoesNotContain("abc123xyz", logs[0].Details);
        Assert.DoesNotContain("my-jwt-token", logs[0].Details);
        Assert.Contains("[REDACTED]", logs[0].Details);
    }

    [Fact]
    public async Task CsrfAndOriginMiddleware_EnforcesHeaderAndSameOriginOnMutatingApiRequests()
    {
        await InitializeAsync();

        bool nextCalled = false;
        var middleware = new CsrfAndOriginMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        // 1. Mutating POST without X-Splitwise-Request is rejected (403)
        var missingHeaderCtx = new DefaultHttpContext();
        missingHeaderCtx.Request.Method = HttpMethods.Post;
        missingHeaderCtx.Request.Path = "/api/events";
        missingHeaderCtx.Request.Scheme = "https";
        missingHeaderCtx.Request.Host = new HostString("localhost", 5001);
        missingHeaderCtx.Request.Headers.Origin = "https://localhost:5001";
        missingHeaderCtx.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(missingHeaderCtx, _auditService);
        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status403Forbidden, missingHeaderCtx.Response.StatusCode);

        // 2. Mutating POST with mismatched Origin is rejected (403)
        var badOriginCtx = new DefaultHttpContext();
        badOriginCtx.Request.Method = HttpMethods.Post;
        badOriginCtx.Request.Path = "/api/events";
        badOriginCtx.Request.Scheme = "https";
        badOriginCtx.Request.Host = new HostString("localhost", 5001);
        badOriginCtx.Request.Headers.Origin = "https://evil.example.com";
        badOriginCtx.Request.Headers[CsrfAndOriginMiddleware.CsrfHeaderName] = "1";
        badOriginCtx.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(badOriginCtx, _auditService);
        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status403Forbidden, badOriginCtx.Response.StatusCode);

        // 3. Mutating POST with matching Origin and X-Splitwise-Request: 1 passes
        var validPostCtx = new DefaultHttpContext();
        validPostCtx.Request.Method = HttpMethods.Post;
        validPostCtx.Request.Path = "/api/events";
        validPostCtx.Request.Scheme = "https";
        validPostCtx.Request.Host = new HostString("localhost", 5001);
        validPostCtx.Request.Headers.Origin = "https://localhost:5001";
        validPostCtx.Request.Headers[CsrfAndOriginMiddleware.CsrfHeaderName] = "1";

        await middleware.InvokeAsync(validPostCtx, _auditService);
        Assert.True(nextCalled);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_testRootDir))
            {
                Directory.Delete(_testRootDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}
