namespace CompanionApp.Tokenomics;

/// <summary>
/// Resolves one model label per record so Tokenomics, Event Hub monitor and Insights views group models the same way.
/// </summary>
public static class TokenomicsModelResolver {
    /// <summary>Label for records that name no model; a matched route is appended when one is known.</summary>
    public const string NoModel = "(no model)";

    private static readonly string[] OutcomeKeys = ["EffectiveModel", "Model", "RequestedModel"];
    private static readonly string[] DecisionKeys = ["ModelAfter", "ModelBefore", "EffectiveModel", "Model", "RequestedModel"];

    /// <summary>
    /// Returns the recorded model: <c>EffectiveModel</c>, then <c>Model</c>, then <c>RequestedModel</c>; policy decisions
    /// first use <c>ModelAfter</c>, then <c>ModelBefore</c>. Returns null when the record names no model.
    /// </summary>
    public static string? Resolve(IReadOnlyDictionary<string, string> fields) {
        var keys = string.Equals(fields.GetValueOrDefault("RecordKind"), "PolicyDecision", StringComparison.Ordinal)
            ? DecisionKeys
            : OutcomeKeys;
        foreach (var key in keys) {
            if (fields.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)) return value;
        }
        return null;
    }

    /// <summary>Returns the recorded model, or the no-model label for the record's <c>MatchedRoute</c>.</summary>
    public static string Label(IReadOnlyDictionary<string, string> fields) =>
        Resolve(fields) ?? NoModelLabel(fields.GetValueOrDefault("MatchedRoute"));

    /// <summary>Formats <c>(no model) · route</c>, or <c>(no model)</c> when the route is unknown.</summary>
    public static string NoModelLabel(string? route) =>
        string.IsNullOrWhiteSpace(route) ? NoModel : $"{NoModel} · {route.Trim()}";
}
