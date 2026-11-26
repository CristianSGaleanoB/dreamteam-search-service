using System.Globalization;
using System.Text.Json;

namespace SearchService.Api.Contracts;

public static partial class CandidateJson
{
    private static long Integer(JsonElement value, string field, long minimum, long maximum = long.MaxValue)
    {
        if (value.ValueKind != JsonValueKind.Number)
        {
            throw FieldError(field, $"Expected an integer for {field}.");
        }
        if (!value.TryGetInt64(out long number))
        {
            number = ExactNonnegativeInteger(value.GetRawText(), field);
        }
        if (number < minimum || number > maximum)
        {
            throw FieldError(field, $"Integer outside supported range for {field}.");
        }
        return number;
    }

    // JSON Schema accepts integral decimals and exponents. Strip insignificant zeros
    // before shifting the point so neither rounding nor a huge power is needed.
    private static long ExactNonnegativeInteger(string raw, string field)
    {
        int exponentAt = raw.AsSpan().IndexOfAny('E', 'e');
        var mantissa = exponentAt < 0 ? raw.AsSpan() : raw.AsSpan(0, exponentAt);
        int point = mantissa.IndexOf('.');
        int fractionalDigits = point < 0 ? 0 : mantissa.Length - point - 1;
        string digits = mantissa.TrimStart('-').ToString().Replace(".", "");
        var trimmed = digits.AsSpan().TrimEnd('0');
        var significant = trimmed.TrimStart('0');
        if (significant.IsEmpty)
        {
            return 0;
        }

        long exponent = 0;
        if (mantissa[0] == '-' || significant.Length > 19 ||
            (exponentAt >= 0 && !long.TryParse(raw.AsSpan(exponentAt + 1), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out exponent)))
        {
            throw FieldError(field, $"Integer outside supported range for {field}.");
        }

        int trailingZeros = digits.Length - trimmed.Length;
        long minimumExponent = fractionalDigits - trailingZeros;
        if (exponent < minimumExponent || exponent > minimumExponent + 19 - significant.Length)
        {
            throw FieldError(field, $"Expected an in-range integer for {field}.");
        }
        string normalized = significant.ToString() + new string('0', (int)(exponent - minimumExponent));
        if (!long.TryParse(normalized, NumberStyles.None, CultureInfo.InvariantCulture, out long number))
        {
            throw FieldError(field, $"Integer outside supported range for {field}.");
        }
        return number;
    }

    private static double Score(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double score) || !double.IsFinite(score))
        {
            throw new JsonException("Expected a finite numeric score.");
        }
        if (score == 0)
        {
            var raw = value.GetRawText().AsSpan();
            int exponentAt = raw.IndexOfAny('e', 'E');
            var mantissa = exponentAt < 0 ? raw : raw[..exponentAt];
            if (mantissa.ContainsAnyInRange('1', '9'))
            {
                throw new JsonException("Score is too small to represent.");
            }
        }
        return score;
    }
}
