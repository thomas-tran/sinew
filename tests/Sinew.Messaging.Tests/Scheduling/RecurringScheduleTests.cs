using System;
using System.Collections.Generic;
using CsCheck;

namespace Sinew.Messaging.Tests.Scheduling;

/// <summary>The recurring schedule: fixed interval and a small cron dialect, both evaluated in UTC with no clock of their own.</summary>
public class RecurringScheduleTests
{
    private const string Seed = "0N0XIzNsQ0O2";

    private static DateTimeOffset Utc(int y, int mo, int d, int h = 0, int mi = 0, int s = 0, int ms = 0) =>
        new(y, mo, d, h, mi, s, ms, TimeSpan.Zero);

    public static TheoryData<string, DateTimeOffset, DateTimeOffset> NextOccurrences => new()
    {
        // Every 15 minutes, on the minute (six fields, seconds first).
        { "0 */15 * * * *", Utc(2026, 12, 6, 9, 0), Utc(2026, 12, 6, 9, 15) },
        { "0 */15 * * * *", Utc(2026, 12, 6, 9, 14, 59, 999), Utc(2026, 12, 6, 9, 15) },
        { "0 */15 * * * *", Utc(2026, 12, 6, 9, 46), Utc(2026, 12, 6, 10, 0) },
        // Five fields mean second 0.
        { "*/5 * * * *", Utc(2026, 12, 6, 9, 0, 0), Utc(2026, 12, 6, 9, 5) },
        // Daily at a fixed time, before and after it has passed.
        { "0 0 2 * * *", Utc(2026, 12, 6, 1, 59, 59), Utc(2026, 12, 6, 2, 0) },
        { "0 0 2 * * *", Utc(2026, 12, 6, 2, 0, 0), Utc(2026, 12, 7, 2, 0) },
        // Weekdays only: Saturday 2026-12-05 11:00 waits for Monday 2026-12-07.
        { "0 30 9 * * MON-FRI", Utc(2026, 12, 5, 11, 0), Utc(2026, 12, 7, 9, 30) },
        { "0 30 9 * * 1-5", Utc(2026, 12, 4, 9, 30), Utc(2026, 12, 7, 9, 30) },
        // First of the month, across a year end.
        { "0 0 0 1 * *", Utc(2026, 12, 6), Utc(2027, 1, 1) },
        // A day that not every month has: 31st skips April, June, September and November.
        { "0 0 0 31 * *", Utc(2026, 3, 31, 0, 0, 1), Utc(2026, 5, 31) },
        // Leap day: the next one after 2026 is in 2028.
        { "0 0 12 29 FEB *", Utc(2026, 12, 6), Utc(2028, 2, 29, 12) },
        // Lists, ranges with a step, names for months.
        { "0 0,30 8-10/2 * * *", Utc(2026, 12, 6, 8, 30), Utc(2026, 12, 6, 10, 0) },
        { "0 0 0 25 DEC,JAN *", Utc(2026, 12, 26), Utc(2027, 1, 25) },
        // Seconds field.
        { "*/20 * * * * *", Utc(2026, 12, 6, 9, 0, 41), Utc(2026, 12, 6, 9, 1, 0) },
        // Day of month and day of week both restricted: either may match (the classic cron rule). 2026-12-06 is a Sunday.
        { "0 0 0 10 * SUN", Utc(2026, 12, 6, 0, 0, 1), Utc(2026, 12, 10) },
        { "0 0 0 10 * SUN", Utc(2026, 12, 10, 0, 0, 1), Utc(2026, 12, 13) },
        // Sunday may be written 0 or 7.
        { "0 0 0 * * 0", Utc(2026, 12, 6, 0, 0, 1), Utc(2026, 12, 13) },
        { "0 0 0 * * 7", Utc(2026, 12, 6, 0, 0, 1), Utc(2026, 12, 13) },
        // A step from a start value runs to the end of the field.
        { "0 10/20 * * * *", Utc(2026, 12, 6, 9, 31), Utc(2026, 12, 6, 9, 50) },
    };

    [Theory]
    [MemberData(nameof(NextOccurrences))]
    public void Cron_returns_the_first_occurrence_strictly_after_the_given_time(string expression, DateTimeOffset after, DateTimeOffset expected)
    {
        var schedule = RecurringSchedule.Cron(expression);

        Assert.Equal(expected, schedule.NextAfter(after));
    }

    [Fact]
    public void The_time_zone_of_the_given_time_does_not_matter_only_the_instant()
    {
        var schedule = RecurringSchedule.Cron("0 0 2 * * *");
        var sydney = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.FromHours(11));

        Assert.Equal(Utc(2026, 12, 6, 2), schedule.NextAfter(sydney));
        Assert.Equal(TimeSpan.Zero, schedule.NextAfter(sydney)!.Value.Offset);
    }

    [Theory]
    [InlineData("0 0 0 30 FEB *")]
    [InlineData("0 0 0 31 4 *")]
    public void An_expression_that_no_date_can_satisfy_has_no_next_occurrence(string expression)
    {
        Assert.Null(RecurringSchedule.Cron(expression).NextAfter(Utc(2026, 12, 6)));
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("* * *", "5 or 6")]
    [InlineData("0 0 0 0 0 0 0", "5 or 6")]
    [InlineData("60 * * * * *", "second")]
    [InlineData("0 60 * * * *", "minute")]
    [InlineData("0 0 24 * * *", "hour")]
    [InlineData("0 0 0 0 * *", "day-of-month")]
    [InlineData("0 0 0 32 * *", "day-of-month")]
    [InlineData("0 0 0 * 13 *", "month")]
    [InlineData("0 0 0 * * 8", "day-of-week")]
    [InlineData("0 0 0 * * FUNDAY", "day-of-week")]
    [InlineData("0 5-1 * * * *", "minute")]
    [InlineData("0 */0 * * * *", "minute")]
    [InlineData("0 */x * * * *", "minute")]
    [InlineData("0 , * * * *", "minute")]
    [InlineData("0 1-2-3 * * * *", "minute")]
    public void An_invalid_expression_is_refused_and_the_message_names_the_field(string expression, string expectedInMessage)
    {
        var ex = Assert.Throws<FormatException>(() => RecurringSchedule.Cron(expression));

        Assert.Contains(expectedInMessage, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_interval_is_anchored_to_the_epoch_so_every_instance_computes_the_same_times()
    {
        var schedule = RecurringSchedule.Every(TimeSpan.FromMinutes(15));

        Assert.Equal(Utc(2026, 12, 6, 9, 15), schedule.NextAfter(Utc(2026, 12, 6, 9, 0)));
        Assert.Equal(Utc(2026, 12, 6, 9, 15), schedule.NextAfter(Utc(2026, 12, 6, 9, 14, 59)));
        Assert.Equal(Utc(2026, 12, 6, 9, 30), schedule.NextAfter(Utc(2026, 12, 6, 9, 15)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(500)]
    public void An_interval_below_one_second_or_not_whole_seconds_is_refused(int milliseconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RecurringSchedule.Every(TimeSpan.FromMilliseconds(milliseconds)));
    }

    [Fact]
    public void An_interval_that_is_not_whole_seconds_is_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RecurringSchedule.Every(TimeSpan.FromMilliseconds(1500)));
    }

    [Fact]
    public void The_text_form_identifies_the_schedule_so_a_changed_definition_can_be_detected()
    {
        Assert.Equal("cron 0 */15 * * * *", RecurringSchedule.Cron("0 */15 * * * *").Text);
        Assert.Equal("cron 0 */15 * * * *", RecurringSchedule.Cron("  0   */15 * * * *  ").Text);
        Assert.Equal("every 900s", RecurringSchedule.Every(TimeSpan.FromMinutes(15)).Text);
        Assert.NotEqual(RecurringSchedule.Cron("0 */15 * * * *").Text, RecurringSchedule.Cron("0 */10 * * * *").Text);
    }

    private sealed record Case(string Expression, Func<DateTimeOffset, bool> Matches);

    private static readonly Case[] Cases =
    [
        new("0 */15 * * * *", t => t.Second == 0 && t.Minute % 15 == 0),
        new("30 0 6,18 * * *", t => t.Second == 30 && t.Minute == 0 && (t.Hour == 6 || t.Hour == 18)),
        new("0 0 0 * * MON-FRI", t => t is { Second: 0, Minute: 0, Hour: 0 } && t.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Friday),
        new("0 0 0 1,15 * *", t => t is { Second: 0, Minute: 0, Hour: 0 } && t.Day is 1 or 15),
        new("*/10 */7 * * * *", t => t.Second % 10 == 0 && t.Minute % 7 == 0),
    ];

    [Fact]
    public void Every_occurrence_matches_the_expression_and_none_is_skipped()
    {
        // The oracle is a per-second scan with a hand-written predicate, so it shares no code with the parser. The scan covers
        // two days, which holds several occurrences of every case.
        var gen = Gen.Int[0, Cases.Length - 1].SelectMany(i => Gen.Int[0, 3 * 365 * 24 * 3600].Select(seconds => (Case: Cases[i], Start: Utc(2026, 1, 1).AddSeconds(seconds))));

        gen.Sample(
            sample =>
            {
                var (testCase, start) = sample;
                var schedule = RecurringSchedule.Cron(testCase.Expression);
                var expected = new List<DateTimeOffset>();
                for (var t = start.AddSeconds(1); t <= start.AddHours(48); t = t.AddSeconds(1))
                {
                    if (testCase.Matches(t))
                    {
                        expected.Add(t);
                    }
                }

                var actual = new List<DateTimeOffset>();
                for (var next = schedule.NextAfter(start); next is { } n && n <= start.AddHours(48); next = schedule.NextAfter(n))
                {
                    actual.Add(n);
                }

                Assert.Equal(expected, actual);
            },
            iter: 60,
            seed: Seed);
    }
}
