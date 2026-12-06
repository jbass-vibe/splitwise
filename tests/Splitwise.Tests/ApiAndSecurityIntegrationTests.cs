using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Splitwise.Web.Models;
using Xunit;

namespace Splitwise.Tests;

public sealed class ApiAndSecurityIntegrationTests : IDisposable
{
    private const string CsrfHeader = "X-Splitwise-Request";
    private const string AdminUsername = "admin";
    private const string AdminPassphrase = "Correct Horse Battery Staple 2026!";

    private readonly string _tempRoot;
    private readonly string _dbPath;
    private readonly string _backupDir;
    private readonly string _keysDir;
    private readonly string _setupTokenPath;
    private readonly SplitwiseApiFactory _factory;

    public ApiAndSecurityIntegrationTests()
    {
        _tempRoot = Path.Combine(AppContext.BaseDirectory, "test_runs", "api_" + Guid.NewGuid().ToString("N"));
        _dbPath = Path.Combine(_tempRoot, "splitwise_api.db");
        _backupDir = Path.Combine(_tempRoot, "Backups");
        _keysDir = Path.Combine(_tempRoot, "keys");
        _setupTokenPath = Path.Combine(_tempRoot, "setup-token.txt");

        Directory.CreateDirectory(_tempRoot);
        _factory = new SplitwiseApiFactory(_dbPath, _backupDir, _keysDir, _setupTokenPath);
    }

    [Fact]
    public async Task AuthLifecycle_SetupLoginChangePasswordAndLogout_WorksEndToEnd()
    {
        using var guestClient = CreateClient(handleCookies: true);

        // 1. Initial status is Guest + setup required
        var status1 = await guestClient.GetFromJsonAsync<AuthStatusDto>("/api/auth/status");
        Assert.NotNull(status1);
        Assert.True(status1.IsSetupRequired);
        Assert.False(status1.IsAdmin);
        Assert.Equal("Guest", status1.Role);

        // 2. Wrong setup token is rejected with 403
        var badSetupResp = await PostJsonWithCsrfAsync(guestClient, "/api/auth/setup", new SetupAdminRequest(
            SetupToken: "wrong-token",
            Username: AdminUsername,
            Password: AdminPassphrase,
            DisplayName: "Admin"));
        Assert.Equal(HttpStatusCode.Forbidden, badSetupResp.StatusCode);

        // 3. Valid setup token from host file succeeds
        string setupToken = (await File.ReadAllTextAsync(_setupTokenPath)).Trim();
        var setupResp = await PostJsonWithCsrfAsync(guestClient, "/api/auth/setup", new SetupAdminRequest(
            SetupToken: setupToken,
            Username: AdminUsername,
            Password: AdminPassphrase,
            DisplayName: "Household Admin"));
        Assert.Equal(HttpStatusCode.OK, setupResp.StatusCode);
        Assert.False(File.Exists(_setupTokenPath));

        // 4. Login sets HttpOnly cookie & unlocks Admin status
        var loginResp = await PostJsonWithCsrfAsync(guestClient, "/api/auth/login", new LoginRequest(
            Username: AdminUsername,
            Password: AdminPassphrase,
            RememberMe: false));
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
        Assert.True(loginResp.Headers.TryGetValues("Set-Cookie", out var setCookies));
        string authCookie = setCookies.First(c => c.StartsWith("Splitwise.Auth=", StringComparison.Ordinal));
        Assert.Contains("httponly", authCookie, StringComparison.OrdinalIgnoreCase);

        var adminStatus = await guestClient.GetFromJsonAsync<AuthStatusDto>("/api/auth/status");
        Assert.NotNull(adminStatus);
        Assert.False(adminStatus.IsSetupRequired);
        Assert.True(adminStatus.IsAdmin);
        Assert.Equal("Admin", adminStatus.Role);
        Assert.Equal("Household Admin", adminStatus.DisplayName);

        // Save stale cookie header before password rotation
        string staleCookieValue = authCookie.Split(';', 2)[0];

        // 5. Change password rotates SecurityStamp and re-issues active cookie
        const string newPassphrase = "Another Strong Passphrase 2026!";
        var changeResp = await PostJsonWithCsrfAsync(guestClient, "/api/auth/change-password", new ChangePasswordRequest(
            CurrentPassword: AdminPassphrase,
            NewPassword: newPassphrase));
        Assert.Equal(HttpStatusCode.OK, changeResp.StatusCode);

        // Current session still works
        var auditResp = await guestClient.GetAsync("/api/admin/audit-logs");
        Assert.Equal(HttpStatusCode.OK, auditResp.StatusCode);

        // Stale cookie from before password change is rejected
        using var staleClient = CreateClient(handleCookies: false);
        staleClient.DefaultRequestHeaders.Add("Cookie", staleCookieValue);
        var staleResp = await staleClient.GetAsync("/api/admin/audit-logs");
        Assert.Equal(HttpStatusCode.Unauthorized, staleResp.StatusCode);

        // 6. Logout returns session cleanly to Guest
        var logoutResp = await PostJsonWithCsrfAsync(guestClient, "/api/auth/logout", new { });
        Assert.Equal(HttpStatusCode.OK, logoutResp.StatusCode);

        var postLogoutStatus = await guestClient.GetFromJsonAsync<AuthStatusDto>("/api/auth/status");
        Assert.NotNull(postLogoutStatus);
        Assert.False(postLogoutStatus.IsAdmin);
        Assert.Equal("Guest", postLogoutStatus.Role);

        var deniedAfterLogout = await guestClient.GetAsync("/api/admin/audit-logs");
        Assert.Equal(HttpStatusCode.Unauthorized, deniedAfterLogout.StatusCode);
    }

    [Fact]
    public async Task CsrfAndOriginMiddleware_RejectsMissingHeaderAndCrossOriginMutatingCalls()
    {
        await CompleteSetupAsync();
        using var adminClient = await LoginAsAdminAsync();
        using var guestClient = CreateClient(handleCookies: false);

        // Guest POST without X-Splitwise-Request -> 403
        var noHeaderGuest = await guestClient.PostAsJsonAsync("/api/attendees",
            new CreateAttendeeRequest("No Header", null, null, null, null));
        Assert.Equal(HttpStatusCode.Forbidden, noHeaderGuest.StatusCode);

        // Admin POST without X-Splitwise-Request -> 403
        var noHeaderAdmin = await adminClient.PostAsJsonAsync("/api/events",
            new CreateEventRequest("No Header Event", null, null, null, "USD", null, true, null));
        Assert.Equal(HttpStatusCode.Forbidden, noHeaderAdmin.StatusCode);

        // Cross-origin header even with X-Splitwise-Request -> 403
        using var crossOriginReq = new HttpRequestMessage(HttpMethod.Post, "/api/attendees")
        {
            Content = JsonContent.Create(new CreateAttendeeRequest("Cross Origin", null, null, null, null))
        };
        crossOriginReq.Headers.Add(CsrfHeader, "1");
        crossOriginReq.Headers.Add("Origin", "https://evil.example");
        var crossOriginResp = await guestClient.SendAsync(crossOriginReq);
        Assert.Equal(HttpStatusCode.Forbidden, crossOriginResp.StatusCode);
    }

    [Fact]
    public async Task GuestRbacAndHiddenEventIsolation_EnforcedAcrossAllEndpoints()
    {
        await CompleteSetupAsync();
        using var adminClient = await LoginAsAdminAsync();
        using var guestClient = CreateClient(handleCookies: false);

        // Seed attendees + 1 visible event + 1 hidden event as Admin
        var alice = await CreateAttendeeAsync(adminClient, "Alice", "@alice");
        var bob = await CreateAttendeeAsync(adminClient, "Bob", "@bob");
        var carol = await CreateAttendeeAsync(adminClient, "Carol", "@carol");

        var visibleEvent = await CreateEventAsync(adminClient, "Tahoe Trip", isGuestVisible: true, alice.AttendeeId, bob.AttendeeId);
        var hiddenEvent = await CreateEventAsync(adminClient, "Private Gift", isGuestVisible: false, alice.AttendeeId, carol.AttendeeId);

        // Admin adds an expense to the hidden event
        var hiddenExpResp = await PostJsonWithCsrfAsync(adminClient, $"/api/events/{hiddenEvent.EventId}/expenses", new CreateExpenseRequest(
            PayerAttendeeId: alice.AttendeeId,
            ExpenseDate: "2026-08-01",
            Title: "Secret Surprise",
            Category: "Gifts",
            ExpenseType: "Expense",
            SplitMode: "Equal",
            OriginalCurrencyCode: "USD",
            OriginalAmountMajor: 200.00m,
            ExchangeRateToUsd: null,
            Notes: null,
            Splits: [new SplitInputDto(alice.AttendeeId, null), new SplitInputDto(carol.AttendeeId, null)]));
        Assert.Equal(HttpStatusCode.Created, hiddenExpResp.StatusCode);

        // Guest lists events: sees ONLY Tahoe Trip
        var guestEvents = await guestClient.GetFromJsonAsync<List<EventSummaryDto>>("/api/events");
        Assert.NotNull(guestEvents);
        Assert.Single(guestEvents);
        Assert.Equal(visibleEvent.EventId, guestEvents[0].EventId);

        // Guest gets 404 on hidden event across all event-scoped routes
        Assert.Equal(HttpStatusCode.NotFound, (await guestClient.GetAsync($"/api/events/{hiddenEvent.EventId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await guestClient.GetAsync($"/api/events/{hiddenEvent.EventId}/expenses")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await guestClient.GetAsync($"/api/events/{hiddenEvent.EventId}/balances")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await guestClient.GetAsync($"/api/events/{hiddenEvent.EventId}/summary-text")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await guestClient.GetAsync($"/api/events/{hiddenEvent.EventId}/export-csv")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await guestClient.GetAsync($"/api/events/{hiddenEvent.EventId}/settlements")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await guestClient.GetAsync($"/api/events/{hiddenEvent.EventId}/exchange-rates")).StatusCode);

        // Guest gets 401 on Admin-only endpoints
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostJsonWithCsrfAsync(guestClient, "/api/events", new CreateEventRequest("X", null, null, null, "USD", null, true, null))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendWithCsrfAsync(guestClient, HttpMethod.Patch, $"/api/events/{visibleEvent.EventId}/visibility", new UpdateEventVisibilityRequest(false))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guestClient.GetAsync("/api/settlements/global")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostJsonWithCsrfAsync(guestClient, "/api/settlements/global", new CreateSettlementRequest(bob.AttendeeId, alice.AttendeeId, "2026-08-02", "USD", 10m, null, "Venmo", null))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guestClient.GetAsync("/api/admin/backups")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guestClient.GetAsync("/api/admin/import-accounts")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostJsonWithCsrfAsync(guestClient, $"/api/events/{visibleEvent.EventId}/csv/stage", new { })).StatusCode);

        // Guest global balances must NOT include hidden event or Carol
        var guestGlobal = await guestClient.GetFromJsonAsync<GlobalBalanceDto>("/api/balances/global");
        Assert.NotNull(guestGlobal);
        Assert.Single(guestGlobal.IncludedEventIds);
        Assert.Equal(visibleEvent.EventId, guestGlobal.IncludedEventIds[0]);
        Assert.DoesNotContain(guestGlobal.Balances, b => b.AttendeeId == carol.AttendeeId);

        // Admin global balances includes both events
        var adminGlobal = await adminClient.GetFromJsonAsync<GlobalBalanceDto>("/api/balances/global");
        Assert.NotNull(adminGlobal);
        Assert.Equal(2, adminGlobal.IncludedEventIds.Count);
        Assert.Contains(adminGlobal.Balances, b => b.AttendeeId == carol.AttendeeId);
    }

    [Fact]
    public async Task GuestWorkflow_CanAddAttendeesExpensesViewBalancesSummaryAndRecordSettlements()
    {
        await CompleteSetupAsync();
        using var adminClient = await LoginAsAdminAsync();
        using var guestClient = CreateClient(handleCookies: false);

        var alice = await CreateAttendeeAsync(adminClient, "Alice", "@alice");
        var visibleEvent = await CreateEventAsync(adminClient, "Dinner Out", isGuestVisible: true, alice.AttendeeId);

        // Guest views currencies
        var currencies = await guestClient.GetFromJsonAsync<List<CurrencyInfo>>("/api/currencies");
        Assert.NotNull(currencies);
        Assert.Contains(currencies, c => c.Code == "USD");
        Assert.Contains(currencies, c => c.Code == "JPY" && c.DecimalPlaces == 0);

        // Guest creates a new attendee and assigns them to the visible event
        var guestCreatedAtt = await CreateAttendeeAsync(guestClient, "Dave", "@dave");
        var addToEventResp = await PostJsonWithCsrfAsync(guestClient, $"/api/events/{visibleEvent.EventId}/attendees",
            new AddEventAttendeeRequest(guestCreatedAtt.AttendeeId, null, null, null, IsDefaultParticipant: true));
        Assert.Equal(HttpStatusCode.OK, addToEventResp.StatusCode);

        // Guest adds a manual expense ($90.00 split equally between Alice & Dave -> $45 each)
        var createExpResp = await PostJsonWithCsrfAsync(guestClient, $"/api/events/{visibleEvent.EventId}/expenses",
            new CreateExpenseRequest(
                PayerAttendeeId: alice.AttendeeId,
                ExpenseDate: "2026-08-05",
                Title: "Sushi Dinner",
                Category: "Dining",
                ExpenseType: "Expense",
                SplitMode: "Equal",
                OriginalCurrencyCode: "USD",
                OriginalAmountMajor: 90.00m,
                ExchangeRateToUsd: null,
                Notes: "Group dinner",
                Splits: []));
        Assert.Equal(HttpStatusCode.Created, createExpResp.StatusCode);
        var createdExpense = await createExpResp.Content.ReadFromJsonAsync<ExpenseResponseDto>();
        Assert.NotNull(createdExpense);
        Assert.Equal(9000, createdExpense.SignedBaseUsdCents);

        // Guest edits the expense to $100.00
        var editExpResp = await SendWithCsrfAsync(guestClient, HttpMethod.Put,
            $"/api/events/{visibleEvent.EventId}/expenses/{createdExpense.ExpenseId}",
            new UpdateExpenseRequest(
                PayerAttendeeId: alice.AttendeeId,
                ExpenseDate: "2026-08-05",
                Title: "Sushi Dinner + Dessert",
                Category: "Dining",
                ExpenseType: "Expense",
                SplitMode: "Equal",
                OriginalCurrencyCode: "USD",
                OriginalAmountMajor: 100.00m,
                ExchangeRateToUsd: null,
                Notes: "Updated",
                Splits: []));
        Assert.Equal(HttpStatusCode.OK, editExpResp.StatusCode);

        // Guest checks balances & summary text
        var balances = await guestClient.GetFromJsonAsync<EventBalanceDto>($"/api/events/{visibleEvent.EventId}/balances");
        Assert.NotNull(balances);
        Assert.Equal(10000, balances.TotalSpendUsdCents);
        Assert.Single(balances.SuggestedTransfers);
        Assert.Equal(guestCreatedAtt.AttendeeId, balances.SuggestedTransfers[0].FromAttendeeId);
        Assert.Equal(alice.AttendeeId, balances.SuggestedTransfers[0].ToAttendeeId);
        Assert.Equal(5000, balances.SuggestedTransfers[0].AmountUsdCents);

        string summaryText = await guestClient.GetStringAsync($"/api/events/{visibleEvent.EventId}/summary-text");
        Assert.Contains("Dinner Out", summaryText);
        Assert.Contains("Dave -> Alice: $50.00", summaryText);

        // Guest records per-event settlement for $50.00
        var settleResp = await PostJsonWithCsrfAsync(guestClient, $"/api/events/{visibleEvent.EventId}/settlements",
            new CreateSettlementRequest(
                FromAttendeeId: guestCreatedAtt.AttendeeId,
                ToAttendeeId: alice.AttendeeId,
                SettlementDate: "2026-08-06",
                CurrencyCode: "USD",
                OriginalAmountMajor: 50.00m,
                ExchangeRateToUsd: null,
                PaymentMethod: "Venmo",
                Notes: "Paid!"));
        Assert.Equal(HttpStatusCode.Created, settleResp.StatusCode);

        var settledBalances = await guestClient.GetFromJsonAsync<EventBalanceDto>($"/api/events/{visibleEvent.EventId}/balances");
        Assert.NotNull(settledBalances);
        Assert.Empty(settledBalances.SuggestedTransfers);
    }

    [Fact]
    public async Task GuestPrivacyBoundary_CsvImportProvenanceNeverLeaksInJsonOrCsvExport()
    {
        await CompleteSetupAsync();
        using var adminClient = await LoginAsAdminAsync();
        using var guestClient = CreateClient(handleCookies: false);

        var alice = await CreateAttendeeAsync(adminClient, "Alice", "@alice");
        var bob = await CreateAttendeeAsync(adminClient, "Bob", "@bob");
        var visibleEvent = await CreateEventAsync(adminClient, "NYC Weekend", isGuestVisible: true, alice.AttendeeId, bob.AttendeeId);

        // Admin creates an import account preset
        var presetResp = await PostJsonWithCsrfAsync(adminClient, "/api/admin/import-accounts",
            new CreateImportAccountRequest("Chase Sapphire Reserve", "Chase", alice.AttendeeId));
        Assert.Equal(HttpStatusCode.Created, presetResp.StatusCode);

        // Admin stages a Chase CSV
        const string chaseCsv =
            """
            Transaction Date,Post Date,Description,Category,Type,Amount,Memo
            08/10/2026,08/11/2026,UBER *TRIP 8842,Travel,Sale,-42.50,
            08/11/2026,08/11/2026,AUTOMATIC PAYMENT - THANK YOU,,Payment,500.00,
            """;

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("Chase"), "institution");
        form.Add(new StringContent("Chase Sapphire Reserve"), "accountLabel");
        form.Add(new StringContent(alice.AttendeeId.ToString()), "defaultPayerAttendeeId");
        var fileBytes = new ByteArrayContent(Encoding.UTF8.GetBytes(chaseCsv));
        fileBytes.Headers.ContentType = MediaTypeHeaderValue.Parse("text/csv");
        form.Add(fileBytes, "files", "chase_nyc.csv");

        using var stageReq = new HttpRequestMessage(HttpMethod.Post, $"/api/events/{visibleEvent.EventId}/csv/stage")
        {
            Content = form
        };
        stageReq.Headers.Add(CsrfHeader, "1");
        var stageResp = await adminClient.SendAsync(stageReq);
        Assert.Equal(HttpStatusCode.OK, stageResp.StatusCode);

        var staged = await stageResp.Content.ReadFromJsonAsync<StagingSessionDto>();
        Assert.NotNull(staged);
        Assert.Equal(2, staged.Candidates.Count);

        // Verify staging session can be resumed via GET
        var resumed = await adminClient.GetFromJsonAsync<StagingSessionDto>(
            $"/api/events/{visibleEvent.EventId}/csv/staging/{staged.StagingSessionId}");
        Assert.NotNull(resumed);
        Assert.Equal(staged.StagingSessionId, resumed.StagingSessionId);

        // Admin commits only the included Uber expense
        var commitItems = staged.Candidates
            .Select(c => new CommitStagingItemDto(c.CandidateId, c.IsIncludedByDefault, false, null, null, null, null, null, null, null, null))
            .ToList();

        var commitResp = await PostJsonWithCsrfAsync(adminClient,
            $"/api/events/{visibleEvent.EventId}/csv/staging/{staged.StagingSessionId}/commit",
            new CommitStagingRequest(commitItems));
        Assert.Equal(HttpStatusCode.OK, commitResp.StatusCode);

        // Admin sees sourceInstitution, sourceAccountLabel, rawDescription
        string adminJson = await adminClient.GetStringAsync($"/api/events/{visibleEvent.EventId}/expenses");
        Assert.Contains("sourceInstitution", adminJson);
        Assert.Contains("Chase Sapphire Reserve", adminJson);
        Assert.Contains("UBER *TRIP 8842", adminJson);

        // Guest raw JSON must NOT contain any CSV/card/bank provenance fields or institution names
        string guestJson = await guestClient.GetStringAsync($"/api/events/{visibleEvent.EventId}/expenses");
        Assert.DoesNotContain("sourceInstitution", guestJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sourceAccountLabel", guestJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rawDescription", guestJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("dedupHash", guestJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("uploadBatchId", guestJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sourceType", guestJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Chase", guestJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Amex", guestJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Citibank", guestJson, StringComparison.OrdinalIgnoreCase);

        // Guest CSV export also strips bank/account columns
        string guestCsv = await guestClient.GetStringAsync($"/api/events/{visibleEvent.EventId}/export-csv");
        Assert.DoesNotContain("SourceInstitution", guestCsv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SourceAccountLabel", guestCsv, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Chase", guestCsv, StringComparison.OrdinalIgnoreCase);

        // Guest edits the expense title; Admin provenance remains intact
        var guestExpenses = JsonSerializer.Deserialize<List<ExpenseResponseDto>>(guestJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var exp = Assert.Single(guestExpenses);
        var editResp = await SendWithCsrfAsync(guestClient, HttpMethod.Put,
            $"/api/events/{visibleEvent.EventId}/expenses/{exp.ExpenseId}",
            new UpdateExpenseRequest(
                PayerAttendeeId: alice.AttendeeId,
                ExpenseDate: exp.ExpenseDate,
                Title: "Airport Uber",
                Category: "Travel",
                ExpenseType: "Expense",
                SplitMode: "Equal",
                OriginalCurrencyCode: "USD",
                OriginalAmountMajor: 42.50m,
                ExchangeRateToUsd: null,
                Notes: "From LGA",
                Splits: []));
        Assert.Equal(HttpStatusCode.OK, editResp.StatusCode);

        string adminJsonAfterEdit = await adminClient.GetStringAsync($"/api/events/{visibleEvent.EventId}/expenses");
        Assert.Contains("Airport Uber", adminJsonAfterEdit);
        Assert.Contains("Chase Sapphire Reserve", adminJsonAfterEdit);
        Assert.Contains("UBER *TRIP 8842", adminJsonAfterEdit);
    }

    [Fact]
    public async Task AdminBackupsRestoreStepUpAndAttendeeConflict_WorkEndToEnd()
    {
        await CompleteSetupAsync();
        using var adminClient = await LoginAsAdminAsync();

        var alice = await CreateAttendeeAsync(adminClient, "Alice", "@alice");
        var unreferenced = await CreateAttendeeAsync(adminClient, "Unreferenced", null);
        await CreateEventAsync(adminClient, "Backup Test Event", isGuestVisible: true, alice.AttendeeId);

        // Deleting referenced attendee returns 409 Conflict
        var conflictDelete = await SendWithCsrfAsync<object?>(adminClient, HttpMethod.Delete, $"/api/attendees/{alice.AttendeeId}", null);
        Assert.Equal(HttpStatusCode.Conflict, conflictDelete.StatusCode);

        // Deleting unreferenced attendee succeeds
        var okDelete = await SendWithCsrfAsync<object?>(adminClient, HttpMethod.Delete, $"/api/attendees/{unreferenced.AttendeeId}", null);
        Assert.Equal(HttpStatusCode.OK, okDelete.StatusCode);

        // Create manual backup
        var backupCreateResp = await PostJsonWithCsrfAsync(adminClient, "/api/admin/backups", new { });
        Assert.Equal(HttpStatusCode.OK, backupCreateResp.StatusCode);
        using var backupDoc = JsonDocument.Parse(await backupCreateResp.Content.ReadAsStringAsync());
        string fileName = backupDoc.RootElement.GetProperty("fileName").GetString()!;

        var backups = await adminClient.GetFromJsonAsync<List<BackupInfoDto>>("/api/admin/backups");
        Assert.NotNull(backups);
        Assert.Contains(backups, b => b.FileName == fileName);

        // Restore with wrong step-up password -> 403
        var badRestore = await PostJsonWithCsrfAsync(adminClient, $"/api/admin/backups/restore/{fileName}",
            new RestoreBackupRequest("WrongPassword123!"));
        Assert.Equal(HttpStatusCode.Forbidden, badRestore.StatusCode);

        // Restore with valid step-up password -> 200 and preserves Users + AuditLogs
        var okRestore = await PostJsonWithCsrfAsync(adminClient, $"/api/admin/backups/restore/{fileName}",
            new RestoreBackupRequest(AdminPassphrase));
        Assert.Equal(HttpStatusCode.OK, okRestore.StatusCode);

        var logs = await adminClient.GetFromJsonAsync<List<SecurityAuditLogDto>>("/api/admin/audit-logs");
        Assert.NotNull(logs);
        Assert.Contains(logs, l => l.EventType == "BACKUP_RESTORED");
    }

    private HttpClient CreateClient(bool handleCookies)
    {
        return _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = handleCookies
        });
    }

    private async Task CompleteSetupAsync()
    {
        using var client = CreateClient(handleCookies: false);
        string token = (await File.ReadAllTextAsync(_setupTokenPath)).Trim();
        var resp = await PostJsonWithCsrfAsync(client, "/api/auth/setup", new SetupAdminRequest(
            SetupToken: token,
            Username: AdminUsername,
            Password: AdminPassphrase,
            DisplayName: "Admin"));
        resp.EnsureSuccessStatusCode();
    }

    private async Task<HttpClient> LoginAsAdminAsync()
    {
        var client = CreateClient(handleCookies: true);
        var resp = await PostJsonWithCsrfAsync(client, "/api/auth/login", new LoginRequest(
            Username: AdminUsername,
            Password: AdminPassphrase,
            RememberMe: false));
        resp.EnsureSuccessStatusCode();
        return client;
    }

    private static async Task<AttendeeDto> CreateAttendeeAsync(HttpClient client, string fullName, string? paymentHandle)
    {
        var resp = await PostJsonWithCsrfAsync(client, "/api/attendees",
            new CreateAttendeeRequest(fullName, null, null, paymentHandle, null));
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<AttendeeDto>())!;
    }

    private static async Task<EventDetailDto> CreateEventAsync(
        HttpClient client,
        string name,
        bool isGuestVisible,
        params long[] attendeeIds)
    {
        var initial = attendeeIds
            .Select(id => new AddEventAttendeeRequest(id, null, null, null, IsDefaultParticipant: true))
            .ToList();

        var resp = await PostJsonWithCsrfAsync(client, "/api/events", new CreateEventRequest(
            Name: name,
            Description: null,
            StartDate: "2026-08-01",
            EndDate: "2026-08-15",
            DefaultCurrencyCode: "USD",
            DefaultExchangeRateToUsd: null,
            IsGuestVisible: isGuestVisible,
            InitialAttendees: initial));
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<EventDetailDto>())!;
    }

    private static Task<HttpResponseMessage> PostJsonWithCsrfAsync<T>(HttpClient client, string url, T body)
        => SendWithCsrfAsync(client, HttpMethod.Post, url, body);

    private static async Task<HttpResponseMessage> SendWithCsrfAsync<T>(HttpClient client, HttpMethod method, string url, T? body)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Add(CsrfHeader, "1");
        if (body is not null)
        {
            req.Content = JsonContent.Create(body);
        }

        return await client.SendAsync(req);
    }

    public void Dispose()
    {
        _factory.Dispose();
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class SplitwiseApiFactory(
        string dbPath,
        string backupDir,
        string keysDir,
        string setupTokenPath) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Splitwise:DatabasePath"] = dbPath,
                    ["Splitwise:BackupDirectoryPath"] = backupDir,
                    ["Splitwise:KeysDirectoryPath"] = keysDir,
                    ["Splitwise:SetupTokenPath"] = setupTokenPath,
                    ["Splitwise:RequireHttps"] = "false",
                    ["Splitwise:BackupAutoMode"] = "ManualOnly"
                });
            });
        }
    }
}
