using Azure.Data.AppConfiguration;
using Azure.Identity;
using SimpleL7Proxy.Config;
using SimpleL7Proxy.Tokenomics;
using System.Collections;
using System.Globalization;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace CompanionApp.Components.Shared;

public sealed record AppConfigurationScaffoldSetting(
    string Key,
    string Mode,
    string Section,
    string Name,
    string Label,
    string LoadedValue)
{
    public DateTimeOffset? LastModified { get; init; }

    public string DraftValue { get; set; } = LoadedValue;

    // Editable identifier for newly-added rows (existing settings keep their Name).
    public string DraftName { get; set; } = Name;

    public bool IsNew { get; set; }

    public bool IsDeleted { get; set; }

    public bool IsChanged => IsNew || IsDeleted || !string.Equals(LoadedValue, DraftValue, StringComparison.Ordinal);

    /// <summary>Restores the loaded value and cancels a staged addition.</summary>
    public void RevertDraft()
    {
        DraftValue = LoadedValue;
        DraftName = Name;
        IsNew = false;
        IsDeleted = false;
    }
}

public sealed class AppConfigurationScaffoldService
{
    private readonly CompanionAppOptions _options;
    private readonly ILogger<AppConfigurationScaffoldService> _logger;
    private readonly DefaultAzureCredential _defaultCredential;
    private ConfigurationClient? _cachedClient;
    private Uri? _cachedEndpoint;
    // Endpoint → whether CompanionApp's identity can write, from the check made after the first successful download.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _writeAccess = new(StringComparer.OrdinalIgnoreCase);
    private const string WriteCheckKeyPrefix = "companion-write-check/";

    public IReadOnlyList<AppConfigurationScaffoldSetting>? CachedSettings { get; private set; }

    public string? CachedEndpoint { get; private set; }

    public string? CachedLabel { get; set; }

    public IReadOnlyList<string>? CachedLabels { get; private set; }

    public string? CachedLabelsEndpoint { get; private set; }

    // Time to first returned setting (connect + auth + first byte) and the remaining enumeration time.
    public long LastConnectMs { get; private set; }

    public long LastDownloadMs { get; private set; }

    public bool LastLoadFromDisk { get; private set; }

    private readonly IHostEnvironment _environment;
    private readonly ConfigurationClientOptions? _clientOptions;

    public AppConfigurationScaffoldService(
        IOptions<CompanionAppOptions> options,
        ILogger<AppConfigurationScaffoldService> logger,
        DefaultAzureCredential defaultCredential,
        IHostEnvironment environment,
        ConfigurationClientOptions? clientOptions = null)
    {
        _options = options.Value;
        _logger = logger;
        _defaultCredential = defaultCredential;
        _environment = environment;
        _clientOptions = clientOptions;
    }

    public string DefaultEndpoint => _options.AppConfigurationEndpoint;

    public string DefaultLabel => _options.AppConfigurationLabel;

    public IReadOnlyDictionary<string, string[]> HostFieldChoices => _options.Hosts.FieldChoices;

    public string HostFieldsDocUrl => _options.Hosts.FieldsDocUrl;

    public IReadOnlyList<string> HostListColumns => _options.Hosts.ListColumns;

    /// <summary>True when <c>CompanionApp:AppConfiguration:ReadOnly</c> opens every label read-only.</summary>
    public bool ReadOnlyConfigured => _options.AppConfiguration.ReadOnly;

    /// <summary>True when labels from <paramref name="endpoint"/> open read-only: configured, or the identity cannot write.</summary>
    public bool IsReadOnly(string? endpoint) => ReadOnlyConfigured || IsWriteDenied(endpoint);

    /// <summary>True when the write check found that CompanionApp's identity cannot write to the store.</summary>
    public bool IsWriteDenied(string? endpoint) =>
        !string.IsNullOrWhiteSpace(endpoint) && _writeAccess.TryGetValue(endpoint.Trim(), out var canWrite) && !canWrite;

    /// <summary>Explains why labels from <paramref name="endpoint"/> are read-only, or returns an empty string.</summary>
    public string ReadOnlyReason(string? endpoint) => ReadOnlyConfigured
        ? "CompanionApp:AppConfiguration:ReadOnly is true."
        : IsWriteDenied(endpoint)
            ? "CompanionApp's identity cannot write to this App Configuration store; publishing requires App Configuration Data Owner."
            : string.Empty;

    public int ApplyProxyDefaults(IReadOnlyCollection<AppConfigurationScaffoldSetting> settings)
    {
        var defaults = ReadProxyDefaults();
        var changedCount = 0;
        foreach (var setting in settings)
        {
            if (string.Equals(setting.Section, "Hosts", StringComparison.OrdinalIgnoreCase)
                || string.Equals(setting.Key, "Warm:Sentinel", StringComparison.OrdinalIgnoreCase)
                || !defaults.TryGetValue(setting.Key, out var defaultValue))
            {
                continue;
            }

            setting.DraftValue = defaultValue;
            if (setting.IsChanged)
            {
                changedCount++;
            }
        }

        return changedCount;
    }

    /// <summary>Creates local defaults or copies saved proxy settings without writing to the store.</summary>
    public IReadOnlyList<AppConfigurationScaffoldSetting> CreateLabelDraft(
        string label, IReadOnlyCollection<AppConfigurationScaffoldSetting>? source = null)
    {
        if (label is null
            || label.Length > 256
            || (label.Length > 0 && string.IsNullOrWhiteSpace(label))
            || label.IndexOfAny(['*', ',', '\\', '\0']) >= 0)
        {
            throw new ArgumentException("Enter no label or a label of 1-256 characters without *, comma, backslash, or null characters.");
        }

        var defaults = ReadProxyDefaults();
        var values = source is null
            ? defaults.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal)
            : source.ToDictionary(setting => setting.Key, setting => setting.LoadedValue, StringComparer.Ordinal);
        if (source is not null)
        {
            foreach (var entry in defaults.Where(entry =>
                entry.Key.StartsWith("Warm:Tokenomics:", StringComparison.OrdinalIgnoreCase)
                && !values.Keys.Contains(entry.Key, StringComparer.OrdinalIgnoreCase)))
            {
                values.Add(entry.Key, entry.Value);
            }
        }

        var drafts = new List<AppConfigurationScaffoldSetting>();
        foreach (var entry in values)
        {
            if (TryParsePublishedKey(entry.Key, out var mode, out var section, out var name))
            {
                drafts.Add(new(entry.Key, mode, section, name, label, string.Empty) {
                    DraftValue = entry.Key == "Warm:Sentinel" ? string.Empty : entry.Value,
                    IsNew = true
                });
            }
        }
        if (!drafts.Any(setting => setting.Key == "Warm:Sentinel"))
        {
            drafts.Add(new("Warm:Sentinel", "Warm", "General", "Sentinel", label, string.Empty) { IsNew = true });
        }
        return drafts;
    }

    /// <summary>
    /// Adds the Tokenomics keys <paramref name="labelSettings"/> lack, with proxy defaults. A writable label gets them as
    /// new drafts, so labels that predate Tokenomics gain them through the normal Update flow. A read-only label gets them
    /// as unchanged values: the editor shows the effective defaults and nothing is staged.
    /// </summary>
    public IReadOnlyList<AppConfigurationScaffoldSetting> CreateMissingTokenomicsSettings(
        string? endpoint,
        string label,
        IReadOnlyCollection<AppConfigurationScaffoldSetting> labelSettings)
    {
        var existingKeys = labelSettings
            .Select(setting => setting.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = CreateLabelDraft(label)
            .Where(setting => string.Equals(setting.Section, "Tokenomics", StringComparison.OrdinalIgnoreCase)
                && existingKeys.Add(setting.Key));
        return IsReadOnly(endpoint)
            ? missing
                .Select(setting => new AppConfigurationScaffoldSetting(
                    setting.Key, setting.Mode, setting.Section, setting.Name, setting.Label, setting.DraftValue))
                .ToList()
            : missing.ToList();
    }

    public async Task<IReadOnlyList<AppConfigurationScaffoldSetting>> LoadAsync(
        string endpoint,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<AppConfigurationScaffoldSetting>? settings = null;
        // Dev-only fast path: serve the previously saved snapshot from disk (no auth, no network).
        if (_options.BypassConfig)
        {
            var diskStopwatch = Stopwatch.StartNew();
            if (TryReadDiskCache(endpoint, out var diskSettings))
            {
                LastConnectMs = diskStopwatch.ElapsedMilliseconds;
                LastDownloadMs = 0;
                LastLoadFromDisk = true;
                CachedSettings = diskSettings;
                CachedEndpoint = endpoint;
                CachedLabels = diskSettings
                    .Select(setting => setting.Label)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(label => label, StringComparer.Ordinal)
                    .ToList();
                CachedLabelsEndpoint = endpoint;
                _logger.LogInformation("Loaded {Count} settings from disk cache (BypassConfig)", diskSettings.Count);
                settings = diskSettings;
            }
        }

        if (settings is null)
        {
            LastLoadFromDisk = false;
            var endpointUri = ParseEndpoint(endpoint);
            var client = GetClient(endpointUri);
            settings = await DownloadAsync(endpoint, endpointUri, client, cancellationToken);
            if (!ReadOnlyConfigured)
            {
                await CheckWriteAccessAsync(endpoint, endpointUri, client, cancellationToken);
            }
        }

        // Read-only labels stage nothing, so the cleanup below waits for a writable identity.
        foreach (var setting in settings.Where(setting =>
            !IsReadOnly(endpoint)
            && string.Equals(setting.Label, DefaultLabel, StringComparison.Ordinal)
            && string.Equals(setting.Key, "Warm:Tokenomics:Options", StringComparison.OrdinalIgnoreCase)))
        {
            var options = new TokenomicsSettings();
            if (options.TryParse(setting.LoadedValue) && options.IgnoredFields.Count > 0)
            {
                setting.DraftValue = options.ToString();
                _logger.LogWarning(
                    "Staged Tokenomics options cleanup for label {Label}. Removed fields: {Fields}. Save changes is required to persist the cleanup.",
                    setting.Label,
                    string.Join(", ", options.IgnoredFields));
            }
        }

        return settings;
    }

    public async Task<(IReadOnlyList<AppConfigurationScaffoldSetting> Settings, string PreviousSentinel, string NewSentinel, int UpdatedCount)> UpdateAsync(
        string endpoint,
        string label,
        IReadOnlyCollection<AppConfigurationScaffoldSetting> settings,
        CancellationToken cancellationToken = default,
        bool createLabel = false)
    {
        if (IsReadOnly(endpoint))
        {
            throw new InvalidOperationException($"App Configuration is read-only: {ReadOnlyReason(endpoint)}");
        }

        var endpointUri = ParseEndpoint(endpoint);
        var client = GetClient(endpointUri);
        if (createLabel)
        {
            _logger.LogInformation(
                "Checking App Configuration for existing label {Label} before creating it at {Endpoint}",
                string.IsNullOrEmpty(label) ? "(No label)" : label,
                endpointUri.Host);
            try
            {
                await foreach (var existing in client.GetConfigurationSettingsAsync(new SettingSelector { KeyFilter = "*" }, cancellationToken))
                {
                    if (string.Equals(existing.Label ?? string.Empty, label, StringComparison.Ordinal))
                    {
                        _logger.LogError(
                            "Cannot create App Configuration label {Label}: an existing setting with that label was found at {Endpoint}",
                            string.IsNullOrEmpty(label) ? "(No label)" : label,
                            endpointUri.Host);
                        throw new InvalidOperationException($"Label '{label}' already exists. Reload the label list and choose another name.");
                    }
                }
            }
            catch (Exception exception) when (exception is not InvalidOperationException)
            {
                _logger.LogError(
                    exception,
                    "Failed checking existing App Configuration labels before creating {Label} at {Endpoint}",
                    string.IsNullOrEmpty(label) ? "(No label)" : label,
                    endpointUri.Host);
                throw;
            }

            _logger.LogInformation(
                "No existing App Configuration settings found for label {Label}; creating it at {Endpoint}",
                string.IsNullOrEmpty(label) ? "(No label)" : label,
                endpointUri.Host);
        }
        var changedSettings = settings
            .Where(setting => setting.IsChanged
                && string.Equals(setting.Label, label, StringComparison.Ordinal)
                && !string.Equals(setting.Key, "Warm:Sentinel", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var sentinel = settings.FirstOrDefault(setting =>
            string.Equals(setting.Key, "Warm:Sentinel", StringComparison.OrdinalIgnoreCase)
            && string.Equals(setting.Label, label, StringComparison.Ordinal));

        if (sentinel is null)
        {
            throw new InvalidOperationException($"Warm:Sentinel was not found for label '{label}'.");
        }

        var previousSentinel = sentinel.LoadedValue;
        var nextSentinelValue = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (long.TryParse(previousSentinel, out var currentSentinel))
        {
            nextSentinelValue = Math.Max(nextSentinelValue, currentSentinel + 1);
        }
        var newSentinel = nextSentinelValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var configurationLabel = string.IsNullOrEmpty(label) ? null : label;
        var warmSettingCount = changedSettings.Count(setting =>
            setting.Key.StartsWith("Warm:", StringComparison.OrdinalIgnoreCase));
        var coldSettingCount = changedSettings.Count(setting =>
            setting.Key.StartsWith("Cold:", StringComparison.OrdinalIgnoreCase));

        _logger.LogInformation(
            "App Configuration write plan for label {Label} at {Endpoint}: CreateLabel={CreateLabel}, WarmSettingCount={WarmSettingCount}, ColdSettingCount={ColdSettingCount}",
            string.IsNullOrEmpty(label) ? "(No label)" : label,
            endpointUri.Host,
            createLabel,
            warmSettingCount,
            coldSettingCount);

        foreach (var setting in changedSettings)
        {
            try
            {
                if (setting.IsDeleted)
                {
                    if (!setting.IsNew && !createLabel)
                    {
                        await client.DeleteConfigurationSettingAsync(setting.Key, configurationLabel, cancellationToken: cancellationToken);
                    }
                }
                else if (createLabel)
                {
                    await client.AddConfigurationSettingAsync(setting.Key, setting.DraftValue, configurationLabel, cancellationToken);
                }
                else
                {
                    await client.SetConfigurationSettingAsync(setting.Key, setting.DraftValue, configurationLabel, cancellationToken);
                }
            }
            catch (Exception exception)
            {
                RecordWriteFailure(endpoint, exception);
                _logger.LogError(
                    exception,
                    "Failed writing App Configuration key {Key} for label {Label} at {Endpoint}; CreateLabel={CreateLabel}",
                    setting.Key,
                    string.IsNullOrEmpty(label) ? "(No label)" : label,
                    endpointUri.Host,
                    createLabel);
                throw;
            }
        }

        try
        {
            if (createLabel)
            {
                await client.AddConfigurationSettingAsync("Warm:Sentinel", newSentinel, configurationLabel, cancellationToken);
            }
            else
            {
                await client.SetConfigurationSettingAsync("Warm:Sentinel", newSentinel, configurationLabel, cancellationToken);
            }
        }
        catch (Exception exception)
        {
            RecordWriteFailure(endpoint, exception);
            _logger.LogError(
                exception,
                "Failed writing App Configuration key Warm:Sentinel for label {Label} at {Endpoint}; CreateLabel={CreateLabel}",
                string.IsNullOrEmpty(label) ? "(No label)" : label,
                endpointUri.Host,
                createLabel);
            throw;
        }

        _logger.LogInformation(
            "App Configuration writes completed for label {Label} at {Endpoint}; verifying by reloading settings",
            string.IsNullOrEmpty(label) ? "(No label)" : label,
            endpointUri.Host);
        var downloadedSettings = await DownloadAsync(endpoint, endpointUri, client, cancellationToken);
        foreach (var submittedSetting in changedSettings)
        {
            var downloadedSetting = downloadedSettings.FirstOrDefault(setting =>
                string.Equals(setting.Key, submittedSetting.Key, StringComparison.Ordinal)
                && string.Equals(setting.Label, label, StringComparison.Ordinal));
            if (submittedSetting.IsDeleted
                ? downloadedSetting is not null
                : downloadedSetting is null
                    || !string.Equals(downloadedSetting.LoadedValue, submittedSetting.DraftValue, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Verification failed after re-downloading '{submittedSetting.Key}'.");
            }
        }

        var downloadedSentinel = downloadedSettings.FirstOrDefault(setting =>
            string.Equals(setting.Key, "Warm:Sentinel", StringComparison.OrdinalIgnoreCase)
            && string.Equals(setting.Label, label, StringComparison.Ordinal));
        if (!string.Equals(downloadedSentinel?.LoadedValue, newSentinel, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Verification failed after re-downloading Warm:Sentinel.");
        }

        _logger.LogInformation(
            "App Configuration write verification succeeded for label {Label} at {Endpoint}; ChangedSettingCount={ChangedSettingCount}, TotalDownloadedSettings={TotalDownloadedSettings}",
            string.IsNullOrEmpty(label) ? "(No label)" : label,
            endpointUri.Host,
            changedSettings.Count,
            downloadedSettings.Count);

        return (downloadedSettings, previousSentinel, newSentinel, changedSettings.Count);
    }

    private async Task<IReadOnlyList<AppConfigurationScaffoldSetting>> DownloadAsync(
        string endpoint,
        Uri endpointUri,
        ConfigurationClient client,
        CancellationToken cancellationToken)
    {
        LastLoadFromDisk = false;

        // Single round-trip across all labels — mirrors the proxy's one-call download.
        var selector = new SettingSelector { KeyFilter = "*" };
        var settings = new List<AppConfigurationScaffoldSetting>();
        var labels = new SortedSet<string>(StringComparer.Ordinal);
        var stopwatch = Stopwatch.StartNew();
        long firstItemMs = -1;

        await foreach (var setting in client.GetConfigurationSettingsAsync(selector, cancellationToken))
        {
            if (firstItemMs < 0)
            {
                firstItemMs = stopwatch.ElapsedMilliseconds;
            }

            var label = setting.Label ?? string.Empty;
            labels.Add(label);
            if (!TryParsePublishedKey(setting.Key, out var mode, out var section, out var name))
            {
                continue;
            }

            settings.Add(new AppConfigurationScaffoldSetting(
                setting.Key,
                mode,
                section,
                name,
                label,
                setting.Value ?? string.Empty) { LastModified = setting.LastModified });
        }

        var elapsedMs = stopwatch.ElapsedMilliseconds;
        LastConnectMs = firstItemMs < 0 ? elapsedMs : firstItemMs;
        LastDownloadMs = elapsedMs - LastConnectMs;

        _logger.LogDebug(
            "Loaded {SettingCount} published proxy settings across {LabelCount} labels from {Endpoint} in one call",
            settings.Count,
            labels.Count,
            endpointUri.Host);

        var ordered = settings
            .OrderBy(setting => setting.Section, StringComparer.OrdinalIgnoreCase)
            .ThenBy(setting => setting.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        CachedSettings = ordered;
        CachedEndpoint = endpoint;
        CachedLabels = labels.ToList();
        CachedLabelsEndpoint = endpoint;

        if (_options.BypassConfig)
        {
            TryWriteDiskCache(endpoint, ordered);
        }

        return ordered;
    }

    private sealed record CachedSettingDto(
        string Key,
        string Mode,
        string Section,
        string Name,
        string Label,
        string LoadedValue)
    {
        public DateTimeOffset? LastModified { get; init; }
    }

    private static IReadOnlyDictionary<string, string> ReadProxyDefaults()
    {
        var proxyConfig = new ProxyConfig();
        return ConfigMetadata.GetPublishableDescriptors()
            .ToDictionary(
                descriptor => $"{descriptor.Mode}:{descriptor.Attribute.KeyPath}",
                descriptor => FormatProxyDefault(descriptor.Property.GetValue(proxyConfig)),
                StringComparer.OrdinalIgnoreCase);
    }

    private static string FormatProxyDefault(object? value)
    {
        return value switch
        {
            null => string.Empty,
            string text => text,
            bool boolean => boolean.ToString().ToLowerInvariant(),
            IEnumerable<HeaderValidationRule> rules => ConfigParser.SerializeHeaderValidationRules(rules),
            IDictionary dictionary when dictionary.Count == 0 => string.Empty,
            IEnumerable sequence => string.Join(',', sequence.Cast<object?>().Select(FormatProxyDefault)),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty,
            _ => value.ToString() ?? string.Empty
        };
    }

    private string DiskCachePath(string endpoint)
    {
        var host = Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ? uri.Host : "endpoint";
        var safeHost = string.Concat(host.Select(character =>
            char.IsLetterOrDigit(character) || character is '-' or '.' ? character : '_'));
        return Path.Combine(_environment.ContentRootPath, "data", "appconfig-cache", safeHost + ".json");
    }

    private bool TryReadDiskCache(string endpoint, out List<AppConfigurationScaffoldSetting> settings)
    {
        settings = new List<AppConfigurationScaffoldSetting>();
        try
        {
            var path = DiskCachePath(endpoint);
            if (!File.Exists(path))
            {
                return false;
            }

            var dtos = JsonSerializer.Deserialize<List<CachedSettingDto>>(File.ReadAllText(path));
            if (dtos is null)
            {
                return false;
            }

            settings = dtos
                .Select(dto => TryParsePublishedKey(dto.Key, out var mode, out var section, out var name)
                    ? new AppConfigurationScaffoldSetting(dto.Key, mode, section, name, dto.Label, dto.LoadedValue) { LastModified = dto.LastModified }
                    : new AppConfigurationScaffoldSetting(dto.Key, dto.Mode, dto.Section, dto.Name, dto.Label, dto.LoadedValue) { LastModified = dto.LastModified })
                .OrderBy(setting => setting.Section, StringComparer.OrdinalIgnoreCase)
                .ThenBy(setting => setting.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read App Configuration disk cache; falling back to live load");
            return false;
        }
    }

    private void TryWriteDiskCache(string endpoint, IReadOnlyList<AppConfigurationScaffoldSetting> settings)
    {
        try
        {
            var path = DiskCachePath(endpoint);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var dtos = settings
                .Select(setting => new CachedSettingDto(
                    setting.Key, setting.Mode, setting.Section, setting.Name, setting.Label, setting.LoadedValue) { LastModified = setting.LastModified })
                .ToList();
            File.WriteAllText(path, JsonSerializer.Serialize(dtos, new JsonSerializerOptions { WriteIndented = true }));
            _logger.LogInformation("Saved {Count} settings to disk cache at {Path} (BypassConfig)", settings.Count, path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to write App Configuration disk cache");
        }
    }

    /// <summary>
    /// Checks once per endpoint whether CompanionApp's identity can write, without writing. The check sends a
    /// conditional set (<c>If-Match: *</c>) for a random key that does not exist: the store answers 412 when the
    /// identity may write and 403 when it may not. Other answers leave the result unknown and the check repeats on
    /// the next load.
    /// </summary>
    private async Task CheckWriteAccessAsync(
        string endpoint,
        Uri endpointUri,
        ConfigurationClient client,
        CancellationToken cancellationToken)
    {
        var endpointKey = endpoint.Trim();
        if (_writeAccess.ContainsKey(endpointKey))
        {
            return;
        }

        var probe = ConfigurationModelFactory.ConfigurationSetting(
            WriteCheckKeyPrefix + Guid.NewGuid().ToString("N"),
            string.Empty,
            label: null,
            contentType: null,
            eTag: Azure.ETag.All,
            lastModified: null,
            isReadOnly: null);
        try
        {
            await client.SetConfigurationSettingAsync(probe, onlyIfUnchanged: true, cancellationToken);
            // The store should refuse a conditional set on a missing key; remove the key if it was created anyway.
            _writeAccess[endpointKey] = true;
            _logger.LogWarning("App Configuration write check created {Key} at {Endpoint}; deleting it", probe.Key, endpointUri.Host);
            await client.DeleteConfigurationSettingAsync(probe.Key, label: null, cancellationToken);
        }
        catch (Azure.RequestFailedException exception) when (exception.Status == 412)
        {
            _writeAccess[endpointKey] = true;
            _logger.LogInformation("App Configuration write check at {Endpoint}: writable", endpointUri.Host);
        }
        catch (Azure.RequestFailedException exception) when (exception.Status == 403)
        {
            _writeAccess[endpointKey] = false;
            _logger.LogWarning("App Configuration write check at {Endpoint}: write denied; labels open read-only", endpointUri.Host);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "App Configuration write check at {Endpoint} was inconclusive; editing stays available", endpointUri.Host);
        }
    }

    /// <summary>Records a write the store refused with 403, so the editor turns read-only.</summary>
    private void RecordWriteFailure(string endpoint, Exception exception)
    {
        if (exception is Azure.RequestFailedException { Status: 403 })
        {
            _writeAccess[endpoint.Trim()] = false;
        }
    }

    private static Uri ParseEndpoint(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUri)
            || endpointUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("Enter a valid HTTPS App Configuration endpoint.", nameof(endpoint));
        }

        return endpointUri;
    }

    private ConfigurationClient GetClient(Uri endpointUri)
    {
        if (_cachedClient != null && _cachedEndpoint == endpointUri)
        {
            return _cachedClient;
        }

        var clientOptions = _clientOptions ?? new ConfigurationClientOptions();
        clientOptions.Diagnostics.IsDistributedTracingEnabled = false;
        clientOptions.Diagnostics.IsLoggingEnabled = false;

        var client = new ConfigurationClient(endpointUri, _defaultCredential, clientOptions);
        _cachedClient = client;
        _cachedEndpoint = endpointUri;
        return client;
    }

    private bool TryParsePublishedKey(
        string key,
        out string mode,
        out string section,
        out string name)
    {
        mode = string.Empty;
        section = string.Empty;
        name = string.Empty;

        var separatorIndex = key.IndexOf(':');
        if (separatorIndex <= 0)
        {
            return false;
        }

        mode = key[..separatorIndex];
        if (!string.Equals(mode, "Warm", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(mode, "Cold", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var keyPath = key[(separatorIndex + 1)..];
        if (string.IsNullOrWhiteSpace(keyPath))
        {
            return false;
        }

        var sectionSeparatorIndex = keyPath.IndexOf(':');
        string defaultSection;
        if (sectionSeparatorIndex > 0)
        {
            defaultSection = keyPath[..sectionSeparatorIndex];
            name = keyPath[(sectionSeparatorIndex + 1)..];
        }
        else
        {
            name = keyPath;
            defaultSection = "General";
        }

        // Config-driven guidance overrides the derived section (e.g. "Host*" -> "Hosts").
        section = ResolveSection(keyPath, defaultSection);
        if (string.Equals(defaultSection, "EventHub", StringComparison.OrdinalIgnoreCase)
            && string.Equals(section, "Logging", StringComparison.OrdinalIgnoreCase))
        {
            name = keyPath;
        }
        return true;
    }

    private string ResolveSection(string keyPath, string defaultSection)
    {
        foreach (var rule in _options.AppConfigurationRules)
        {
            if (string.IsNullOrWhiteSpace(rule.Match) || string.IsNullOrWhiteSpace(rule.Section))
            {
                continue;
            }

            if (MatchesPattern(keyPath, rule.Match))
            {
                return rule.Section!;
            }
        }

        return defaultSection;
    }

    private static bool MatchesPattern(string value, string pattern)
    {
        if (pattern == "*")
        {
            return true;
        }

        var startWild = pattern.StartsWith('*');
        var endWild = pattern.EndsWith('*');
        var core = pattern.Trim('*');

        if (startWild && endWild)
        {
            return value.Contains(core, StringComparison.OrdinalIgnoreCase);
        }
        if (endWild)
        {
            return value.StartsWith(core, StringComparison.OrdinalIgnoreCase);
        }
        if (startWild)
        {
            return value.EndsWith(core, StringComparison.OrdinalIgnoreCase);
        }
        return string.Equals(value, core, StringComparison.OrdinalIgnoreCase);
    }
}