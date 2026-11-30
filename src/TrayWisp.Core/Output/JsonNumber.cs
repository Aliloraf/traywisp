using System.Buffers.Text;

namespace TrayWisp.Core.Output;

/// <summary>
/// Numbers of the JSON protocol. Whether one is in its range is decided from the decimal number as it is written, exactly;
/// only an accepted one is rounded to a <see cref="double"/> (docs/json-output-protocol.md, "Numbers"). The other way round, a
/// number outside of the range could be rounded to one of its bounds, and a negative one to zero.
/// </summary>
internal static class JsonNumber
{
    // An exponent beyond this decides the comparison by itself, whatever the (at most 32) digits are.
    private const int ExponentLimit = 10_000;

    // Below 10^MinMagnitude, less than half of the smallest double: rounded to zero.
    private const int MinMagnitude = -400;

    /// <summary>Whether a number is in a range, bounds included; if so, the <see cref="double"/> nearest to it, never a negative zero.</summary>
    /// <param name="token">A syntactically valid JSON number, at most <see cref="PluginOutputProtocol.MaxJsonNumberLength"/> characters long.</param>
    /// <param name="min">The smallest accepted number, not negative.</param>
    /// <param name="max">The largest accepted number, not negative.</param>
    /// <param name="value">The rounded number; 0 when it is not in the range.</param>
    public static bool TryRead(ReadOnlySpan<byte> token, int min, int max, out double value)
    {
        value = 0;
        if (token.Length > PluginOutputProtocol.MaxJsonNumberLength)
        {
            return false;
        }

        // The number without its sign is 0.DIGITS x 10^magnitude; the first digit is not zero, and there is none for zero.
        Span<byte> digits = stackalloc byte[PluginOutputProtocol.MaxJsonNumberLength];
        int count = 0;
        int magnitude = 0;
        bool isNegative = token[0] == '-';
        bool isFraction = false;
        int i = isNegative ? 1 : 0;
        for (; i < token.Length && token[i] is not ((byte)'e' or (byte)'E'); i++)
        {
            if (token[i] == '.')
            {
                isFraction = true;
                continue;
            }

            if (count == 0 && token[i] == '0')
            {
                magnitude -= isFraction ? 1 : 0;
                continue;
            }

            digits[count++] = token[i];
            magnitude += isFraction ? 0 : 1;
        }

        if (count == 0)
        {
            // Exactly zero, with any sign and exponent.
            return min <= 0;
        }

        magnitude += Exponent(token[i..]);
        if (isNegative || Compare(digits[..count], magnitude, min) < 0 || Compare(digits[..count], magnitude, max) > 0)
        {
            return false;
        }

        // Rounding is monotonic and the bounds are doubles, so the result is in the range too.
        return magnitude < MinMagnitude || (Utf8Parser.TryParse(token, out value, out int consumed) && consumed == token.Length);
    }

    // The exponent with its "e", or nothing.
    private static int Exponent(ReadOnlySpan<byte> token)
    {
        int exponent = 0;
        foreach (byte character in token)
        {
            if (character is >= (byte)'0' and <= (byte)'9')
            {
                exponent = Math.Min(ExponentLimit, (exponent * 10) + character - '0');
            }
        }

        return token.Contains((byte)'-') ? -exponent : exponent;
    }

    // Compares 0.DIGITS x 10^magnitude, which is positive, with a bound.
    private static int Compare(ReadOnlySpan<byte> digits, int magnitude, int bound)
    {
        if (bound <= 0)
        {
            return 1;
        }

        Span<byte> boundDigits = stackalloc byte[10];
        Utf8Formatter.TryFormat(bound, boundDigits, out int boundMagnitude);
        for (int i = 0; magnitude == boundMagnitude && i < Math.Max(digits.Length, boundMagnitude); i++)
        {
            int difference = (i < digits.Length ? digits[i] : '0') - (i < boundMagnitude ? boundDigits[i] : '0');
            if (difference != 0)
            {
                return difference;
            }
        }

        return magnitude.CompareTo(boundMagnitude);
    }
}
