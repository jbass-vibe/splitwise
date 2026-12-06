using System.Globalization;
using System.Text;
using CsvHelper;
using Dapper;
using Splitwise.Web.Data;
using Splitwise.Web.Models;

namespace Splitwise.Web.Services;

public sealed class SummaryExportService
{
    private readonly BalanceAndSettlementService _balanceService;
    private readonly SqliteConnectionFactory _connectionFactory;

    public SummaryExportService(
        BalanceAndSettlementService balanceService,
        SqliteConnectionFactory connectionFactory)
    {
        _balanceService = balanceService;
        _connectionFactory = connectionFactory;
    }

    public async Task<string?> BuildEventSummaryTextAsync(
        long eventId,
        bool isAdmin,
        CancellationToken ct = default)
    {
        EventBalanceDto? balance = await _balanceService.GetEventBalancesAsync(eventId, isAdmin, ct);
        if (balance is null)
        {
            return null;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"=== {balance.EventName} — Group Summary ===");
        sb.AppendLine($"Total Spend: {CurrencyCatalog.FormatUsdCents(balance.TotalSpendUsdCents)}");

        if (balance.PendingRateCount > 0)
        {
            sb.AppendLine($"Note: {balance.PendingRateCount} expense(s) have pending exchange rates and are excluded from USD totals.");
        }

        sb.AppendLine();
        sb.AppendLine("Net Balances:");
        if (balance.Balances.Count == 0)
        {
            sb.AppendLine("- No attendees or expenses recorded.");
        }
        else
        {
            foreach (var b in balance.Balances)
            {
                string status = b.NetBalanceUsdCents switch
                {
                    > 0 => $"is owed {CurrencyCatalog.FormatUsdCents(b.NetBalanceUsdCents)}",
                    < 0 => $"owes {CurrencyCatalog.FormatUsdCents(-b.NetBalanceUsdCents)}",
                    _ => "settled ($0.00)"
                };

                sb.AppendLine(
                    $"- {b.FullName}: {FormatSignedUsd(b.NetBalanceUsdCents)} ({status}; paid {CurrencyCatalog.FormatUsdCents(b.TotalPaidUsdCents)}, share {CurrencyCatalog.FormatUsdCents(b.TotalShareUsdCents)})");
            }
        }

        sb.AppendLine();
        sb.AppendLine("Suggested Minimum Transfers:");
        if (balance.SuggestedTransfers.Count == 0)
        {
            sb.AppendLine("- All settled! No transfers needed.");
        }
        else
        {
            foreach (var t in balance.SuggestedTransfers)
            {
                string handleSuffix = string.IsNullOrWhiteSpace(t.ToPaymentHandle)
                    ? string.Empty
                    : $" [Pay to: {t.ToPaymentHandle}]";

                sb.AppendLine(
                    $"- {t.FromAttendeeName} -> {t.ToAttendeeName}: {CurrencyCatalog.FormatUsdCents(t.AmountUsdCents)}{handleSuffix}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    public async Task<string> BuildGlobalSummaryTextAsync(
        bool isAdmin,
        CancellationToken ct = default)
    {
        GlobalBalanceDto global = await _balanceService.GetGlobalBalancesAsync(isAdmin, ct);

        var sb = new StringBuilder();
        sb.AppendLine($"=== Global Balances Summary ({global.IncludedEventIds.Count} event(s)) ===");

        if (global.TotalPendingRateCount > 0)
        {
            sb.AppendLine($"Note: {global.TotalPendingRateCount} expense(s) across included events have pending exchange rates.");
        }

        sb.AppendLine();
        sb.AppendLine("Net Balances:");
        if (global.Balances.Count == 0)
        {
            sb.AppendLine("- No active balances.");
        }
        else
        {
            foreach (var b in global.Balances)
            {
                string status = b.GlobalNetUsdCents switch
                {
                    > 0 => $"is owed {CurrencyCatalog.FormatUsdCents(b.GlobalNetUsdCents)}",
                    < 0 => $"owes {CurrencyCatalog.FormatUsdCents(-b.GlobalNetUsdCents)}",
                    _ => "settled ($0.00)"
                };

                sb.AppendLine($"- {b.FullName}: {FormatSignedUsd(b.GlobalNetUsdCents)} ({status})");
            }
        }

        sb.AppendLine();
        sb.AppendLine("Suggested Minimum Transfers:");
        if (global.SuggestedTransfers.Count == 0)
        {
            sb.AppendLine("- All settled! No transfers needed.");
        }
        else
        {
            foreach (var t in global.SuggestedTransfers)
            {
                string handleSuffix = string.IsNullOrWhiteSpace(t.ToPaymentHandle)
                    ? string.Empty
                    : $" [Pay to: {t.ToPaymentHandle}]";

                sb.AppendLine(
                    $"- {t.FromAttendeeName} -> {t.ToAttendeeName}: {CurrencyCatalog.FormatUsdCents(t.AmountUsdCents)}{handleSuffix}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    public async Task<string?> ExportEventCsvAsync(
        long eventId,
        bool isAdmin,
        CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);

        var ev = await conn.QuerySingleOrDefaultAsync<EventVisibilityRow>(
            new CommandDefinition(
                "SELECT EventId, IsGuestVisible FROM Events WHERE EventId = @EventId;",
                new { EventId = eventId },
                cancellationToken: ct));

        if (ev is null || (!isAdmin && !ev.IsGuestVisible))
        {
            return null;
        }

        var expenses = (await conn.QueryAsync<CsvExpenseRow>(
            new CommandDefinition(
                """
                SELECT
                    e.ExpenseId,
                    e.ExpenseDate,
                    e.Title,
                    e.Category,
                    e.ExpenseType,
                    p.FullName AS PayerName,
                    e.SplitMode,
                    e.OriginalCurrencyCode,
                    e.SignedOriginalAmountMinor,
                    e.ExchangeRateToUsd,
                    e.RateSource,
                    e.SignedBaseUsdCents,
                    e.Notes,
                    e.SourceType,
                    e.SourceInstitution,
                    e.SourceAccountLabel,
                    e.RawDescription
                FROM Expenses e
                INNER JOIN Attendees p ON p.AttendeeId = e.PayerAttendeeId
                WHERE e.EventId = @EventId
                ORDER BY e.ExpenseDate ASC, e.ExpenseId ASC;
                """,
                new { EventId = eventId },
                cancellationToken: ct))).ToList();

        var splits = (await conn.QueryAsync<CsvSplitRow>(
            new CommandDefinition(
                """
                SELECT
                    es.ExpenseId,
                    a.FullName AS AttendeeName,
                    es.ShareOriginalMinor,
                    es.ShareBaseUsdCents
                FROM ExpenseSplits es
                INNER JOIN Expenses e ON e.ExpenseId = es.ExpenseId
                INNER JOIN Attendees a ON a.AttendeeId = es.AttendeeId
                WHERE e.EventId = @EventId
                ORDER BY es.ExpenseId ASC, a.AttendeeId ASC;
                """,
                new { EventId = eventId },
                cancellationToken: ct))).ToList();

        var splitsByExpense = splits
            .GroupBy(s => s.ExpenseId)
            .ToDictionary(g => g.Key, g => g.ToList());

        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        using var csv = new CsvWriter(writer, CultureInfo.InvariantCulture);

        // Header
        csv.WriteField("ExpenseId");
        csv.WriteField("ExpenseDate");
        csv.WriteField("Title");
        csv.WriteField("Category");
        csv.WriteField("ExpenseType");
        csv.WriteField("Payer");
        csv.WriteField("SplitMode");
        csv.WriteField("OriginalCurrencyCode");
        csv.WriteField("OriginalAmount");
        csv.WriteField("ExchangeRateToUsd");
        csv.WriteField("RateSource");
        csv.WriteField("BaseUsdAmount");
        csv.WriteField("SplitsSummary");
        csv.WriteField("Notes");

        if (isAdmin)
        {
            csv.WriteField("SourceType");
            csv.WriteField("SourceInstitution");
            csv.WriteField("SourceAccountLabel");
            csv.WriteField("RawDescription");
        }

        await csv.NextRecordAsync();

        foreach (var exp in expenses)
        {
            decimal originalMajor = CurrencyCatalog.ToMajorUnits(exp.SignedOriginalAmountMinor, exp.OriginalCurrencyCode);
            string baseUsdFormatted = exp.SignedBaseUsdCents.HasValue
                ? CurrencyCatalog.ToMajorUnits(exp.SignedBaseUsdCents.Value, "USD").ToString("F2", CultureInfo.InvariantCulture)
                : "PENDING";

            string splitsSummary = string.Empty;
            if (splitsByExpense.TryGetValue(exp.ExpenseId, out var expSplits))
            {
                splitsSummary = string.Join("; ", expSplits.Select(s =>
                {
                    string orig = CurrencyCatalog.FormatMinorUnits(s.ShareOriginalMinor, exp.OriginalCurrencyCode);
                    return s.ShareBaseUsdCents.HasValue
                        ? $"{s.AttendeeName}: {CurrencyCatalog.FormatUsdCents(s.ShareBaseUsdCents.Value)} ({orig})"
                        : $"{s.AttendeeName}: {orig} (Pending USD)";
                }));
            }

            csv.WriteField(exp.ExpenseId);
            csv.WriteField(exp.ExpenseDate);
            csv.WriteField(exp.Title);
            csv.WriteField(exp.Category);
            csv.WriteField(exp.ExpenseType);
            csv.WriteField(exp.PayerName);
            csv.WriteField(exp.SplitMode);
            csv.WriteField(exp.OriginalCurrencyCode);
            csv.WriteField(originalMajor.ToString(CultureInfo.InvariantCulture));
            csv.WriteField(exp.ExchangeRateToUsd?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
            csv.WriteField(exp.RateSource);
            csv.WriteField(baseUsdFormatted);
            csv.WriteField(splitsSummary);
            csv.WriteField(exp.Notes ?? string.Empty);

            if (isAdmin)
            {
                csv.WriteField(exp.SourceType);
                csv.WriteField(exp.SourceInstitution ?? string.Empty);
                csv.WriteField(exp.SourceAccountLabel ?? string.Empty);
                csv.WriteField(exp.RawDescription ?? string.Empty);
            }

            await csv.NextRecordAsync();
        }

        await csv.FlushAsync();
        return writer.ToString();
    }

    private static string FormatSignedUsd(long cents)
        => cents > 0 ? $"+{CurrencyCatalog.FormatUsdCents(cents)}" : CurrencyCatalog.FormatUsdCents(cents);

    private sealed record EventVisibilityRow(long EventId, bool IsGuestVisible);

    private sealed record CsvExpenseRow(
        long ExpenseId,
        string ExpenseDate,
        string Title,
        string Category,
        string ExpenseType,
        string PayerName,
        string SplitMode,
        string OriginalCurrencyCode,
        long SignedOriginalAmountMinor,
        decimal? ExchangeRateToUsd,
        string RateSource,
        long? SignedBaseUsdCents,
        string? Notes,
        string SourceType,
        string? SourceInstitution,
        string? SourceAccountLabel,
        string? RawDescription);

    private sealed record CsvSplitRow(
        long ExpenseId,
        string AttendeeName,
        long ShareOriginalMinor,
        long? ShareBaseUsdCents);
}
