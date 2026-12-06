using System.Data.Common;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Splitwise.Web.Data;
using Splitwise.Web.Models;

namespace Splitwise.Web.Services;

public sealed class AuthService
{
    public const int MaxFailedAttempts = 5;
    public const int LockoutMinutes = 15;
    public const int PersistentAbsoluteMaxDays = 180;
    public const int SessionAbsoluteMaxHours = 24;

    public const string ClaimUserId = "sw:uid";
    public const string ClaimSecurityStamp = "sw:stamp";
    public const string ClaimIssuedAtUtc = "sw:iat";
    public const string ClaimPersistent = "sw:persist";
    public const string ClaimDisplayName = "sw:display";

    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SecurityAuditService _auditService;
    private readonly ILogger<AuthService> _logger;
    private readonly PasswordHasher<UserEntity> _hasher;
    private readonly string _dummyHash;
    private readonly bool _requireHttps;
    private readonly SemaphoreSlim _setupMutex = new(1, 1);

    public string SetupTokenFilePath { get; }

    public AuthService(
        SqliteConnectionFactory connectionFactory,
        SecurityAuditService auditService,
        IConfiguration configuration,
        ILogger<AuthService> logger)
    {
        _connectionFactory = connectionFactory;
        _auditService = auditService;
        _logger = logger;
        _requireHttps = configuration.GetValue<bool>("Splitwise:RequireHttps");

        _hasher = new PasswordHasher<UserEntity>(Options.Create(new PasswordHasherOptions
        {
            CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV3
        }));
        _dummyHash = _hasher.HashPassword(new UserEntity { Username = "dummy" }, "DummyTimingBalancePassphrase!2026");

        string? configuredTokenPath = configuration["Splitwise:SetupTokenPath"];
        if (string.IsNullOrWhiteSpace(configuredTokenPath)
            || (!OperatingSystem.IsWindows() && configuredTokenPath.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase)))
        {
            string dbDir = Path.GetDirectoryName(_connectionFactory.DatabasePath) ?? AppContext.BaseDirectory;
            SetupTokenFilePath = Path.Combine(dbDir, "setup-token.txt");
        }
        else
        {
            SetupTokenFilePath = configuredTokenPath;
        }
    }

    public async Task EnsureBootstrapTokenIfNeededAsync(CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        bool setupRequired = await IsSetupRequiredCoreAsync(conn);

        if (!setupRequired)
        {
            TryDeleteFileQuietly(SetupTokenFilePath);
            return;
        }

        if (!File.Exists(SetupTokenFilePath) || string.IsNullOrWhiteSpace(await File.ReadAllTextAsync(SetupTokenFilePath, ct)))
        {
            string? dir = Path.GetDirectoryName(SetupTokenFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            byte[] bytes = RandomNumberGenerator.GetBytes(32);
            string token = Convert.ToBase64String(bytes)
                .Replace('+', '-')
                .Replace('/', '_')
                .TrimEnd('=');

            await File.WriteAllTextAsync(SetupTokenFilePath, token + Environment.NewLine, Encoding.UTF8, ct);
            _logger.LogWarning(
                "First-run Admin setup is required. A one-time bootstrap token has been written to {TokenPath}.",
                SetupTokenFilePath);
        }
    }

    public async Task<bool> IsSetupRequiredAsync(CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        return await IsSetupRequiredCoreAsync(conn);
    }

    private static async Task<bool> IsSetupRequiredCoreAsync(DbConnection conn, DbTransaction? tx = null)
    {
        int userCount = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Users;", transaction: tx);
        if (userCount > 0)
        {
            return false;
        }

        string? authInit = await conn.ExecuteScalarAsync<string?>(
            "SELECT Value FROM Settings WHERE Key = 'AuthInitialized' LIMIT 1;",
            transaction: tx);

        return !string.Equals(authInit, "1", StringComparison.Ordinal);
    }

    public static bool IsAdmin(ClaimsPrincipal? principal)
    {
        return principal?.Identity?.IsAuthenticated == true && principal.IsInRole("Admin");
    }

    public static long? GetUserId(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true) return null;
        string? raw = principal.FindFirstValue(ClaimUserId);
        return long.TryParse(raw, out long userId) ? userId : null;
    }

    public async Task<AuthStatusDto> GetAuthStatusAsync(ClaimsPrincipal? principal, CancellationToken ct = default)
    {
        bool setupRequired = await IsSetupRequiredAsync(ct);
        if (setupRequired || !IsAdmin(principal))
        {
            return new AuthStatusDto(setupRequired, false, "Guest", "Guest", _requireHttps);
        }

        string displayName = principal!.FindFirstValue(ClaimDisplayName)
            ?? principal!.FindFirstValue(ClaimTypes.Name)
            ?? "Administrator";

        return new AuthStatusDto(false, true, "Admin", displayName, _requireHttps);
    }

    public async Task<(bool Success, int StatusCode, string? Error, UserEntity? User)> CompleteInitialSetupAsync(
        SetupAdminRequest req,
        string? sourceIp,
        CancellationToken ct = default)
    {
        await _setupMutex.WaitAsync(ct);
        try
        {
            if (string.IsNullOrWhiteSpace(req.SetupToken) || !File.Exists(SetupTokenFilePath))
            {
                await _auditService.LogEventAsync("SETUP_FAILED", "Denied", sourceIp: sourceIp, details: "Missing setup token", ct: ct);
                return (false, StatusCodes.Status403Forbidden, "Invalid or missing host setup token.", null);
            }

            string expectedToken = (await File.ReadAllTextAsync(SetupTokenFilePath, ct)).Trim();
            string providedToken = req.SetupToken.Trim();

            byte[] expectedBytes = Encoding.UTF8.GetBytes(expectedToken);
            byte[] providedBytes = Encoding.UTF8.GetBytes(providedToken);
            if (expectedBytes.Length == 0 || !CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes))
            {
                await _auditService.LogEventAsync("SETUP_FAILED", "Denied", sourceIp: sourceIp, details: "Setup token mismatch", ct: ct);
                return (false, StatusCodes.Status403Forbidden, "Invalid or missing host setup token.", null);
            }

            string username = string.IsNullOrWhiteSpace(req.Username) ? "admin" : req.Username.Trim();
            if (username.Length is < 2 or > 64 || username.Any(char.IsWhiteSpace) || username.Any(char.IsControl))
            {
                return (false, StatusCodes.Status400BadRequest, "Username must be 2–64 characters with no whitespace.", null);
            }

            string displayName = string.IsNullOrWhiteSpace(req.DisplayName) ? "Administrator" : req.DisplayName.Trim();

            var (valid, err) = PasswordPolicyValidator.Validate(req.Password, username, displayName);
            if (!valid)
            {
                return (false, StatusCodes.Status400BadRequest, err, null);
            }

            await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            bool stillRequired = await IsSetupRequiredCoreAsync(conn, tx);
            if (!stillRequired)
            {
                await tx.RollbackAsync(ct);
                return (false, StatusCodes.Status409Conflict, "Initial setup has already been completed.", null);
            }

            var adminUser = new UserEntity
            {
                Username = username,
                DisplayName = displayName,
                Role = "Admin",
                SecurityStamp = Guid.NewGuid().ToString("N"),
                IsActive = true
            };
            adminUser.PasswordHash = _hasher.HashPassword(adminUser, req.Password);

            const string insertSql =
                """
                INSERT INTO Users (
                    Username, PasswordHash, DisplayName, Role, SecurityStamp,
                    FailedLoginAttempts, LockoutEndUtc, IsActive, CreatedAt, UpdatedAt
                ) VALUES (
                    @Username, @PasswordHash, @DisplayName, @Role, @SecurityStamp,
                    0, NULL, 1, datetime('now'), datetime('now')
                );
                SELECT last_insert_rowid();
                """;

            adminUser.UserId = await conn.ExecuteScalarAsync<long>(insertSql, adminUser, tx);

            await conn.ExecuteAsync(
                "INSERT INTO Settings (Key, Value) VALUES ('AuthInitialized', '1') ON CONFLICT(Key) DO UPDATE SET Value = '1';",
                transaction: tx);

            await tx.CommitAsync(ct);

            TryDeleteFileQuietly(SetupTokenFilePath);
            await _auditService.LogEventAsync(
                "SETUP_COMPLETED",
                "Success",
                actorUsername: adminUser.Username,
                sourceIp: sourceIp,
                details: "Initial Admin account created",
                ct: ct);

            return (true, StatusCodes.Status200OK, null, adminUser);
        }
        finally
        {
            _setupMutex.Release();
        }
    }

    public async Task<(bool Success, int StatusCode, string? Error, UserEntity? User)> AuthenticateAsync(
        string username,
        string password,
        string? sourceIp,
        CancellationToken ct = default)
    {
        const string genericInvalidError = "Invalid username or password.";
        const string genericLockedError = "Sign-in temporarily throttled or credentials invalid. Please wait before retrying.";

        string normalizedUsername = (username ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(normalizedUsername) || string.IsNullOrEmpty(password))
        {
            return (false, StatusCodes.Status401Unauthorized, genericInvalidError, null);
        }

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        var user = await conn.QueryFirstOrDefaultAsync<UserEntity>(
            "SELECT * FROM Users WHERE Username = @Username COLLATE NOCASE LIMIT 1;",
            new { Username = normalizedUsername });

        if (user is null)
        {
            // Equalize timing to avoid username enumeration
            _hasher.VerifyHashedPassword(new UserEntity { Username = normalizedUsername }, _dummyHash, password);
            await _auditService.LogEventAsync("LOGIN_FAILURE", "Failure", actorUsername: normalizedUsername, sourceIp: sourceIp, details: "Unknown username", ct: ct);
            return (false, StatusCodes.Status401Unauthorized, genericInvalidError, null);
        }

        if (!user.IsActive)
        {
            _hasher.VerifyHashedPassword(user, _dummyHash, password);
            await _auditService.LogEventAsync("LOGIN_FAILURE", "Denied", actorUsername: user.Username, sourceIp: sourceIp, details: "Inactive account", ct: ct);
            return (false, StatusCodes.Status401Unauthorized, genericInvalidError, null);
        }

        if (!string.IsNullOrWhiteSpace(user.LockoutEndUtc) &&
            DateTime.TryParse(user.LockoutEndUtc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime lockoutEnd) &&
            lockoutEnd > DateTime.UtcNow)
        {
            await _auditService.LogEventAsync("LOGIN_FAILURE", "Denied", actorUsername: user.Username, sourceIp: sourceIp, details: "Account currently locked", ct: ct);
            return (false, StatusCodes.Status429TooManyRequests, genericLockedError, null);
        }

        var verifyResult = _hasher.VerifyHashedPassword(user, user.PasswordHash, password);
        if (verifyResult == PasswordVerificationResult.Failed)
        {
            var updatedLockout = await conn.QuerySingleAsync<(int FailedLoginAttempts, string? LockoutEndUtc)>(
                """
                UPDATE Users
                SET FailedLoginAttempts = FailedLoginAttempts + 1,
                    LockoutEndUtc = CASE
                        WHEN FailedLoginAttempts + 1 >= @MaxAttempts THEN datetime('now', @LockoutModifier)
                        ELSE LockoutEndUtc
                    END,
                    UpdatedAt = datetime('now')
                WHERE UserId = @UserId
                RETURNING FailedLoginAttempts, LockoutEndUtc;
                """,
                new
                {
                    user.UserId,
                    MaxAttempts = MaxFailedAttempts,
                    LockoutModifier = $"+{LockoutMinutes} minutes"
                });

            await _auditService.LogEventAsync(
                "LOGIN_FAILURE",
                "Failure",
                actorUsername: user.Username,
                sourceIp: sourceIp,
                details: $"Failed attempt {updatedLockout.FailedLoginAttempts}",
                ct: ct);

            if (updatedLockout.FailedLoginAttempts >= MaxFailedAttempts)
            {
                await _auditService.LogEventAsync(
                    "ACCOUNT_LOCKED",
                    "Failure",
                    actorUsername: user.Username,
                    sourceIp: sourceIp,
                    details: $"Locked for {LockoutMinutes} minutes",
                    ct: ct);
                return (false, StatusCodes.Status429TooManyRequests, genericLockedError, null);
            }

            return (false, StatusCodes.Status401Unauthorized, genericInvalidError, null);
        }

        string? upgradedHash = verifyResult == PasswordVerificationResult.SuccessRehashNeeded
            ? _hasher.HashPassword(user, password)
            : null;

        await conn.ExecuteAsync(
            """
            UPDATE Users
            SET FailedLoginAttempts = 0,
                LockoutEndUtc = NULL,
                LastLoginAt = datetime('now'),
                PasswordHash = COALESCE(@UpgradedHash, PasswordHash),
                UpdatedAt = datetime('now')
            WHERE UserId = @UserId;
            """,
            new { user.UserId, UpgradedHash = upgradedHash });

        if (upgradedHash is not null)
        {
            user.PasswordHash = upgradedHash;
        }

        await _auditService.LogEventAsync("LOGIN_SUCCESS", "Success", actorUsername: user.Username, sourceIp: sourceIp, ct: ct);
        return (true, StatusCodes.Status200OK, null, user);
    }

    public static ClaimsPrincipal BuildClaimsPrincipal(UserEntity user, bool isPersistent)
    {
        var claims = new List<Claim>
        {
            new(ClaimUserId, user.UserId.ToString(CultureInfo.InvariantCulture)),
            new(ClaimTypes.Name, user.Username),
            new(ClaimDisplayName, user.DisplayName),
            new(ClaimTypes.Role, user.Role),
            new(ClaimSecurityStamp, user.SecurityStamp),
            new(ClaimIssuedAtUtc, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)),
            new(ClaimPersistent, isPersistent ? "1" : "0")
        };

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        return new ClaimsPrincipal(identity);
    }

    public async Task<bool> ValidatePrincipalSecurityStampAsync(ClaimsPrincipal? principal, CancellationToken ct = default)
    {
        if (principal?.Identity?.IsAuthenticated != true) return false;

        string? uidRaw = principal.FindFirstValue(ClaimUserId);
        string? claimStamp = principal.FindFirstValue(ClaimSecurityStamp);
        string? claimRole = principal.FindFirstValue(ClaimTypes.Role);
        string? issuedAtRaw = principal.FindFirstValue(ClaimIssuedAtUtc);
        bool isPersistent = principal.FindFirstValue(ClaimPersistent) == "1";

        if (!long.TryParse(uidRaw, out long userId) || string.IsNullOrEmpty(claimStamp))
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(issuedAtRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset issuedAt))
        {
            return false;
        }

        TimeSpan age = DateTimeOffset.UtcNow - issuedAt;
        TimeSpan maxAllowed = isPersistent
            ? TimeSpan.FromDays(PersistentAbsoluteMaxDays)
            : TimeSpan.FromHours(SessionAbsoluteMaxHours);

        if (age < TimeSpan.FromMinutes(-5) || age > maxAllowed)
        {
            return false;
        }

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        var dbUser = await conn.QueryFirstOrDefaultAsync<UserEntity>(
            "SELECT UserId, Role, SecurityStamp, IsActive FROM Users WHERE UserId = @UserId LIMIT 1;",
            new { UserId = userId });

        if (dbUser is null || !dbUser.IsActive)
        {
            return false;
        }

        if (!string.Equals(dbUser.SecurityStamp, claimStamp, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(dbUser.Role, claimRole, StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    public async Task<(bool Success, string? Error, UserEntity? UpdatedUser)> ChangePasswordAsync(
        long userId,
        string currentPassword,
        string newPassword,
        string? sourceIp,
        CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        var user = await conn.QueryFirstOrDefaultAsync<UserEntity>(
            "SELECT * FROM Users WHERE UserId = @UserId LIMIT 1;",
            new { UserId = userId });

        if (user is null || !user.IsActive)
        {
            return (false, "Account not found or inactive.", null);
        }

        if (_hasher.VerifyHashedPassword(user, user.PasswordHash, currentPassword ?? string.Empty) == PasswordVerificationResult.Failed)
        {
            await _auditService.LogEventAsync(
                "PASSWORD_CHANGE_FAILED",
                "Failure",
                actorUsername: user.Username,
                sourceIp: sourceIp,
                details: "Current password mismatch",
                ct: ct);
            return (false, "Current passphrase is incorrect.", null);
        }

        var (valid, err) = PasswordPolicyValidator.Validate(newPassword, user.Username, user.DisplayName);
        if (!valid)
        {
            return (false, err, null);
        }

        string newHash = _hasher.HashPassword(user, newPassword);
        string newStamp = Guid.NewGuid().ToString("N");

        await conn.ExecuteAsync(
            "UPDATE Users SET PasswordHash = @Hash, SecurityStamp = @Stamp, UpdatedAt = datetime('now') WHERE UserId = @UserId;",
            new { Hash = newHash, Stamp = newStamp, user.UserId });

        user.PasswordHash = newHash;
        user.SecurityStamp = newStamp;

        await _auditService.LogEventAsync(
            "PASSWORD_CHANGED",
            "Success",
            actorUsername: user.Username,
            sourceIp: sourceIp,
            details: "Admin passphrase rotated; prior sessions revoked",
            ct: ct);

        return (true, null, user);
    }

    public async Task<bool> VerifyStepUpPasswordAsync(
        long userId,
        string? password,
        string? sourceIp,
        string operationName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(password))
        {
            await _auditService.LogEventAsync(
                "STEPUP_FAILED",
                "Denied",
                sourceIp: sourceIp,
                details: $"Missing step-up password for {operationName}",
                ct: ct);
            return false;
        }

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        var user = await conn.QueryFirstOrDefaultAsync<UserEntity>(
            "SELECT * FROM Users WHERE UserId = @UserId AND IsActive = 1 LIMIT 1;",
            new { UserId = userId });

        if (user is null) return false;

        var res = _hasher.VerifyHashedPassword(user, user.PasswordHash, password);
        if (res == PasswordVerificationResult.Failed)
        {
            await _auditService.LogEventAsync(
                "STEPUP_FAILED",
                "Failure",
                actorUsername: user.Username,
                sourceIp: sourceIp,
                details: $"Incorrect step-up password for {operationName}",
                ct: ct);
            return false;
        }

        return true;
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
