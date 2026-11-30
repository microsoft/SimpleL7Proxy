using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.ApplicationInsights.WorkerService;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OS = System;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text;
using System.Threading.Tasks;
using System.Reflection;

using SimpleL7Proxy.Backend;
using SimpleL7Proxy.Backend.Iterators;
using SimpleL7Proxy.Events;

namespace SimpleL7Proxy.Config;

/// <summary>
/// Builds and registers the singleton BackendOptions instance.
/// Handles environment variable collection, App Config merging,
/// backend host discovery, and DI registration.
/// </summary>
public static class ConfigFactory
{
  private static ILogger? _logger;

  /// <summary>
  /// Collects all OS env vars and seeds the Hostname identity fallback chain:
  /// explicit Hostname > ReplicaID > CONTAINER_APP_REPLICA_NAME > HOSTNAME > MachineName.
  /// </summary>
  public static Dictionary<string, string> EffectiveEnvironment()
  {
    var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (DictionaryEntry de in Environment.GetEnvironmentVariables())
    {
      if (de.Key?.ToString() is string key)
        env[key] = de.Value?.ToString() ?? string.Empty;
    }

    if (!env.ContainsKey("Hostname"))
    {
      env["Hostname"] =
          env.GetValueOrDefault("ReplicaID")
          ?? Environment.GetEnvironmentVariable("CONTAINER_APP_REPLICA_NAME")
          ?? Environment.GetEnvironmentVariable("HOSTNAME")
          ?? Environment.MachineName;
    }

    return env;
  }

  /// <summary>
  /// Builds and returns two BackendOptions instances:
  /// <list type="bullet">
  ///   <item><c>baseOptions</c> — env vars only (pristine defaults snapshot, never mutated after startup).</item>
  ///   <item><c>envOptions</c> — env vars + App Config warm/cold overrides merged on top (warm wins on collision). This is the live singleton.</item>
  /// </list>
  /// </summary>
  public static async Task<(ProxyConfig baseOptions, ProxyConfig envOptions)> CreateOptions(AppConfigService appConfigBootstrap)
  {
    var baseOptions = ConfigParser.ApplyEnv(EffectiveEnvironment(), new ProxyConfig());

    var (warmSettings, coldSettings) = await appConfigBootstrap.GetSettingsAsync().ConfigureAwait(false);

    ProxyConfig envOptions;

    if (warmSettings == null && coldSettings == null)
    {
      envOptions = baseOptions.DeepClone();
    }
    else
    {
      var incoming = new Dictionary<string, string>(coldSettings ?? new Dictionary<string, string>());
      if (warmSettings != null)
        foreach (var kvp in warmSettings) incoming[kvp.Key] = kvp.Value;

      envOptions = ConfigParser.ApplyEnv(incoming, baseOptions);
    }

    ConfigParser.ConfigureHttpClient(envOptions);

    return (baseOptions, envOptions);
  }

  /// <summary>
  /// Applies a warm-refresh: detects changes, updates the live options, re-registers
  /// backends, derives dependent settings, and notifies subscribers.
  /// Called by AppConfigBootstrap when the sentinel value changes.
  /// </summary>
  public static async Task ApplyRefresh(
      ProxyConfig liveOptions,
      ProxyConfig defaultOptions,
      Dictionary<string, string> warm,
      ConfigChangeNotifier? notifier,
      IHostHealthCollection? hostCollection,
      ILogger logger,
      CancellationToken ct)
  {
    var (changes, parsedValues, hostChanges) = DetectWarmChanges(liveOptions, warm, logger);
    var rebuildRoutes = hostChanges.Count > 0 || hostCollection?.Current.HasCallerBindings == true;
    if (changes.Count == 0 && !rebuildRoutes)
      return;

    var fields = ConfigMetadata.GetFieldsByConfigName();
    var ds = new Dictionary<string, string>(1);

    foreach (var kvp in parsedValues)
    {
      var field = fields[kvp.Key];
      var before = field.GetValue(liveOptions); // TODO: remove debug
      ds.Clear();
      ds[kvp.Key] = kvp.Value?.ToString() ?? "";
      liveOptions.ApplyFieldFromEnv(ds, kvp.Key, field.Name);
      var after = field.GetValue(liveOptions); // TODO: remove debug
                                               // Console.WriteLine($"[WARM] Applied {kvp.Key} ({field.Name}): '{before}' -> '{after}'"); // TODO: remove debug
    }

    // Collect changed PropertyInfos for derived-settings recalculation.
    var changedProps = new List<System.Reflection.PropertyInfo>(changes.Count);
    foreach (var change in changes)
    {
      if (fields.TryGetValue(change.PropertyName, out var prop))
        changedProps.Add(prop);
    }
    // Console.WriteLine($"[WARM] {changedProps.Count} derived-settings prop(s) to recalculate"); // TODO: remove debug
    if (changedProps.Count > 0)
      ConfigParser.ApplyDerivedSettings(liveOptions, [.. changedProps]);

    if (rebuildRoutes)
    {
      // Console.WriteLine($"[WARM] {hostChanges.Count} host change(s) detected, re-registering backends"); // TODO: remove debug
      RegisterBackends(liveOptions, null, hostChanges, hostCollection);
    }

    if (changes.Count > 0)
    {
      // Console.WriteLine($"[WARM] Notifying {changes.Count} change(s): {string.Join(", ", changes.Select(c => c.PropertyName))}"); // TODO: remove debug
      logger.LogInformation("[BOOTSTRAP] Applied {Count} warm change(s): {Names}",
          changes.Count, string.Join(", ", changes.Select(c => c.PropertyName)));
      if (notifier != null)
        await notifier.NotifyAsync(changes, liveOptions, ct);
    }
  }

  /// <summary>
  /// Single-pass warm-refresh: detects changes, applies them to liveOptions, derives
  /// dependent settings, re-registers backends, and notifies subscribers — all without
  /// throwaway ProxyConfig allocations or double-parsing.
  /// Parallel replacement for ApplyRefresh + DetectWarmChanges for comparison.
  /// </summary>
  public static async Task ApplyRefreshV2(
      ProxyConfig liveOptions,
      ProxyConfig defaultOptions,
      Dictionary<string, string> warm,
      ConfigChangeNotifier? notifier,
      IHostHealthCollection? hostCollection,
      ILogger logger,
      CancellationToken ct)
  {
    var changeList = new List<ConfigChange>();
    var changedProps = new List<PropertyInfo>();
    var hostChanges = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var env = new Dictionary<string, string>(1, StringComparer.OrdinalIgnoreCase);

    foreach (var kvp in warm)
    {
      var (key, rawValue) = (kvp.Key, kvp.Value);
      if (string.IsNullOrEmpty(rawValue)) continue;

      // Host keys are handled separately via RegisterBackends.
      if (key.StartsWith("Host", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("Path_", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("Path-", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("Probe", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("IP", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("Api_Key", StringComparison.OrdinalIgnoreCase))
      {
        hostChanges[key] = rawValue;
        continue;
      }

      // Resolve the warm descriptor (try key-path first, then config name).
      if (!ConfigMetadata.WarmDescriptorsByKeyPath.TryGetValue(key, out var descriptor)
          && !ConfigMetadata.WarmDescriptorsByConfigName.TryGetValue(key, out descriptor))
        continue;

      var configName = descriptor.ConfigName;
      if (!ConfigMetadata.TryGetFieldByConfigName(configName, out var field) || field == null)
        continue;

      // Capture the current live value before applying.
      var currentValue = field.GetValue(liveOptions);

      // Parse the raw value by applying directly to liveOptions (single parse).
      env.Clear();
      env[configName] = rawValue;
      liveOptions.ApplyFieldFromEnv(env, configName, field.Name);
      var newValue = field.GetValue(liveOptions);

      // If unchanged, skip.
      if (DeepEquals(currentValue, newValue)) continue;

      Console.WriteLine($"[WARM-V2] Applied {configName} ({field.Name}): '{MaskSensitive(descriptor.Attribute, currentValue?.ToString() ?? "")}' -> '{MaskSensitive(descriptor.Attribute, newValue?.ToString() ?? "")}'");

      changedProps.Add(field);
      changeList.Add(new ConfigChange
      {
        PropertyName = configName,
        KeyPath = descriptor.Attribute.KeyPath,
        RawOldValue = currentValue,
        RawNewValue = newValue
      });
    }

    // The sentinel download is a complete warm snapshot. Removing its last protected
    // route/host is a revocation too, even when there are no host keys left to parse.
    var rebuildRoutes = hostChanges.Count > 0 || hostCollection?.Current.HasCallerBindings == true;
    if (changeList.Count == 0 && !rebuildRoutes)
      return;

    // Recalculate derived settings for any changed properties.
    if (changedProps.Count > 0)
      ConfigParser.ApplyDerivedSettings(liveOptions, [.. changedProps]);

    // Re-register backends if host keys changed.
    if (rebuildRoutes)
      RegisterBackends(liveOptions, null, hostChanges, hostCollection);

    // Notify subscribers.
    if (changeList.Count > 0)
    {
      logger.LogInformation("[BOOTSTRAP] Applied {Count} warm change(s): {Names}",
          changeList.Count, string.Join(", ", changeList.Select(c => c.PropertyName)));
      if (notifier != null)
        await notifier.NotifyAsync(changeList, liveOptions, ct);
    }
  }

  /// <summary>
  /// Diffs bare-keyed warm settings against live options. Does not mutate liveOptions.
  /// Host keys (Host*, Probe*, IP*) are returned separately in HostChanges.
  /// </summary>
  private static (List<ConfigChange> Changes, Dictionary<string, object?> ParsedValues, Dictionary<string, string> HostChanges) DetectWarmChanges(
      ProxyConfig liveOptions,
      Dictionary<string, string> warmSettings,
      ILogger? logger = null)
  {
    var changeList = new List<ConfigChange>();
    var updates = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
    var hostChanges = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var defaultTarget = new ProxyConfig();
    var env = new Dictionary<string, string>(1, StringComparer.OrdinalIgnoreCase);

    foreach (var kvp in warmSettings)
    {
      var rawValue = kvp.Value;
      if (string.IsNullOrEmpty(rawValue)) continue;

      var key = kvp.Key;
      if (key.StartsWith("Host", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("Path_", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("Path-", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("Probe", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("IP", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("Api_Key", StringComparison.OrdinalIgnoreCase))
      {
        hostChanges[key] = rawValue;
        continue;
      }

      if (!ConfigMetadata.WarmDescriptorsByKeyPath.TryGetValue(key, out var descriptor)
          && !ConfigMetadata.WarmDescriptorsByConfigName.TryGetValue(key, out descriptor))
        continue;

      var configName = descriptor.ConfigName;
      if (!ConfigMetadata.TryGetFieldByConfigName(configName, out var field) || field == null)
        continue;

      var currentValue = field.GetValue(liveOptions);

      // Parse the raw value via ApplyFieldFromEnv on a throwaway target.
      env.Clear();
      env[configName] = rawValue;

      defaultTarget.ApplyFieldFromEnv(env, configName, field.Name);
      var newValue = field.GetValue(defaultTarget);

      if (DeepEquals(currentValue, newValue)) continue;

      updates[configName] = newValue;
      changeList.Add(new ConfigChange
      {
        PropertyName = configName,
        KeyPath = descriptor.Attribute.KeyPath,
        RawOldValue = currentValue,
        RawNewValue = newValue
      });
    }

    return (changeList, updates, hostChanges);
  }

  /// <summary>Deep-compares two values, handling List, array, and Dictionary types.</summary>
  private static bool DeepEquals(object? a, object? b)
  {
    if (ReferenceEquals(a, b)) return true;
    if (a is null || b is null) return false;
    if (a.GetType() != b.GetType()) return false;

    return (a, b) switch
    {
      (int[] la, int[] lb) => la.SequenceEqual(lb),
      (IList<HeaderValidationRule> la, IList<HeaderValidationRule> lb) =>
          la.Count == lb.Count && la.Zip(lb).All(pair =>
              string.Equals(pair.First.HeaderName, pair.Second.HeaderName, StringComparison.Ordinal)
              && pair.First.MatchType == pair.Second.MatchType
              && pair.First.AllowedValues.SequenceEqual(pair.Second.AllowedValues, StringComparer.Ordinal)
              && string.Equals(pair.First.AllowedValuesHeader, pair.Second.AllowedValuesHeader, StringComparison.Ordinal)),
      (IList<string> la, IList<string> lb) => la.SequenceEqual(lb),
      (IList<int> la, IList<int> lb) => la.SequenceEqual(lb),
      (IDictionary<string, string> da, IDictionary<string, string> db) =>
          da.Count == db.Count && da.All(kvp => db.TryGetValue(kvp.Key, out var v) && v == kvp.Value),
      (IDictionary<int, int> da, IDictionary<int, int> db) =>
          da.Count == db.Count && da.All(kvp => db.TryGetValue(kvp.Key, out var v) && v == kvp.Value),
      _ => Equals(a, b)
    };
  }

  /// <summary>
  /// Emits a telemetry event with all resolved config values,
  /// masking options marked as sensitive.
  /// </summary>
  public static void OutputEnvVars(ProxyConfig backendOptions)
  {

    ProxyEvent pe = new()
    {
      Type = EventType.CustomEvent,
      ["Message"] = "Configuration loaded",
    };

    var warm = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var cold = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var hidden = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    foreach (var prop in typeof(ProxyConfig).GetProperties(BindingFlags.Public | BindingFlags.Instance))
    {
      var attr = prop.GetCustomAttribute<ConfigOptionAttribute>();
      if (attr == null) continue;

      var rawValue = prop.GetValue(backendOptions);
      var value = FormatValue(rawValue);
      var display = MaskSensitive(attr, value);

      var bucket = attr.Mode switch
      {
        ConfigMode.Warm => warm,
        ConfigMode.Cold => cold,
        _ => hidden
      };
      bucket[$"{attr.Mode}:{attr.KeyPath}"] = display;
      pe[attr.KeyPath] = display;
    }

    pe.SendEvent();

    var all = warm.Concat(cold).Concat(hidden).ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
    string json = System.Text.Json.JsonSerializer.Serialize(all, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });

    static string FormatValue(object? rawValue)
    {
      if (rawValue == null) return "";
      return rawValue switch
      {
        string s => s,
        int[] arr => string.Join(", ", arr),
        IEnumerable<HeaderValidationRule> rules => ConfigParser.SerializeHeaderValidationRules(rules),
        IEnumerable<string> list => string.Join(", ", list),
        IEnumerable<int> list => string.Join(", ", list),
        IDictionary<string, string> dict => string.Join(", ", dict.Select(kvp => $"{kvp.Key}={kvp.Value}")),
        IDictionary<int, int> dict => string.Join(", ", dict.Select(kvp => $"{kvp.Key}:{kvp.Value}")),
        _ => rawValue.ToString() ?? ""
      };
    }
  }

  private static string MaskSensitive(ConfigOptionAttribute option, string value)
  {
    if (!option.Sensitive || string.IsNullOrEmpty(value)) return value;

    return value.Length <= 4 ? "****" : $"{value[..2]}***{value[^2..]}";
  }

  /// <summary>
  /// Registers BackendOptions as a singleton for IOptions, IOptionsMonitor, and direct injection.
  /// All resolve to the same instance so in-place warm-refresh is visible everywhere.
  /// </summary>
  public static IServiceCollection RegisterBackendOptions(this IServiceCollection services, ILogger logger, ProxyConfig backendOptions)
  {
    _logger = logger;

    var wrapper = new OptionsWrapper<ProxyConfig>(backendOptions);
    services.AddSingleton(backendOptions);
    services.AddSingleton<IOptions<ProxyConfig>>(wrapper);
    services.AddSingleton<IOptionsMonitor<ProxyConfig>>(new SingletonOptionsMonitor<ProxyConfig>(backendOptions));

    return services;
  }

  /// <summary>IOptionsMonitor that always returns the same singleton. No change notifications.</summary>
  private sealed class SingletonOptionsMonitor<T>(T instance) : IOptionsMonitor<T>
  {
    public T CurrentValue => instance;
    public T Get(string? name) => instance;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
  }

  private static int ReadEnvironmentVariableOrDefault(Dictionary<string, string> env, string variableName, int defaultValue)
  {
    int value = _ReadEnvironmentVariableOrDefault(env, variableName, defaultValue);
    return value;
  }

  private static bool ReadEnvironmentVariableOrDefault(Dictionary<string, string> env, string variableName, bool defaultValue)
  {
    bool value = _ReadEnvironmentVariableOrDefault(env, variableName, defaultValue);
    return value;
  }

  private static readonly System.Data.DataTable s_mathTable = new();

  /// <summary>Tries to evaluate a simple arithmetic expression (e.g. "60*10").</summary>
  private static bool TryEvaluateMathExpression(string expression, out double result)
  {
    result = 0;
    if (string.IsNullOrWhiteSpace(expression)) return false;
    try
    {
      var computed = s_mathTable.Compute(expression, null);
      result = Convert.ToDouble(computed);
      return true;
    }
    catch { return false; }
  }

  /// <summary>Reads an int from the env dict, falling back to math expression eval then default.</summary>
  private static int _ReadEnvironmentVariableOrDefault(Dictionary<string, string> env, string variableName, int defaultValue)
  {
    var envValue = env.GetValueOrDefault(variableName);
    if (envValue?.Trim() == ConfigMetadata.DefaultPlaceholder) envValue = null;
    if (!int.TryParse(envValue, out var value))
    {
      if (TryEvaluateMathExpression(envValue!, out var mathResult))
        return (int)mathResult;
      return defaultValue;
    }
    return value;
  }

  /// <summary>Reads a bool from the env dict, falling back to default.</summary>
  private static bool _ReadEnvironmentVariableOrDefault(Dictionary<string, string> env, string variableName, bool defaultValue)
  {
    var envValue = env.GetValueOrDefault(variableName);
    if (string.IsNullOrEmpty(envValue) || envValue.Trim() == ConfigMetadata.DefaultPlaceholder)
    {
      _logger?.LogWarning($"Using default: {variableName}: {defaultValue}");
      return defaultValue;
    }
    return envValue.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
  }

  /// <summary>
  /// Rebuilds the backend host list from Host1..N, Probe_path1..N, IP1..N keys.
  /// Resolution priority: appConfigSettings → fallbackConfig (Warm/Cold/bare) → env var.
  /// Optionally appends to /etc/hosts for Linux container deployments.
  /// </summary>
  public static void RegisterBackends(
    ProxyConfig backendOptions,
    IConfiguration? fallbackConfig = null,
    Dictionary<string, string>? appConfigSettings = null,
    IHostHealthCollection? hostCollection = null)
  {
    // Resolve a key using cascading priority:
    //   1. appConfigSettings dict (e.g. warm snapshot)
    //   2. IConfiguration Warm: prefix
    //   3. IConfiguration Cold: prefix
    //   4. IConfiguration bare key
    //   5. OS environment variable
    string? ReadWithFallback(string key)
    {
      var configured =
          (appConfigSettings != null && appConfigSettings.TryGetValue(key, out var cfgVal) ? cfgVal : null)
          ?? fallbackConfig?[$"Warm:{key}"]
          ?? fallbackConfig?[$"Cold:{key}"]
          ?? fallbackConfig?[key];

      return !string.IsNullOrWhiteSpace(configured)
          ? configured.Trim()
          : Environment.GetEnvironmentVariable(key)?.Trim();
    }

    var hostsFileContent = new StringBuilder();
    var hostConfigs = new List<HostConfig>();
    var hasInvalidHost = false;

    var namedHostKeys = CollectNamedHostKeys(appConfigSettings, fallbackConfig);
    var namedPathKeys = CollectNamedPathKeys(appConfigSettings, fallbackConfig);

    foreach (var entry in ReadHostEntries(ReadWithFallback, namedHostKeys))
    {
      try
      {
        var hostname = entry.Hostname;
        if (!string.IsNullOrWhiteSpace(entry.ApiKey))
        {
          hostname += $";api-key={entry.ApiKey}";
        }

        var hostConfig = new HostConfig(hostname, entry.ProbePath, entry.Ip, entry.HostKey);//, backendOptions.OAuthAudience);
        hostConfigs.Add(hostConfig);
        hostsFileContent.AppendLine($"{entry.Ip} {hostConfig.Host}");
      }
      catch (HostConfigDisabledException e)
      {
        _logger?.LogInformation(e, "Skipping disabled backend host {HostKey}: {Host}", entry.HostKey, e.Host);
      }
      catch (Exception e) when (e is UriFormatException or ArgumentException)
      {
        _logger?.LogError(e, "{msg}: Could not add {HostKey} with {Hostname}", e.Message, entry.HostKey, entry.Hostname);
        hasInvalidHost = true;
      }
    }

    if (hasInvalidHost)
    {
      _logger?.LogError("[CONFIGS] Backend configuration rejected; retaining the last known-good snapshot");
      return;
    }

    var routeDefinitions = new List<PathRouteDefinition>();
    foreach (var pathKey in namedPathKeys)
    {
      var routeValue = ReadWithFallback(pathKey);
      if (string.IsNullOrWhiteSpace(routeValue)) continue;

      try
      {
        routeDefinitions.Add(ParsePathRoute(pathKey, routeValue));
      }
      catch (UriFormatException e)
      {
        _logger?.LogError(e, "{Message}: Could not add {PathKey} with {RouteValue}", e.Message, pathKey, routeValue);
        return;
      }
    }

    try
    {
      hostCollection?.ReplaceConfiguration(hostConfigs, routeDefinitions);
      AppendHostsFileIfEnabled(
          ReadWithFallback("APPENDHOSTSFILE") ?? ReadWithFallback("AppendHostsFile"),
          hostsFileContent);
    }
    catch (Exception e) when (e is InvalidOperationException or UriFormatException or ArgumentException)
    {
      _logger?.LogError(e, "[CONFIGS] Backend configuration rejected; retaining the last known-good snapshot");
    }
  }

  private record ParsedHostEntry(string HostKey, string Hostname, string? ProbePath, string? Ip, string? ApiKey);

  private static readonly string[] s_hostApiKeySuffixes = ["-api-key", "_api_key", "-api_key", "_api-key"];

  /// <summary>
  /// Yields backend host entries: first the numeric Host1..N series (stopping at the first
  /// gap), then any named Host-&lt;name&gt;/Host_&lt;name&gt; entries discovered in configuration.
  /// For a named host, the paired keys mirror the suffix: e.g. Host-eastus pairs with
  /// IP-eastus, Probe_path-eastus, and Host-eastus-api-key.
  /// </summary>
  private static IEnumerable<ParsedHostEntry> ReadHostEntries(
      Func<string, string?> readWithFallback,
      IEnumerable<string> namedHostKeys)
  {
    for (int i = 1; ; i++)
    {
      var hostname = readWithFallback($"Host{i}");
      if (string.IsNullOrEmpty(hostname)) break;

      var apiKey = readWithFallback($"Host{i}-api-key") ?? readWithFallback($"Host{i}-api_key") ?? readWithFallback($"Host{i}_api_key");

      yield return new ParsedHostEntry(
          $"Host{i}",
          hostname,
          readWithFallback($"Probe_path{i}"),
          readWithFallback($"IP{i}"),
          apiKey
      );
    }

    foreach (var hostKey in namedHostKeys)
    {
      var hostname = readWithFallback(hostKey);
      if (string.IsNullOrEmpty(hostname)) continue;

      // Suffix after "Host", including the separator (e.g. "-eastus"). Paired IP/Probe_path
      // keys reuse the same suffix so naming stays consistent with the numeric series.
      var suffix = hostKey["Host".Length..];

      var apiKey = readWithFallback($"{hostKey}-api-key")
          ?? readWithFallback($"{hostKey}-api_key")
          ?? readWithFallback($"{hostKey}_api_key");

      yield return new ParsedHostEntry(
          hostKey,
          hostname,
          readWithFallback($"Probe_path{suffix}"),
          readWithFallback($"IP{suffix}"),
          apiKey
      );
    }
  }

  /// <summary>
  /// Discovers named backend host root keys (Host-&lt;name&gt; / Host_&lt;name&gt;) across all
  /// configuration sources: the App Configuration snapshot, the fallback IConfiguration
  /// (Warm:/Cold: prefixes stripped), and OS environment variables. API-key variants and
  /// the numeric Host1..N series are excluded; results are de-duplicated case-insensitively.
  /// </summary>
  private static List<string> CollectNamedHostKeys(
      Dictionary<string, string>? appConfigSettings,
      IConfiguration? fallbackConfig)
  {
    var roots = new List<string>();
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    foreach (var rawKey in EnumerateConfigKeys(appConfigSettings, fallbackConfig))
    {
      var key = StripWarmColdPrefix(rawKey);
      if (IsNamedHostRoot(key) && seen.Add(key))
      {
        roots.Add(key);
      }
    }

    return roots;
  }

  private static List<string> CollectNamedPathKeys(
      Dictionary<string, string>? appConfigSettings,
      IConfiguration? fallbackConfig)
  {
    var roots = new List<string>();
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    foreach (var rawKey in EnumerateConfigKeys(appConfigSettings, fallbackConfig))
    {
      var key = StripWarmColdPrefix(rawKey);
      if (IsNamedPathRoot(key) && seen.Add(key))
        roots.Add(key);
    }

    return roots;
  }

  private static PathRouteDefinition ParsePathRoute(string pathKey, string routeValue)
  {
    var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var part in routeValue.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
      var splitIndex = part.IndexOf('=');
      if (splitIndex <= 0 || splitIndex >= part.Length - 1)
        throw new UriFormatException($"Invalid path route configuration part: {part}");
      var key = part[..splitIndex].Trim();
      if (key.Equals("callers", StringComparison.OrdinalIgnoreCase) && values.ContainsKey(key))
        throw new UriFormatException("Duplicate callers setting.");
      values[key] = part[(splitIndex + 1)..].Trim();
    }

    foreach (var key in values.Keys)
    {
      if (!key.Equals("prefix", StringComparison.OrdinalIgnoreCase) &&
          !key.Equals("callers", StringComparison.OrdinalIgnoreCase) &&
          !key.Equals("hosts", StringComparison.OrdinalIgnoreCase) &&
          !key.Equals("stripprefix", StringComparison.OrdinalIgnoreCase) &&
          !key.Equals("strippathprefix", StringComparison.OrdinalIgnoreCase) &&
          !key.Equals("iterationmode", StringComparison.OrdinalIgnoreCase) &&
          !key.Equals("maxattempts", StringComparison.OrdinalIgnoreCase))
      {
        throw new UriFormatException($"Invalid path route configuration key: {key}");
      }
    }

    if (!values.TryGetValue("prefix", out var prefix))
      throw new UriFormatException($"Path route '{pathKey}' requires prefix.");
    if (!values.TryGetValue("hosts", out var hostsValue))
      throw new UriFormatException($"Path route '{pathKey}' requires hosts.");

    var stripPrefixValue = values.GetValueOrDefault("stripprefix")
        ?? values.GetValueOrDefault("strippathprefix");
    var stripPrefix = true;
    if (stripPrefixValue != null && !bool.TryParse(stripPrefixValue, out stripPrefix))
      throw new UriFormatException($"Invalid stripprefix value: {stripPrefixValue}");

    IterationModeEnum? iterationMode = null;
    if (values.TryGetValue("iterationmode", out var iterationModeValue))
    {
      if (!Enum.TryParse(iterationModeValue, true, out IterationModeEnum parsedIterationMode) ||
          parsedIterationMode is not IterationModeEnum.SinglePass and not IterationModeEnum.MultiPass)
        throw new UriFormatException($"Invalid iterationmode value: {iterationModeValue}");
      iterationMode = parsedIterationMode;
    }

    int? maxAttempts = null;
    if (values.TryGetValue("maxattempts", out var maxAttemptsValue))
    {
      if (!int.TryParse(maxAttemptsValue, out var parsedMaxAttempts) || parsedMaxAttempts < 1)
        throw new UriFormatException($"Invalid maxattempts value: {maxAttemptsValue}");
      maxAttempts = parsedMaxAttempts;
    }

    var hostKeys = hostsValue.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    return new PathRouteDefinition(pathKey, prefix, hostKeys, stripPrefix, maxAttempts, iterationMode,
        values.GetValueOrDefault("callers"));
  }

  private static IEnumerable<string> EnumerateConfigKeys(
      Dictionary<string, string>? appConfigSettings,
      IConfiguration? fallbackConfig)
  {
    if (appConfigSettings != null)
    {
      foreach (var key in appConfigSettings.Keys)
      {
        yield return key;
      }
    }

    if (fallbackConfig != null)
    {
      foreach (var pair in fallbackConfig.AsEnumerable())
      {
        if (pair.Key != null)
        {
          yield return pair.Key;
        }
      }
    }

    foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
    {
      if (entry.Key is string key)
      {
        yield return key;
      }
    }
  }

  private static string StripWarmColdPrefix(string key)
  {
    if (key.StartsWith("Warm:", StringComparison.OrdinalIgnoreCase))
    {
      return key["Warm:".Length..];
    }
    if (key.StartsWith("Cold:", StringComparison.OrdinalIgnoreCase))
    {
      return key["Cold:".Length..];
    }
    return key;
  }

  /// <summary>
  /// True when <paramref name="key"/> names a named host root: "Host" followed by a
  /// '-'/'_' separator and at least one more character, and not an api-key variant.
  /// This deliberately excludes "HostN" (numeric) and the unrelated "Hostname" setting.
  /// </summary>
  private static bool IsNamedHostRoot(string key)
  {
    if (key.Length < 6 || !key.StartsWith("Host", StringComparison.OrdinalIgnoreCase))
    {
      return false;
    }

    var separator = key["Host".Length];
    if (separator != '-' && separator != '_')
    {
      return false;
    }

    foreach (var apiKeySuffix in s_hostApiKeySuffixes)
    {
      if (key.EndsWith(apiKeySuffix, StringComparison.OrdinalIgnoreCase))
      {
        return false;
      }
    }

    return true;
  }

  private static bool IsNamedPathRoot(string key)
  {
    if (key.Length < 6 || !key.StartsWith("Path", StringComparison.OrdinalIgnoreCase))
      return false;

    var separator = key["Path".Length];
    return (separator == '-' || separator == '_') && key.Length > "Path".Length + 1;
  }

  /// <summary>Appends host/IP pairs to /etc/hosts when APPENDHOSTSFILE=true.</summary>
  private static void AppendHostsFileIfEnabled(string? flag, StringBuilder hostsContent)
  {
    if (flag?.Equals("true", StringComparison.OrdinalIgnoreCase) != true) return;

    _logger?.LogInformation("Appending {HostEntries} to /etc/hosts", hostsContent);
    using StreamWriter sw = File.AppendText("/etc/hosts");
    sw.WriteLine(hostsContent.ToString());
  }
}
