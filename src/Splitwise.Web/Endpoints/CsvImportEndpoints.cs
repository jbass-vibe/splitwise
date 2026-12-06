using System.Text;
using Splitwise.Web.Models;
using Splitwise.Web.Services;

namespace Splitwise.Web.Endpoints;

public static class CsvImportEndpoints
{
    public static IEndpointRouteBuilder MapCsvImportEndpoints(this IEndpointRouteBuilder app)
    {
        var accountsGroup = app.MapGroup("/api/admin/import-accounts")
            .RequireAuthorization("AdminOnly");

        accountsGroup.MapGet("/", async (
            CsvStagingService stagingService,
            CancellationToken ct) =>
        {
            var accounts = await stagingService.GetImportAccountsAsync(ct);
            return Results.Ok(accounts);
        });

        accountsGroup.MapPost("/", async (
            CreateImportAccountRequest req,
            CsvStagingService stagingService,
            CancellationToken ct) =>
        {
            try
            {
                var created = await stagingService.CreateImportAccountAsync(req, ct);
                return Results.Created($"/api/admin/import-accounts/{created.ImportAccountId}", created);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        });

        accountsGroup.MapDelete("/{id:long}", async (
            long id,
            CsvStagingService stagingService,
            CancellationToken ct) =>
        {
            bool deleted = await stagingService.DeleteImportAccountAsync(id, ct);
            return deleted
                ? Results.Ok(new { deleted = true })
                : Results.NotFound(new { error = $"Import account {id} was not found." });
        });

        var csvGroup = app.MapGroup("/api/events/{id:long}/csv")
            .RequireAuthorization("AdminOnly");

        csvGroup.MapPost("/stage", async (
            long id,
            HttpRequest httpRequest,
            CsvStagingService stagingService,
            CancellationToken ct) =>
        {
            if (!httpRequest.HasFormContentType)
            {
                return Results.BadRequest(new { error = "Expected multipart/form-data upload." });
            }

            IFormCollection form = await httpRequest.ReadFormAsync(ct);
            string? institution = form["institution"].FirstOrDefault();
            string accountLabel = form["accountLabel"].FirstOrDefault() ?? string.Empty;
            string? defaultPayerRaw = form["defaultPayerAttendeeId"].FirstOrDefault();

            if (!long.TryParse(defaultPayerRaw, out long defaultPayerAttendeeId) || defaultPayerAttendeeId <= 0)
            {
                return Results.BadRequest(new { error = "A valid defaultPayerAttendeeId is required." });
            }

            if (form.Files.Count == 0)
            {
                return Results.BadRequest(new { error = "At least one CSV file must be uploaded." });
            }

            var uploadFiles = new List<CsvUploadFile>(form.Files.Count);
            foreach (var file in form.Files)
            {
                using var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                string content = await reader.ReadToEndAsync(ct);
                uploadFiles.Add(new CsvUploadFile(file.FileName, content));
            }

            try
            {
                var session = await stagingService.StageFilesForEventAsync(
                    id,
                    institution,
                    accountLabel,
                    defaultPayerAttendeeId,
                    uploadFiles,
                    ct);
                return Results.Ok(session);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        csvGroup.MapGet("/staging/{sid}", async (
            long id,
            string sid,
            CsvStagingService stagingService,
            CancellationToken ct) =>
        {
            var session = await stagingService.GetStagingSessionAsync(id, sid, ct);
            return session is null
                ? Results.NotFound(new { error = $"Staging session '{sid}' for event {id} was not found." })
                : Results.Ok(session);
        });

        csvGroup.MapPost("/staging/{sid}/commit", async (
            long id,
            string sid,
            CommitStagingRequest req,
            CsvStagingService stagingService,
            CancellationToken ct) =>
        {
            try
            {
                var result = await stagingService.CommitStagingSessionAsync(id, sid, req, ct);
                return Results.Ok(result);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        return app;
    }
}
