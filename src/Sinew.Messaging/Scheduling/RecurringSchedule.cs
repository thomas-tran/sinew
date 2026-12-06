using System;
using System.Collections.Generic;
using System.Globalization;

namespace Sinew.Messaging;

/// <summary>
/// When a recurring message is due: a fixed interval, or a cron expression. Both are evaluated in UTC and read no clock, so the same
/// instant gives the same answer on every instance and in tests.
/// </summary>
/// <remarks>
/// No time zones, no calendars, and no <c>L</c>, <c>W</c> or <c>#</c> modifiers. A daily time of day is a cron expression such as
/// <c>0 30 9 * * *</c>. Day of month and day of week follow the classic cron rule: when both are restricted, a day matches if
/// either does.
/// </remarks>
public sealed class RecurringSchedule
{
    // The longest gap between two valid dates is the leap day, up to eight years in a century change (2096 to 2104). A search
    // past this horizon means the expression names no date that exists, such as 30 February.
    private const int SearchYears = 9;

    private static readonly string[] MonthNames = ["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"];
    private static readonly string[] DayNames = ["SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT"];

    private readonly TimeSpan? _interval;
    private readonly CronFields? _cron;

    private RecurringSchedule(string text, TimeSpan? interval, CronFields? cron)
    {
        Text = text;
        _interval = interval;
        _cron = cron;
    }

    /// <summary>
    /// A stable description of the schedule. The store keeps it to notice that a definition changed between deployments, in which case
    /// the next due time is computed again.
    /// </summary>
    public string Text { get; }

    /// <summary>
    /// Due every <paramref name="interval"/>, counted from 1970-01-01T00:00:00Z. Anchoring to the epoch, not to the first run, means every
    /// instance and every restart agree on the due times, and a 15-minute interval fires on the quarter hours.
    /// </summary>
    /// <param name="interval">The gap between due times: a whole number of seconds, at least one.</param>
    /// <returns>The schedule.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The interval is shorter than a second or not a whole number of seconds.</exception>
    public static RecurringSchedule Every(TimeSpan interval)
    {
        if (interval < TimeSpan.FromSeconds(1) || interval.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(interval), interval, "An interval must be a whole number of seconds, at least one.");
        }

        return new RecurringSchedule(string.Create(CultureInfo.InvariantCulture, $"every {(long)interval.TotalSeconds}s"), interval, null);
    }

    /// <summary>
    /// Due when a cron expression matches, in UTC. Six fields, seconds first: <c>second minute hour day-of-month month day-of-week</c>.
    /// Five fields leave out the seconds and mean second 0. Each field takes <c>*</c>, a number, a range <c>a-b</c>, a step
    /// <c>*/n</c> or <c>a-b/n</c> or <c>a/n</c>, and comma-separated lists of those. Months and weekdays accept three-letter English names;
    /// Sunday is 0 or 7.
    /// </summary>
    /// <param name="expression">The expression.</param>
    /// <returns>The schedule.</returns>
    /// <exception cref="FormatException">The expression is not valid. The message names the field and says what is wrong.</exception>
    public static RecurringSchedule Cron(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        var fields = CronFields.Parse(expression);
        return new RecurringSchedule("cron " + string.Join(' ', fields.Normalized), null, fields);
    }

    /// <summary>The first due time strictly after <paramref name="after"/>.</summary>
    /// <param name="after">The instant to search from. Only the instant matters, not its offset.</param>
    /// <returns>The due time in UTC, or <see langword="null"/> when no date can ever match, such as 30 February.</returns>
    public DateTimeOffset? NextAfter(DateTimeOffset after)
    {
        if (_interval is { } interval)
        {
            var seconds = (long)interval.TotalSeconds;
            var elapsed = after.ToUnixTimeSeconds();
            var intervalsPassed = elapsed >= 0 ? elapsed / seconds : -((-elapsed + seconds - 1) / seconds);
            return DateTimeOffset.FromUnixTimeSeconds((intervalsPassed + 1) * seconds);
        }

        return _cron!.Next(after);
    }

    private sealed class CronFields
    {
        private readonly bool[] _seconds;
        private readonly bool[] _minutes;
        private readonly bool[] _hours;
        private readonly bool[] _daysOfMonth;
        private readonly bool[] _months;
        private readonly bool[] _daysOfWeek;
        private readonly bool _dayOfMonthRestricted;
        private readonly bool _dayOfWeekRestricted;

        private CronFields(string[] normalized, bool[] seconds, bool[] minutes, bool[] hours, bool[] daysOfMonth, bool[] months, bool[] daysOfWeek, bool domRestricted, bool dowRestricted)
        {
            Normalized = normalized;
            _seconds = seconds;
            _minutes = minutes;
            _hours = hours;
            _daysOfMonth = daysOfMonth;
            _months = months;
            _daysOfWeek = daysOfWeek;
            _dayOfMonthRestricted = domRestricted;
            _dayOfWeekRestricted = dowRestricted;
        }

        public string[] Normalized { get; }

        public static CronFields Parse(string expression)
        {
            var parts = expression.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                throw new FormatException("The cron expression is empty. Write 5 or 6 fields, for example '0 */15 * * * *'.");
            }

            if (parts.Length is not (5 or 6))
            {
                throw new FormatException($"The cron expression '{expression}' has {parts.Length} fields; it needs 5 or 6 (second minute hour day-of-month month day-of-week, seconds optional).");
            }

            // Five fields have no seconds field: second 0.
            var all = parts.Length == 5 ? ["0", .. parts] : parts;
            var seconds = Field(all[0], "second", 0, 59, null, false);
            var minutes = Field(all[1], "minute", 0, 59, null, false);
            var hours = Field(all[2], "hour", 0, 23, null, false);
            var dom = Field(all[3], "day-of-month", 1, 31, null, false);
            var months = Field(all[4], "month", 1, 12, MonthNames, true);
            var dow = Field(all[5], "day-of-week", 0, 7, DayNames, false);

            // 7 is the second spelling of Sunday.
            dow[0] |= dow[7];
            return new CronFields(all, seconds, minutes, hours, dom, months, dow, IsRestricted(all[3]), IsRestricted(all[5]));
        }

        // A field that starts with '*' counts as unrestricted, as in Vixie cron, so '*/2' in one day field does not switch on the OR rule.
        private static bool IsRestricted(string field) => !field.StartsWith('*') && field != "?";

        public DateTimeOffset? Next(DateTimeOffset after)
        {
            var utc = after.UtcDateTime;
            var t = new DateTime(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc).AddSeconds(1);
            var horizon = t.AddYears(SearchYears);

            // Advance the largest field that does not match to its next value and reset the smaller ones, so every step skips a
            // whole unit instead of testing each second.
            while (t <= horizon)
            {
                if (!_months[t.Month])
                {
                    t = new DateTime(t.Year, t.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
                }
                else if (!DayMatches(t))
                {
                    t = t.Date.AddDays(1);
                }
                else if (!_hours[t.Hour])
                {
                    t = new DateTime(t.Year, t.Month, t.Day, t.Hour, 0, 0, DateTimeKind.Utc).AddHours(1);
                }
                else if (!_minutes[t.Minute])
                {
                    t = new DateTime(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, DateTimeKind.Utc).AddMinutes(1);
                }
                else if (!_seconds[t.Second])
                {
                    t = t.AddSeconds(1);
                }
                else
                {
                    return new DateTimeOffset(t, TimeSpan.Zero);
                }
            }

            return null;
        }

        private bool DayMatches(DateTime t)
        {
            var domMatches = _daysOfMonth[t.Day];
            var dowMatches = _daysOfWeek[(int)t.DayOfWeek];
            return _dayOfMonthRestricted && _dayOfWeekRestricted
                ? domMatches || dowMatches
                : domMatches && dowMatches;
        }

        private static bool[] Field(string text, string name, int min, int max, string[]? names, bool namesStartAtOne)
        {
            var set = new bool[max + 1];
            foreach (var item in text.Split(','))
            {
                AddItem(set, item, text, name, min, max, names, namesStartAtOne);
            }

            return set;
        }

        private static void AddItem(bool[] set, string item, string whole, string name, int min, int max, string[]? names, bool namesStartAtOne)
        {
            if (item.Length == 0)
            {
                throw Bad(name, whole, "a list has an empty entry");
            }

            var step = 1;
            var range = item;
            var slash = item.IndexOf('/', StringComparison.Ordinal);
            if (slash >= 0)
            {
                range = item[..slash];
                if (!int.TryParse(item[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out step) || step < 1)
                {
                    throw Bad(name, whole, $"'{item[(slash + 1)..]}' is not a step of 1 or more");
                }
            }

            int from, to;
            if (range is "*" or "?")
            {
                (from, to) = (min, name == "day-of-week" ? 6 : max);
            }
            else
            {
                var dash = range.IndexOf('-', StringComparison.Ordinal);
                if (dash < 0)
                {
                    from = Value(range, name, whole, min, max, names, namesStartAtOne);

                    // 'a/n' means a through the end of the field; a bare 'a' is just a.
                    to = slash >= 0 ? (name == "day-of-week" ? 6 : max) : from;
                }
                else
                {
                    from = Value(range[..dash], name, whole, min, max, names, namesStartAtOne);
                    to = Value(range[(dash + 1)..], name, whole, min, max, names, namesStartAtOne);
                    if (to < from)
                    {
                        throw Bad(name, whole, $"the range '{range}' runs backwards");
                    }
                }
            }

            for (var v = from; v <= to; v += step)
            {
                set[v] = true;
            }
        }

        private static int Value(string text, string name, string whole, int min, int max, string[]? names, bool namesStartAtOne)
        {
            if (names is not null)
            {
                var index = Array.FindIndex(names, n => string.Equals(n, text, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                {
                    return index + (namesStartAtOne ? 1 : 0);
                }
            }

            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                throw Bad(name, whole, $"'{text}' is not a number{(names is null ? string.Empty : " or a name")}");
            }

            return value >= min && value <= max
                ? value
                : throw Bad(name, whole, $"{value} is outside {min} to {max}");
        }

        private static FormatException Bad(string field, string text, string why) =>
            new($"Invalid cron {field} field '{text}': {why}.");
    }
}
