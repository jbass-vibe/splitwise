using System.Text;
using Splitwise.Web.Services;
using Xunit;

namespace Splitwise.Tests;

public sealed class CsvParserServiceTests
{
    private readonly CsvParserService _parser = new();

    [Fact]
    public void DetectInstitution_IdentifiesChaseAmexAndCitibankFormats()
    {
        const string chaseHeader = "Transaction Date,Post Date,Description,Category,Type,Amount,Memo\n04/10/2026,04/11/2026,STARBUCKS #1234,Food,Sale,-5.50,";
        const string amexSimpleHeader = "Date,Description,Amount\n04/12/2026,UBER *TRIP 8X92A,48.50";
        const string amexExtendedHeader = "Date,Description,Card Member,Account #,Amount,Extended Details,Category,Foreign Spend Amount\n04/12/2026,UBER,JORDAN,-11005,48.50,Ride,Transport,";
        const string citiHeader = "Status,Date,Description,Debit,Credit\nCleared,04/11/2026,TRADER JOE'S,42.80,";

        Assert.Equal(CsvInstitutions.Chase, _parser.DetectInstitution(chaseHeader));
        Assert.Equal(CsvInstitutions.Amex, _parser.DetectInstitution(amexSimpleHeader));
        Assert.Equal(CsvInstitutions.Amex, _parser.DetectInstitution(amexExtendedHeader));
        Assert.Equal(CsvInstitutions.Citibank, _parser.DetectInstitution(citiHeader));
    }

    [Fact]
    public void DetectInstitution_RespectsManualOverride_AndRejectsInvalidHeaders()
    {
        const string genericHeader = "Date,Description,Amount\n04/12/2026,TEST,10.00";
        Assert.Equal(CsvInstitutions.Citibank, _parser.DetectInstitution(genericHeader, "Citi"));
        Assert.Equal(CsvInstitutions.Amex, _parser.DetectInstitution(genericHeader, "American Express"));
        Assert.Equal(CsvInstitutions.Chase, _parser.DetectInstitution(genericHeader, "Chase"));

        Assert.Throws<FormatException>(() => _parser.DetectInstitution("Foo,Bar,Baz\n1,2,3"));
        Assert.Throws<ArgumentException>(() => _parser.DetectInstitution(genericHeader, "BankOfAmerica"));
    }

    [Fact]
    public void ParseChaseCsv_NormalizesSignsAndClassifications()
    {
        const string csv = """
            Transaction Date,Post Date,Description,Category,Type,Amount,Memo
            04/10/2026,04/11/2026,STARBUCKS #1234 SEATTLE WA,Food & Drink,Sale,-6.75,
            04/17/2026,04/18/2026,HOTEL GRACERY SHINJUKU,Travel,Return,45.00,Deposit Refund
            04/18/2026,04/18/2026,PAYMENT THANK YOU - WEB,,Payment,850.00,
            """;

        var rows = _parser.ParseCsvContent(csv, "Chase Sapphire", 1);

        Assert.Equal(3, rows.Count);

        // Expense: Chase negative -> positive minor units
        Assert.Equal(CsvInstitutions.Chase, rows[0].Institution);
        Assert.Equal("2026-04-10", rows[0].TransactionDate);
        Assert.Equal("2026-04-11", rows[0].PostDate);
        Assert.Equal(CsvClassifications.Expense, rows[0].Classification);
        Assert.Equal(675, rows[0].SignedOriginalAmountMinor);
        Assert.Equal(675, rows[0].SignedBaseUsdCents);
        Assert.Equal("USD", rows[0].OriginalCurrencyCode);
        Assert.Equal(1.0m, rows[0].ExchangeRateToUsd);
        Assert.Equal(CsvRateSources.BaseUsd, rows[0].RateSource);

        // Refund: Chase positive (non-payment) -> negative minor units
        Assert.Equal(CsvClassifications.Refund, rows[1].Classification);
        Assert.Equal(-4500, rows[1].SignedOriginalAmountMinor);
        Assert.Equal(-4500, rows[1].SignedBaseUsdCents);

        // Payment: CreditCardPayoff
        Assert.Equal(CsvClassifications.CreditCardPayoff, rows[2].Classification);
        Assert.Equal(85000, rows[2].SignedOriginalAmountMinor);
    }

    [Fact]
    public void ParseAmexCsv_NormalizesSignsAndClassifications()
    {
        const string csv = """
            Date,Description,Card Member,Account #,Amount,Extended Details,Category,Foreign Spend Amount
            04/12/2026,UBER *TRIP 8X92A,JORDAN BASS,-11005,48.50,Airport ride to SFO,Transportation,
            04/16/2026,AIRBNB *HMQ8821,JORDAN BASS,-11005,-120.00,Partial host refund,Lodging,
            04/18/2026,ONLINE PAYMENT - THANK YOU,JORDAN BASS,-11005,-500.00,Payment received,Payment,
            """;

        var rows = _parser.ParseCsvContent(csv, "Amex Gold", 2);

        Assert.Equal(3, rows.Count);

        // Amex positive -> Expense
        Assert.Equal(CsvInstitutions.Amex, rows[0].Institution);
        Assert.Equal(CsvClassifications.Expense, rows[0].Classification);
        Assert.Equal(4850, rows[0].SignedOriginalAmountMinor);
        Assert.Equal(4850, rows[0].SignedBaseUsdCents);
        Assert.Equal("USD", rows[0].OriginalCurrencyCode);
        Assert.Equal(CsvRateSources.BaseUsd, rows[0].RateSource);

        // Amex negative -> Refund
        Assert.Equal(CsvClassifications.Refund, rows[1].Classification);
        Assert.Equal(-12000, rows[1].SignedOriginalAmountMinor);
        Assert.Equal(-12000, rows[1].SignedBaseUsdCents);

        // Amex payment -> CreditCardPayoff
        Assert.Equal(CsvClassifications.CreditCardPayoff, rows[2].Classification);
        Assert.Equal(50000, rows[2].SignedOriginalAmountMinor);
    }

    [Fact]
    public void ParseCitibankCsv_NormalizesDebitCreditAndPayments()
    {
        const string csv = """
            Status,Date,Description,Debit,Credit
            Cleared,04/11/2026,TRADER JOE'S #089 SAN FRANCISCO CA,42.80,
            Cleared,04/16/2026,UNIQLO GINZA TOKYO,,18.50
            Cleared,04/18/2026,CITI AUTOPAY PAYMENT THANK YOU,,325.00
            """;

        var rows = _parser.ParseCsvContent(csv, "Citi Premier", 3);

        Assert.Equal(3, rows.Count);

        Assert.Equal(CsvInstitutions.Citibank, rows[0].Institution);
        Assert.Equal(CsvClassifications.Expense, rows[0].Classification);
        Assert.Equal(4280, rows[0].SignedOriginalAmountMinor);
        Assert.Equal(4280, rows[0].SignedBaseUsdCents);

        Assert.Equal(CsvClassifications.Refund, rows[1].Classification);
        Assert.Equal(-1850, rows[1].SignedOriginalAmountMinor);
        Assert.Equal(-1850, rows[1].SignedBaseUsdCents);

        Assert.Equal(CsvClassifications.CreditCardPayoff, rows[2].Classification);
        Assert.Equal(32500, rows[2].SignedOriginalAmountMinor);
    }

    [Fact]
    public void ForeignSpendExtraction_ComputesExactImpliedExchangeRate_AcrossInstitutions()
    {
        const string amexCsv = """
            Date,Description,Card Member,Account #,Amount,Extended Details,Category,Foreign Spend Amount
            04/14/2026,JR EAST TICKET TOKYO,JORDAN,-11005,95.00,Shinkansen seats,Travel,14250 JPY
            04/15/2026,CAFE DE FLORE PARIS,JORDAN,-11005,54.25,Foreign Spend Amount: 50.00 EUR,Dining,
            04/16/2026,JR EAST REFUND,JORDAN,-11005,-10.00,Ticket refund,Travel,1500 JPY
            """;

        var amexRows = _parser.ParseCsvContent(amexCsv, "Amex Platinum", 1);
        Assert.Equal(3, amexRows.Count);

        // JPY (0 decimal places) from Foreign Spend Amount column
        Assert.Equal("JPY", amexRows[0].OriginalCurrencyCode);
        Assert.Equal(14250, amexRows[0].SignedOriginalAmountMinor);
        Assert.Equal(9500, amexRows[0].SignedBaseUsdCents);
        Assert.Equal(CsvRateSources.CsvExact, amexRows[0].RateSource);
        Assert.Equal(Math.Round(95.00m / 14250m, 6, MidpointRounding.AwayFromZero), amexRows[0].ExchangeRateToUsd);

        // EUR (2 decimal places) from Extended Details
        Assert.Equal("EUR", amexRows[1].OriginalCurrencyCode);
        Assert.Equal(5000, amexRows[1].SignedOriginalAmountMinor);
        Assert.Equal(5425, amexRows[1].SignedBaseUsdCents);
        Assert.Equal(CsvRateSources.CsvExact, amexRows[1].RateSource);
        Assert.Equal(1.085000m, amexRows[1].ExchangeRateToUsd);

        // Foreign refund preserves negative sign on both original minor and USD cents
        Assert.Equal(CsvClassifications.Refund, amexRows[2].Classification);
        Assert.Equal("JPY", amexRows[2].OriginalCurrencyCode);
        Assert.Equal(-1500, amexRows[2].SignedOriginalAmountMinor);
        Assert.Equal(-1000, amexRows[2].SignedBaseUsdCents);
        Assert.Equal(CsvRateSources.CsvExact, amexRows[2].RateSource);

        // Chase Memo + Description extraction
        const string chaseCsv = """
            Transaction Date,Post Date,Description,Category,Type,Amount,Memo
            04/14/2026,04/15/2026,SHIBUYA SKY TOKYO JP,Entertainment,Sale,-33.50,Foreign Spend Amount: 5000 JPY
            04/15/2026,04/16/2026,RAMEN NISHIKI TOKYO JP 2400 JPY,Food & Drink,Sale,-16.00,
            """;

        var chaseRows = _parser.ParseCsvContent(chaseCsv, "Chase Sapphire", 1);
        Assert.Equal(2, chaseRows.Count);

        Assert.Equal("JPY", chaseRows[0].OriginalCurrencyCode);
        Assert.Equal(5000, chaseRows[0].SignedOriginalAmountMinor);
        Assert.Equal(3350, chaseRows[0].SignedBaseUsdCents);
        Assert.Equal(CsvRateSources.CsvExact, chaseRows[0].RateSource);
        Assert.Equal(0.006700m, chaseRows[0].ExchangeRateToUsd);

        Assert.Equal("JPY", chaseRows[1].OriginalCurrencyCode);
        Assert.Equal(2400, chaseRows[1].SignedOriginalAmountMinor);
        Assert.Equal(1600, chaseRows[1].SignedBaseUsdCents);
        Assert.Equal(CsvRateSources.CsvExact, chaseRows[1].RateSource);

        // Citibank explicit Exchange Rate + Currency column fallback
        const string citiExplicitRateCsv = """
            Status,Date,Description,Debit,Credit,Currency,Exchange Rate
            Cleared,04/15/2026,HOTEL PARIS,108.50,,EUR,1.0850
            """;

        var citiRows = _parser.ParseCsvContent(citiExplicitRateCsv, "Citi", 1);
        Assert.Single(citiRows);
        Assert.Equal("EUR", citiRows[0].OriginalCurrencyCode);
        Assert.Equal(10000, citiRows[0].SignedOriginalAmountMinor);
        Assert.Equal(10850, citiRows[0].SignedBaseUsdCents);
        Assert.Equal(1.0850m, citiRows[0].ExchangeRateToUsd);
        Assert.Equal(CsvRateSources.CsvExact, citiRows[0].RateSource);
    }

    [Fact]
    public void ForeignSpendExtraction_DoesNotFalsePositiveOnNonCurrencyTokens()
    {
        const string csv = """
            Date,Description,Amount
            04/12/2026,AIRPORT 400 SFO TERMINAL 2,24.50
            04/13/2026,COFFEE 123 USA INC,5.75
            """;

        var rows = _parser.ParseCsvContent(csv, "Amex", 1);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal("USD", row.OriginalCurrencyCode);
            Assert.Equal(1.0m, row.ExchangeRateToUsd);
            Assert.Equal(CsvRateSources.BaseUsd, row.RateSource);
        });
    }

    [Fact]
    public void CleanMerchant_StripsHashAndStarTokens_WhilePreservingRawDescription()
    {
        const string csv = """
            Transaction Date,Post Date,Description,Category,Type,Amount,Memo
            04/10/2026,04/11/2026,STARBUCKS #1234 SEATTLE WA,Food & Drink,Sale,-6.75,
            04/12/2026,04/13/2026,UBER *TRIP 8X92A,Travel,Sale,-22.00,
            """;

        var rows = _parser.ParseCsvContent(csv, "Chase", 1);
        Assert.Equal(2, rows.Count);

        Assert.Equal("STARBUCKS #1234 SEATTLE WA", rows[0].RawDescription);
        Assert.Equal("STARBUCKS SEATTLE WA", rows[0].CleanMerchantName);

        Assert.Equal("UBER *TRIP 8X92A", rows[1].RawDescription);
        Assert.Equal("UBER 8X92A", rows[1].CleanMerchantName);
    }

    [Fact]
    public void ComputeBaseHash_IsDeterministic_AndSensitiveToKeyComponents()
    {
        string h1 = CsvParserService.ComputeBaseHash("Chase", "Sapphire", 1, "2026-04-10", "STARBUCKS #1234", 6.75m);
        string h2 = CsvParserService.ComputeBaseHash("Chase", "Sapphire", 1, "2026-04-10", "  starbucks #1234  ", 6.75m);
        string hDiffAccount = CsvParserService.ComputeBaseHash("Chase", "Freedom", 1, "2026-04-10", "STARBUCKS #1234", 6.75m);
        string hDiffPayer = CsvParserService.ComputeBaseHash("Chase", "Sapphire", 2, "2026-04-10", "STARBUCKS #1234", 6.75m);
        string hDiffAmount = CsvParserService.ComputeBaseHash("Chase", "Sapphire", 1, "2026-04-10", "STARBUCKS #1234", 6.76m);

        Assert.Equal(24, h1.Length);
        Assert.Equal(h1, h2);
        Assert.NotEqual(h1, hDiffAccount);
        Assert.NotEqual(h1, hDiffPayer);
        Assert.NotEqual(h1, hDiffAmount);
    }

    [Fact]
    public void ParseCsvStream_HandlesSampleDataFilesCleanly()
    {
        string? repoRoot = FindRepoRoot();
        if (repoRoot is null)
        {
            return;
        }

        string chasePath = Path.Combine(repoRoot, "sample_data", "Chase_Trip_Sample.csv");
        string amexPath = Path.Combine(repoRoot, "sample_data", "Amex_Trip_Sample.csv");
        string citiPath = Path.Combine(repoRoot, "sample_data", "Citibank_Trip_Sample.csv");

        using (var chaseStream = File.OpenRead(chasePath))
        {
            var chaseRows = _parser.ParseCsvStream(chaseStream, "Chase Sapphire", 1);
            Assert.Equal(8, chaseRows.Count);
            Assert.Equal(6, chaseRows.Count(r => r.Classification == CsvClassifications.Expense));
            Assert.Equal(1, chaseRows.Count(r => r.Classification == CsvClassifications.Refund));
            Assert.Equal(1, chaseRows.Count(r => r.Classification == CsvClassifications.CreditCardPayoff));
            Assert.Equal(2, chaseRows.Count(r => r.RateSource == CsvRateSources.CsvExact && r.OriginalCurrencyCode == "JPY"));
        }

        using (var amexStream = File.OpenRead(amexPath))
        {
            var amexRows = _parser.ParseCsvStream(amexStream, "Amex Gold", 1);
            Assert.Equal(6, amexRows.Count);
            Assert.Equal(4, amexRows.Count(r => r.Classification == CsvClassifications.Expense));
            Assert.Equal(1, amexRows.Count(r => r.Classification == CsvClassifications.Refund));
            Assert.Equal(1, amexRows.Count(r => r.Classification == CsvClassifications.CreditCardPayoff));
            Assert.Contains(amexRows, r => r.OriginalCurrencyCode == "JPY" && r.RateSource == CsvRateSources.CsvExact);
            Assert.Contains(amexRows, r => r.OriginalCurrencyCode == "EUR" && r.RateSource == CsvRateSources.CsvExact);
        }

        using (var citiStream = File.OpenRead(citiPath))
        {
            var citiRows = _parser.ParseCsvStream(citiStream, "Citi Premier", 1);
            Assert.Equal(6, citiRows.Count);
            Assert.Equal(4, citiRows.Count(r => r.Classification == CsvClassifications.Expense));
            Assert.Equal(1, citiRows.Count(r => r.Classification == CsvClassifications.Refund));
            Assert.Equal(1, citiRows.Count(r => r.Classification == CsvClassifications.CreditCardPayoff));
            Assert.Contains(citiRows, r => r.OriginalCurrencyCode == "JPY" && r.RateSource == CsvRateSources.CsvExact);
        }
    }

    [Fact]
    public void ParseCsvContent_EmptyInput_ReturnsEmptyList()
    {
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes("   \n  "));
        var rows = _parser.ParseCsvStream(ms, "Chase", 1);
        Assert.Empty(rows);
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Splitwise.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return null;
    }
}
