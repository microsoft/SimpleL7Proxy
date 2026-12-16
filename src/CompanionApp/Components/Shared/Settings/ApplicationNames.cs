using System.Collections.Immutable;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CompanionApp.Components.Shared;

/// <summary>
/// Display names for validated caller application IDs, read at startup from
/// <c>CompanionApp:ApplicationNames:&lt;appId&gt;=&lt;name&gt;</c>. Views show the name instead of the ID;
/// unnamed IDs are shown as the ID. IDs that share a name are grouped together.
/// </summary>
public sealed class ApplicationNames
{
    /// <summary>Configuration section whose child keys are application (client) IDs.</summary>
    public const string SectionName = CompanionAppOptions.SectionName + ":ApplicationNames";

    private readonly ImmutableDictionary<Guid, string> _names;

    /// <summary>Creates a map from ID/name pairs, ignoring entries whose key is not a nonempty GUID or whose name is blank.</summary>
    public ApplicationNames(IEnumerable<KeyValuePair<string, string?>> entries)
    {
        var names = ImmutableDictionary.CreateBuilder<Guid, string>();
        foreach (var (key, value) in entries)
        {
            if (Guid.TryParse(key, out var app) && app != Guid.Empty && !string.IsNullOrWhiteSpace(value))
            {
                names[app] = value.Trim();
            }
        }

        _names = names.ToImmutable();
    }

    /// <summary>A map without names; every view shows application IDs.</summary>
    public static ApplicationNames Empty { get; } = new([]);

    /// <summary>Number of configured names.</summary>
    public int Count => _names.Count;

    /// <summary>Reads <see cref="SectionName"/> and logs entries that cannot be used.</summary>
    public static ApplicationNames FromConfiguration(IConfiguration configuration, ILogger? logger = null)
    {
        var entries = configuration.GetSection(SectionName).GetChildren()
            .Select(child => new KeyValuePair<string, string?>(child.Key, child.Value))
            .ToArray();
        foreach (var (key, value) in entries)
        {
            if (!Guid.TryParse(key, out var app) || app == Guid.Empty)
            {
                logger?.LogWarning("Ignoring {Section} entry {Key}: the key must be an application (client) ID.", SectionName, key);
            }
            else if (string.IsNullOrWhiteSpace(value))
            {
                logger?.LogWarning("Ignoring {Section} entry {Key}: the display name is empty.", SectionName, key);
            }
        }

        return new ApplicationNames(entries);
    }

    /// <summary>Returns the configured name, the normalized ID when unnamed, or null when the value is not a nonempty GUID.</summary>
    public string? Label(string? appId) =>
        Guid.TryParse(appId, out var app) && app != Guid.Empty
            ? _names.TryGetValue(app, out var name) ? name : app.ToString("D")
            : null;
}
