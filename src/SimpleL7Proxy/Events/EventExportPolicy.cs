using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SimpleL7Proxy.Config;
using SimpleL7Proxy.Tokenomics;

namespace SimpleL7Proxy.Events;

// A projected event contains no source URI, exception, headers, arbitrary metrics or extra properties.
internal sealed class EventExportPolicy {
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private readonly FrozenSet<string> _models;
    private readonly byte[]? _aliasKey;
    private readonly string _midPrefix;

    internal EventExportPolicy(ProxyConfig? options = null) {
        _midPrefix = options?.CompleteIDstr ?? "";
        _models = options?.EventModelLabels.ToFrozenSet(StringComparer.Ordinal) ?? FrozenSet<string>.Empty;
        if (_models.Any(label => !IsLabel(label)))
            throw new FormatException("EventModelLabels requires 1-64 character ASCII model labels.");
        if (!string.IsNullOrEmpty(options?.EventUserAliasKey)) {
            _aliasKey = Convert.FromBase64String(options.EventUserAliasKey);
            if (_aliasKey.Length != 32)
                throw new FormatException("EventUserAliasKey requires a Base64-encoded 32-byte random key.");
        }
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
            if (_aliasKey != null && source.ExportSubject is { } subject && subject != Guid.Empty) {
                var input = Encoding.ASCII.GetBytes($"s7p-user-v1:{app:N}:{subject:N}");
                result["UserAlias"] = Convert.ToHexStringLower(HMACSHA256.HashData(_aliasKey, input));
            }
        }

        foreach (var (key, value) in source) {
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
        if (source.Exception != null || (int)result.Status >= 400 || source.ContainsKey("Error") ||
            result.Type is EventType.Exception or EventType.ServerError or EventType.ProxyError or EventType.Authentication) {
            result["ErrorClass"] = source.Exception is Proxy.S7PClientReadException ? "ClientRead" : (int)result.Status switch {
                401 or 403 => "Authorization", 408 or 504 => "Timeout", 429 => "Throttled",
                >= 500 => "ServerError", >= 400 => "ClientError", _ => "Error"
            };
        }
        return result;
    }

    private static bool IsLabel(string? value) => value is { Length: > 0 and <= 64 } &&
        char.IsAsciiLetterOrDigit(value[0]) && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private string? Correlation(string? raw) {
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
