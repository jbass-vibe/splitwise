using System.Collections.ObjectModel;
using System.Globalization;

namespace Splitwise.Web.Models;

public sealed record CurrencyInfo(string Code, string Symbol, string Name, int DecimalPlaces);

public static class CurrencyCatalog
{
    private static readonly IReadOnlyList<CurrencyInfo> CatalogList = new ReadOnlyCollection<CurrencyInfo>(
    [
        new("USD", "$", "US Dollar", 2),
        new("EUR", "€", "Euro", 2),
        new("GBP", "£", "British Pound", 2),
        new("JPY", "¥", "Japanese Yen", 0),
        new("CAD", "CA$", "Canadian Dollar", 2),
        new("MXN", "MX$", "Mexican Peso", 2),
        new("CHF", "CHF", "Swiss Franc", 2),
        new("AUD", "A$", "Australian Dollar", 2),
        new("NZD", "NZ$", "New Zealand Dollar", 2),
        new("KRW", "₩", "South Korean Won", 0),
        new("TWD", "NT$", "New Taiwan Dollar", 2),
        new("THB", "฿", "Thai Baht", 2),
        new("SGD", "S$", "Singapore Dollar", 2),
        new("HKD", "HK$", "Hong Kong Dollar", 2),
        new("INR", "₹", "Indian Rupee", 2),
        new("BRL", "R$", "Brazilian Real", 2),
        new("SEK", "kr", "Swedish Krona", 2),
        new("NOK", "kr", "Norwegian Krone", 2),
        new("DKK", "kr", "Danish Krone", 2),
        new("ISK", "kr", "Icelandic Króna", 0),
        new("CZK", "Kč", "Czech Koruna", 2),
        new("PLN", "zł", "Polish Złoty", 2),
        new("ZAR", "R", "South African Rand", 2),
        new("TRY", "₺", "Turkish Lira", 2),
        new("AED", "د.إ", "UAE Dirham", 2),
        new("VND", "₫", "Vietnamese Dong", 0),
        new("CLP", "$", "Chilean Peso", 0)
    ]);

    private static readonly IReadOnlyDictionary<string, CurrencyInfo> ByCode =
        CatalogList.ToDictionary(c => c.Code, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<CurrencyInfo> All => CatalogList;

    public static bool IsValidIsoCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        var trimmed = code.Trim();
        return trimmed.Length == 3 && trimmed.All(char.IsAsciiLetter);
    }

    public static string NormalizeCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return "USD";
        }

        var normalized = code.Trim().ToUpperInvariant();
        if (!IsValidIsoCode(normalized))
        {
            throw new ArgumentException($"Invalid 3-letter ISO currency code: '{code}'.", nameof(code));
        }

        return normalized;
    }

    public static CurrencyInfo Get(string? code)
    {
        var normalized = NormalizeCode(code);
        if (ByCode.TryGetValue(normalized, out var info))
        {
            return info;
        }

        return new CurrencyInfo(normalized, normalized, normalized, 2);
    }

    public static bool TryGet(string? code, out CurrencyInfo? info)
    {
        if (!IsValidIsoCode(code))
        {
            info = null;
            return false;
        }

        info = Get(code);
        return true;
    }

    public static long ToMinorUnits(decimal majorAmount, string? currencyCode)
    {
        var info = Get(currencyCode);
        var factor = Pow10(info.DecimalPlaces);
        return (long)Math.Round(majorAmount * factor, 0, MidpointRounding.AwayFromZero);
    }

    public static decimal ToMajorUnits(long minorUnits, string? currencyCode)
    {
        var info = Get(currencyCode);
        var factor = Pow10(info.DecimalPlaces);
        return minorUnits / factor;
    }

    public static string FormatMinorUnits(long minorUnits, string? currencyCode)
    {
        var info = Get(currencyCode);
        var major = ToMajorUnits(minorUnits, info.Code);
        var absMajor = Math.Abs(major);
        var sign = minorUnits < 0 ? "-" : string.Empty;
        var format = info.DecimalPlaces == 0 ? "N0" : $"N{info.DecimalPlaces}";
        var formattedNumber = absMajor.ToString(format, CultureInfo.InvariantCulture);

        return info.Symbol.Length > 1 && !info.Symbol.EndsWith('$')
            ? $"{sign}{formattedNumber} {info.Code}"
            : $"{sign}{info.Symbol}{formattedNumber}";
    }

    public static string FormatUsdCents(long usdCents) => FormatMinorUnits(usdCents, "USD");

    private static decimal Pow10(int exponent) => exponent switch
    {
        0 => 1m,
        1 => 10m,
        2 => 100m,
        3 => 1000m,
        _ => (decimal)Math.Pow(10, exponent)
    };
}
