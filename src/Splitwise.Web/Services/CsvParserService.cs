using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CsvHelper;
using CsvHelper.Configuration;
using Splitwise.Web.Models;

namespace Splitwise.Web.Services;

public static class CsvInstitutions
{
    public const string Chase = "Chase";
    public const string Amex = "Amex";
    public const string Citibank = "Citibank";
}

public static class CsvClassifications
{
    public const string Expense = "Expense";
    public const string Refund = "Refund";
    public const string CreditCardPayoff = "CreditCardPayoff";
}

public static class CsvRateSources
{
    public const string BaseUsd = "BaseUsd";
    public const string CsvExact = "CsvExact";
    public const string CsvAverage = "CsvAverage";
    public const string Manual = "Manual";
    public const string Pending = "Pending";
}

public sealed class ParsedCsvRow
{
    public string TransactionDate { get; set; } = string.Empty;
    public string? PostDate { get; set; }
    public string RawDescription { get; set; } = string.Empty;
    public string CleanMerchantName { get; set; } = string.Empty;
    public string Category { get; set; } = "General";
    public string Classification { get; set; } = CsvClassifications.Expense;
    public string Institution { get; set; } = string.Empty;
    public string OriginalCurrencyCode { get; set; } = "USD";
    public long SignedOriginalAmountMinor { get; set; }
    public decimal? ExchangeRateToUsd { get; set; }
    public string RateSource { get; set; } = CsvRateSources.BaseUsd;
    public long? SignedBaseUsdCents { get; set; }
    public string BaseDedupHash { get; set; } = string.Empty;
}

public sealed class CsvParserService
{
    private static readonly HashSet<string> KnownForeignCurrencyCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "EUR", "GBP", "JPY", "CAD", "MXN", "CHF", "AUD", "NZD", "KRW", "TWD",
        "THB", "SGD", "HKD", "INR", "BRL", "SEK", "NOK", "DKK", "ISK", "CZK",
        "PLN", "ZAR", "TRY", "AED", "VND", "CLP", "CNY", "RMB", "PHP", "IDR",
        "MYR", "COP", "PEN", "ARS", "ILS", "QAR", "SAR", "HUF", "RON", "BGN"
    };

    private static readonly Regex AmountThenCurrencyRegex = new(
        @"(?<![A-Z0-9.])(?<amt>\d{1,3}(?:,\d{3})*(?:\.\d{1,4})?|\d+(?:\.\d{1,4})?)\s*(?<cur>[A-Z]{3})(?![A-Z0-9])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex CurrencyThenAmountRegex = new(
        @"(?<![A-Z0-9])(?<cur>[A-Z]{3})\s*(?<amt>\d{1,3}(?:,\d{3})*(?:\.\d{1,4})?|\d+(?:\.\d{1,4})?)(?![A-Z0-9.])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ExchangeRateTextRegex = new(
        @"(?:EXCHANGE\s*RATE|FX\s*RATE|RATE)\s*[:=@]?\s*(?<rate>\d+(?:\.\d{1,8})?)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public string DetectInstitution(string csvContent, string? overrideInstitution = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideInstitution)
            && !overrideInstitution.Equals("Auto", StringComparison.OrdinalIgnoreCase))
        {
            return NormalizeInstitution(overrideInstitution);
        }

        string firstLine = GetFirstNonEmptyLine(csvContent);
        if (string.IsNullOrWhiteSpace(firstLine))
        {
            throw new FormatException("CSV content is empty; cannot detect institution.");
        }

        var headers = ParseHeaderColumns(firstLine);

        // Citibank: Status,Date,Description,Debit,Credit (or Debit/Credit columns)
        if (headers.Contains("Debit") && headers.Contains("Credit"))
        {
            return CsvInstitutions.Citibank;
        }

        if (headers.Contains("Status") && headers.Contains("Description")
            && (headers.Contains("Debit") || headers.Contains("Credit") || headers.Contains("Amount")))
        {
            return CsvInstitutions.Citibank;
        }

        // Chase: Transaction Date,Post Date,Description,Category,Type,Amount,Memo
        if ((headers.Contains("Transaction Date") && headers.Contains("Post Date"))
            || (headers.Contains("Type") && headers.Contains("Memo") && headers.Contains("Amount")))
        {
            return CsvInstitutions.Chase;
        }

        // Amex: Date,Description,Amount or extended Amex columns
        if (headers.Contains("Extended Details")
            || headers.Contains("Foreign Spend Amount")
            || headers.Contains("Card Member")
            || headers.Contains("Account #")
            || headers.Contains("Appears On Your Statement As"))
        {
            return CsvInstitutions.Amex;
        }

        if (headers.Contains("Date") && headers.Contains("Description") && headers.Contains("Amount")
            && !headers.Contains("Post Date") && !headers.Contains("Status"))
        {
            return CsvInstitutions.Amex;
        }

        if (headers.Contains("Post Date"))
        {
            return CsvInstitutions.Chase;
        }

        if (headers.Contains("Debit") || headers.Contains("Credit"))
        {
            return CsvInstitutions.Citibank;
        }

        throw new FormatException($"Unable to auto-detect CSV institution from header: '{firstLine}'.");
    }

    public List<ParsedCsvRow> ParseCsvStream(
        Stream stream,
        string accountLabel,
        long payerAttendeeId,
        string? overrideInstitution = null)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        string content = reader.ReadToEnd();
        return ParseCsvContent(content, accountLabel, payerAttendeeId, overrideInstitution);
    }

    public List<ParsedCsvRow> ParseCsvContent(
        string content,
        string accountLabel,
        long payerAttendeeId,
        string? overrideInstitution = null)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return [];
        }

        string institution = DetectInstitution(content, overrideInstitution);
        string normalizedLabel = accountLabel?.Trim() ?? string.Empty;

        return institution switch
        {
            CsvInstitutions.Chase => ParseChaseCsv(content, normalizedLabel, payerAttendeeId),
            CsvInstitutions.Amex => ParseAmexCsv(content, normalizedLabel, payerAttendeeId),
            CsvInstitutions.Citibank => ParseCitibankCsv(content, normalizedLabel, payerAttendeeId),
            _ => throw new ArgumentException($"Unsupported institution: '{institution}'.", nameof(overrideInstitution))
        };
    }

    private static List<ParsedCsvRow> ParseChaseCsv(string content, string accountLabel, long payerAttendeeId)
    {
        var results = new List<ParsedCsvRow>();
        using var csv = CreateCsvReader(content);

        if (!csv.Read() || !csv.ReadHeader())
        {
            return results;
        }

        while (csv.Read())
        {
            string? txDateRaw = GetFieldOptional(csv, "Transaction Date") ?? GetFieldOptional(csv, "Date") ?? GetFieldAt(csv, 0);
            string? postDateRaw = GetFieldOptional(csv, "Post Date") ?? GetFieldAt(csv, 1);
            string? descRaw = GetFieldOptional(csv, "Description") ?? GetFieldAt(csv, 2);
            string? categoryRaw = GetFieldOptional(csv, "Category");
            string? typeRaw = GetFieldOptional(csv, "Type") ?? GetFieldAt(csv, 4);
            string? amtRaw = GetFieldOptional(csv, "Amount") ?? GetFieldAt(csv, 5);
            string? memoRaw = GetFieldOptional(csv, "Memo");
            string? currencyRaw = GetFieldOptional(csv, "Currency") ?? GetFieldOptional(csv, "Foreign Currency");
            string? foreignAmtRaw = GetFieldOptional(csv, "Foreign Spend Amount") ?? GetFieldOptional(csv, "Foreign Amount");
            string? exchangeRateRaw = GetFieldOptional(csv, "Exchange Rate");

            if (string.IsNullOrWhiteSpace(txDateRaw) || string.IsNullOrWhiteSpace(amtRaw) || string.IsNullOrWhiteSpace(descRaw))
            {
                continue;
            }

            if (!TryParseDate(txDateRaw, out string isoTxDate))
            {
                continue;
            }

            TryParseDate(postDateRaw, out string isoPostDate);

            if (!TryParseAmount(amtRaw, out decimal csvAmt) || csvAmt == 0m)
            {
                continue;
            }

            string rawDesc = descRaw.Trim();
            string cleanMerchant = CleanMerchant(rawDesc);
            string category = string.IsNullOrWhiteSpace(categoryRaw) ? "General" : categoryRaw.Trim();

            bool isPayment = (typeRaw?.Equals("Payment", StringComparison.OrdinalIgnoreCase) == true)
                || IsCreditCardPaymentDescription(rawDesc);

            string classification;
            int sign;
            if (isPayment)
            {
                classification = CsvClassifications.CreditCardPayoff;
                sign = 1;
            }
            else if (csvAmt < 0m)
            {
                // Chase Credit Card: negative = Sale/Expense
                classification = CsvClassifications.Expense;
                sign = 1;
            }
            else
            {
                // Chase Credit Card: positive = Return/Refund
                classification = CsvClassifications.Refund;
                sign = -1;
            }

            decimal absUsd = Math.Abs(csvAmt);
            var fx = ResolveForeignCurrency(
                absUsd,
                sign,
                foreignAmtRaw,
                currencyRaw,
                exchangeRateRaw,
                memoRaw,
                rawDesc);

            results.Add(new ParsedCsvRow
            {
                TransactionDate = isoTxDate,
                PostDate = string.IsNullOrEmpty(isoPostDate) ? null : isoPostDate,
                RawDescription = rawDesc,
                CleanMerchantName = cleanMerchant,
                Category = category,
                Classification = classification,
                Institution = CsvInstitutions.Chase,
                OriginalCurrencyCode = fx.CurrencyCode,
                SignedOriginalAmountMinor = fx.SignedOriginalMinor,
                ExchangeRateToUsd = fx.ExchangeRateToUsd,
                RateSource = fx.RateSource,
                SignedBaseUsdCents = fx.SignedBaseUsdCents,
                BaseDedupHash = ComputeBaseHash(CsvInstitutions.Chase, accountLabel, payerAttendeeId, isoTxDate, rawDesc, absUsd)
            });
        }

        return results;
    }

    private static List<ParsedCsvRow> ParseAmexCsv(string content, string accountLabel, long payerAttendeeId)
    {
        var results = new List<ParsedCsvRow>();
        using var csv = CreateCsvReader(content);

        if (!csv.Read() || !csv.ReadHeader())
        {
            return results;
        }

        while (csv.Read())
        {
            string? txDateRaw = GetFieldOptional(csv, "Date") ?? GetFieldOptional(csv, "Transaction Date") ?? GetFieldAt(csv, 0);
            string? descRaw = GetFieldOptional(csv, "Description") ?? GetFieldAt(csv, 1);
            string? amtRaw = GetFieldOptional(csv, "Amount") ?? GetFieldAt(csv, 2);
            string? categoryRaw = GetFieldOptional(csv, "Category");
            string? extendedDetails = GetFieldOptional(csv, "Extended Details");
            string? foreignSpendRaw = GetFieldOptional(csv, "Foreign Spend Amount") ?? GetFieldOptional(csv, "Foreign Amount");
            string? currencyRaw = GetFieldOptional(csv, "Currency") ?? GetFieldOptional(csv, "Foreign Currency");
            string? exchangeRateRaw = GetFieldOptional(csv, "Exchange Rate");

            if (string.IsNullOrWhiteSpace(txDateRaw) || string.IsNullOrWhiteSpace(amtRaw) || string.IsNullOrWhiteSpace(descRaw))
            {
                continue;
            }

            if (!TryParseDate(txDateRaw, out string isoTxDate))
            {
                continue;
            }

            if (!TryParseAmount(amtRaw, out decimal csvAmt) || csvAmt == 0m)
            {
                continue;
            }

            string rawDesc = descRaw.Trim();
            string cleanMerchant = CleanMerchant(rawDesc);
            string category = string.IsNullOrWhiteSpace(categoryRaw) ? "General" : categoryRaw.Trim();

            string classification;
            int sign;
            if (IsCreditCardPaymentDescription(rawDesc))
            {
                classification = CsvClassifications.CreditCardPayoff;
                sign = 1;
            }
            else if (csvAmt > 0m)
            {
                // Amex: positive = Purchase/Expense
                classification = CsvClassifications.Expense;
                sign = 1;
            }
            else
            {
                // Amex: negative = Credit/Refund
                classification = CsvClassifications.Refund;
                sign = -1;
            }

            decimal absUsd = Math.Abs(csvAmt);
            var fx = ResolveForeignCurrency(
                absUsd,
                sign,
                foreignSpendRaw,
                currencyRaw,
                exchangeRateRaw,
                extendedDetails,
                rawDesc);

            results.Add(new ParsedCsvRow
            {
                TransactionDate = isoTxDate,
                PostDate = isoTxDate,
                RawDescription = rawDesc,
                CleanMerchantName = cleanMerchant,
                Category = category,
                Classification = classification,
                Institution = CsvInstitutions.Amex,
                OriginalCurrencyCode = fx.CurrencyCode,
                SignedOriginalAmountMinor = fx.SignedOriginalMinor,
                ExchangeRateToUsd = fx.ExchangeRateToUsd,
                RateSource = fx.RateSource,
                SignedBaseUsdCents = fx.SignedBaseUsdCents,
                BaseDedupHash = ComputeBaseHash(CsvInstitutions.Amex, accountLabel, payerAttendeeId, isoTxDate, rawDesc, absUsd)
            });
        }

        return results;
    }

    private static List<ParsedCsvRow> ParseCitibankCsv(string content, string accountLabel, long payerAttendeeId)
    {
        var results = new List<ParsedCsvRow>();
        using var csv = CreateCsvReader(content);

        if (!csv.Read() || !csv.ReadHeader())
        {
            return results;
        }

        var headers = (csv.HeaderRecord ?? [])
            .Select(h => h?.Trim() ?? string.Empty)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool hasSplitDebitCredit = headers.Contains("Debit") || headers.Contains("Credit");

        while (csv.Read())
        {
            string? txDateRaw = GetFieldOptional(csv, "Date") ?? GetFieldOptional(csv, "Transaction Date") ?? GetFieldAt(csv, 1) ?? GetFieldAt(csv, 0);
            string? postDateRaw = GetFieldOptional(csv, "Post Date");
            string? descRaw = GetFieldOptional(csv, "Description") ?? GetFieldAt(csv, 2) ?? GetFieldAt(csv, 1);
            string? categoryRaw = GetFieldOptional(csv, "Category");
            string? foreignAmtRaw = GetFieldOptional(csv, "Foreign Spend Amount") ?? GetFieldOptional(csv, "Foreign Amount");
            string? currencyRaw = GetFieldOptional(csv, "Currency") ?? GetFieldOptional(csv, "Foreign Currency");
            string? exchangeRateRaw = GetFieldOptional(csv, "Exchange Rate");

            if (string.IsNullOrWhiteSpace(txDateRaw) || string.IsNullOrWhiteSpace(descRaw))
            {
                continue;
            }

            if (!TryParseDate(txDateRaw, out string isoTxDate))
            {
                continue;
            }

            TryParseDate(postDateRaw, out string isoPostDate);

            string rawDesc = descRaw.Trim();
            string cleanMerchant = CleanMerchant(rawDesc);
            string category = string.IsNullOrWhiteSpace(categoryRaw) ? "General" : categoryRaw.Trim();

            string classification;
            int sign;
            decimal absUsd;

            if (hasSplitDebitCredit)
            {
                string? debitRaw = GetFieldOptional(csv, "Debit");
                string? creditRaw = GetFieldOptional(csv, "Credit");

                bool hasDebit = TryParseAmount(debitRaw, out decimal debitAmt) && debitAmt != 0m;
                bool hasCredit = TryParseAmount(creditRaw, out decimal creditAmt) && creditAmt != 0m;

                if (!hasDebit && !hasCredit)
                {
                    continue;
                }

                if (IsCreditCardPaymentDescription(rawDesc))
                {
                    classification = CsvClassifications.CreditCardPayoff;
                    absUsd = Math.Abs(hasCredit ? creditAmt : debitAmt);
                    sign = 1;
                }
                else if (hasDebit && !hasCredit)
                {
                    if (debitAmt > 0m)
                    {
                        classification = CsvClassifications.Expense;
                        absUsd = debitAmt;
                        sign = 1;
                    }
                    else
                    {
                        classification = CsvClassifications.Refund;
                        absUsd = Math.Abs(debitAmt);
                        sign = -1;
                    }
                }
                else
                {
                    classification = CsvClassifications.Refund;
                    absUsd = Math.Abs(creditAmt);
                    sign = -1;
                }
            }
            else
            {
                string? amtRaw = GetFieldOptional(csv, "Amount") ?? GetFieldAt(csv, 2);
                if (!TryParseAmount(amtRaw, out decimal csvAmt) || csvAmt == 0m)
                {
                    continue;
                }

                absUsd = Math.Abs(csvAmt);
                if (IsCreditCardPaymentDescription(rawDesc))
                {
                    classification = CsvClassifications.CreditCardPayoff;
                    sign = 1;
                }
                else if (csvAmt > 0m)
                {
                    classification = CsvClassifications.Expense;
                    sign = 1;
                }
                else
                {
                    classification = CsvClassifications.Refund;
                    sign = -1;
                }
            }

            var fx = ResolveForeignCurrency(
                absUsd,
                sign,
                foreignAmtRaw,
                currencyRaw,
                exchangeRateRaw,
                null,
                rawDesc);

            results.Add(new ParsedCsvRow
            {
                TransactionDate = isoTxDate,
                PostDate = string.IsNullOrEmpty(isoPostDate) ? isoTxDate : isoPostDate,
                RawDescription = rawDesc,
                CleanMerchantName = cleanMerchant,
                Category = category,
                Classification = classification,
                Institution = CsvInstitutions.Citibank,
                OriginalCurrencyCode = fx.CurrencyCode,
                SignedOriginalAmountMinor = fx.SignedOriginalMinor,
                ExchangeRateToUsd = fx.ExchangeRateToUsd,
                RateSource = fx.RateSource,
                SignedBaseUsdCents = fx.SignedBaseUsdCents,
                BaseDedupHash = ComputeBaseHash(CsvInstitutions.Citibank, accountLabel, payerAttendeeId, isoTxDate, rawDesc, absUsd)
            });
        }

        return results;
    }

    private sealed record ForeignCurrencyResolution(
        string CurrencyCode,
        long SignedOriginalMinor,
        decimal? ExchangeRateToUsd,
        string RateSource,
        long? SignedBaseUsdCents);

    private static ForeignCurrencyResolution ResolveForeignCurrency(
        decimal absUsd,
        int sign,
        string? foreignAmountColumn,
        string? currencyColumn,
        string? exchangeRateColumn,
        string? secondaryTextColumn,
        string rawDescription)
    {
        long signedUsdCents = sign * CurrencyCatalog.ToMinorUnits(absUsd, "USD");

        string? explicitCurrency = TryNormalizeForeignCurrency(currencyColumn);
        decimal? explicitRate = TryParsePositiveDecimal(exchangeRateColumn);
        decimal? foreignAmt = null;
        string? detectedCurrency = null;

        // 1. Dedicated Foreign Spend Amount column (e.g. Amex "15000 JPY", "120.50 EUR", or numeric "15000" + Currency column)
        if (!string.IsNullOrWhiteSpace(foreignAmountColumn))
        {
            if (TryExtractForeignAmountAndCurrency(foreignAmountColumn, explicitCurrency, out decimal parsedAmt, out string parsedCur))
            {
                foreignAmt = parsedAmt;
                detectedCurrency = parsedCur;
            }
            else if (TryParseAmount(foreignAmountColumn, out decimal rawNum) && rawNum != 0m && explicitCurrency is not null)
            {
                foreignAmt = Math.Abs(rawNum);
                detectedCurrency = explicitCurrency;
            }
        }

        // 2. Secondary text column (Amex Extended Details / Chase Memo)
        if (foreignAmt is null && !string.IsNullOrWhiteSpace(secondaryTextColumn))
        {
            if (TryExtractForeignAmountAndCurrency(secondaryTextColumn, explicitCurrency, out decimal parsedAmt, out string parsedCur))
            {
                foreignAmt = parsedAmt;
                detectedCurrency = parsedCur;
            }
            if (explicitRate is null)
            {
                explicitRate = TryExtractExchangeRateFromText(secondaryTextColumn);
            }
        }

        // 3. Raw description fallback (Chase / Citi / Amex)
        if (foreignAmt is null && !string.IsNullOrWhiteSpace(rawDescription))
        {
            if (TryExtractForeignAmountAndCurrency(rawDescription, explicitCurrency, out decimal parsedAmt, out string parsedCur))
            {
                foreignAmt = parsedAmt;
                detectedCurrency = parsedCur;
            }
            if (explicitRate is null)
            {
                explicitRate = TryExtractExchangeRateFromText(rawDescription);
            }
        }

        string? finalCurrency = detectedCurrency ?? explicitCurrency;

        if (finalCurrency is not null && !finalCurrency.Equals("USD", StringComparison.OrdinalIgnoreCase))
        {
            if (foreignAmt is > 0m)
            {
                decimal absForeign = Math.Abs(foreignAmt.Value);
                long signedOriginalMinor = sign * CurrencyCatalog.ToMinorUnits(absForeign, finalCurrency);
                decimal impliedRate = Math.Round(absUsd / absForeign, 6, MidpointRounding.AwayFromZero);

                return new ForeignCurrencyResolution(
                    finalCurrency,
                    signedOriginalMinor,
                    impliedRate,
                    CsvRateSources.CsvExact,
                    signedUsdCents);
            }

            if (explicitRate is > 0m)
            {
                decimal absForeign = absUsd / explicitRate.Value;
                long signedOriginalMinor = sign * CurrencyCatalog.ToMinorUnits(absForeign, finalCurrency);
                decimal roundedRate = Math.Round(explicitRate.Value, 6, MidpointRounding.AwayFromZero);

                return new ForeignCurrencyResolution(
                    finalCurrency,
                    signedOriginalMinor,
                    roundedRate,
                    CsvRateSources.CsvExact,
                    signedUsdCents);
            }
        }

        // Default: standard USD row (graceful fallback when no foreign spend breakdown is available)
        return new ForeignCurrencyResolution(
            "USD",
            signedUsdCents,
            1.0m,
            CsvRateSources.BaseUsd,
            signedUsdCents);
    }

    private static bool TryExtractForeignAmountAndCurrency(
        string text,
        string? hintCurrency,
        out decimal amount,
        out string currencyCode)
    {
        amount = 0m;
        currencyCode = string.Empty;
        string upper = text.ToUpperInvariant();

        foreach (Match match in AmountThenCurrencyRegex.Matches(upper))
        {
            string cur = match.Groups["cur"].Value;
            if (IsSupportedForeignCurrency(cur, hintCurrency)
                && TryParseAmount(match.Groups["amt"].Value, out decimal parsed)
                && parsed > 0m)
            {
                amount = parsed;
                currencyCode = NormalizeCurrencyAlias(cur);
                return true;
            }
        }

        foreach (Match match in CurrencyThenAmountRegex.Matches(upper))
        {
            string cur = match.Groups["cur"].Value;
            if (IsSupportedForeignCurrency(cur, hintCurrency)
                && TryParseAmount(match.Groups["amt"].Value, out decimal parsed)
                && parsed > 0m)
            {
                amount = parsed;
                currencyCode = NormalizeCurrencyAlias(cur);
                return true;
            }
        }

        return false;
    }

    private static decimal? TryExtractExchangeRateFromText(string text)
    {
        var match = ExchangeRateTextRegex.Match(text);
        if (match.Success && TryParsePositiveDecimal(match.Groups["rate"].Value) is decimal rate)
        {
            return rate;
        }
        return null;
    }

    private static bool IsSupportedForeignCurrency(string code, string? hintCurrency)
    {
        if (code.Equals("USD", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (KnownForeignCurrencyCodes.Contains(code))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(hintCurrency) && code.Equals(hintCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return CurrencyCatalog.All.Any(c => c.Code.Equals(code, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeCurrencyAlias(string code)
    {
        string upper = code.Trim().ToUpperInvariant();
        return upper == "RMB" ? "CNY" : upper;
    }

    private static string? TryNormalizeForeignCurrency(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        string trimmed = NormalizeCurrencyAlias(code);
        if (trimmed == "USD" || !CurrencyCatalog.IsValidIsoCode(trimmed))
        {
            return null;
        }

        return trimmed;
    }

    private static decimal? TryParsePositiveDecimal(string? input)
    {
        if (TryParseAmount(input, out decimal val) && val > 0m)
        {
            return val;
        }
        return null;
    }

    public static bool IsCreditCardPaymentDescription(string rawDesc)
    {
        return rawDesc.Contains("PAYMENT THANK YOU", StringComparison.OrdinalIgnoreCase)
            || rawDesc.Contains("PAYMENT - THANK YOU", StringComparison.OrdinalIgnoreCase)
            || rawDesc.Contains("THANK YOU FOR YOUR PAYMENT", StringComparison.OrdinalIgnoreCase)
            || rawDesc.Contains("AUTOMATIC PAYMENT", StringComparison.OrdinalIgnoreCase)
            || rawDesc.Contains("AUTOPAY PAYMENT", StringComparison.OrdinalIgnoreCase)
            || rawDesc.Contains("CITI AUTOPAY", StringComparison.OrdinalIgnoreCase)
            || rawDesc.Contains("ONLINE PAYMENT", StringComparison.OrdinalIgnoreCase)
            || rawDesc.Contains("MOBILE PAYMENT", StringComparison.OrdinalIgnoreCase)
            || rawDesc.Contains("ELECTRONIC PAYMENT", StringComparison.OrdinalIgnoreCase)
            || rawDesc.Contains("PAYMENT RECEIVED", StringComparison.OrdinalIgnoreCase)
            || rawDesc.Contains("AUTOPAY PYMT", StringComparison.OrdinalIgnoreCase);
    }

    public static string CleanMerchant(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "Unknown Merchant";
        }

        string cleaned = Regex.Replace(raw.ToUpperInvariant(), @"[#*]\S+", "");
        cleaned = Regex.Replace(cleaned, @" \d{4,} ", "");
        cleaned = Regex.Replace(cleaned, @"\s{2,}", " ").Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? raw.Trim() : cleaned;
    }

    public static string ComputeBaseHash(
        string institution,
        string accountLabel,
        long payerAttendeeId,
        string isoDate,
        string rawDescription,
        decimal absUsdAmount)
    {
        string canonical = string.Create(
            CultureInfo.InvariantCulture,
            $"{institution.Trim()}|{accountLabel.Trim()}|{payerAttendeeId}|{isoDate}|{rawDescription.Trim().ToUpperInvariant()}|{Math.Abs(absUsdAmount):F2}");
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(bytes)[..24];
    }

    private static string NormalizeInstitution(string institution)
    {
        string trimmed = institution.Trim();
        if (trimmed.Equals("Chase", StringComparison.OrdinalIgnoreCase))
            return CsvInstitutions.Chase;
        if (trimmed.Equals("Amex", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("AmericanExpress", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("American Express", StringComparison.OrdinalIgnoreCase))
            return CsvInstitutions.Amex;
        if (trimmed.Equals("Citibank", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Citi", StringComparison.OrdinalIgnoreCase))
            return CsvInstitutions.Citibank;

        throw new ArgumentException($"Unsupported institution: '{institution}'. Supported institutions: Chase, Amex, Citibank.", nameof(institution));
    }

    private static CsvReader CreateCsvReader(string content)
    {
        var config = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            HasHeaderRecord = true,
            MissingFieldFound = null,
            HeaderValidated = null,
            BadDataFound = null,
            TrimOptions = TrimOptions.Trim
        };
        var sr = new StringReader(content);
        return new CsvReader(sr, config);
    }

    private static HashSet<string> ParseHeaderColumns(string firstLine)
    {
        using var sr = new StringReader(firstLine);
        using var csv = new CsvReader(sr, new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            HasHeaderRecord = true,
            MissingFieldFound = null,
            HeaderValidated = null,
            BadDataFound = null,
            TrimOptions = TrimOptions.Trim
        });

        if (!csv.Read() || !csv.ReadHeader() || csv.HeaderRecord is null)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return csv.HeaderRecord
            .Select(h => h?.Trim() ?? string.Empty)
            .Where(h => !string.IsNullOrEmpty(h))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static string GetFirstNonEmptyLine(string content)
    {
        using var sr = new StringReader(content);
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                return line.Trim();
            }
        }
        return string.Empty;
    }

    private static string? GetFieldOptional(CsvReader csv, string name)
    {
        return csv.TryGetField<string>(name, out var val) ? val : null;
    }

    private static string? GetFieldAt(CsvReader csv, int index)
    {
        return csv.TryGetField<string>(index, out var val) ? val : null;
    }

    private static bool TryParseAmount(string? input, out decimal amount)
    {
        amount = 0m;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        string cleaned = input.Trim().Replace("$", string.Empty);
        return decimal.TryParse(cleaned, NumberStyles.Any, CultureInfo.InvariantCulture, out amount);
    }

    private static bool TryParseDate(string? input, out string isoDate)
    {
        isoDate = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        string[] formats = ["MM/dd/yyyy", "M/d/yyyy", "yyyy-MM-dd", "MM-dd-yyyy", "MM/dd/yy", "M/d/yy"];
        if (DateOnly.TryParseExact(input.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
            || DateOnly.TryParse(input.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
        {
            isoDate = dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return true;
        }

        return false;
    }
}
