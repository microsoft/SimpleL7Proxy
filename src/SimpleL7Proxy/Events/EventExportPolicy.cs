using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SharedParser.Tokenomics.LLM.Catalog;
using SimpleL7Proxy.Admission;
using SimpleL7Proxy.Config;
using SimpleL7Proxy.Tokenomics;

namespace SimpleL7Proxy.Events;

// A projected event contains no source URI, exception, headers, arbitrary metrics or extra properties.
internal sealed class EventExportPolicy {
    private const string ItemHeader = "x-gw-session";
    private static readonly FrozenSet<string> AssertionHeaders = FrozenSet.Create(StringComparer.OrdinalIgnoreCase,
        ItemHeader, "x-gw-end-user", "x-gw-feature");
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private readonly FrozenSet<string> _models;
    private readonly FrozenDictionary<string, string> _responseModels;
    private readonly FrozenSet<Guid> _endUserApps;
    private readonly FrozenSet<(Guid App, string Feature)> _features;
    private readonly FrozenSet<EventItemBinding> _itemKinds;
    private readonly bool _aliasDelegated;
    private readonly byte[]? _aliasKey;
    private readonly string _midPrefix;
    private readonly bool _backendHostLabels;

    internal EventExportPolicy(ProxyConfig? options = null) {
        _midPrefix = options?.CompleteIDstr ?? "";
        _backendHostLabels = options?.EventBackendHostLabels ?? false;
        _models = options?.EventModelLabels.ToFrozenSet(StringComparer.Ordinal) ?? FrozenSet<string>.Empty;
        if (_models.Any(label => !IsLabel(label)))
            throw new FormatException("EventModelLabels requires 1-64 character ASCII model labels.");
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(options?.EventResponseModelMap)) {
            foreach (var entry in options.EventResponseModelMap.Split(',')) {
                var pair = entry.Split('=', 2);
                if (pair.Length != 2 || !IsLabel(pair[0]) || !_models.Contains(pair[1]) || !map.TryAdd(pair[0], pair[1]))
                    throw new FormatException("EventResponseModelMap requires unique spelling=label pairs targeting EventModelLabels.");
            }
            if (map.Values.Any(label => map.TryGetValue(label, out var target) && target != label))
                throw new FormatException("EventResponseModelMap cannot chain model mappings.");
        }
        _responseModels = options is { ObservePassThroughModel: true, ObservePassThroughUsage: true,
            ObserveRequestMetadata: true, TokenomicsEnable: false }
            ? map.ToFrozenDictionary(StringComparer.Ordinal) : FrozenDictionary<string, string>.Empty;

        _aliasDelegated = options?.EventUserAliasDelegated ?? false;
        _endUserApps = (options?.EventEndUserAppIds ?? []).Select(ParseAppId).ToFrozenSet();
        _features = (options?.EventFeatureLabels ?? []).Select(entry => {
            var pair = entry.Split('/', 2);
            if (pair.Length != 2 || !EventItemBinding.IsFeature(pair[1]))
                throw new FormatException("EventFeatureLabels requires application GUID/feature pairs with lowercase ASCII labels up to 48 characters.");
            return (ParseAppId(pair[0]), pair[1]);
        }).ToFrozenSet();
        var itemKinds = new HashSet<EventItemBinding>();
        foreach (var entry in options?.EventItemKinds ?? []) {
            var binding = EventItemBinding.Parse(entry);
            if (!_features.Contains((binding.App, binding.Feature)) || !itemKinds.Add(binding))
                throw new FormatException("EventItemKinds requires unique app-guid/feature/kind entries covered by EventFeatureLabels.");
        }
        _itemKinds = itemKinds.ToFrozenSet();
        if (!string.IsNullOrEmpty(options?.EventUserAliasKey)) {
            _aliasKey = Convert.FromBase64String(options.EventUserAliasKey);
            if (_aliasKey.Length != 32)
                throw new FormatException("EventUserAliasKey requires a Base64-encoded 32-byte random key.");
        }
        if ((_aliasDelegated || _endUserApps.Count != 0) && _aliasKey is null)
            throw new FormatException("User alias export requires EventUserAliasKey.");
    }

    internal static Guid ParseAppId(string value) =>
        Guid.TryParseExact(value, "D", out var app) && app != Guid.Empty && value.Equals(app.ToString("D"), StringComparison.OrdinalIgnoreCase)
            ? app : throw new FormatException("Event attribution requires a nonempty dashed application GUID.");

    // Raw header diagnostics must not become a second export path, even for malformed assertions.
    internal bool IsAttributionHeader(string? name) => _itemKinds.Count != 0 && name != null && AssertionHeaders.Contains(name);

    // Capture once after header stripping, before profile rules. Never retain an unparsed session value.
    internal void ApplyAttribution(RequestData request) {
        var data = request.EventData;
        data.ExportAttribution = default;
        if (request.ValidatedCallerAppId is not { } app || app == Guid.Empty || data.ExportCaller != app) return;

        string? input = null;
        if (_aliasDelegated && !request.IsAppOnly && data.ExportSubject is { } subject && subject != Guid.Empty) {
            input = $"s7p-user-v1:{app:N}:{subject:N}";
        } else if (request.IsAppOnly && _endUserApps.Contains(app)) {
            var value = request.Headers["x-gw-end-user"]?.Trim();
            if (value is { Length: >= 22 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') &&
                !Guid.TryParseExact(value, "N", out _) && !Guid.TryParseExact(value, "D", out _))
                input = $"s7p-end-user-v1:{app:N}:{value}";
        }
        var alias = input is null ? null : Convert.ToHexStringLower(HMACSHA256.HashData(_aliasKey!, Encoding.ASCII.GetBytes(input)));
        var feature = _features.Count == 0 ? null : request.Headers["x-gw-feature"]?.Trim();
        if (feature != null && (!EventItemBinding.IsFeature(feature) || !_features.Contains((app, feature)))) feature = null;
        (string Kind, string Handle)? item = null;
        if (_itemKinds.Count != 0 && request.IsAppOnly && feature is not null &&
            request.Headers.GetValues(ItemHeader) is [{ Length: <= 49 } session] &&
            session.Split('.', 2) is [var kind, var handle] && _itemKinds.Contains(new(app, feature, kind)) &&
            EventItemBinding.IsHandle(handle))
            item = (kind, handle);
        data.ExportAttribution = (app, request.IsAppOnly, alias, feature, item);
    }

    internal ProxyEvent Project(ProxyEvent source) {
        var result = new ProxyEvent {
            Type = Enum.IsDefined(source.Type) ? source.Type : EventType.CustomEvent,
            Method = source.Method is "GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS" ? source.Method : "OTHER",
            Status = (int)source.Status is >= 100 and <= 599 ? source.Status : 0,
            Duration = source.Duration >= TimeSpan.Zero && source.Duration <= TimeSpan.FromDays(365) ? source.Duration : TimeSpan.Zero,
            MID = Correlation(source.MID),
            ParentId = Correlation(source.ParentId)
        };
        result["Type"] = "S7P-" + result.Type;
        result["Method"] = result.Method!;
        result["Status"] = ((int)result.Status).ToString(Culture);
        result["Duration"] = result.Duration.TotalMilliseconds.ToString(Culture);
        result["Ver"] = Constants.VERSION;
        if (result.MID is not null) result["MID"] = result.MID;
        if (result.ParentId is not null) result["ParentId"] = result.ParentId;
        if (IsLabel(source.ExportRoute)) result["MatchedRoute"] = source.ExportRoute!;
        if (IsLabel(source.ExportBackendKey)) result["BackendKey"] = source.ExportBackendKey!;
        if (source.ExportCaller is { } app && app != Guid.Empty) {
            result["ValidatedCallerAppId"] = app.ToString("D");
            var attribution = source.ExportAttribution;
            if (attribution.App == app) {
                if (attribution.UserAlias is { } alias && (attribution.AppOnly ? _endUserApps.Contains(app) : _aliasDelegated))
                    result["UserAlias"] = alias;
                if (attribution.Feature is { } feature && _features.Contains((app, feature))) {
                    result["CallerFeature"] = feature;
                    // Only the final root request owns a locator, never an attempt, summary or child.
                    if (result.Type == EventType.ProxyRequest && result.MID is not null && source.ParentId == source.MID &&
                        attribution.AppOnly && attribution.Item is { } item && _itemKinds.Contains(new(app, feature, item.Kind)) &&
                        EventItemBinding.IsHandle(item.Handle)) {
                        result["CallerItemKind"] = item.Kind;
                        result["CallerItemHandle"] = item.Handle;
                    }
                }
            }
        }

        if (source.ExportAdmission is { } admission && source.Type == EventType.CustomEvent) {
            ProjectAdmission(source, result, admission.Kind, admission.PolicyVersion);
        } else {
            ProjectStandardFields(source, result);
        }
        if (source.Exception != null || (int)result.Status >= 400 || source.ContainsKey("Error") ||
            result.Type is EventType.Exception or EventType.ServerError or EventType.ProxyError or EventType.Authentication) {
            result["ErrorClass"] = source.Exception is Proxy.S7PClientReadException ? "ClientRead" : (int)result.Status switch {
                401 or 403 => "Authorization", 408 or 504 => "Timeout", 429 => "Throttled",
                >= 500 => "ServerError", >= 400 => "ClientError", _ => "Error"
            };
        }
        return result;
    }

    private void ProjectStandardFields(ProxyEvent source, ProxyEvent result) {
        var backendHealth = _backendHostLabels && source.Type == EventType.Backend;
        foreach (var (key, value) in source) {
            if (backendHealth && ProjectBackendHealth(source, result, key, value)) continue;
            switch (key) {
                case "Model": case "RequestedModel": case "EffectiveModel": case "ModelBefore": case "ModelAfter":
                    if (_models.Contains(value)) result[key] = value;
                    break;
                case "RecordKind" when value is "RequestOutcome" or "PolicyDecision":
                case "SchemaVersion" when value == "1":
                case "Source" when source.Type == EventType.Metric && value == "BlobWr-Q":
                case "OutcomeSource" when value is "Backend" or "Policy":
                case "PolicyAction" when Enum.IsDefined(typeof(TokenActionEnum), value):
                case "Decision" when value == "Pending" || Enum.IsDefined(typeof(TokenDecisionEnum), value):
                case "PolicyCondition" when Enum.IsDefined(typeof(TokenConditionEnum), value):
                    result[key] = value;
                    break;
                case "OutcomeId": case "DecisionId":
                    if (value.Length == 32 && Correlation(value) is { } correlation) result[key] = correlation;
                    break;
                case "TimestampUtc": case "EnqueueTime": case "Date": case "Request-Date":
                    if (DateTimeOffset.TryParseExact(value, "O", Culture, DateTimeStyles.AssumeUniversal, out var time))
                        result[key] = time.UtcDateTime.ToString("O", Culture);
                    break;
                case "BackendResponseReceived": case "BackendCallAllowed": case "Success": case "UsageAvailable": case "Usage.Available":
                case "ModelChanged": case "PriorityChanged": case "IsContentFiltered": case "IsJailbreakDetected":
                    if (bool.TryParse(value, out var flag)) result[key] = flag ? "true" : "false";
                    break;
                case "LocalStatusCode": case "StatusCode":
                    if (int.TryParse(value, NumberStyles.None, Culture, out var status) && status is >= 100 and <= 599)
                        result[key] = status.ToString(Culture);
                    break;
                case "InputTokens": case "OutputTokens": case "CachedTokens":
                    if (!source.TryGetValue("UsageAvailable", out var available) || !bool.TryParse(available, out var hasUsage) || !hasUsage) break;
                    goto case "Attempts";
                case "Attempt": case "Attempts": case "Lifetime-Attempt": case "BackendAttempts": case "LifetimeBackendAttempts":
                case "Usage.Prompt_Tokens": case "Usage.Completion_Tokens": case "Usage.Total_Tokens":
                case "Usage.Input_Tokens": case "Usage.Output_Tokens":
                case "Usage.Cached_Tokens":
                case "Usage.Prompt_Tokens_Details.Cached_Tokens": case "Usage.Input_Tokens_Details.Cached_Tokens":
                case "EvaluationSequence": case "RetryAfterMs": case "QueueLength": case "ActiveHosts": case "ActiveHostsCount":
                case "Priority": case "Priority2": case "PriorityBefore": case "PriorityAfter":
                    if (long.TryParse(value, NumberStyles.None, Culture, out var count)) result[key] = count.ToString(Culture);
                    break;
                case "BlobsWritten": case "BatchesWritten": case "QueueSize": case "BlobWriters": case "InFlight": case "Failed": case "Dedup":
                    if (source.Type == EventType.Metric && long.TryParse(value, NumberStyles.None, Culture, out var metric)) {
                        result[key] = metric.ToString(Culture);
                        (result.MetricValues ??= new())[key] = metric;
                    }
                    break;
                case "LatencyMs": case "Total-Latency": case "Response-Latency":
                case "Request-Queue-Duration": case "Request-Process-Duration": case "Request-Requeue-Delay":
                    if (double.TryParse(value, NumberStyles.Float, Culture, out var ms) && ms >= 0 && ms <= TimeSpan.FromDays(365).TotalMilliseconds)
                        result[key] = ms.ToString(Culture);
                    break;
            }
        }
        if (result.Type == EventType.Tokenomics && result.GetValueOrDefault("RecordKind") == "RequestOutcome" && result.Status != 0)
            result["StatusCode"] = result["Status"];
        if (source.ExportResponseModel is { } spelling && source.Exception == null && !source.ContainsKey("Error") &&
            (int)result.Status is >= 200 and <= 299 &&
            (result.Type == EventType.ProxyRequest || result.Type == EventType.Tokenomics && result.GetValueOrDefault("RecordKind") == "RequestOutcome") &&
            !source.ContainsKey("Model") && !source.ContainsKey("RequestedModel") && !source.ContainsKey("EffectiveModel") &&
            !source.ContainsKey("ModelBefore") && !source.ContainsKey("ModelAfter") && _responseModels.TryGetValue(spelling, out var canonical))
            result["ResponseModel"] = canonical;
    }

    private void ProjectAdmission(ProxyEvent source, ProxyEvent result, string kind, string? version) {
        if (kind is not ("S7P-Admission" or "S7P-AdmissionDispatch" or "S7P-AdmissionSettlement")) return;
        result["Event"] = kind;
        if (version is not null && AdmissionPolicy.IsValidVersion(version)) result["PolicyVersion"] = version;
        var settlement = kind == "S7P-AdmissionSettlement";
        foreach (var (key, value) in source) {
            switch (key) {
                case "Mode" when value is "enforce" or "observe":
                case "LedgerDurable" when value is "true" or "false":
                case "Ledger" when value is "memory" or "unavailable":
                case "Operation" when Enum.IsDefined(typeof(LLMApiEnum), value):
                case "Model" or "DispatchModel" when _models.Contains(value):
                case "Decision" when !settlement && value is AdmissionController.DecisionAllow or AdmissionController.DecisionDeny or AdmissionController.DecisionWouldDeny:
                case "Reason" when !settlement && value is "granted" or "caller_unverified" or "no_grant" or "policy_unavailable"
                    or "admission_mode_invalid" or "body_too_large" or "body_read_timeout" or "body_read_failed" or "admission_busy"
                    or "request_ambiguous" or "ledger_not_durable" or "input_exceeds_grant" or "output_bound_invalid"
                    or "output_bound_required" or "output_bound_exceeds_grant" or "user_attribute_required" or "user_attribute_invalid"
                    or "price_unknown" or "token_limit_exceeded" or "budget_exceeded" or "ledger_unavailable" or "admission_state_missing"
                    or "grant_revoked" or "model_substitution_exceeds_reservation" or "paid_attempts_exhausted":
                case "Window" when !settlement && value is "hour" or "day" or "month":
                case "EstimatedUsd" when kind == "S7P-Admission" && value == "unpriced":
                    result[key] = value;
                    break;
                case "EstimatedUsd" when kind == "S7P-Admission":
                    if (value.Length <= 38 && decimal.TryParse(value, NumberStyles.AllowDecimalPoint, Culture, out var usd) &&
                        value == usd.ToString("0.########", Culture)) result[key] = value;
                    break;
                case "EstimatedTokens" when kind == "S7P-Admission":
                    if (long.TryParse(value, NumberStyles.None, Culture, out var tokens)) result[key] = tokens.ToString(Culture);
                    break;
                case "ResetAt" when !settlement:
                    if (DateTime.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss'Z'", Culture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var reset))
                        result[key] = AdmissionWindows.Format(reset);
                    break;
                case "Slots" or "SlotsReleased" or "SlotsRetained" or "SlotsDeclined" or "SlotsSettled" or "SettlementErrors" when settlement:
                    if (uint.TryParse(value, NumberStyles.None, Culture, out var slots) && slots <= AdmissionPolicy.MaxPaidAttemptsCeiling)
                        result[key] = slots.ToString(Culture);
                    break;
            }
        }
    }

    // Backend health rows are exported only under the producer's validated label; the raw host description never crosses.
    private static bool ProjectBackendHealth(ProxyEvent source, ProxyEvent result, string key, string value) {
        switch (key) {
            case "LoadBalanceMode":
                if (value is Constants.Latency or Constants.TimeToFirstByte or Constants.RoundRobin or Constants.PriorityGroup or Constants.Random)
                    result[key] = value;
                return true;
            case "SuccessRate":
                if (double.TryParse(value, NumberStyles.Float, Culture, out var threshold) && threshold is >= 0 and <= 1)
                    result[key] = threshold.ToString(Culture);
                return true;
        }
        var dash = key.IndexOf('-');
        if (dash is < 1 or > 3 || key[0] == '0' || !int.TryParse(key.AsSpan(0, dash), NumberStyles.None, Culture, out var row))
            return false;
        if (!source.TryGetValue($"{row}-Label", out var label) || !IsLabel(label)) return true;
        switch (key[(dash + 1)..]) {
            case "Label":
                result[$"{row}-Host"] = label;
                break;
            case "Status" when value.EndsWith(" Active", StringComparison.Ordinal):
                result[key] = "Active";
                break;
            case "Status" when value.EndsWith(" Below threshold", StringComparison.Ordinal):
                result[key] = "BelowThreshold";
                break;
            case "Latency":
                if (double.TryParse(value, NumberStyles.Float, Culture, out var latency) && latency >= 0 && latency <= TimeSpan.FromDays(365).TotalMilliseconds)
                    result[key] = latency.ToString(Culture);
                break;
            case "SuccessRate":
                if (double.TryParse(value, NumberStyles.Float, Culture, out var rate) && rate is >= 0 and <= 100)
                    result[key] = rate.ToString(Culture);
                break;
            case "Calls": case "Errors":
                if (long.TryParse(value, NumberStyles.None, Culture, out var count)) result[key] = count.ToString(Culture);
                break;
        }
        return true;
    }

    internal static bool IsLabel(string? value) => value is { Length: > 0 and <= 64 } &&
        char.IsAsciiLetterOrDigit(value[0]) && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal string? Correlation(string? raw) {
        if (raw is not { Length: > 0 and <= 256 }) return null;
        // Proxy MIDs are <configured prefix><GUID>_<counter>[-<attempt>]; never export the prefix.
        var span = raw.AsSpan();
        if (_midPrefix.Length != 0 && span.StartsWith(_midPrefix, StringComparison.Ordinal)) span = span[_midPrefix.Length..];
        var split = span.IndexOf('_');
        var guid = split < 0 ? span : span[..split];
        if (guid.Length is not (32 or 36) || !Guid.TryParseExact(guid, guid.Length == 32 ? "N" : "D", out var id) || id == Guid.Empty)
            return null;
        if (split >= 0) {
            var tail = span[(split + 1)..];
            var dash = tail.IndexOf('-');
            if (!uint.TryParse(dash < 0 ? tail : tail[..dash], NumberStyles.None, Culture, out _) ||
                (dash >= 0 && !uint.TryParse(tail[(dash + 1)..], NumberStyles.None, Culture, out _))) return null;
        }
        // Do not echo even a GUID-shaped caller-supplied parent or credential.
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..32];
    }
}
