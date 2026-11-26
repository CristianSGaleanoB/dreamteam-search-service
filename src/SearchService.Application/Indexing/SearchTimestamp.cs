using System.Globalization;
using System.Text.RegularExpressions;

namespace SearchService.Application.Indexing;

public static partial class SearchTimestamp
{
    private const long UnixEpochTicks = 621355968000000000;
    private const long MaximumPythonUtcTicks = 3155378975999999990;
    public const long MinimumEpochMicroseconds = -62135596800000000;
    public const long MaximumEpochMicroseconds = 253402300799999999;

    [GeneratedRegex(
        @"\A(?<year>[0-9]{4})-(?<month>[0-9]{2})-(?<day>[0-9]{2})[Tt](?<hour>[0-9]{2}):(?<minute>[0-9]{2}):(?<second>[0-9]{2})(?<fraction>\.[0-9]{1,6})?(?<zone>[Zz]|[+-][0-9]{2}:[0-9]{2})\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex TimestampPattern();

    public static bool TryParseEpochMicroseconds(string? value, out long epochMicroseconds)
    {
        epochMicroseconds = default;
        if (value is null) { return false; }

        var match = TimestampPattern().Match(value);
        if (!match.Success
            || !TryNumber(match, "year", out int year)
            || !TryNumber(match, "month", out int month)
            || !TryNumber(match, "day", out int day)
            || !TryNumber(match, "hour", out int hour)
            || !TryNumber(match, "minute", out int minute)
            || !TryNumber(match, "second", out int second)
            || hour > 23 || second > 59)
        {
            return false;
        }

        DateTime local;
        try
        {
            local = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified);
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        string fraction = match.Groups["fraction"].Value;
        long microseconds = fraction.Length == 0 ? 0
            : long.Parse(fraction.AsSpan(1).ToString().PadRight(6, '0'), NumberStyles.None, CultureInfo.InvariantCulture);

        string zone = match.Groups["zone"].Value;
        int offsetMinutes = 0;
        if (zone is not ("Z" or "z"))
        {
            int offsetHour = int.Parse(zone.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture);
            int offsetMinute = int.Parse(zone.AsSpan(4, 2), NumberStyles.None, CultureInfo.InvariantCulture);
            if (offsetHour > 23 || offsetMinute > 59) { return false; }
            int sign = zone[0] == '+' ? 1 : -1;
            offsetMinutes = sign * (offsetHour * 60 + offsetMinute);
        }

        long utcTicks = local.Ticks + microseconds * 10L - offsetMinutes * TimeSpan.TicksPerMinute;
        if (utcTicks < DateTime.MinValue.Ticks || utcTicks > MaximumPythonUtcTicks) { return false; }

        epochMicroseconds = (utcTicks - UnixEpochTicks) / 10;
        return true;
    }

    private static bool TryNumber(Match match, string group, out int value) =>
        int.TryParse(match.Groups[group].Value, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
