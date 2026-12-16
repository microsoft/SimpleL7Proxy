using System.Collections.Immutable;
using System.Globalization;
using CompanionApp.Components.Shared;
using CompanionApp.Components.Shared.EventHub;
using SimpleL7Proxy.Tokenomics;

namespace CompanionApp.Tokenomics;

/// <summary>Aggregates live Tokenomics summaries or replays ten local events per second.</summary>
public sealed class TokenomicsEventReplay : BackgroundService {
    private readonly TokenomicsReplayOptions _options;
    private readonly TokenomicsDashboardStore _store;
    private readonly ILogger<TokenomicsEventReplay> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly AppConfigurationScaffoldService? _appConfiguration;
    private readonly ApplicationNames _applicationNames;
    private readonly List<ImmutableDictionary<string, string>> _received = [];
    private int _position;
    private readonly object _ingestionLock = new();
    private const int LiveRecordLimit = 10_000;
    private bool _liveDirty;
    private int _ticksSinceWindowRefresh;
    private string? _lastInvalidPricingValue;
    private string? _lastPricingContext;

    /// <summary>Disables synthetic data before file replay; live reading initializes it when the reader starts.</summary>
    public TokenomicsEventReplay(TokenomicsReplayOptions options, TokenomicsDashboardStore store,
        ILogger<TokenomicsEventReplay> logger, TimeProvider? timeProvider = null,
        AppConfigurationScaffoldService? appConfiguration = null, ApplicationNames? applicationNames = null) {
        _options = options;
        _store = store;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _appConfiguration = appConfiguration;
        _applicationNames = applicationNames ?? ApplicationNames.Empty;
        if (_options.FileName is not null) UpdateStore();
    }

    /// <summary>Replaces sample data with an empty live snapshot before Event Hub reading or local import.</summary>
    public void BeginLive() {
        if (_options.FileName is not null) return;
        lock (_ingestionLock) {
            UpdateStore();
        }
    }

    /// <summary>Buffers validated live summaries from all partitions for the next one-second publication.</summary>
    public void PublishRecords(IReadOnlyList<ParsedEventRecord> records) {
        if (_options.FileName is not null) return;
        lock (_ingestionLock) {
            var added = false;
            foreach (var record in records) {
                var fields = record.Data;
                if (fields.GetValueOrDefault("Type") != "S7P-Tokenomics"
                    || (!fields.ContainsKey("RecordKind") && !fields.ContainsKey("SchemaVersion"))) continue;
                try {
                    var summary = fields.ToImmutableDictionary(StringComparer.Ordinal);
                    if (summary.GetValueOrDefault("Type") != "S7P-Tokenomics") continue;
                    TokenomicsReplayOptions.ValidateSummary(summary);
                    _received.Add(summary);
                    added = true;
                }
                catch (FormatException exception) {
                    _logger.LogWarning(exception, "Ignoring invalid Tokenomics summary.");
                }
            }
            if (!added) return;
            if (_received.Count > LiveRecordLimit)
                _received.RemoveRange(0, _received.Count - LiveRecordLimit);
            _liveDirty = true;
        }
    }

    /// <summary>Publishes live updates each second or replays fixed-size batches until EOF or cancellation.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        try {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), _timeProvider);
            if (_options.FileName is null) {
                while (await timer.WaitForNextTickAsync(stoppingToken)) {
                    lock (_ingestionLock) {
                        var activeLabel = _appConfiguration?.CachedLabel ?? _appConfiguration?.DefaultLabel;
                        var activePricingValue = _appConfiguration?.CachedSettings?.FirstOrDefault(setting =>
                            string.Equals(setting.Label, activeLabel, StringComparison.Ordinal)
                            && string.Equals(setting.Key, "Warm:Tokenomics:Options", StringComparison.OrdinalIgnoreCase))
                            ?.LoadedValue;
                        var pricingContext = string.Concat(activeLabel, "\0", activePricingValue);
                        if (!_liveDirty
                            && ++_ticksSinceWindowRefresh < 60
                            && string.Equals(_lastPricingContext, pricingContext, StringComparison.Ordinal)) continue;
                        UpdateStore();
                        _liveDirty = false;
                        _ticksSinceWindowRefresh = 0;
                    }
                }
                return;
            }
            while (_position < _options.Events.Length && await timer.WaitForNextTickAsync(stoppingToken)) {
                var count = Math.Min(10, _options.Events.Length - _position);
                _received.AddRange(_options.Events.Skip(_position).Take(count)
                    .Where(fields => fields["Type"] == "S7P-Tokenomics" && fields.ContainsKey("RecordKind")));
                _position += count;
                UpdateStore();
                _logger.LogInformation("Tokenomics replay: {Processed}/{Total} local events", _position, _options.Events.Length);
            }
            if (!stoppingToken.IsCancellationRequested)
                _logger.LogInformation("Tokenomics replay reached EOF; retaining the final snapshot");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private void UpdateStore() {
        var rangeEnd = _timeProvider.GetUtcNow();
        if (_options.FileName is not null) {
            DateTimeOffset? latestTimestamp = null;
            foreach (var fields in _received) {
                if (DateTimeOffset.TryParse(fields.GetValueOrDefault("TimestampUtc"), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var timestamp)
                    && (latestTimestamp is null || timestamp > latestTimestamp.Value)) {
                    latestTimestamp = timestamp;
                }
            }
            if (latestTimestamp is { } replayTimestamp) rangeEnd = replayTimestamp;
        }

        var modelPricing = new Dictionary<string, ModelTokenPricing>(StringComparer.OrdinalIgnoreCase);
        TokenomicsSettings? currentSettings = null;
        var currentLabel = _appConfiguration?.CachedLabel ?? _appConfiguration?.DefaultLabel;
        var pricingSetting = _appConfiguration?.CachedSettings?.FirstOrDefault(setting =>
            string.Equals(setting.Label, currentLabel, StringComparison.Ordinal)
            && string.Equals(setting.Key, "Warm:Tokenomics:Options", StringComparison.OrdinalIgnoreCase));
        _lastPricingContext = string.Concat(currentLabel, "\0", pricingSetting?.LoadedValue);
        if (pricingSetting is not null) {
            var tokenomicsSettings = new TokenomicsSettings();
            if (tokenomicsSettings.TryParse(pricingSetting.LoadedValue)) {
                currentSettings = tokenomicsSettings;
                foreach (var entry in tokenomicsSettings.ModelCostPerToken) {
                    modelPricing.TryAdd(entry.Key, entry.Value);
                }
                _lastInvalidPricingValue = null;
            } else if (!string.Equals(_lastInvalidPricingValue, pricingSetting.LoadedValue, StringComparison.Ordinal)) {
                _logger.LogWarning(
                    "Ignoring invalid Tokenomics pricing settings for App Configuration label {Label}.",
                    string.IsNullOrEmpty(currentLabel) ? "(No label)" : currentLabel);
                _lastInvalidPricingValue = pricingSetting.LoadedValue;
            }
        } else {
            _lastInvalidPricingValue = null;
        }

        if (_options.FileName is not null && modelPricing.Count == 0) {
            modelPricing["gpt-4.1"] = new ModelTokenPricing { Input = 0.000002m, CachedInput = 0.0000005m, Output = 0.000008m };
            modelPricing["gpt-4.1-mini"] = new ModelTokenPricing { Input = 0.0000004m, CachedInput = 0.0000001m, Output = 0.0000016m };
            modelPricing["gpt-4o"] = new ModelTokenPricing { Input = 0.0000025m, CachedInput = 0.00000125m, Output = 0.00001m };
            modelPricing["gpt-4o-mini"] = new ModelTokenPricing { Input = 0.00000015m, CachedInput = 0.000000075m, Output = 0.0000006m };
        }

        var periodSnapshots = Enum.GetValues<TokenomicsPeriod>().ToImmutableDictionary(
            period => period,
            period => CreateSnapshot(period, rangeEnd, modelPricing, currentSettings));
        _store.Update(CreateSnapshot(modelPricing: modelPricing, tokenomicsSettings: currentSettings), periodSnapshots);
    }

    private TokenomicsDashboardSnapshot CreateSnapshot(
        TokenomicsPeriod? period = null,
        DateTimeOffset? rangeEnd = null,
        IReadOnlyDictionary<string, ModelTokenPricing>? modelPricing = null,
        TokenomicsSettings? tokenomicsSettings = null) {
        var culture = CultureInfo.InvariantCulture;
        var prices = modelPricing ?? ImmutableDictionary<string, ModelTokenPricing>.Empty;
        var hasPriceData = prices.Count > 0;
        Func<IReadOnlyDictionary<string, string>, int?> quotaLimit = fields => {
            var limits = tokenomicsSettings?.ModelLimitsAndBudgets.TryGetValue(Model(fields), out var modelLimits) == true
                ? modelLimits : tokenomicsSettings?.DefaultLimitsAndBudgets;
            return period switch {
                TokenomicsPeriod.Hourly => limits?.HourlyTokenLimit,
                TokenomicsPeriod.Daily => limits?.DailyTokenLimit,
                TokenomicsPeriod.Monthly => limits?.MonthlyTokenLimit,
                _ => null
            };
        };
        var anchor = (rangeEnd ?? _timeProvider.GetUtcNow()).ToUniversalTime();
        DateTimeOffset? windowStart = period switch {
            TokenomicsPeriod.Hourly => new DateTimeOffset(
                anchor.Year, anchor.Month, anchor.Day, anchor.Hour, 0, 0, TimeSpan.Zero),
            TokenomicsPeriod.Daily => new DateTimeOffset(
                anchor.Year, anchor.Month, anchor.Day, 0, 0, 0, TimeSpan.Zero),
            TokenomicsPeriod.Monthly => new DateTimeOffset(
                anchor.Year, anchor.Month, 1, 0, 0, 0, TimeSpan.Zero),
            _ => null
        };
        DateTimeOffset? windowEnd = period switch {
            TokenomicsPeriod.Hourly => windowStart!.Value.AddHours(1),
            TokenomicsPeriod.Daily => windowStart!.Value.AddDays(1),
            TokenomicsPeriod.Monthly => windowStart!.Value.AddMonths(1),
            _ => null
        };
        string? Application(IReadOnlyDictionary<string, string> fields) =>
            _applicationNames.Label(fields.GetValueOrDefault("ValidatedCallerAppId"));
        // Without Workload or Tenant, group by the validated caller app (shown by name), else by the matched route.
        ImmutableDictionary<string, string> WithWorkload(ImmutableDictionary<string, string> fields) {
            if (!string.IsNullOrWhiteSpace(fields.GetValueOrDefault("Workload"))) return fields;
            var workload = fields.GetValueOrDefault("Tenant") is { } tenant && !string.IsNullOrWhiteSpace(tenant)
                ? tenant
                : Application(fields)
                    ?? (string.IsNullOrWhiteSpace(fields.GetValueOrDefault("MatchedRoute")) ? null : fields["MatchedRoute"]);
            return workload is null ? fields : fields.SetItem("Workload", workload);
        }
        IReadOnlyList<ImmutableDictionary<string, string>> summaries = _received.Select(WithWorkload).ToArray();
        if (windowStart is { } startUtc && windowEnd is { } endUtc) {
            summaries = summaries.Where(fields =>
                DateTimeOffset.TryParse(fields.GetValueOrDefault("TimestampUtc"), culture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var timestamp)
                && timestamp >= startUtc
                && timestamp < endUtc).ToArray();
        }

        string Identity(IReadOnlyDictionary<string, string> fields, string key) =>
            string.IsNullOrWhiteSpace(fields.GetValueOrDefault(key)) ? "(unknown)" : fields[key];
        string Model(IReadOnlyDictionary<string, string> fields) => TokenomicsModelResolver.Label(fields);
        bool HasUsage(IReadOnlyDictionary<string, string> fields) => TokenomicsReplayOptions.HasCompleteUsage(fields);
        string Number(double value) => value.ToString("N0", culture);
        DateTimeOffset? Timestamp(IReadOnlyDictionary<string, string> fields) =>
            DateTimeOffset.TryParse(fields.GetValueOrDefault("TimestampUtc"), culture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var timestamp)
                ? timestamp
                : null;
        DateTimeOffset Bucket(DateTimeOffset timestamp) {
            var utc = timestamp.UtcDateTime;
            return period switch {
                TokenomicsPeriod.Hourly => new DateTimeOffset(
                    utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, 0, TimeSpan.Zero),
                TokenomicsPeriod.Daily => new DateTimeOffset(
                    utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero),
                _ => new DateTimeOffset(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero)
            };
        }
        string BucketLabel(DateTimeOffset timestamp) => period switch {
            TokenomicsPeriod.Hourly => timestamp.ToString("mm", culture),
            TokenomicsPeriod.Daily => timestamp.ToString("HH", culture),
            TokenomicsPeriod.Monthly => timestamp.Day.ToString(culture),
            _ => timestamp.ToString("yyyy-MM-dd", culture)
        };
        var outcomes = summaries.Where(fields => fields["RecordKind"] == "RequestOutcome")
            .GroupBy(fields => fields["MID"], StringComparer.Ordinal).Select(group => group.Last()).ToArray();
        var hasQuotaData = outcomes.Any(fields => HasUsage(fields) && quotaLimit(fields) is > 0);
        var outcomesByModel = outcomes.ToLookup(Model, StringComparer.Ordinal);
        var outcomesByUser = outcomes.ToLookup(fields => (Name: Identity(fields, "UserId"), Tenant: Identity(fields, "Workload")));
        var decisions = summaries.Where(fields => fields["RecordKind"] == "PolicyDecision")
            .DistinctBy(fields => fields.GetValueOrDefault("DecisionId") is { Length: > 0 } id
                ? id : $"{fields["MID"]}:{fields.GetValueOrDefault("EvaluationSequence")}:{fields["PolicyAction"]}").ToArray();
        var policyActions = decisions.Where(fields =>
            !string.Equals(fields["PolicyAction"], "Bypass", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(fields["PolicyAction"], "None", StringComparison.OrdinalIgnoreCase)).ToArray();
        double Tokens(IReadOnlyDictionary<string, string> fields, string key) => HasUsage(fields) ? TokenomicsReplayOptions.GetTokens(fields, key) : 0;
        double Total(IReadOnlyDictionary<string, string> fields) => Tokens(fields, "InputTokens") + Tokens(fields, "OutputTokens");
        Func<IReadOnlyDictionary<string, string>, decimal> spend = fields => {
            if (!HasUsage(fields) || !prices.TryGetValue(Model(fields), out var pricing)) return 0m;
            var input = TokenomicsReplayOptions.GetTokens(fields, "InputTokens");
            var cached = TokenomicsReplayOptions.GetTokens(fields, "CachedTokens");
            var output = TokenomicsReplayOptions.GetTokens(fields, "OutputTokens");
            return Math.Max(0L, input - cached) * pricing.Input
                + cached * pricing.CachedInput
                + output * pricing.Output;
        };
        Func<decimal, string> money = value => value == 0m
            ? "$0.00"
            : value < 0.01m
                ? "$" + value.ToString("0.######", culture)
                : "$" + value.ToString("N2", culture);
        var total = outcomes.Sum(Total);
        var totalSpend = outcomes.Sum(spend);
        string CountLabel(IEnumerable<ImmutableDictionary<string, string>> records, double value) {
            var group = records.ToArray();
            return group.Length == 0 ? "0" : !group.Any(HasUsage) ? "Unknown"
                : Number(value) + (group.All(HasUsage) ? "" : " (partial)");
        }
        bool Priced(IReadOnlyDictionary<string, string> fields) => HasUsage(fields) && prices.ContainsKey(Model(fields));
        // Priced and unpriced parts are reported separately so a partial estimate is never shown as the whole.
        string SpendLabel(IEnumerable<ImmutableDictionary<string, string>> records, decimal value) {
            var group = records.ToArray();
            if (!hasPriceData || group.Length == 0) return "Unavailable";
            var unpriced = group.Where(fields => !Priced(fields)).ToArray();
            if (unpriced.Length == 0) return money(value);
            var unpricedTokens = unpriced.Sum(Total);
            var unpricedText = FormattableString.Invariant($"{unpriced.Length:N0} {(unpriced.Length == 1 ? "call" : "calls")}")
                + (unpricedTokens > 0 ? $" / {FormatTokenTick(unpricedTokens)} tokens" : "") + " unpriced";
            return unpriced.Length == group.Length ? unpricedText : $"{money(value)} priced · {unpricedText}";
        }
        var requests = summaries.Select(fields => fields["MID"]).Distinct(StringComparer.Ordinal).Count();
        var throttles = outcomes.Where(fields => TokenomicsReplayOptions.GetStatus(fields) == 429).Select(fields => fields["MID"])
            .Concat(decisions.Where(fields => fields.GetValueOrDefault("LocalStatusCode") == "429" || fields["PolicyAction"] == "Throttle")
                .Select(fields => fields["MID"])).Distinct(StringComparer.Ordinal).Count();
        var trendByBucket = outcomes.Select(fields => (Fields: fields, Timestamp: Timestamp(fields)))
            .GroupBy(entry => entry.Timestamp is { } timestamp ? Bucket(timestamp) : DateTimeOffset.MinValue)
            .ToDictionary(group => group.Key, group => (
                InputNet: group.Sum(entry => Tokens(entry.Fields, "InputTokens") - Tokens(entry.Fields, "CachedTokens")),
                Cached: group.Sum(entry => Tokens(entry.Fields, "CachedTokens")),
                Output: group.Sum(entry => Tokens(entry.Fields, "OutputTokens")),
                Spend: group.Sum(entry => spend(entry.Fields)),
                Outcomes: group.Count(),
                Unknown: group.Count(entry => !HasUsage(entry.Fields)),
                Priced: group.All(entry => HasUsage(entry.Fields) && prices.ContainsKey(Model(entry.Fields)))));
        IEnumerable<DateTimeOffset> trendBuckets = period switch {
            TokenomicsPeriod.Hourly => Enumerable.Range(0, 60).Select(index => windowStart!.Value.AddMinutes(index)),
            TokenomicsPeriod.Daily => Enumerable.Range(0, 24).Select(index => windowStart!.Value.AddHours(index)),
            TokenomicsPeriod.Monthly => Enumerable.Range(0, DateTime.DaysInMonth(anchor.Year, anchor.Month))
                .Select(index => windowStart!.Value.AddDays(index)),
            _ => trendByBucket.Keys.OrderBy(timestamp => timestamp)
        };
        var orderedTrendBuckets = trendBuckets.ToArray();
        string TrendLabel(DateTimeOffset timestamp) => timestamp == DateTimeOffset.MinValue ? "Undated" : BucketLabel(timestamp);
        var unknownUsageCounts = orderedTrendBuckets
            .Where(timestamp => trendByBucket.GetValueOrDefault(timestamp).Unknown > 0)
            .ToImmutableDictionary(TrendLabel, timestamp => {
                var values = trendByBucket.GetValueOrDefault(timestamp);
                return (values.Unknown, Total: values.Outcomes);
            }, StringComparer.Ordinal);
        var unknownUsageBuckets = unknownUsageCounts.Keys.ToImmutableHashSet(StringComparer.Ordinal);
        // Live retention drops the oldest records, so empty buckets before the oldest retained record are not known zero.
        var retainedFrom = _options.FileName is null && _received.Count >= LiveRecordLimit
            ? _received.Select(Timestamp).Min()
            : null;
        bool SpendUnavailable(DateTimeOffset timestamp) =>
            period is not null && (timestamp > anchor || retainedFrom is { } oldest && timestamp < oldest);
        var trend = orderedTrendBuckets.Select(timestamp => {
            var values = trendByBucket.GetValueOrDefault(timestamp);
            return (
                Date: timestamp == DateTimeOffset.MinValue ? "Undated" : BucketLabel(timestamp),
                values.InputNet,
                values.Cached,
                values.Output);
        })
            .ToImmutableArray();
        var spendTrend = orderedTrendBuckets.Where(timestamp => trendByBucket.GetValueOrDefault(timestamp).Priced).Select(timestamp => {
            var values = trendByBucket.GetValueOrDefault(timestamp);
            return (
                Date: timestamp == DateTimeOffset.MinValue ? "Undated" : BucketLabel(timestamp),
                values.Spend);
        })
            .ToImmutableArray();
        var knownTokenMaximum = trend.Select(point => point.InputNet + point.Cached + point.Output).DefaultIfEmpty(0).Max();
        var (maximum, tokenAxisTicks) = CreateTokenAxis(knownTokenMaximum);
        var tokenAxisEmptyState = !tokenAxisTicks.IsEmpty ? string.Empty
            : outcomes.Length == 0 ? "No request outcomes in this window"
            : outcomes.Any(HasUsage) ? "No tokens recorded in this window"
            : "No known token usage in this window";
        var spendValues = orderedTrendBuckets
            .Select(timestamp => trendByBucket.GetValueOrDefault(timestamp).Spend)
            .ToImmutableArray();
        var spendMaximum = spendValues.DefaultIfEmpty(0m).Max();
        var spendSegments = ImmutableArray.CreateBuilder<ImmutableArray<(int X, int Y)>>();
        if (hasPriceData && spendMaximum > 0m) {
            var segment = ImmutableArray.CreateBuilder<(int X, int Y)>();
            for (var index = 0; index < orderedTrendBuckets.Length; index++) {
                var values = trendByBucket.GetValueOrDefault(orderedTrendBuckets[index]);
                decimal? knownSpend = values.Outcomes > 0
                    ? values.Priced ? values.Spend : null
                    : SpendUnavailable(orderedTrendBuckets[index]) ? null : 0m;
                if (knownSpend is { } value) {
                    segment.Add((
                        X: (int)Math.Round((index + 0.5) * 800 / orderedTrendBuckets.Length),
                        Y: 155 - (int)Math.Round((double)(value / spendMaximum) * 150)));
                } else if (segment.Count > 0) {
                    spendSegments.Add(segment.ToImmutable());
                    segment.Clear();
                }
            }
            if (segment.Count > 0) spendSegments.Add(segment.ToImmutable());
        }
        var spendLine = spendSegments.SelectMany(segment => segment).ToImmutableArray();
        var spendAxisIntervals = tokenAxisTicks.Length > 1 ? tokenAxisTicks.Length - 1 : 4;
        var spendAxisTicks = hasPriceData && spendMaximum > 0m
            ? Enumerable.Range(0, spendAxisIntervals + 1)
                .Select(index => money(spendMaximum * (spendAxisIntervals - index) / spendAxisIntervals))
                .ToImmutableArray()
            : [];
        var atRiskRequests = decisions
            .Where(fields => {
                var action = fields.GetValueOrDefault("PolicyAction");
                return action == "Reject" || action == "Requeue" || fields.GetValueOrDefault("ContentFilterReason") is { Length: > 0 };
            })
            .Select((fields, index) => {
                var reason = fields.GetValueOrDefault("PolicyAction") switch {
                    "Reject" => fields.GetValueOrDefault("ContentFilterReason") ?? "Content policy violation",
                    "Requeue" => "Token limit exceeded",
                    _ => fields.GetValueOrDefault("ContentFilterReason") ?? "Flagged"
                };
                var statusMap = new Dictionary<string, string>(StringComparer.Ordinal) {
                    { "Reject", "Blocked" },
                    { "Requeue", "Throttled" }
                };
                statusMap.TryGetValue(fields.GetValueOrDefault("PolicyAction") ?? "", out var status);
                status ??= "Flagged";
                var timestamp = Timestamp(fields) is { } ts ? BucketLabel(ts) : "Unknown";
                return (
                    Rank: index + 1,
                    User: Identity(fields, "UserId"),
                    Model: Model(fields),
                    Reason: reason,
                    Timestamp: timestamp,
                    Status: status);
            })
            .Take(10)
            .ToImmutableArray();
        string[] colors = ["#287cf0", "#31c1df", "#48c58a", "#9652ef", "#ffa21b", "#9ba9c1"];
        string[] modelColors = ["model-blue", "model-cyan", "model-green", "model-purple", "model-orange", "model-gray"];
        string[] barColors = ["bar-blue", "bar-cyan", "bar-green", "bar-purple", "bar-orange", "bar-gray"];
        var modelNames = summaries.SelectMany(fields => new[] { "Model", "RequestedModel", "EffectiveModel", "ModelBefore", "ModelAfter" }
            .Select(key => fields.GetValueOrDefault(key)).Where(name => !string.IsNullOrWhiteSpace(name)).Cast<string>()
            .Append(Model(fields)))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var start = 0.0;
        var stops = new List<string>();
        var models = modelNames.Select((name, index) => {
            var tokens = outcomesByModel[name].Sum(Total);
            var share = total == 0 ? 0 : tokens / total * 100;
            var end = start + share;
            if (share > 0) stops.Add(FormattableString.Invariant($"{colors[index % colors.Length]} {start:F6}% {end:F6}%"));
            start = end;
            return (Name: name, Tokens: CountLabel(outcomesByModel[name], tokens),
                Share: outcomes.Any(fields => !HasUsage(fields)) ? "Unknown" : share.ToString("F1", culture) + "%",
                Color: modelColors[index % modelColors.Length]);
        }).ToImmutableArray();
        var users = summaries.Where(fields => Application(fields) == null || !string.IsNullOrWhiteSpace(fields.GetValueOrDefault("UserId")))
            .Select(fields => (Name: Identity(fields, "UserId"), Tenant: Identity(fields, "Workload")))
            .Distinct().Select(user => {
                var usage = outcomesByUser[user].ToArray();
                return (user.Name, user.Tenant, Total: usage.Sum(Total), Input: usage.Sum(fields => Tokens(fields, "InputTokens")),
                    Output: usage.Sum(fields => Tokens(fields, "OutputTokens")), Cached: usage.Sum(fields => Tokens(fields, "CachedTokens")),
                    Spend: usage.Sum(spend));
            }).OrderByDescending(user => user.Total).ThenBy(user => user.Name, StringComparer.Ordinal).ThenBy(user => user.Tenant, StringComparer.Ordinal)
            .Select((user, index) => {
                var usage = outcomesByUser[(user.Name, user.Tenant)].ToArray();
                var hasUserQuotaData = usage.Length > 0 && usage.All(HasUsage) && usage.Any(fields => quotaLimit(fields) is > 0);
                var quotaPercent = usage.Where(fields => quotaLimit(fields) is > 0)
                    .Sum(fields => Total(fields) / quotaLimit(fields)!.Value * 100);
                return (Rank: index + 1, user.Name, user.Tenant, Total: CountLabel(usage, user.Total), Input: CountLabel(usage, user.Input),
                    Output: CountLabel(usage, user.Output), Cached: CountLabel(usage, user.Cached), Spend: SpendLabel(usage, user.Spend),
                    Quota: hasUserQuotaData ? quotaPercent.ToString("F0", culture) + "%" : "Unavailable",
                    QuotaColor: hasUserQuotaData ? quotaPercent >= 75 ? "quota-red" : quotaPercent >= 50 ? "quota-orange" : "quota-green" : "",
                    Color: "user-blue", Sparkline: "");
            }).ToImmutableArray();
        var tenantSpendValues = outcomes
            .GroupBy(fields => Identity(fields, "Workload"), StringComparer.Ordinal)
            .Select(group => (Name: group.Key, Amount: group.Sum(spend)))
            .OrderByDescending(tenant => tenant.Amount)
            .ThenBy(tenant => tenant.Name, StringComparer.Ordinal)
            .ToArray();
        var maximumTenantSpend = tenantSpendValues.Select(tenant => tenant.Amount).DefaultIfEmpty(0m).Max();
        var tenantSpend = hasPriceData
            ? tenantSpendValues.Select((tenant, index) => (
                tenant.Name,
                Amount: SpendLabel(outcomes.Where(fields => Identity(fields, "Workload") == tenant.Name), tenant.Amount),
                Width: maximumTenantSpend == 0m
                    ? "0%"
                    : (tenant.Amount / maximumTenantSpend * 100m).ToString("F0", culture) + "%",
                Color: barColors[index % barColors.Length]))
                .ToImmutableArray()
            : [];
        var tenantQuotaValues = outcomes
            .GroupBy(fields => Identity(fields, "Workload"), StringComparer.Ordinal)
            .Select(group => (Name: group.Key, Tokens: group.Sum(Total),
                HasQuotaData: group.All(HasUsage) && group.Any(fields => quotaLimit(fields) is > 0),
                QuotaPercent: group.Where(fields => quotaLimit(fields) is > 0)
                    .Sum(fields => Total(fields) / quotaLimit(fields)!.Value * 100)))
            .OrderByDescending(tenant => tenant.Tokens)
            .ThenBy(tenant => tenant.Name, StringComparer.Ordinal)
            .ToArray();
        var quotas = hasQuotaData
            ? tenantQuotaValues.Select(tenant => {
                var quotaPercent = tenant.QuotaPercent;
                return (
                    tenant.Name,
                    Amount: tenant.HasQuotaData ? quotaPercent.ToString("F0", culture) + "%" : "Unavailable",
                    Width: Math.Min(100, quotaPercent).ToString("F0", culture) + "%",
                    Color: quotaPercent >= 75 ? "bar-red" : quotaPercent >= 50 ? "bar-orange" : "bar-green");
            }).ToImmutableArray()
            : [];
        var periodLabel = period switch {
            TokenomicsPeriod.Hourly => "Current UTC hour",
            TokenomicsPeriod.Daily => "Today in UTC",
            TokenomicsPeriod.Monthly => "Current UTC month",
            _ => null
        };
        var snapshotLabel = _options.FileName is null
            ? periodLabel is null
                ? FormattableString.Invariant($"Event Hub · {_received.Count:N0} summaries · latest {LiveRecordLimit:N0} retained")
                : FormattableString.Invariant($"Event Hub · {summaries.Count:N0} summaries · {periodLabel.ToLowerInvariant()} · {_received.Count:N0} retained")
            : periodLabel is null
                ? $"Local replay · {_position}/{_options.Events.Length} events" + (_position == _options.Events.Length ? " · EOF" : "")
                : $"Local replay · {summaries.Count:N0} summaries · {periodLabel.ToLowerInvariant()}";
        var trendInterval = period switch {
            TokenomicsPeriod.Hourly => "per-minute",
            TokenomicsPeriod.Daily => "hourly",
            _ => "daily"
        };
        return new TokenomicsDashboardSnapshot {
            SnapshotLabel = snapshotLabel,
            TimePeriods = [periodLabel ?? (_options.FileName is null ? "Retained events" : "Replay to date")],
            Tenants = summaries.Select(fields => Identity(fields, "Workload")).Distinct().Order(StringComparer.Ordinal).Prepend("All workloads").ToImmutableArray(),
            UserFilters = users.Select(user => user.Name).Distinct().Prepend("All users").ToImmutableArray(),
            ModelFilters = modelNames.Prepend("All models").ToImmutableArray(),
            Metrics = [
                ("Total Tokens", CountLabel(outcomes, total), "", "▤", "blue", ""),
                (_options.FileName is not null && (tokenomicsSettings is null || tokenomicsSettings.ModelCostPerToken.Count == 0)
                    ? "Sample Spend (USD)" : "Total Spend (USD)", SpendLabel(outcomes, totalSpend), "", "$", "blue", ""),
                ("Total Requests", Number(requests), "", "▣", "blue", ""),
                ("Success Rate", outcomes.Length == 0 ? "Unavailable" : (outcomes.Count(fields => TokenomicsReplayOptions.GetStatus(fields) is >= 200 and < 300) * 100.0 / outcomes.Length).ToString("F1", culture) + "%", "", "✓", "green", ""),
                ("Policy Actions", Number(policyActions.Length), "", "⬟", "red", ""),
                ("429 Throttles", Number(throttles), "", "!", "red", "")
            ],
            Trend = trend, TokenAxisMaximum = maximum,
            TokenAxisTicks = tokenAxisTicks,
            TokenAxisEmptyState = tokenAxisEmptyState,
            SpendTrend = spendTrend,
            UnknownUsageBuckets = unknownUsageBuckets,
            UnknownUsageCounts = unknownUsageCounts,
            ConnectSpendPoints = !orderedTrendBuckets.Any(timestamp =>
                trendByBucket.GetValueOrDefault(timestamp) is { Outcomes: > 0, Priced: false }),
            SpendSegments = spendSegments.ToImmutable(),
            UsageCoverage = $"{outcomes.Count(HasUsage)} of {outcomes.Length} outcomes have complete usage; unknown/partial usage is not zero.",
            SpendNote = hasPriceData
                ? "Spend is an estimate from the current label's model prices; it excludes the cache-write premium."
                : string.Empty,
            Applications = outcomes.Where(fields => Application(fields) != null)
                .GroupBy(fields => Application(fields)!, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => (group.Key, group.Count(), CountLabel(group, group.Sum(Total)), SpendLabel(group, group.Sum(spend)))).ToImmutableArray(),
            SpendAxisTicks = spendAxisTicks,
            HasPriceData = hasPriceData,
            HasQuotaData = hasQuotaData,
            TrendDescription = hasPriceData
                ? $"Recorded {trendInterval} input (excluding cached), cached input, output tokens and calculated spend in UTC; spend excludes the cache-write premium"
                : $"Recorded {trendInterval} input (excluding cached), cached input and output tokens in UTC; no price data",
            SpendLine = spendLine,
            TotalTokens = CountLabel(outcomes, total), Models = models,
            ModelSpend = hasPriceData
                ? modelNames.Where(name => outcomesByModel[name].Any()).ToImmutableDictionary(
                    name => name, name => SpendLabel(outcomesByModel[name], outcomesByModel[name].Sum(spend)), StringComparer.Ordinal)
                : ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal),
            ModelDescription = outcomes.Any(fields => !HasUsage(fields)) ? "Unknown/partial usage; token shares are not complete."
                : total == 0 ? "No recorded token usage" : string.Join(", ", models.Select(model => $"{model.Name} {model.Share}")),
            ModelGradient = stops.Count == 0 || outcomes.Any(fields => !HasUsage(fields))
                ? "conic-gradient(#9ba9c1 0% 100%)" : $"conic-gradient({string.Join(", ", stops)})",
            TenantSpend = tenantSpend,
            Quotas = quotas,
            Users = users,
            AtRiskRequests = atRiskRequests,
            PolicyDecisions = decisions.OrderByDescending(fields => Timestamp(fields)).ToImmutableArray(),
            RoutingEvents = summaries.ToImmutableArray(),
            RoutingPrices = prices.ToImmutableDictionary(entry => entry.Key,
                entry => (entry.Value.Input, entry.Value.CachedInput, entry.Value.Output), StringComparer.OrdinalIgnoreCase),
            Reports = TokenomicsDashboardSnapshot.Empty.Reports
        };
    }

    /// <summary>
    /// Builds a token axis with distinct 1-2-5 steps that covers the known maximum, or no ticks when nothing is known.
    /// </summary>
    /// <param name="knownMaximum">Largest known per-bucket token total; unknown usage must not be included.</param>
    /// <returns>The axis maximum used to scale bars and its tick labels ordered from top to bottom.</returns>
    public static (double Maximum, ImmutableArray<string> Ticks) CreateTokenAxis(double knownMaximum) {
        if (!double.IsFinite(knownMaximum) || knownMaximum <= 0) return (1, []);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(knownMaximum / 4)));
        var step = new[] { 1d, 2d, 5d, 10d }.Select(multiplier => multiplier * magnitude).First(candidate => candidate * 4 >= knownMaximum);
        step = Math.Max(1, step);
        var steps = (int)Math.Ceiling(knownMaximum / step);
        var ticks = Enumerable.Range(0, steps + 1)
            .Select(index => FormatTokenTick((steps - index) * step))
            .ToImmutableArray();
        return (steps * step, ticks);
    }

    private static string FormatTokenTick(double value) {
        var culture = CultureInfo.InvariantCulture;
        return value switch {
            >= 1_000_000_000 => (value / 1_000_000_000).ToString("0.#", culture) + "B",
            >= 1_000_000 => (value / 1_000_000).ToString("0.#", culture) + "M",
            >= 1_000 => (value / 1_000).ToString("0.#", culture) + "K",
            _ => value.ToString("0", culture)
        };
    }
}
