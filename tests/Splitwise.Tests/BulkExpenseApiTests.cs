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

public sealed class BulkExpenseApiTests : IDisposable
{
    private const string CsrfHeader = "X-Splitwise-Request";
    private const string AdminUsername = "admin";
    private const string AdminPassphrase = "Correct Horse Battery Staple 2026!";

    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _tempRoot;
    private readonly string _dbPath;
    private readonly string _backupDir;
    private readonly string _keysDir;
    private readonly string _setupTokenPath;
    private readonly SplitwiseApiFactory _factory;

    public BulkExpenseApiTests()
    {
        _tempRoot = Path.Combine(AppContext.BaseDirectory, "test_runs", "bulk_api_" + Guid.NewGuid().ToString("N"));
        _dbPath = Path.Combine(_tempRoot, "splitwise_bulk_api.db");
        _backupDir = Path.Combine(_tempRoot, "Backups");
        _keysDir = Path.Combine(_tempRoot, "keys");
        _setupTokenPath = Path.Combine(_tempRoot, "setup-token.txt");

        Directory.CreateDirectory(_tempRoot);
        _factory = new SplitwiseApiFactory(_dbPath, _backupDir, _keysDir, _setupTokenPath);
    }

    [Fact]
    public async Task Guest_BulkUpdate_OnVisibleCsvEvent_SucceedsAndStripsAllCsvProvenance()
    {
        await CompleteSetupAsync();
        using var adminClient = await LoginAsAdminAsync();
        using var guestClient = CreateClient(handleCookies: false);

        var alice = await CreateAttendeeAsync(adminClient, "Alice", "@alice");
        var bob = await CreateAttendeeAsync(adminClient, "Bob", "@bob");
        var carol = await CreateAttendeeAsync(adminClient, "Carol", "@carol");
        var visibleEvent = await CreateEventAsync(adminClient, "NYC Weekend", isGuestVisible: true, alice.AttendeeId, bob.AttendeeId, carol.AttendeeId);

        // Seed 1 CSV-imported Chase expense + 1 manual expense
        var csvExpense = await SeedChaseCsvExpenseAsync(adminClient, visibleEvent.EventId, alice.AttendeeId);
        var manualExpense = await CreateManualExpenseAsync(adminClient, visibleEvent.EventId, bob.AttendeeId, "Coffee", "Dining", 15.00m, alice.AttendeeId, bob.AttendeeId);

        var bulkReq = new BulkUpdateExpensesRequest(
            ExpenseIds: [csvExpense.ExpenseId, manualExpense.ExpenseId],
            Category: "Travel",
            NotesMode: "Append",
            Notes: "Shared trip",
            SplitUpdate: new BulkSplitUpdateDto(
                Action: "Replace",
                SplitMode: "Equal",
                Splits:
                [
                    new SplitInputDto(alice.AttendeeId, null),
                    new SplitInputDto(bob.AttendeeId, null),
                    new SplitInputDto(carol.AttendeeId, null)
                ],
                AttendeeIds: null));

        var resp = await PostJsonWithCsrfAsync(guestClient, $"/api/events/{visibleEvent.EventId}/expenses/bulk-update", bulkReq);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        string rawJson = await resp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("sourceInstitution", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sourceAccountLabel", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rawDescription", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("dedupHash", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("uploadBatchId", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sourceType", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Chase", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Amex", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Citibank", rawJson, StringComparison.OrdinalIgnoreCase);

        var result = JsonSerializer.Deserialize<BulkUpdateExpensesResultDto>(rawJson, WebJsonOptions);
        Assert.NotNull(result);
        Assert.Equal(2, result.UpdatedCount);
        Assert.Equal(2, result.Expenses.Count);
        Assert.All(result.Expenses, e =>
        {
            Assert.Equal("Travel", e.Category);
            Assert.Contains("Shared trip", e.Notes);
            Assert.Equal(3, e.Splits.Count);
        });

        // Admin still sees intact CSV provenance
        string adminJson = await adminClient.GetStringAsync($"/api/events/{visibleEvent.EventId}/expenses");
        Assert.Contains("sourceInstitution", adminJson);
        Assert.Contains("Chase Sapphire Reserve", adminJson);
        Assert.Contains("UBER *TRIP 8842", adminJson);
    }

    [Fact]
    public async Task Guest_BulkUpdate_OnHiddenEvent_Returns404()
    {
        await CompleteSetupAsync();
        using var adminClient = await LoginAsAdminAsync();
        using var guestClient = CreateClient(handleCookies: false);

        var alice = await CreateAttendeeAsync(adminClient, "Alice", "@alice");
        var hiddenEvent = await CreateEventAsync(adminClient, "Private Gift", isGuestVisible: false, alice.AttendeeId);
        var exp = await CreateManualExpenseAsync(adminClient, hiddenEvent.EventId, alice.AttendeeId, "Secret", "Gifts", 50.00m, alice.AttendeeId);

        var resp = await PostJsonWithCsrfAsync(
            guestClient,
            $"/api/events/{hiddenEvent.EventId}/expenses/bulk-update",
            new BulkUpdateExpensesRequest(ExpenseIds: [exp.ExpenseId], Category: "Other"));

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task BulkUpdate_ValidationErrors_Return400_WithZeroPartialWrites()
    {
        await CompleteSetupAsync();
        using var adminClient = await LoginAsAdminAsync();
        using var guestClient = CreateClient(handleCookies: false);

        var alice = await CreateAttendeeAsync(adminClient, "Alice", "@alice");
        var bob = await CreateAttendeeAsync(adminClient, "Bob", "@bob");
        var eventA = await CreateEventAsync(adminClient, "Event A", isGuestVisible: true, alice.AttendeeId, bob.AttendeeId);
        var eventB = await CreateEventAsync(adminClient, "Event B", isGuestVisible: true, alice.AttendeeId, bob.AttendeeId);

        var expA1 = await CreateManualExpenseAsync(adminClient, eventA.EventId, alice.AttendeeId, "Lunch", "Dining", 30.00m, alice.AttendeeId, bob.AttendeeId);
        var expA2 = await CreateManualExpenseAsync(adminClient, eventA.EventId, alice.AttendeeId, "Solo Taxi", "Travel", 20.00m, alice.AttendeeId);
        var expB1 = await CreateManualExpenseAsync(adminClient, eventB.EventId, bob.AttendeeId, "Other Event", "Other", 10.00m, bob.AttendeeId);

        // 1. Empty ExpenseIds -> 400
        var emptyIdsResp = await PostJsonWithCsrfAsync(guestClient, $"/api/events/{eventA.EventId}/expenses/bulk-update",
            new BulkUpdateExpensesRequest(ExpenseIds: [], Category: "Travel"));
        Assert.Equal(HttpStatusCode.BadRequest, emptyIdsResp.StatusCode);

        // 2. No mutation fields -> 400
        var noMutationResp = await PostJsonWithCsrfAsync(guestClient, $"/api/events/{eventA.EventId}/expenses/bulk-update",
            new BulkUpdateExpensesRequest(ExpenseIds: [expA1.ExpenseId]));
        Assert.Equal(HttpStatusCode.BadRequest, noMutationResp.StatusCode);

        // 3. SplitMode = Exact rejected -> 400
        var exactSplitResp = await PostJsonWithCsrfAsync(guestClient, $"/api/events/{eventA.EventId}/expenses/bulk-update",
            new BulkUpdateExpensesRequest(
                ExpenseIds: [expA1.ExpenseId],
                SplitUpdate: new BulkSplitUpdateDto(
                    Action: "Replace",
                    SplitMode: "Exact",
                    Splits: [new SplitInputDto(alice.AttendeeId, 15.00m), new SplitInputDto(bob.AttendeeId, 15.00m)],
                    AttendeeIds: null)));
        Assert.Equal(HttpStatusCode.BadRequest, exactSplitResp.StatusCode);

        // 4. Cross-event ExpenseId -> 400 and zero partial writes
        var crossEventResp = await PostJsonWithCsrfAsync(guestClient, $"/api/events/{eventA.EventId}/expenses/bulk-update",
            new BulkUpdateExpensesRequest(ExpenseIds: [expA1.ExpenseId, expB1.ExpenseId], Category: "Groceries"));
        Assert.Equal(HttpStatusCode.BadRequest, crossEventResp.StatusCode);

        // 5. RemoveAttendees leaving 0 participants on expA2 -> 400 and zero partial writes
        var zeroPartResp = await PostJsonWithCsrfAsync(guestClient, $"/api/events/{eventA.EventId}/expenses/bulk-update",
            new BulkUpdateExpensesRequest(
                ExpenseIds: [expA1.ExpenseId, expA2.ExpenseId],
                Category: "Groceries",
                SplitUpdate: new BulkSplitUpdateDto(
                    Action: "RemoveAttendees",
                    SplitMode: null,
                    Splits: null,
                    AttendeeIds: [alice.AttendeeId])));
        Assert.Equal(HttpStatusCode.BadRequest, zeroPartResp.StatusCode);

        // Verify expA1 and expA2 are completely unchanged (zero partial writes)
        var expensesAfter = await guestClient.GetFromJsonAsync<List<ExpenseResponseDto>>($"/api/events/{eventA.EventId}/expenses");
        Assert.NotNull(expensesAfter);
        Assert.Equal("Dining", expensesAfter.Single(e => e.ExpenseId == expA1.ExpenseId).Category);
        Assert.Equal("Travel", expensesAfter.Single(e => e.ExpenseId == expA2.ExpenseId).Category);
    }

    [Fact]
    public async Task Guest_BulkDelete_Returns401()
    {
        await CompleteSetupAsync();
        using var adminClient = await LoginAsAdminAsync();
        using var guestClient = CreateClient(handleCookies: false);

        var alice = await CreateAttendeeAsync(adminClient, "Alice", "@alice");
        var visibleEvent = await CreateEventAsync(adminClient, "Visible Trip", isGuestVisible: true, alice.AttendeeId);
        var exp = await CreateManualExpenseAsync(adminClient, visibleEvent.EventId, alice.AttendeeId, "Hotel", "Lodging", 100.00m, alice.AttendeeId);

        var resp = await PostJsonWithCsrfAsync(
            guestClient,
            $"/api/events/{visibleEvent.EventId}/expenses/bulk-delete",
            new BulkDeleteExpensesRequest(ExpenseIds: [exp.ExpenseId], TombstoneScope: "none"));

        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task BulkEndpoints_MissingCsrfHeaderOrCrossOrigin_Return403()
    {
        await CompleteSetupAsync();
        using var adminClient = await LoginAsAdminAsync();
        using var guestClient = CreateClient(handleCookies: false);

        var alice = await CreateAttendeeAsync(adminClient, "Alice", "@alice");
        var visibleEvent = await CreateEventAsync(adminClient, "CSRF Trip", isGuestVisible: true, alice.AttendeeId);
        var exp = await CreateManualExpenseAsync(adminClient, visibleEvent.EventId, alice.AttendeeId, "Snack", "Dining", 10.00m, alice.AttendeeId);

        // 1. Guest bulk-update without X-Splitwise-Request -> 403
        var noHeaderGuestUpdate = await guestClient.PostAsJsonAsync(
            $"/api/events/{visibleEvent.EventId}/expenses/bulk-update",
            new BulkUpdateExpensesRequest(ExpenseIds: [exp.ExpenseId], Category: "Other"));
        Assert.Equal(HttpStatusCode.Forbidden, noHeaderGuestUpdate.StatusCode);

        // 2. Admin bulk-delete without X-Splitwise-Request -> 403
        var noHeaderAdminDelete = await adminClient.PostAsJsonAsync(
            $"/api/events/{visibleEvent.EventId}/expenses/bulk-delete",
            new BulkDeleteExpensesRequest(ExpenseIds: [exp.ExpenseId], TombstoneScope: "none"));
        Assert.Equal(HttpStatusCode.Forbidden, noHeaderAdminDelete.StatusCode);

        // 3. Cross-origin Origin header even with X-Splitwise-Request -> 403
        using var crossOriginReq = new HttpRequestMessage(HttpMethod.Post, $"/api/events/{visibleEvent.EventId}/expenses/bulk-update")
        {
            Content = JsonContent.Create(new BulkUpdateExpensesRequest(ExpenseIds: [exp.ExpenseId], Category: "Other"))
        };
        crossOriginReq.Headers.Add(CsrfHeader, "1");
        crossOriginReq.Headers.Add("Origin", "https://evil.example");
        var crossOriginResp = await guestClient.SendAsync(crossOriginReq);
        Assert.Equal(HttpStatusCode.Forbidden, crossOriginResp.StatusCode);
    }

    [Fact]
    public async Task Admin_BulkUpdateAndBulkDeleteWithEventTombstone_Succeeds()
    {
        await CompleteSetupAsync();
        using var adminClient = await LoginAsAdminAsync();

        var alice = await CreateAttendeeAsync(adminClient, "Alice", "@alice");
        var bob = await CreateAttendeeAsync(adminClient, "Bob", "@bob");
        var ev = await CreateEventAsync(adminClient, "Admin Bulk Event", isGuestVisible: false, alice.AttendeeId, bob.AttendeeId);

        var csvExpense = await SeedChaseCsvExpenseAsync(adminClient, ev.EventId, alice.AttendeeId);
        var manualExpense = await CreateManualExpenseAsync(adminClient, ev.EventId, bob.AttendeeId, "Parking", "Travel", 18.00m, alice.AttendeeId, bob.AttendeeId);

        // Admin bulk-update includes CSV provenance in response
        var updateResp = await PostJsonWithCsrfAsync(
            adminClient,
            $"/api/events/{ev.EventId}/expenses/bulk-update",
            new BulkUpdateExpensesRequest(
                ExpenseIds: [csvExpense.ExpenseId, manualExpense.ExpenseId],
                Category: "Transport",
                NotesMode: "Replace",
                Notes: "Admin updated"));
        Assert.Equal(HttpStatusCode.OK, updateResp.StatusCode);

        string updateJson = await updateResp.Content.ReadAsStringAsync();
        Assert.Contains("sourceInstitution", updateJson);
        var updateResult = JsonSerializer.Deserialize<BulkUpdateExpensesResultDto>(updateJson, WebJsonOptions);
        Assert.NotNull(updateResult);
        Assert.Equal(2, updateResult.UpdatedCount);

        // Admin bulk-delete with tombstoneScope: "event"
        var deleteResp = await PostJsonWithCsrfAsync(
            adminClient,
            $"/api/events/{ev.EventId}/expenses/bulk-delete",
            new BulkDeleteExpensesRequest(
                ExpenseIds: [csvExpense.ExpenseId, manualExpense.ExpenseId],
                TombstoneScope: "event"));
        Assert.Equal(HttpStatusCode.OK, deleteResp.StatusCode);

        var deleteResult = await deleteResp.Content.ReadFromJsonAsync<BulkDeleteExpensesResultDto>();
        Assert.NotNull(deleteResult);
        Assert.Equal(2, deleteResult.DeletedCount);
        Assert.Equal(1, deleteResult.TombstonedCount);

        // Expenses list is now empty
        var remaining = await adminClient.GetFromJsonAsync<List<ExpenseResponseDto>>($"/api/events/{ev.EventId}/expenses");
        Assert.NotNull(remaining);
        Assert.Empty(remaining);

        // Re-staging the exact same Chase CSV flags the deleted row as previously deleted
        var restaged = await StageChaseCsvAsync(adminClient, ev.EventId, alice.AttendeeId);
        var uberCandidate = restaged.Candidates.Single(c => c.RawDescription.Contains("UBER *TRIP 8842", StringComparison.Ordinal));
        Assert.True(uberCandidate.IsTombstoned);
        Assert.False(uberCandidate.IsIncludedByDefault);

        // Non-existent event returns 404
        var notFoundResp = await PostJsonWithCsrfAsync(
            adminClient,
            "/api/events/999999/expenses/bulk-delete",
            new BulkDeleteExpensesRequest(ExpenseIds: [1], TombstoneScope: "none"));
        Assert.Equal(HttpStatusCode.NotFound, notFoundResp.StatusCode);
    }

    private async Task<ExpenseResponseDto> SeedChaseCsvExpenseAsync(HttpClient adminClient, long eventId, long payerAttendeeId)
    {
        var staged = await StageChaseCsvAsync(adminClient, eventId, payerAttendeeId);
        var commitItems = staged.Candidates
            .Select(c => new CommitStagingItemDto(c.CandidateId, c.IsIncludedByDefault, false, null, null, null, null, null, null, null, null))
            .ToList();

        var commitResp = await PostJsonWithCsrfAsync(
            adminClient,
            $"/api/events/{eventId}/csv/staging/{staged.StagingSessionId}/commit",
            new CommitStagingRequest(commitItems));
        commitResp.EnsureSuccessStatusCode();

        var expenses = await adminClient.GetFromJsonAsync<List<ExpenseResponseDto>>($"/api/events/{eventId}/expenses");
        Assert.NotNull(expenses);
        return expenses.Single(e => e.SourceInstitution == "Chase");
    }

    private static async Task<StagingSessionDto> StageChaseCsvAsync(HttpClient adminClient, long eventId, long payerAttendeeId)
    {
        const string chaseCsv =
            """
            Transaction Date,Post Date,Description,Category,Type,Amount,Memo
            08/10/2026,08/11/2026,UBER *TRIP 8842,Travel,Sale,-42.50,
            """;

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("Chase"), "institution");
        form.Add(new StringContent("Chase Sapphire Reserve"), "accountLabel");
        form.Add(new StringContent(payerAttendeeId.ToString()), "defaultPayerAttendeeId");
        var fileBytes = new ByteArrayContent(Encoding.UTF8.GetBytes(chaseCsv));
        fileBytes.Headers.ContentType = MediaTypeHeaderValue.Parse("text/csv");
        form.Add(fileBytes, "files", "chase_nyc.csv");

        using var stageReq = new HttpRequestMessage(HttpMethod.Post, $"/api/events/{eventId}/csv/stage")
        {
            Content = form
        };
        stageReq.Headers.Add(CsrfHeader, "1");
        var stageResp = await adminClient.SendAsync(stageReq);
        stageResp.EnsureSuccessStatusCode();
        return (await stageResp.Content.ReadFromJsonAsync<StagingSessionDto>())!;
    }

    private static async Task<ExpenseResponseDto> CreateManualExpenseAsync(
        HttpClient client,
        long eventId,
        long payerAttendeeId,
        string title,
        string category,
        decimal amountMajor,
        params long[] participantIds)
    {
        var splits = participantIds.Select(id => new SplitInputDto(id, null)).ToList();
        var resp = await PostJsonWithCsrfAsync(client, $"/api/events/{eventId}/expenses", new CreateExpenseRequest(
            PayerAttendeeId: payerAttendeeId,
            ExpenseDate: "2026-08-10",
            Title: title,
            Category: category,
            ExpenseType: "Expense",
            SplitMode: "Equal",
            OriginalCurrencyCode: "USD",
            OriginalAmountMajor: amountMajor,
            ExchangeRateToUsd: null,
            Notes: null,
            Splits: splits));
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<ExpenseResponseDto>())!;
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
