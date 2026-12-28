using System.Collections.Frozen;
using System.Text.RegularExpressions;
using SimpleL7Proxy.Events;

namespace CompanionApp.Components.Shared;

/// <summary>Operator-owned HTTPS fragment routes for approved caller, feature and item kind triples.</summary>
public sealed class ItemLinks {
    private readonly FrozenDictionary<EventItemBinding, string> _routes;

    /// <summary>Reads the startup allowlist. A malformed or duplicate route cannot replace another binding.</summary>
    public ItemLinks(IConfiguration configuration) {
        var routes = new Dictionary<EventItemBinding, string>();
        var section = configuration.GetSection(CompanionAppOptions.SectionName + ":ItemLinks");
        if (!string.IsNullOrEmpty(section.Value))
            throw new FormatException("CompanionApp:ItemLinks must be an array of route bindings.");
        foreach (var entry in section.GetChildren()) {
            if (!entry.Key.All(char.IsAsciiDigit) || entry.Value?.Split('=', 2) is not [var binding, var prefix] ||
                !Uri.TryCreate(prefix, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                uri.HostNameType != UriHostNameType.Dns || uri.UserInfo.Length != 0 || uri.Query.Length != 0 ||
                !Regex.IsMatch(prefix, @"\Ahttps://[a-zA-Z0-9.-]+/(?:[a-zA-Z0-9_-]+/)*#/(?:[a-zA-Z0-9_-]+/)+\z") ||
                !routes.TryAdd(EventItemBinding.Parse(binding), prefix))
                throw new FormatException("CompanionApp:ItemLinks requires unique app-guid/feature/kind=https://host/#/route/ entries.");
        }
        _routes = routes.ToFrozenDictionary();
    }

    internal string? Resolve(Guid app, string? feature, string? kind, string? handle) =>
        _routes.Count != 0 && feature is not null && kind is not null && EventItemBinding.IsHandle(handle) &&
        _routes.TryGetValue(new(app, feature, kind), out var prefix) ? prefix + handle : null;
}
