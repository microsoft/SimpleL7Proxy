namespace SimpleL7Proxy.Events;

/// <summary>Exact caller, feature and item kind shared by the export and link allowlists.</summary>
public readonly record struct EventItemBinding(Guid App, string Feature, string Kind) {
    /// <summary>Parses one operator-configured app-guid/feature/kind entry.</summary>
    public static EventItemBinding Parse(string value) {
        if (value.Split('/', 3) is not [var app, var feature, var kind] || !IsFeature(feature) ||
            kind.Length is < 1 or > 16 || !char.IsAsciiLetterLower(kind[0]) ||
            !kind.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_'))
            throw new FormatException("Item bindings require app-guid/feature/kind with a lowercase ASCII kind of 1-16 characters starting with a letter.");
        return new(EventExportPolicy.ParseAppId(app), feature, kind);
    }

    /// <summary>Checks the reporting feature grammar, not membership in an allowlist.</summary>
    public static bool IsFeature(string? value) =>
        value is { Length: <= 48 } && EventExportPolicy.IsLabel(value) && !value.Any(char.IsAsciiLetterUpper);

    /// <summary>Only an opaque 128-bit reference in canonical lowercase hex can be used as an item handle.</summary>
    public static bool IsHandle(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigitLower);
}
