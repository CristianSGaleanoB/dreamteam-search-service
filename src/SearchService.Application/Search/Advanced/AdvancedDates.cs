using System.Globalization;
using System.Text.RegularExpressions;

namespace SearchService.Application.Search.Advanced;

internal static partial class AdvancedDates
{
    private enum PeriodKind { Calendar, Year, RelativeInstant, LowerBound }
    private readonly record struct Period(DateTime Start, DateTime End, bool Utc = false,
        bool InferredYear = false, PeriodKind Kind = PeriodKind.Calendar)
    {
        internal bool Exact => Kind != PeriodKind.LowerBound && Start == End;
    }

    private static readonly CultureInfo s_english = CultureInfo.InvariantCulture;

    [GeneratedRegex(@"^(?<year>[0-9]{4})(?:(?<msep>[-/. ]?)(?<month>[0-9]{2})(?:(?<dsep>[-/. ]?)(?<day>[0-9]{2})(?:(?<hsep>[ Tt.-]?)(?<hour>[0-9]{2})(?::?(?<minute>[0-9]{2})(?::?(?<second>[0-9]{2})(?:\.?(?<micro>[0-9]{6}))?)?)?)?)?)?(?<utc>[Zz])?\z")]
    private static partial Regex Calendar();

    [GeneratedRegex(@"^now(?<n>[+-][0-9]+)(?<unit>[yMwdhms])\z")]
    private static partial Regex CompactOffset();

    [GeneratedRegex(@"\G *(?<n>[0-9]+) *(?<unit>years?|yrs?|ys?|months?|mons?|mos?|weeks?|wks?|ws?|days?|dys?|ds?|hours?|hrs?|hs?|minutes?|mins?|ms?|seconds?|secs?|s) *")]
    private static partial Regex OffsetUnit();

    [GeneratedRegex(@"^(?<hour>[0-9]{1,2})(?::(?<minute>[0-9]{2})(?::(?<second>[0-9]{2})(?:\.(?<micro>[0-9]{1,5}))?)?)?\s*(?<am>am|pm)?\z")]
    private static partial Regex Clock();

    internal static bool IsClock(string text) => Clock().IsMatch(text.ToLowerInvariant())
        && (text.Contains(':') || text.EndsWith("am", StringComparison.OrdinalIgnoreCase) || text.EndsWith("pm", StringComparison.OrdinalIgnoreCase))
        || text.ToLowerInvariant() is "now" or "noon" or "midnight";

    internal static bool Recognizes(string text, TemporalContext context)
    {
        int to = text.IndexOf(" to ", StringComparison.OrdinalIgnoreCase);
        return Interpret(to < 0 ? text : text[..to], to < 0 ? text : text[(to + 4)..], true, true, context, false) is not null;
    }

    internal static Bounds<DateTimeOffset>? Interpret(string? lower, string? upper, bool includeLower,
        bool includeUpper, TemporalContext context, bool dateOnly)
    {
        var now = TimeZoneInfo.ConvertTime(context.ReferenceInstant, context.Zone).DateTime;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        try
        {
            Period? lo = null, hi = null;
            if (!string.IsNullOrWhiteSpace(lower) && (lo = Read(lower.Trim(), now, startOnly: string.IsNullOrWhiteSpace(upper))) is null)
            {
                return null;
            }
            if (!string.IsNullOrWhiteSpace(upper) && (hi = lower == upper ? lo : Read(upper.Trim(), now)) is null)
            {
                return null;
            }

            if (lo is { } first && hi is { } last && lower != upper)
            {
                if (first.InferredYear)
                {
                    first = InYear(first, last.Start.Year);
                }
                if (last.InferredYear)
                {
                    last = InYear(last, Math.Max(now.Year, first.Start.Year));
                }
                if (first.Start.Year == last.Start.Year && (first.Kind == PeriodKind.Year) != (last.Kind == PeriodKind.Year))
                {
                    // Whoosh fills a bare year's missing month/day jointly with the
                    // other bound. On the right it takes the reference month/day.
                    if (first.Kind == PeriodKind.Year)
                    {
                        var end = last.End;
                        bool monthOnly = last.Start.Day == 1 && !last.Exact && end.Day == 1 &&
                            last.Start.AddMonths(1) == end;
                        first = monthOnly ? new(last.Start.Date, end.Date, first.Utc) :
                            Day(last.Start.Date) with { Utc = first.Utc };
                    }
                    else
                    {
                        last = Day(new DateTime(last.Start.Year, now.Month, now.Day)) with { Utc = last.Utc };
                    }
                }
                var lastInclusive = last.Exact ? last.End : last.End.AddMicroseconds(-1);
                if (first.Start.Date > lastInclusive.Date)
                {
                    if (first.InferredYear)
                    {
                        first = InYear(first, last.Start.Year - 1);
                    }
                    else if (last.InferredYear)
                    {
                        last = InYear(last, first.Start.Year + 1);
                    }
                    else
                    {
                        (first, last) = (last, first);
                    }
                }
                else if (first.Start > lastInclusive)
                {
                    if (first.Kind == PeriodKind.RelativeInstant && last.Kind == PeriodKind.RelativeInstant)
                    {
                        (first, last) = (last, first);
                    }
                    else
                    {
                        last = last with { Start = last.Start.AddDays(1), End = last.End.AddDays(1) };
                    }
                }
                lo = first;
                hi = last;
            }
            bool leftClosed = lo is null || !lo.Value.Exact || includeLower;
            bool rightClosed = hi is null || hi.Value.Exact && includeUpper;
            return new(lo is { } l ? Convert(l.Start, l.Utc, false) : null,
                hi is { } h ? Convert(h.End, h.Utc, !rightClosed) : null, leftClosed, rightClosed);
        }
        catch (ArgumentOutOfRangeException) { return null; } // calendar or UTC boundary overflow
        catch (OverflowException) { return null; }

        DateTimeOffset Convert(DateTime wall, bool utc, bool ceil)
        {
            if (dateOnly)
            {
                return new(ceil && wall.TimeOfDay != TimeSpan.Zero ? wall.Date.AddDays(1) : wall.Date, TimeSpan.Zero);
            }
            var zone = context.Zone;
            // Python zoneinfo attaches fold=0. Choose the earlier instant in a fold and
            // the offset before the transition for a nonexistent spring-forward time.
            var offset = utc ? TimeSpan.Zero : zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max()
                : zone.GetUtcOffset(zone.IsInvalidTime(wall) ? wall.AddDays(-1) : wall);
            return new DateTimeOffset(wall, offset).ToUniversalTime();
        }
    }

    private static Period InYear(Period period, int year)
    {
        int delta = year - period.Start.Year;
        return period with { Start = period.Start.AddYears(delta), End = period.End.AddYears(delta) };
    }

    private static Period? Read(string value, DateTime now, bool startOnly = false)
    {
        var today = now.Date;
        var month = new DateTime(now.Year, now.Month, 1);
        var year = new DateTime(now.Year, 1, 1);
        var lower = value.ToLowerInvariant();
        switch (lower)
        {
            case "today": return Day(today);
            case "tomorrow": return Day(today.AddDays(1));
            case "yesterday": return Day(today.AddDays(-1));
            case "now": return new(now, now, Kind: PeriodKind.RelativeInstant);
            case "noon": return new(today.AddHours(12), today.AddHours(12));
            case "midnight": return new(today, today);
            case "previous week":
                var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
                return new(monday.AddDays(-7), monday);
            case "previous quarter":
                var quarter = month.AddMonths(-((now.Month - 1) % 3));
                return new(quarter.AddMonths(-3), quarter);
            case "previous month": return new(month.AddMonths(-1), month);
            case "this month": return new(month, month.AddMonths(1));
            case "previous year": return new(year.AddYears(-1), year, Kind: PeriodKind.Year);
            case "this year": return new(year, year.AddYears(1), Kind: PeriodKind.Year);
        }

        var absolute = Calendar().Match(value);
        if (absolute.Success)
        {
            return ReadCalendar(absolute, startOnly);
        }

        if (value.StartsWith("now+", StringComparison.Ordinal) || value.StartsWith("now-", StringComparison.Ordinal) || value[0] is '+' or '-')
        {
            return Relative(value, now);
        }

        var parts = lower.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && parts[0] is "next" or "last")
        {
            string spelling = parts[1] switch
            {
                "mo" => "mon",
                "tu" or "tues" => "tue",
                "we" => "wed",
                "th" or "thur" => "thu",
                "fr" => "fri",
                "sa" => "sat",
                "su" => "sun",
                _ => parts[1],
            };
            int weekday = Array.FindIndex(s_english.DateTimeFormat.DayNames, d =>
                d.Equals(spelling, StringComparison.OrdinalIgnoreCase) || d[..3].Equals(spelling, StringComparison.OrdinalIgnoreCase));
            if (weekday < 0)
            {
                return null;
            }
            int delta = (weekday - (int)today.DayOfWeek + 7) % 7;
            return Day(today.AddDays(parts[0] == "next" ? (delta == 0 ? 7 : delta) : (delta == 0 ? -7 : delta - 7)));
        }

        int named = Array.FindIndex(s_english.DateTimeFormat.MonthNames, m => m.Length >= 3 &&
            (m.Equals(lower, StringComparison.OrdinalIgnoreCase) || m[..3].Equals(lower, StringComparison.OrdinalIgnoreCase)));
        if (named >= 0)
        {
            var start = new DateTime(now.Year, named + 1, 1);
            return new(start, start.AddMonths(1), InferredYear: true);
        }
        if (DateTime.TryParseExact(value, ["d MMMM yyyy", "d MMM yyyy", "MMMM d yyyy", "MMM d yyyy", "yyyy MMMM d", "yyyy MMM d", "yyyy d MMMM", "yyyy d MMM"], s_english,
            DateTimeStyles.None, out var day))
        {
            return Day(day);
        }

        if (DateTime.TryParseExact(value, ["MMMM yyyy", "MMM yyyy"], s_english, DateTimeStyles.None, out var namedMonth))
        {
            return new(namedMonth, namedMonth.AddMonths(1));
        }
        if (DateTime.TryParseExact($"{value} {now.Year:D4}", ["d MMMM yyyy", "d MMM yyyy", "MMMM d yyyy", "MMM d yyyy"],
            s_english, DateTimeStyles.None, out var namedDay))
        {
            return Day(namedDay) with { InferredYear = true };
        }
        if (parts.Length == 2 && parts[0] == "now" && parts[1].Length == 4 && parts[1].All(char.IsAsciiDigit))
        {
            int y = int.Parse(parts[1], s_english);
            var instant = new DateTime(y, now.Month, now.Day) + now.TimeOfDay;
            return new(instant, instant);
        }

        // A time on its own uses the reference day. A day plus a time retains clock precision.
        int space = lower.IndexOf(' ');
        var date = today;
        string time = lower;
        if (space >= 0 && lower[..space] is "today" or "yesterday" or "tomorrow")
        {
            date = today.AddDays(lower[..space] switch { "yesterday" => -1, "tomorrow" => 1, _ => 0 });
            time = lower[(space + 1)..];
        }
        if (time is "noon" or "midnight")
        {
            var point = date.AddHours(time == "noon" ? 12 : 0);
            return new(point, point);
        }
        var clock = Clock().Match(time);
        if (!clock.Success || !clock.Groups["minute"].Success && !clock.Groups["am"].Success)
        {
            return null;
        }
        int hour = Part(clock, "hour");
        if (clock.Groups["am"].Success)
        {
            if (clock.Groups["hour"].Value[0] == '0' || hour is < 1 or > 12)
            {
                return null;
            }
            hour = hour % 12 + (clock.Groups["am"].Value == "pm" ? 12 : 0);
        }
        else if (clock.Groups["hour"].Length != 2)
        {
            return null;
        }
        var local = date + new TimeOnly(hour, Part(clock, "minute"), Part(clock, "second")).ToTimeSpan();
        if (clock.Groups["micro"].Success)
        {
            local = local.AddMicroseconds(Part(clock, "micro"));
            return new(local, local);
        }
        return new(local, clock.Groups["second"].Success ? local.AddSeconds(1)
            : clock.Groups["minute"].Success ? local.AddMinutes(1) : local.AddHours(1));
    }

    private static Period? Relative(string value, DateTime now)
    {
        long months = 0, ticks = 0;
        var compact = CompactOffset().Match(value);
        if (compact.Success)
        {
            if (!long.TryParse(compact.Groups["n"].Value, s_english, out long count))
            {
                return null;
            }
            Add("yMwdhms".IndexOf(compact.Groups["unit"].Value[0]), count);
        }
        else
        {
            if (value[0] is not ('+' or '-'))
            {
                return null;
            }
            string lower = value.ToLowerInvariant();
            int position = 1, previousUnit = -1;
            while (position < lower.Length)
            {
                var part = OffsetUnit().Match(lower, position);
                if (!part.Success || !long.TryParse(part.Groups["n"].Value, s_english, out long count))
                {
                    return null;
                }
                string spelling = part.Groups["unit"].Value;
                int unit = spelling[0] switch
                {
                    'y' => 0,
                    'm' when spelling.StartsWith("mo", StringComparison.Ordinal) => 1,
                    'w' => 2,
                    'd' => 3,
                    'h' => 4,
                    'm' => 5,
                    _ => 6,
                };
                if (unit <= previousUnit)
                {
                    return null;
                }
                previousUnit = unit;
                Add(unit, value[0] == '-' ? -count : count);
                position += part.Length;
            }
        }
        var instant = now.AddMonths(checked((int)months)).AddTicks(ticks);
        return new(instant, instant, Kind: PeriodKind.RelativeInstant);

        void Add(int unit, long count)
        {
            checked
            {
                if (unit <= 1)
                {
                    months += count * (unit == 0 ? 12 : 1);
                }
                else
                {
                    ticks += count * (unit switch
                    {
                        2 => 7 * TimeSpan.TicksPerDay,
                        3 => TimeSpan.TicksPerDay,
                        4 => TimeSpan.TicksPerHour,
                        5 => TimeSpan.TicksPerMinute,
                        _ => TimeSpan.TicksPerSecond,
                    });
                }
            }
        }
    }

    private static Period Day(DateTime start) => new(start, start.AddDays(1));
    private static int Part(Match match, string group, int fallback = 0) =>
        match.Groups[group].Success ? int.Parse(match.Groups[group].Value, s_english) : fallback;

    private static Period? ReadCalendar(Match m, bool startOnly)
    {
        bool utc = m.Groups["utc"].Success;
        string hourSeparator = m.Groups["hsep"].Value;
        if (utc && hourSeparator is not ("T" or "t"))
        {
            return null;
        }
        if (m.Groups["day"].Success && m.Groups["dsep"].Length == 0 && m.Groups["msep"].Length > 0
            || m.Groups["hour"].Success && hourSeparator.Length == 0 && m.Groups["dsep"].Length > 0)
        {
            return null;
        }
        var start = new DateTime(Part(m, "year"), Part(m, "month", 1), Part(m, "day", 1),
            Part(m, "hour"), Part(m, "minute"), Part(m, "second")).AddMicroseconds(Part(m, "micro"));
        if (startOnly && !m.Groups["micro"].Success)
        {
            return new(start, start, utc, Kind: PeriodKind.LowerBound);
        }
        var end = m.Groups["micro"].Success ? start : m.Groups["second"].Success ? start.AddSeconds(1)
            : m.Groups["minute"].Success ? start.AddMinutes(1) : m.Groups["hour"].Success ? start.AddHours(1)
            : m.Groups["day"].Success ? start.AddDays(1) : m.Groups["month"].Success ? start.AddMonths(1) : start.AddYears(1);
        return new(start, end, utc, Kind: m.Groups["month"].Success ? PeriodKind.Calendar : PeriodKind.Year);
    }
}
