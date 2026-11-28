using System.Globalization;

namespace NexoraRent.Core;

/// <summary>Writes a double as JavaScript's <c>String(number)</c> and <c>JSON.stringify</c> do.</summary>
public static class JsNumber
{
    /// <summary>
    /// ECMAScript Number::toString: the shortest digits that read back the same, in plain decimal
    /// notation from 1e-6 up to 1e21 and in exponent notation (<c>1e+21</c>, <c>1e-7</c>) outside it.
    /// </summary>
    public static string Format(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "JSON has no NaN or infinity");
        }

        if (value == 0)
        {
            return "0"; // -0 too.
        }

        var sign = value < 0 ? "-" : "";

        // "E16" is not the shortest; "R" is the shortest round trip, in either notation.
        var roundTrip = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        var (digits, n) = Decompose(roundTrip);
        var k = digits.Length;

        string text;
        if (k <= n && n <= 21)
        {
            text = digits + new string('0', n - k);
        }
        else if (0 < n && n <= 21)
        {
            text = digits[..n] + "." + digits[n..];
        }
        else if (-6 < n && n <= 0)
        {
            text = "0." + new string('0', -n) + digits;
        }
        else
        {
            var exponent = n - 1;
            text = digits[..1] + (k > 1 ? "." + digits[1..] : "") + "e" + (exponent >= 0 ? "+" : "-") + Math.Abs(exponent).ToString(CultureInfo.InvariantCulture);
        }

        return sign + text;
    }

    /// <summary>
    /// The significant digits <c>s</c> (no leading or trailing zeros) and <c>n</c> such that the
    /// value is <c>0.s × 10^n</c> shifted, i.e. <c>s × 10^(n − k)</c> as in the specification.
    /// </summary>
    private static (string Digits, int N) Decompose(string roundTrip)
    {
        var exponent = 0;
        var mantissa = roundTrip;
        var e = roundTrip.IndexOfAny(['E', 'e']);
        if (e >= 0)
        {
            exponent = int.Parse(roundTrip[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            mantissa = roundTrip[..e];
        }

        var dot = mantissa.IndexOf('.', StringComparison.Ordinal);
        var integerPart = dot >= 0 ? mantissa[..dot] : mantissa;
        var fraction = dot >= 0 ? mantissa[(dot + 1)..] : "";
        var all = integerPart + fraction;
        var pointPosition = integerPart.Length + exponent;

        var leading = all.Length - all.TrimStart('0').Length;
        var digits = all.Trim('0');
        return (digits, pointPosition - leading);
    }
}
