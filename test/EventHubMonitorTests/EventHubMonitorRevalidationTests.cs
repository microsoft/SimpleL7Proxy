using CompanionApp.Components.Shared;
using CompanionApp.Tokenomics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace EventHubMonitorTests;

/// <summary>
/// Revalidation suite for the EventHub Monitor page. Drives the real ingest path
/// (<see cref="EventHubReader"/> importing an NDJSON fixture into a real
/// <see cref="EventHubMonitorStore"/>) and asserts the derived snapshot values that the
/// page renders. Maps 1:1 to the validation checklist in
/// <c>EVENTHUB_MONITOR_REQUIREMENTS.md</c> (§J) and the invariants (§I).
///
/// Run: <c>dotnet test test/EventHubMonitorTests/EventHubMonitorTests.csproj</c>
/// </summary>
[TestClass]
public sealed class EventHubMonitorRevalidationTests
{
    // Deterministic clock so requests-per-second (5s trailing window) and retention are exact.
    private static readonly DateTimeOffset FixedNow = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private MonitorSnapshot _snapshot = new();
    private EventHubMonitorStore _store = null!;

    [TestInitialize]
    public async Task LoadFixtureAsync()
    {
        _store = new EventHubMonitorStore(new FixedTimeProvider(FixedNow));
        var catalog = new ProxyMetricsCatalog();

        var options = Options.Create(new EventHubMonitorOptions
        {
            EventHubEnabled = false, // import the file, then ExecuteAsync returns.
            LocalFilePath = Path.Combine(AppContext.BaseDirectory, "fixtures", "eventhub-sample.ndjson"),
        });

        var reader = new EventHubReader(_store, catalog, options, NullLogger<EventHubReader>.Instance);

        await reader.StartAsync(CancellationToken.None);
        await reader.ExecuteTask!; // completes once the file import finishes.
        await reader.StopAsync(CancellationToken.None);

        _snapshot = _store.GetSnapshot();
    }

    // ── §J: page loads / has data, aging disabled during import (§I #4) ──

    [TestMethod]
    public async Task MetadataOnlyFixture_RetainsRouteAndApplicationWithoutInventingUserOrUsage()
    {
        var app = Guid.NewGuid().ToString("D");
        var path = Path.GetTempFileName();
        try {
            await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> {
                ["Type"] = "S7P-ProxyRequest", ["MID"] = Guid.NewGuid().ToString("N"), ["Method"] = "POST",
                ["Status"] = "200", ["MatchedRoute"] = "Path_catalog", ["ValidatedCallerAppId"] = app,
                ["UsageAvailable"] = "false", ["Usage.Prompt_Tokens"] = "10"
            }));
            var monitor = new EventHubMonitorStore();
            using var reader = new EventHubReader(monitor, new ProxyMetricsCatalog(),
                Options.Create(new EventHubMonitorOptions { EventHubEnabled = false, LocalFilePath = path }),
                NullLogger<EventHubReader>.Instance);
            await reader.StartAsync(CancellationToken.None);
            await reader.ExecuteTask!;
            var item = monitor.GetSnapshot().Requests.Single();
            StringAssert.StartsWith(item.RequestHeadersText!, "POST Path_catalog");
            StringAssert.Contains(item.RequestHeadersText!, "ValidatedCallerAppId: " + app);
            Assert.IsTrue(string.IsNullOrEmpty(item.UserId));
            Assert.AreEqual(0, CompanionApp.Observability.ObservedUsageParser.Parse(item).Count);
            await reader.StopAsync(CancellationToken.None);
        }
        finally {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void Import_MarksDataReceived_AndDisablesAging()
    {
        Assert.IsTrue(_snapshot.HasData, "Snapshot should report data after import.");
        Assert.IsTrue(_store.DisableRequestAging, "Local-file import MUST disable request aging.");
    }

    // ── §I #1: backend-request items feed Endpoints only, excluded from runtime aggregates ──

    [TestMethod]
    public void BackendRequestItems_AreStoredButExcludedFromRuntimeTotals()
    {
        var backendRequestCount = _snapshot.Requests.Count(r =>
            string.Equals(r.EventType, "S7P-BackendRequest", StringComparison.OrdinalIgnoreCase));

        Assert.AreEqual(2, backendRequestCount, "Both S7P-BackendRequest attempts should be retained for Endpoints.");
        Assert.AreEqual(9, _snapshot.Requests.Count, "7 final requests + 2 backend attempts.");
        Assert.AreEqual(7, _snapshot.Stats.TotalRequests, "Runtime totals must exclude backend-request items.");
    }

    // ── §F.1: Request tile ──

    [TestMethod]
    public void RequestTile_CountsMatchFixture()
    {
        var stats = _snapshot.Stats;
        Assert.AreEqual(7, stats.CompletedCount, "Completed = non-backend request count.");
        Assert.AreEqual(3, stats.Failed, "Failed decided requests: 500, 429, expired(408).");
        Assert.AreEqual(57.142, stats.SuccessRate, 0.01, "4 of 7 decided requests are 2xx.");
        Assert.AreEqual(7, stats.EnqueuedCount, "7 S7P-ProxyRequestEnqueued successes.");
        Assert.AreEqual(0, stats.ProcessingCount, "max(0, Enqueued - Completed) = 0.");
        Assert.AreEqual(197.142, stats.AverageRequestSizeBytes, 0.01, "Mean RequestContentLength over 7 items.");
        Assert.AreEqual(1.4, stats.RequestsPerSecond, 0.001, "7 requests within the 5s trailing window.");
    }

    // ── §F.2: Server tile ──

    [TestMethod]
    public void ServerTile_LatencyAndEnqueueMetrics()
    {
        var stats = _snapshot.Stats;
        var errors = _snapshot.ServerErrors;

        Assert.AreEqual(5702.857, stats.AvgLatencyMs, 0.01, "Mean Duration over 7 non-backend requests.");
        Assert.AreEqual("latency", stats.LoadBalancingMode);
        Assert.AreEqual(3060.0, stats.BackendProbeLatencyMs, 0.01, "Mean backend latency (120, 6000).");

        Assert.AreEqual(9, errors.EnqueueAttempts, "7 enqueues + 2 server errors.");
        Assert.AreEqual(7, errors.EnqueueSuccess);
        Assert.AreEqual(2, errors.EnqueueFailed);
        Assert.AreEqual(77.777, errors.EnqueueSuccessRate, 0.01);
        Assert.AreEqual(2, errors.RejectedRequests, "Two S7P-ServerError events.");
        Assert.AreEqual(1, errors.NotAuthorized403Count, "One 403 'Not Authorized'.");
        Assert.AreEqual(3, errors.LastEnqueueQueueLength, "Last enqueue QueueLength.");
        Assert.AreEqual(2, errors.LastEnqueueActiveHosts);
    }

    // ── §F.3: Circuit-breaker tile (§I #7) ──

    [TestMethod]
    public void CircuitBreakerTile_StateAndCounts()
    {
        var stats = _snapshot.Stats;
        var cb = _snapshot.CircuitBreaker;

        Assert.IsFalse(stats.ServerCircuitBreakerOpen, "Last request (200) resets server CB to CLOSED.");
        Assert.AreEqual(2, stats.EndpointCount, "Two distinct endpoint paths observed.");
        Assert.AreEqual(1, stats.EndpointCircuitBreakerOpenCount, "/responses is open; /chat is closed.");
        Assert.AreEqual(1, cb.ServerEventCount, "One hostless S7P-CircuitBreakerError.");
        Assert.AreEqual(503, cb.LastErrorCode);
    }

    // ── §F.4: Backends card ──

    [TestMethod]
    public void Backends_ParsedWithProbeAndRequestStats()
    {
        Assert.AreEqual(2, _snapshot.Backends.Count);

        var good = _snapshot.Backends.Single(b => b.Name == "good.openai.azure.com");
        Assert.AreEqual("healthy", good.Css, "Active + success rate >= threshold.");
        Assert.AreEqual(50, good.ProbeSuccesses); // Calls - Errors
        Assert.AreEqual(0, good.ProbeFailures);
        Assert.AreEqual(4, good.RequestCalls, "4 final S7P-ProxyRequest routed to good host.");
        Assert.AreEqual(0, good.RequestFailures);
        Assert.AreEqual(975.0, good.AvgRequestLatencyMs, 0.01, "(1000+1200+900+800)/4.");

        var bad = _snapshot.Backends.Single(b => b.Name == "bad.openai.azure.com");
        Assert.AreEqual("down", bad.Css, "Success rate 60 < threshold 80.");
        Assert.AreEqual(12, bad.ProbeSuccesses); // 20 - 8
        Assert.AreEqual(8, bad.ProbeFailures);
        Assert.AreEqual(2, bad.RequestCalls, "500 and 429 routed to bad host.");
        Assert.AreEqual(2, bad.RequestFailures);
        Assert.AreEqual(3010.0, bad.AvgRequestLatencyMs, 0.01, "(6000+20)/2.");
    }

    // ── §F.7 inputs: Paths (success = [200,400)) ──

    [TestMethod]
    public void PathClassificationInputs_MatchFixture()
    {
        // Success paths from final proxy requests with 2xx/3xx status.
        var chatSuccess = FinalRequests()
            .Count(r => GetHeader(r.RequestHeadersText, "Path") == "/openai/v1/chat/completions"
                && r.StatusCode is >= 200 and < 400);
        Assert.AreEqual(4, chatSuccess, "req1, req2, req5, req6.");

        var responsesFailed = FinalRequests()
            .Count(r => GetHeader(r.RequestHeadersText, "Path") == "/openai/v1/responses"
                && !(r.StatusCode is >= 200 and < 400));
        Assert.AreEqual(1, responsesFailed, "req3 (500).");
    }

    // ── §F.8 inputs: Users ──

    [TestMethod]
    public void UserClassificationInputs_MatchFixture()
    {
        Assert.AreEqual(2, UserSuccessCount("alice"));
        Assert.AreEqual(2, UserSuccessCount("carol"));
        Assert.AreEqual(0, UserSuccessCount("bob"), "bob has only failures (500, 429).");
        Assert.AreEqual(0, UserSuccessCount("dave"), "dave has only an expired request.");
    }

    // ── §F.6 inputs + §I #2: Endpoints dedupe scenario is set up ──

    [TestMethod]
    public void EndpointDedupe_AttemptEchoedInProxyRequest_UsesIdenticalBackendLog()
    {
        var backendAttempt = _snapshot.Requests.Single(r =>
            string.Equals(r.EventType, "S7P-BackendRequest", StringComparison.OrdinalIgnoreCase)
            && GetHeader(r.ResponseHeadersText, "backendLog").Contains("Using GOOD URL"));

        var attemptLog = GetHeader(backendAttempt.ResponseHeadersText, "backendLog");

        // The same log string is echoed inside the final S7P-ProxyRequest for s1 as
        // Attempt-1-backendLog; the Endpoints card MUST dedupe on the exact string.
        var proxyEcho = _snapshot.Requests.Any(r =>
            string.Equals(r.EventType, "S7P-ProxyRequest", StringComparison.OrdinalIgnoreCase)
            && r.ResponseHeadersText.Contains(attemptLog, StringComparison.Ordinal));

        Assert.IsTrue(attemptLog.Contains("Using GOOD URL"), "Backend log must carry the endpoint target.");
        Assert.IsTrue(proxyEcho, "The attempt log must also appear inside a proxy request (dedupe input).");
    }

    // ── §J: malformed/unsupported records are skipped without stopping ingestion ──

    [TestMethod]
    public void MalformedAndUnsupportedRecords_AreSkipped()
    {
        // If the garbage line or unknown type had crashed the reader, we would not have
        // the full, exact request set. Reaching the expected totals proves they were skipped.
        Assert.AreEqual(7, _snapshot.Stats.TotalRequests);
        Assert.IsFalse(_snapshot.Requests.Any(r =>
            string.Equals(r.EventType, "S7P-UnknownEvent", StringComparison.OrdinalIgnoreCase)));
    }

    // ── §E / §I #4: retention purges records older than one hour when aging is enabled ──

    [TestMethod]
    public void Retention_PurgesRequestsOlderThanOneHour()
    {
        var clock = new MutableTimeProvider(FixedNow);
        var store = new EventHubMonitorStore(clock);

        store.AddRequest(new MultiRequestStatusItem { EventType = "S7P-ProxyRequest", StatusCode = 200 });
        Assert.AreEqual(1, store.GetSnapshot().Requests.Count);

        clock.Now = FixedNow.AddHours(2);
        Assert.AreEqual(0, store.GetSnapshot().Requests.Count, "Request older than 1h must be purged.");
    }

    [TestMethod]
    public void Retention_FollowsConfiguredHoursAndCapsTheRetainedCount()
    {
        var clock = new MutableTimeProvider(FixedNow);
        var store = new EventHubMonitorStore(clock, Microsoft.Extensions.Options.Options.Create(
            new EventHubMonitorOptions { RequestRetentionHours = 168, MaxRetainedRequests = 3 }));
        Assert.AreEqual(TimeSpan.FromDays(7), store.RequestRetention);
        for (var index = 1; index <= 5; index++)
        {
            store.AddRequest(new MultiRequestStatusItem { EventType = "S7P-ProxyRequest", StatusCode = 200, StatusMessage = $"{index}" });
        }

        CollectionAssert.AreEqual(new[] { "3", "4", "5" }, store.GetSnapshot().Requests.Select(item => item.StatusMessage).ToArray(),
            "At the cap the oldest requests are dropped first.");
        clock.Now = FixedNow.AddDays(7).AddTicks(-1);
        Assert.AreEqual(3, store.GetSnapshot().Requests.Count, "Requests younger than the retention stay.");
        clock.Now = FixedNow.AddDays(7).AddTicks(1);
        Assert.AreEqual(0, store.GetSnapshot().Requests.Count);

        var defaults = new EventHubMonitorStore(clock, Microsoft.Extensions.Options.Options.Create(
            new EventHubMonitorOptions { RequestRetentionHours = 0, MaxRetainedRequests = 0 }));
        Assert.AreEqual(TimeSpan.FromHours(1), defaults.RequestRetention);
        Assert.AreEqual(EventHubMonitorOptions.DefaultMaxRetainedRequests, defaults.MaxRetainedRequests);
    }

    [TestMethod]
    public void WindowStats_MatchStoreRuntimeStatsForTheSameRequests()
    {
        var store = new EventHubMonitorStore(new FixedTimeProvider(FixedNow));
        store.AddRequests(new[]
        {
            new MultiRequestStatusItem { EventType = "S7P-ProxyRequest", StatusCode = 200, Duration = TimeSpan.FromMilliseconds(100), RequestContentLength = 400 },
            new MultiRequestStatusItem { EventType = "S7P-ProxyRequest", StatusCode = 503, Duration = TimeSpan.FromMilliseconds(300) },
            new MultiRequestStatusItem { EventType = "S7P-ProxyRequestExpired" },
            new MultiRequestStatusItem { EventType = "S7P-BackendRequest", StatusCode = 500, Duration = TimeSpan.FromSeconds(9) },
            new MultiRequestStatusItem { EventType = "S7P-ProxyRequestEnqueued", IsRunning = true },
        });
        var snapshot = store.GetSnapshot();
        var window = CompanionApp.Observability.RequestWindowStats.Summarize(snapshot.Requests);

        Assert.AreEqual(snapshot.Stats.TotalRequests, window.TotalRequests);
        Assert.AreEqual(snapshot.Stats.Failed, window.Failed);
        Assert.AreEqual(snapshot.Stats.SuccessRate, window.SuccessRate, 0.0001);
        Assert.AreEqual(snapshot.Stats.AvgLatencyMs, window.AvgLatencyMs, 0.0001);
        Assert.AreEqual(snapshot.Stats.AverageRequestSizeBytes, window.AverageRequestSizeBytes, 0.0001);
        Assert.AreEqual(3, window.TotalRequests);
    }

    // ── §F.4: label-only and aggregate-only backend reports ──

    [TestMethod]
    public async Task Backends_LabelledRowsRenderWithoutEndpointDetail()
    {
        var store = new EventHubMonitorStore(new FixedTimeProvider(FixedNow));
        await ImportAsync(store, LabelledBackendEvent());

        var snapshot = store.GetSnapshot();
        CollectionAssert.AreEqual(new[] { "Host1", "host-2" }, snapshot.Backends.Select(b => b.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "healthy", "down" }, snapshot.Backends.Select(b => b.Css).ToArray(), "50% < 0.8 threshold.");
        Assert.AreEqual("BelowThreshold", snapshot.Backends[1].Status);
        Assert.AreEqual(120.5, snapshot.Backends[0].LatencyMs, 0.001);
        Assert.AreEqual(4, snapshot.Backends[0].ProbeSuccesses);
        Assert.AreEqual(1, snapshot.Stats.ActiveHosts);
        Assert.AreEqual(2, snapshot.Stats.TotalHosts);
        Assert.AreEqual("roundrobin", snapshot.Stats.LoadBalancingMode);
        Assert.IsFalse(snapshot.Stats.HostDetailUnavailable);
    }

    [TestMethod]
    public async Task Backends_AggregateOnlyReportKeepsActiveCountInsteadOfZeroHosts()
    {
        var store = new EventHubMonitorStore(new FixedTimeProvider(FixedNow));
        await ImportAsync(store, new Dictionary<string, string> { ["Type"] = "S7P-Backend", ["Ver"] = "9.9.9" });
        var missing = store.GetSnapshot();
        Assert.IsFalse(missing.Stats.HostDetailUnavailable, "A report without ActiveHostsCount carries no host information.");
        Assert.AreEqual(0, missing.Backends.Count);

        await ImportAsync(store, new Dictionary<string, string> { ["Type"] = "S7P-Backend", ["ActiveHostsCount"] = "2", ["Ver"] = "9.9.9" });
        var aggregate = store.GetSnapshot();
        Assert.IsTrue(aggregate.Stats.HostDetailUnavailable);
        Assert.AreEqual(2, aggregate.Stats.ActiveHosts);
        Assert.AreEqual(0, aggregate.Backends.Count);
        Assert.AreEqual("9.9.9", aggregate.Stats.ProxyVersion);
    }

    [TestMethod]
    public async Task Backends_MixedProducerVersionsKeepRecentRowsUntilTheyAgeOut()
    {
        var aggregateOnly = new Dictionary<string, string> { ["Type"] = "S7P-Backend", ["ActiveHostsCount"] = "3" };
        var store = new EventHubMonitorStore(new FixedTimeProvider(FixedNow));
        await ImportAsync(store, aggregateOnly, LabelledBackendEvent(), aggregateOnly);
        var mixed = store.GetSnapshot();
        Assert.AreEqual(2, mixed.Backends.Count, "A recent labelled report outranks an aggregate from an older producer.");
        Assert.IsFalse(mixed.Stats.HostDetailUnavailable);
        Assert.AreEqual(1, mixed.Stats.ActiveHosts);

        var clock = new MutableTimeProvider(FixedNow);
        var aging = new EventHubMonitorStore(clock);
        aging.UpdateBackends(mixed.Backends);
        aging.UpdateFleet(new FleetInfoSnapshot { ActiveHosts = 1, TotalHosts = 2 });
        clock.Now = FixedNow + EventHubMonitorStore.BackendDetailRetention - TimeSpan.FromSeconds(1);
        aging.UpdateBackendAggregate(new FleetInfoSnapshot { ActiveHosts = 3 });
        Assert.AreEqual(2, aging.GetSnapshot().Backends.Count);

        clock.Now = FixedNow + EventHubMonitorStore.BackendDetailRetention;
        aging.UpdateBackendAggregate(new FleetInfoSnapshot { ActiveHosts = 3 });
        var aged = aging.GetSnapshot();
        Assert.AreEqual(0, aged.Backends.Count);
        Assert.IsTrue(aged.Stats.HostDetailUnavailable);
        Assert.AreEqual(3, aged.Stats.ActiveHosts);
    }

    // ── helpers ──

    // Shape of an S7P-Backend event exported with EventBackendHostLabels=true.
    private static Dictionary<string, string> LabelledBackendEvent() => new()
    {
        ["Type"] = "S7P-Backend", ["ActiveHostsCount"] = "1", ["LoadBalanceMode"] = "roundrobin", ["SuccessRate"] = "0.8", ["Ver"] = "9.9.9",
        ["1-Host"] = "Host1", ["1-Status"] = "Active", ["1-Latency"] = "120.5", ["1-SuccessRate"] = "100", ["1-Calls"] = "5", ["1-Errors"] = "1",
        ["2-Host"] = "host-2", ["2-Status"] = "BelowThreshold", ["2-Latency"] = "300", ["2-SuccessRate"] = "50", ["2-Calls"] = "2", ["2-Errors"] = "1",
    };

    private static async Task ImportAsync(EventHubMonitorStore store, params Dictionary<string, string>[] events)
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllLinesAsync(path, events.Select(record => System.Text.Json.JsonSerializer.Serialize(record)));
            using var reader = new EventHubReader(store, new ProxyMetricsCatalog(),
                Options.Create(new EventHubMonitorOptions { EventHubEnabled = false, LocalFilePath = path }),
                NullLogger<EventHubReader>.Instance);
            await reader.StartAsync(CancellationToken.None);
            await reader.ExecuteTask!;
            await reader.StopAsync(CancellationToken.None);
        }
        finally
        {
            File.Delete(path);
        }
    }
    private IEnumerable<MultiRequestStatusItem> FinalRequests() => _snapshot.Requests.Where(r =>
        string.Equals(r.EventType, "S7P-ProxyRequest", StringComparison.OrdinalIgnoreCase)
        || string.Equals(r.EventType, "S7P-ProxyRequestExpired", StringComparison.OrdinalIgnoreCase));

    private int UserSuccessCount(string user) => FinalRequests()
        .Count(r => GetHeader(r.RequestHeadersText, "UserID") == user && r.StatusCode is >= 200 and < 400);

    private static string GetHeader(string headers, string name)
    {
        var prefix = name + ":";
        foreach (var line in headers.Replace("\r\n", "\n").Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return line[prefix.Length..].Trim();
            }
        }

        return string.Empty;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
