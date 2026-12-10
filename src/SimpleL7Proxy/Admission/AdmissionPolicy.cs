using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SharedParser.Tokenomics.LLM.Catalog;

namespace SimpleL7Proxy.Admission;

/// <summary>
/// Window limits for one ledger scope. A null value disables that limit, zero admits no
/// new reserved consumption, and negative values are rejected when the policy is parsed.
/// </summary>
public sealed record AdmissionLimits(
    long? HourlyTokens,
    long? DailyTokens,
    long? MonthlyTokens,
    decimal? HourlyUsd,
    decimal? DailyUsd,
    decimal? MonthlyUsd)
{
    public bool HasUsdLimit => HourlyUsd.HasValue || DailyUsd.HasValue || MonthlyUsd.HasValue;

    public long? TokenLimit(AdmissionWindow window) => window switch
    {
        AdmissionWindow.Hour => HourlyTokens,
        AdmissionWindow.Day => DailyTokens,
        _ => MonthlyTokens
    };

    public decimal? UsdLimit(AdmissionWindow window) => window switch
    {
        AdmissionWindow.Hour => HourlyUsd,
        AdmissionWindow.Day => DailyUsd,
        _ => MonthlyUsd
    };

    /// <summary>Combines two limit sets that account against the same ledger key; the lower limit wins.</summary>
    public static AdmissionLimits Stricter(AdmissionLimits a, AdmissionLimits b) => new(
        Min(a.HourlyTokens, b.HourlyTokens),
        Min(a.DailyTokens, b.DailyTokens),
        Min(a.MonthlyTokens, b.MonthlyTokens),
        Min(a.HourlyUsd, b.HourlyUsd),
        Min(a.DailyUsd, b.DailyUsd),
        Min(a.MonthlyUsd, b.MonthlyUsd));

    private static T? Min<T>(T? a, T? b) where T : struct, IComparable<T> =>
        a.HasValue && b.HasValue ? (a.Value.CompareTo(b.Value) <= 0 ? a : b) : a ?? b;
}

/// <summary>USD price per token for one model.</summary>
public sealed record AdmissionPrice(decimal Input, decimal CachedInput, decimal Output);

/// <summary>
/// One grant in an admission policy. Callers are verified application IDs or "*" (each
/// caller separately). Models and operations are exact values or "*" (pooled for the caller).
/// </summary>
public sealed record AdmissionScope(
    string Caller,
    string Model,
    string Operation,
    long? MaxInputTokens,
    long? MaxOutputTokens,
    AdmissionLimits? Limits,
    AdmissionLimits? UserLimits)
{
    public bool HasUsdLimit => Limits?.HasUsdLimit == true || UserLimits?.HasUsdLimit == true;

    public bool Matches(string caller, string model, string operation) =>
        (Caller == AdmissionPolicy.Wildcard || Caller == caller) &&
        (Model == AdmissionPolicy.Wildcard || Model == model) &&
        (Operation == AdmissionPolicy.Wildcard || Operation == operation);
}

/// <summary>
/// An immutable, fully validated admission policy version. Only a document that passes every
/// validation rule can be constructed; partial documents never activate.
/// </summary>
public sealed partial class AdmissionPolicy
{
    public const int SchemaVersion = 1;
    public const string Wildcard = "*";
    public const int MaxPaidAttemptsCeiling = 10;

    private readonly FrozenDictionary<string, AdmissionPrice> _prices;

    private AdmissionPolicy(
        string version,
        string contentHash,
        double inputBytesPerToken,
        long? defaultMaxOutputTokens,
        int maxPaidAttempts,
        int downstreamAttemptsPerDispatch,
        string? userAttributeHeader,
        IReadOnlyList<AdmissionScope> scopes,
        FrozenDictionary<string, AdmissionPrice> prices)
    {
        Version = version;
        ContentHash = contentHash;
        InputBytesPerToken = inputBytesPerToken;
        DefaultMaxOutputTokens = defaultMaxOutputTokens;
        MaxPaidAttempts = maxPaidAttempts;
        DownstreamAttemptsPerDispatch = downstreamAttemptsPerDispatch;
        UserAttributeHeader = userAttributeHeader;
        Scopes = scopes;
        _prices = prices;
    }

    public string Version { get; }
    public string ContentHash { get; }
    public double InputBytesPerToken { get; }
    public long? DefaultMaxOutputTokens { get; }
    public int MaxPaidAttempts { get; }

    /// <summary>
    /// Worst-case provider attempts behind one proxy dispatch, such as retries by a downstream
    /// gateway. Each slot reserves this many attempts; unreported downstream attempts stay charged.
    /// </summary>
    public int DownstreamAttemptsPerDispatch { get; }
    public string? UserAttributeHeader { get; }
    public IReadOnlyList<AdmissionScope> Scopes { get; }

    public bool TryGetPrice(string model, out AdmissionPrice price) =>
        _prices.TryGetValue(model, out price!);

    public List<AdmissionScope> MatchScopes(string caller, string model, string operation)
    {
        var matched = new List<AdmissionScope>();
        foreach (var scope in Scopes)
        {
            if (scope.Matches(caller, model, operation))
            {
                matched.Add(scope);
            }
        }

        return matched;
    }

    /// <summary>Normalizes a model name for matching, pricing and ledger keys.</summary>
    public static string NormalizeModel(string? model) =>
        string.IsNullOrWhiteSpace(model) ? string.Empty : model.Trim().ToLowerInvariant();

    /// <summary>Normalizes a verified caller application ID; returns null unless it is a non-empty GUID.</summary>
    public static string? NormalizeCaller(string? caller) =>
        !string.IsNullOrWhiteSpace(caller) &&
        Guid.TryParse(caller.Trim(), out var id) &&
        id != Guid.Empty
            ? id.ToString("D")
            : null;

    /// <summary>
    /// Parses and validates a complete policy document. Unknown properties, missing required
    /// fields, negative limits, duplicate scopes and unpriced dollar-limited models are errors.
    /// </summary>
    public static bool TryParse(string? json, out AdmissionPolicy? policy, out string error)
    {
        policy = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "policy is empty";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow
            });
            policy = Parse(document.RootElement, ComputeHash(json));
            error = string.Empty;
            return true;
        }
        catch (JsonException ex)
        {
            error = "invalid JSON: " + ex.Message;
        }
        catch (FormatException ex)
        {
            error = ex.Message;
        }

        return false;
    }

    private static AdmissionPolicy Parse(JsonElement root, string hash)
    {
        RequireObject(root, "policy");
        RequireKnown(root, "policy", "schema", "version", "priceUnit", "prices", "estimation", "userAttribute", "scopes");

        var schema = ReadLong(root, "schema", "policy") ?? throw Invalid("policy.schema is required");
        if (schema != SchemaVersion)
        {
            throw Invalid($"policy.schema must be {SchemaVersion}");
        }

        var version = ReadString(root, "version", "policy") ?? throw Invalid("policy.version is required");
        if (!IsValidVersion(version))
        {
            throw Invalid("policy.version must be 1-64 characters: letters, digits, '.', '_', ':' or '-'");
        }

        double inputBytesPerToken = 1.0;
        long? defaultMaxOutputTokens = null;
        int maxPaidAttempts = 1;
        int downstreamAttemptsPerDispatch = 1;
        if (root.TryGetProperty("estimation", out var estimation) && estimation.ValueKind != JsonValueKind.Null)
        {
            RequireObject(estimation, "estimation");
            RequireKnown(estimation, "estimation", "inputBytesPerToken", "defaultMaxOutputTokens", "maxPaidAttempts", "downstreamAttemptsPerDispatch");
            if (estimation.TryGetProperty("inputBytesPerToken", out var bytesPerToken) && bytesPerToken.ValueKind != JsonValueKind.Null)
            {
                if (bytesPerToken.ValueKind != JsonValueKind.Number ||
                    !bytesPerToken.TryGetDouble(out inputBytesPerToken) ||
                    double.IsNaN(inputBytesPerToken) || inputBytesPerToken < 0.25 || inputBytesPerToken > 16)
                {
                    throw Invalid("estimation.inputBytesPerToken must be a number from 0.25 to 16");
                }
            }

            defaultMaxOutputTokens = ReadPositiveLong(estimation, "defaultMaxOutputTokens", "estimation");
            if (defaultMaxOutputTokens > AdmissionController.MaxOutputBound)
            {
                throw Invalid($"estimation.defaultMaxOutputTokens must be at most {AdmissionController.MaxOutputBound}");
            }
            maxPaidAttempts = ReadAttemptCount(estimation, "maxPaidAttempts") ?? maxPaidAttempts;
            downstreamAttemptsPerDispatch = ReadAttemptCount(estimation, "downstreamAttemptsPerDispatch") ?? downstreamAttemptsPerDispatch;
        }

        string? userAttributeHeader = null;
        if (root.TryGetProperty("userAttribute", out var userAttribute) && userAttribute.ValueKind != JsonValueKind.Null)
        {
            RequireObject(userAttribute, "userAttribute");
            RequireKnown(userAttribute, "userAttribute", "header");
            userAttributeHeader = ReadString(userAttribute, "header", "userAttribute");
            if (string.IsNullOrWhiteSpace(userAttributeHeader) || !HeaderPattern().IsMatch(userAttributeHeader))
            {
                throw Invalid("userAttribute.header must be a valid HTTP header name");
            }
        }

        var prices = ParsePrices(root);

        if (!root.TryGetProperty("scopes", out var scopesElement) || scopesElement.ValueKind != JsonValueKind.Array)
        {
            throw Invalid("policy.scopes must be an array");
        }

        var scopes = new List<AdmissionScope>();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var element in scopesElement.EnumerateArray())
        {
            var path = $"scopes[{index++}]";
            var scope = ParseScope(element, path);
            if (!identities.Add($"{scope.Caller}|{scope.Model}|{scope.Operation}"))
            {
                throw Invalid($"{path} duplicates another scope for the same caller, model and operation");
            }

            if (scope.UserLimits is not null && userAttributeHeader is null)
            {
                throw Invalid($"{path}.userLimits requires policy.userAttribute");
            }

            if (scope.HasUsdLimit && scope.Model != Wildcard && !prices.ContainsKey(scope.Model))
            {
                throw Invalid($"{path} has a dollar limit but prices does not contain model '{scope.Model}'");
            }

            scopes.Add(scope);
        }

        if (scopes.Count == 0)
        {
            throw Invalid("policy.scopes must contain at least one scope");
        }

        return new AdmissionPolicy(
            version,
            hash,
            inputBytesPerToken,
            defaultMaxOutputTokens,
            maxPaidAttempts,
            downstreamAttemptsPerDispatch,
            userAttributeHeader,
            scopes,
            prices);
    }

    private static int? ReadAttemptCount(JsonElement estimation, string name)
    {
        var value = ReadPositiveLong(estimation, name, "estimation");
        if (value > MaxPaidAttemptsCeiling)
        {
            throw Invalid($"estimation.{name} must be between 1 and {MaxPaidAttemptsCeiling}");
        }

        return (int?)value;
    }

    private static FrozenDictionary<string, AdmissionPrice> ParsePrices(JsonElement root)
    {
        var hasPrices = root.TryGetProperty("prices", out var pricesElement) && pricesElement.ValueKind != JsonValueKind.Null;
        var unit = ReadString(root, "priceUnit", "policy");
        if (!hasPrices)
        {
            if (unit is not null)
            {
                throw Invalid("policy.priceUnit requires policy.prices");
            }

            return FrozenDictionary<string, AdmissionPrice>.Empty;
        }

        decimal divisor = unit switch
        {
            "usdPerToken" => 1m,
            "usdPerMillionTokens" => 1_000_000m,
            null => throw Invalid("policy.priceUnit is required when prices are present (usdPerToken or usdPerMillionTokens)"),
            _ => throw Invalid("policy.priceUnit must be usdPerToken or usdPerMillionTokens")
        };

        RequireObject(pricesElement, "prices");
        var prices = new Dictionary<string, AdmissionPrice>(StringComparer.Ordinal);
        foreach (var property in pricesElement.EnumerateObject())
        {
            var model = NormalizeModel(property.Name);
            var path = $"prices.{property.Name}";
            if (model.Length == 0 || model == Wildcard || model.Length > 128)
            {
                throw Invalid($"{path} must name one model");
            }

            RequireObject(property.Value, path);
            RequireKnown(property.Value, path, "input", "cachedInput", "output");
            var input = ReadNonNegativeDecimal(property.Value, "input", path) ?? throw Invalid($"{path}.input is required");
            var output = ReadNonNegativeDecimal(property.Value, "output", path) ?? throw Invalid($"{path}.output is required");
            var cachedInput = ReadNonNegativeDecimal(property.Value, "cachedInput", path) ?? input;
            if (!prices.TryAdd(model, new AdmissionPrice(input / divisor, cachedInput / divisor, output / divisor)))
            {
                throw Invalid($"{path} duplicates another model price");
            }
        }

        return prices.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static AdmissionScope ParseScope(JsonElement element, string path)
    {
        RequireObject(element, path);
        RequireKnown(element, path, "caller", "model", "operation", "maxInputTokens", "maxOutputTokens", "limits", "userLimits");

        var callerValue = ReadString(element, "caller", path) ?? throw Invalid($"{path}.caller is required");
        var caller = callerValue == Wildcard
            ? Wildcard
            : NormalizeCaller(callerValue) ?? throw Invalid($"{path}.caller must be a non-empty application GUID or '*'");

        var modelValue = ReadString(element, "model", path) ?? throw Invalid($"{path}.model is required");
        var model = modelValue == Wildcard ? Wildcard : NormalizeModel(modelValue);
        if (model.Length == 0 || model.Length > 128)
        {
            throw Invalid($"{path}.model must be a model name or '*'");
        }

        var operationValue = ReadString(element, "operation", path) ?? Wildcard;
        var operation = operationValue == Wildcard
            ? Wildcard
            : TryParseOperation(operationValue, out var api)
                ? api.ToString()
                : throw Invalid($"{path}.operation must be '*' or a known API name");

        return new AdmissionScope(
            caller,
            model,
            operation,
            ReadPositiveLong(element, "maxInputTokens", path),
            ReadPositiveLong(element, "maxOutputTokens", path),
            ParseLimits(element, "limits", path),
            ParseLimits(element, "userLimits", path));
    }

    internal static bool TryParseOperation(string value, out LLMApiEnum api)
    {
        var trimmed = value.Trim();
        if (LLMApiEnumParser.TryParse(trimmed, out api) && api != LLMApiEnum.Unknown)
        {
            return true;
        }

        return trimmed.Length > 0 &&
            !trimmed.All(char.IsDigit) &&
            Enum.TryParse(trimmed, ignoreCase: true, out api) &&
            Enum.IsDefined(api) &&
            api != LLMApiEnum.Unknown;
    }

    private static AdmissionLimits? ParseLimits(JsonElement parent, string name, string parentPath)
    {
        if (!parent.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var path = $"{parentPath}.{name}";
        RequireObject(element, path);
        RequireKnown(element, path, "hourlyTokens", "dailyTokens", "monthlyTokens", "hourlyUsd", "dailyUsd", "monthlyUsd");
        return new AdmissionLimits(
            ReadNonNegativeLong(element, "hourlyTokens", path),
            ReadNonNegativeLong(element, "dailyTokens", path),
            ReadNonNegativeLong(element, "monthlyTokens", path),
            ReadNonNegativeDecimal(element, "hourlyUsd", path),
            ReadNonNegativeDecimal(element, "dailyUsd", path),
            ReadNonNegativeDecimal(element, "monthlyUsd", path));
    }

    private static void RequireObject(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw Invalid($"{path} must be an object");
        }
    }

    private static void RequireKnown(JsonElement element, string path, params string[] names)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!names.Contains(property.Name, StringComparer.Ordinal))
            {
                throw Invalid($"{path}.{property.Name} is not a recognized property");
            }

            if (!seen.Add(property.Name))
            {
                throw Invalid($"{path}.{property.Name} is specified more than once");
            }
        }
    }

    private static string? ReadString(JsonElement element, string name, string path)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String
            ? value.GetString()!.Trim()
            : throw Invalid($"{path}.{name} must be a string");
    }

    private static long? ReadLong(JsonElement element, string name, string path)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var result)
            ? result
            : throw Invalid($"{path}.{name} must be an integer");
    }

    private static long? ReadNonNegativeLong(JsonElement element, string name, string path)
    {
        var value = ReadLong(element, name, path);
        return value is < 0 ? throw Invalid($"{path}.{name} must not be negative") : value;
    }

    private static long? ReadPositiveLong(JsonElement element, string name, string path)
    {
        var value = ReadLong(element, name, path);
        return value is <= 0 ? throw Invalid($"{path}.{name} must be greater than zero") : value;
    }

    private static decimal? ReadNonNegativeDecimal(JsonElement element, string name, string path)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var result))
        {
            throw Invalid($"{path}.{name} must be a number");
        }

        return result < 0 ? throw Invalid($"{path}.{name} must not be negative") : result;
    }

    private static string ComputeHash(string json) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..16].ToLowerInvariant();

    private static FormatException Invalid(string message) => new(message);

    internal static bool IsValidVersion(string version) => VersionPattern().IsMatch(version);

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._:-]{0,63}\z")]
    private static partial Regex VersionPattern();

    [GeneratedRegex("^[A-Za-z0-9!#$%&'*+.^_`|~-]{1,128}$")]
    private static partial Regex HeaderPattern();
}

/// <summary>A UTC accounting window. Buckets are calendar hour, day and month.</summary>
public enum AdmissionWindow
{
    Hour,
    Day,
    Month
}

/// <summary>Computes UTC calendar bucket boundaries for admission windows.</summary>
public static class AdmissionWindows
{
    public static readonly AdmissionWindow[] All = [AdmissionWindow.Hour, AdmissionWindow.Day, AdmissionWindow.Month];

    public static DateTime Start(AdmissionWindow window, DateTime timestampUtc)
    {
        var utc = timestampUtc.Kind == DateTimeKind.Utc ? timestampUtc : timestampUtc.ToUniversalTime();
        return window switch
        {
            AdmissionWindow.Hour => new DateTime(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, DateTimeKind.Utc),
            AdmissionWindow.Day => new DateTime(utc.Year, utc.Month, utc.Day, 0, 0, 0, DateTimeKind.Utc),
            _ => new DateTime(utc.Year, utc.Month, 1, 0, 0, 0, DateTimeKind.Utc)
        };
    }

    public static DateTime End(AdmissionWindow window, DateTime timestampUtc)
    {
        var start = Start(window, timestampUtc);
        return window switch
        {
            AdmissionWindow.Hour => start.AddHours(1),
            AdmissionWindow.Day => start.AddDays(1),
            _ => start.AddMonths(1)
        };
    }

    public static string Format(DateTime value) =>
        value.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
}
