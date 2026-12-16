using System.Collections.Immutable;
using System.Globalization;

namespace CompanionApp.Tokenomics;

/// <summary>
/// Windows, timeline buckets and labels for each dashboard period. Calendar periods use UTC hour, day and month
/// boundaries. Rolling periods end with the bucket that contains the anchor: <see cref="TokenomicsPeriod.Last24Hours"/>
/// is the current UTC hour and the 23 before it, and <see cref="TokenomicsPeriod.Last7Days"/> is the current UTC day
/// and the 6 before it.
/// </summary>
public static class TokenomicsPeriods {
    /// <summary>Label shown on the dashboard's period toggle.</summary>
    public static string DisplayName(this TokenomicsPeriod period) => period switch {
        TokenomicsPeriod.Hourly => "This hour (UTC)",
        TokenomicsPeriod.Daily => "Today (UTC)",
        TokenomicsPeriod.Monthly => "This month (UTC)",
        TokenomicsPeriod.Last24Hours => "Last 24 h",
        TokenomicsPeriod.Last7Days => "Last 7 d",
        _ => period.ToString()
    };

    /// <summary>True for periods that trail the anchor rather than follow a calendar boundary.</summary>
    public static bool IsRolling(this TokenomicsPeriod period) =>
        period is TokenomicsPeriod.Last24Hours or TokenomicsPeriod.Last7Days;

    /// <summary>Returns the half-open UTC window [Start, End) for the period that contains <paramref name="anchor"/>.</summary>
    public static (DateTimeOffset Start, DateTimeOffset End) Window(this TokenomicsPeriod period, DateTimeOffset anchor) {
        var utc = anchor.ToUniversalTime();
        var hour = new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
        var day = new DateTimeOffset(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero);
        var month = new DateTimeOffset(utc.Year, utc.Month, 1, 0, 0, 0, TimeSpan.Zero);
        return period switch {
            TokenomicsPeriod.Hourly => (hour, hour.AddHours(1)),
            TokenomicsPeriod.Daily => (day, day.AddDays(1)),
            TokenomicsPeriod.Monthly => (month, month.AddMonths(1)),
            TokenomicsPeriod.Last24Hours => (hour.AddHours(-23), hour.AddHours(1)),
            TokenomicsPeriod.Last7Days => (day.AddDays(-6), day.AddDays(1)),
            _ => throw new ArgumentOutOfRangeException(nameof(period), period, "Unknown Tokenomics period.")
        };
    }

    /// <summary>Returns the start of every timeline bucket in the period's window, oldest first.</summary>
    public static ImmutableArray<DateTimeOffset> Buckets(this TokenomicsPeriod period, DateTimeOffset anchor) {
        var (start, end) = period.Window(anchor);
        var buckets = ImmutableArray.CreateBuilder<DateTimeOffset>();
        for (var bucket = start; bucket < end; bucket = period.NextBucket(bucket)) buckets.Add(bucket);
        return buckets.ToImmutable();
    }

    /// <summary>Returns the start of the bucket containing <paramref name="timestamp"/>.</summary>
    public static DateTimeOffset BucketStart(this TokenomicsPeriod period, DateTimeOffset timestamp) {
        var utc = timestamp.UtcDateTime;
        return period switch {
            TokenomicsPeriod.Hourly => new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, 0, TimeSpan.Zero),
            TokenomicsPeriod.Daily or TokenomicsPeriod.Last24Hours => new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero),
            _ => new DateTimeOffset(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero)
        };
    }

    /// <summary>Returns the bucket index of <paramref name="timestamp"/> within the period anchored at <paramref name="anchor"/>, or -1 outside it.</summary>
    public static int BucketIndex(this TokenomicsPeriod period, DateTimeOffset anchor, DateTimeOffset timestamp) {
        var (start, end) = period.Window(anchor);
        if (timestamp < start || timestamp >= end) return -1;
        var offset = period.BucketStart(timestamp) - start;
        return period switch {
            TokenomicsPeriod.Hourly => (int)offset.TotalMinutes,
            TokenomicsPeriod.Daily or TokenomicsPeriod.Last24Hours => (int)offset.TotalHours,
            _ => (int)offset.TotalDays
        };
    }

    /// <summary>Report timeline label: <c>HH:mm</c> for minute and hour buckets, <c>MMM d</c> for day buckets.</summary>
    public static string ReportLabel(this TokenomicsPeriod period, DateTimeOffset bucket) =>
        bucket.ToString(period is TokenomicsPeriod.Monthly or TokenomicsPeriod.Last7Days ? "MMM d" : "HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Timeline interval wording used in report descriptions.</summary>
    public static string IntervalLabel(this TokenomicsPeriod period) => period switch {
        TokenomicsPeriod.Hourly => "per minute",
        TokenomicsPeriod.Daily or TokenomicsPeriod.Last24Hours => "per hour",
        _ => "per day"
    };

    private static DateTimeOffset NextBucket(this TokenomicsPeriod period, DateTimeOffset bucket) => period switch {
        TokenomicsPeriod.Hourly => bucket.AddMinutes(1),
        TokenomicsPeriod.Daily or TokenomicsPeriod.Last24Hours => bucket.AddHours(1),
        _ => bucket.AddDays(1)
    };
}
