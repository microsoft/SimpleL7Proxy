using System.Globalization;
using CompanionApp.Components.Shared;

namespace CompanionApp.Observability;

/// <summary>Time windows selectable on EventHub Monitor and Insights; data older than the request retention is not available.</summary>
public static class ObservabilityWindows
{
    /// <summary>Window labels and durations, shortest first; the first is the default.</summary>
    public static IReadOnlyList<(string Label, TimeSpan Duration)> Options { get; } =
    [
        ("Last 1 h", TimeSpan.FromHours(1)),
        ("Last 24 h", TimeSpan.FromHours(24)),
        ("Last 7 d", TimeSpan.FromDays(7)),
    ];

    public static string DefaultLabel => Options[0].Label;

    /// <summary>Returns the duration for a window label, or the default window for an unknown label.</summary>
    public static TimeSpan Duration(string? label)
    {
        foreach (var option in Options)
        {
            if (string.Equals(option.Label, label, StringComparison.OrdinalIgnoreCase))
            {
                return option.Duration;
            }
        }

        return Options[0].Duration;
    }

    /// <summary>Short description such as "1 h" or "7 d" for tiles and notes.</summary>
    public static string Describe(TimeSpan duration) =>
        duration.TotalHours >= 48 && duration.TotalDays == Math.Floor(duration.TotalDays)
            ? duration.TotalDays.ToString("0", CultureInfo.InvariantCulture) + " d"
            : duration.TotalHours.ToString("0.#", CultureInfo.InvariantCulture) + " h";
}

/// <summary>Places each monitored request in time for windows and trend charts.</summary>
public static class ObservabilityRequestTime
{
    /// <summary>Observation delay beyond which a request is placed at the time the proxy completed it.</summary>
    public static readonly TimeSpan LateObservationTolerance = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Returns when CompanionApp observed the final event. A final event observed more than
    /// <see cref="LateObservationTolerance"/> after the proxy completed the request (for example, retained events replayed
    /// with <c>StartPosition=earliest</c> after a restart) is placed at the proxy's arrival time plus the request duration,
    /// so replayed history keeps its original times. A request is never placed later than it was observed.
    /// </summary>
    public static DateTimeOffset? Resolve(MultiRequestStatusItem item)
    {
        if (item.FinalizedAtUtc is { } finalized)
        {
            var observed = finalized.ToUniversalTime();
            if (item.EnqueuedAtUtc is { } enqueued)
            {
                var completed = enqueued.ToUniversalTime() + (item.Duration ?? TimeSpan.Zero);
                if (observed - completed > LateObservationTolerance)
                {
                    return completed;
                }
            }

            return observed;
        }

        if (item.EnqueuedAtUtc is { } enqueuedOnly)
        {
            return enqueuedOnly.ToUniversalTime();
        }

        var dateText = ObservabilityRequestProjection.ExtractHeaderValue(item.ResponseHeadersText, "Date")
            ?? ObservabilityRequestProjection.ExtractHeaderValue(item.ResponseHeadersText, "Timestamp")
            ?? ObservabilityRequestProjection.ExtractHeaderValue(item.ResponseHeadersText, "Request-Date")
            ?? ObservabilityRequestProjection.ExtractHeaderValue(item.RequestHeadersText, "Date")
            ?? ObservabilityRequestProjection.ExtractHeaderValue(item.RequestHeadersText, "Timestamp")
            ?? ObservabilityRequestProjection.ExtractHeaderValue(item.RequestHeadersText, "Request-Date");

        return DateTimeOffset.TryParse(dateText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToUniversalTime()
            : null;
    }
}

/// <summary>Completed-request totals for one window, using the same rules as the monitor store's runtime stats.</summary>
public sealed record RequestWindowStats(int TotalRequests, int Failed, double SuccessRate, double AvgLatencyMs, double AverageRequestSizeBytes)
{
    /// <summary>Summarizes final requests; backend attempts and still-running rows are not completed requests.</summary>
    public static RequestWindowStats Summarize(IEnumerable<MultiRequestStatusItem> items)
    {
        var total = 0;
        var decided = 0;
        var succeeded = 0;
        var failed = 0;
        var latencyCount = 0;
        var latencyTotalMs = 0.0;
        var sizeTotal = 0L;
        var sizeCount = 0;
        foreach (var item in items)
        {
            if (string.Equals(item.EventType, "S7P-BackendRequest", StringComparison.OrdinalIgnoreCase) || item.IsRunning)
            {
                continue;
            }

            total++;
            if (item.RequestContentLength > 0)
            {
                sizeTotal += item.RequestContentLength;
                sizeCount++;
            }

            if (item.StatusCode is { } status)
            {
                decided++;
                if (status is >= 200 and < 300)
                {
                    succeeded++;
                }
                else
                {
                    failed++;
                }
            }

            if (item.Duration is { } duration)
            {
                latencyTotalMs += duration.TotalMilliseconds;
                latencyCount++;
            }
        }

        return new RequestWindowStats(
            total,
            failed,
            decided == 0 ? 0 : succeeded * 100.0 / decided,
            latencyCount == 0 ? 0 : latencyTotalMs / latencyCount,
            sizeCount == 0 ? 0 : (double)sizeTotal / sizeCount);
    }
}
