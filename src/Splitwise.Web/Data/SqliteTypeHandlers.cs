using System.Data;
using System.Globalization;
using Dapper;

namespace Splitwise.Web.Data;

public sealed class SqliteDecimalHandler : SqlMapper.TypeHandler<decimal>
{
    public override void SetValue(IDbDataParameter parameter, decimal value)
        => parameter.Value = (double)value;

    public override decimal Parse(object value) => value switch
    {
        decimal d => d,
        double db => Convert.ToDecimal(db, CultureInfo.InvariantCulture),
        float f => Convert.ToDecimal(f, CultureInfo.InvariantCulture),
        long l => l,
        int i => i,
        string s when decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal parsed) => parsed,
        _ => Convert.ToDecimal(value, CultureInfo.InvariantCulture)
    };
}

public sealed class SqliteBoolHandler : SqlMapper.TypeHandler<bool>
{
    public override void SetValue(IDbDataParameter parameter, bool value)
        => parameter.Value = value ? 1L : 0L;

    public override bool Parse(object value) => value switch
    {
        bool b => b,
        long l => l != 0,
        int i => i != 0,
        string s => s == "1" || (bool.TryParse(s, out bool parsed) && parsed),
        _ => Convert.ToBoolean(value, CultureInfo.InvariantCulture)
    };
}

public static class SqliteTypeHandlers
{
    private static int _registered;

    public static void Register()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 0)
        {
            SqlMapper.AddTypeHandler(new SqliteDecimalHandler());
            SqlMapper.AddTypeHandler(new SqliteBoolHandler());
        }
    }
}
