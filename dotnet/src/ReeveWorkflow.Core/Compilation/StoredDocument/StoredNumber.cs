using System.Globalization;

namespace ReeveWorkflow.Core.Compilation;

internal static class StoredNumber
{
    public const int ExponentDigits = 15;

    public static string? Refusal(string text)
    {
        var written = Decimal(text);
        if (written.Digits.Length == 0)
            return null;
        if (written.Beyond != 0)
            return written.Beyond > 0 ? NotFinite(text) : NotShortest(text);

        var value = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (!double.IsFinite(value))
            return NotFinite(text);

        return Decimal(value.ToString("R", CultureInfo.InvariantCulture)) == written ? null : NotShortest(text);
    }

    private static string NotFinite(string text) => $"the number {text}, which is not a finite double";

    private static string NotShortest(string text) =>
        $"the number {text}, whose value differs from its double's shortest round-trip form";

    private readonly record struct DecimalValue(bool Negative, string Digits, long Exponent, int Beyond);

    private static DecimalValue Decimal(string text)
    {
        var negative = text.StartsWith('-');
        var body = negative ? text.AsSpan(1) : text.AsSpan();
        var e = body.IndexOfAny('e', 'E');
        var (exponent, beyond) = e >= 0 ? ReadExponent(body[(e + 1)..]) : (0L, 0);
        var mantissa = e < 0 ? body : body[..e];
        var digits = JoinDigits(mantissa, ref exponent);

        var significant = digits.AsSpan().TrimStart('0');
        var trailing = significant.Length - significant.TrimEnd('0').Length;
        significant = significant[..^trailing];
        exponent += trailing;
        return significant.Length == 0
            ? new DecimalValue(false, "", 0, 0)
            : new DecimalValue(negative, significant.ToString(), beyond == 0 ? exponent : 0, beyond);
    }

    private static (long Exponent, int Beyond) ReadExponent(ReadOnlySpan<char> power)
    {
        var negativePower = power.Length > 0 && power[0] == '-';
        if (power.Length > 0 && power[0] is '+' or '-')
            power = power[1..];
        power = power.TrimStart('0');
        if (power.Length > ExponentDigits)
            return (0, negativePower ? -1 : 1);
        if (power.Length == 0)
            return (0, 0);
        return ((negativePower ? -1 : 1) * long.Parse(power, NumberStyles.None, CultureInfo.InvariantCulture), 0);
    }

    private static string JoinDigits(ReadOnlySpan<char> mantissa, ref long exponent)
    {
        var dot = mantissa.IndexOf('.');
        if (dot < 0)
            return mantissa.ToString();

        exponent -= mantissa.Length - dot - 1;
        return string.Concat(mantissa[..dot], mantissa[(dot + 1)..]);
    }
}
