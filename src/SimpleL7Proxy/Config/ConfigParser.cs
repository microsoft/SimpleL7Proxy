using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using SimpleL7Proxy.Backend.Iterators;
using SimpleL7Proxy.Events;
using System.Reflection;

using SimpleL7Proxy.Extensions;
using SimpleL7Proxy.Plugin;

namespace SimpleL7Proxy.Config;

public static class ConfigParser
{
    private static readonly ProxyConfig s_defaults = new();
    private static readonly System.Data.DataTable s_mathTable = new();
    private static readonly JsonSerializerOptions s_headerValidationJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static readonly (string envVar, string property)[] SimpleFields =
    [
        ("AuthProviders", "AuthProviderClass"),
        ("AsyncBlobWorkerCount", "AsyncBlobWorkerCount"),
        ("AsyncBlobMaxQueue", "AsyncBlobMaxQueue"),
        ("AsyncStreamingBufferSizeBytes", "AsyncStreamingBufferSizeBytes"),
        ("AsyncClassNames", "AsyncClassNames"),
        ("AsyncClientConfigFieldName", "AsyncClientConfigFieldName"),
        ("AsyncClientRequestHeader", "AsyncClientRequestHeader"),
        ("AsyncModeEnabled", "AsyncModeEnabled"),
        ("AsyncTimeout", "AsyncTimeout"),
        ("AsyncTriggerTimeout", "AsyncTriggerTimeout"),
        ("AsyncTTLSecs", "AsyncTTLSecs"),
        ("RequestAPIBaseUri", "RequestAPIBaseUri"),
        ("CBErrorThreshold", "CircuitBreakerErrorThreshold"),
        ("CBTimeslice", "CircuitBreakerTimeslice"),
        ("DefaultPriority", "DefaultPriority"),
        ("DefaultTTLSecs", "DefaultTTLSecs"),
        ("DependancyHeaders", "DependancyHeaders"),
        ("DisallowedHeaders", "DisallowedHeaders"),
        ("EnvPluginClass", "EnvPluginClass"),
        ("HealthProbeSidecar", "HealthProbeSidecar"),
        ("ListenerHost", "ListenerHost"),
        ("LoadBalanceMode", "LoadBalanceMode"),
        ("LogAllRequestHeaders", "LogAllRequestHeaders"),
        ("LogAllRequestHeadersExcept", "LogAllRequestHeadersExcept"),
        ("LogAllResponseHeaders", "LogAllResponseHeaders"),
        ("LogAllResponseHeadersExcept", "LogAllResponseHeadersExcept"),
        ("LogHeaders", "LogHeaders"),
        ("LogToAI", "LogToAI"),
        ("LogToConsole", "LogToConsole"),
        ("LogToEvents", "LogToEvents"),
        ("LookupHeaderName", "UserIDFieldName"),  // older field name, kept for backward compatibility
        ("MaxAttempts", "MaxAttempts"),
        ("MaxQueueLength", "MaxQueueLength"),
        // ("OAuthAudience", "OAuthAudience"),
        ("PollInterval", "PollInterval"),
        ("PollTimeout", "PollTimeout"),
        ("Port", "Port"),
        ("PriorityKeyHeader", "PriorityKeyHeader"),
        ("PriorityKeys", "PriorityKeys"),
        ("PriorityValues", "PriorityValues"),
        ("RequiredHeaders", "RequiredHeaders"),
        ("RequestPreprocessorPlugins", "RequestPreprocessorPlugins"),
        // ("ResetPolicyCounterOnRequeue", "ResetPolicyCounterOnRequeue"),
        ("SharedIteratorCleanupIntervalSeconds", "SharedIteratorCleanupIntervalSeconds"),
        ("SharedIteratorTTLSeconds", "SharedIteratorTTLSeconds"),
        ("StorageDbContainerName", "StorageDbContainerName"),
        ("StripRequestHeaders", "StripRequestHeaders"),
        ("StripResponseHeaders", "StripResponseHeaders"),
        ("SuccessRate", "SuccessRate"),
        ("SuspendedUserConfigUrl", "SuspendedUserConfigUrl"),
        ("TERMINATION_GRACE_PERIOD_SECONDS", "TerminationGracePeriodSeconds"),
        ("Timeout", "Timeout"),
        ("TimeoutHeader", "TimeoutHeader"),
        ("TTLHeader", "TTLHeader"),
        ("TokenomicsEnable", "TokenomicsEnable"),
        ("TokenomicsOptions", "TokenomicsOptions"),
        ("TokenomicsMetricsServer", "TokenomicsMetricsServer"),
        ("AdmissionPolicy", "AdmissionPolicy"),
        ("AdmissionMode", "AdmissionMode"),
        ("AdmissionLedger", "AdmissionLedger"),
        ("AdmissionAllowEphemeralLedger", "AdmissionAllowEphemeralLedger"),
        ("AdmissionMaxBodyBytes", "AdmissionMaxBodyBytes"),
        ("AdmissionBodyReadTimeoutMs", "AdmissionBodyReadTimeoutMs"),
        ("UniqueUserHeaders", "UniqueUserHeaders"),
        // ("UseOAuth", "UseOAuth"),
        ("UseOAuthGov", "UseOAuthGov"),
        ("UseProfiles", "UseProfiles"),
        ("UserConfigRefreshIntervalSecs", "UserConfigRefreshIntervalSecs"),
        ("UserConfigRequired", "UserConfigRequired"),
        ("UserConfigUrl", "UserConfigUrl"),
        ("UserIDFieldName", "UserIDFieldName"),   // newer field name
        ("UserPriorityThreshold", "UserPriorityThreshold"),
        ("UserProfileHeader", "UserProfileHeader"),
        ("UserSoftDeleteTTLMinutes", "UserSoftDeleteTTLMinutes"),
        ("UseSharedIterators", "UseSharedIterators"),
        ("ValidateAuthAppFieldName", "ValidateAuthAppFieldName"),
        ("DebugCallerAppIds", "DebugCallerAppIds"),
        ("ValidateAuthAppID", "ValidateAuthAppID"),
        ("ValidateAuthAppIDHeader", "ValidateAuthAppIDHeader"),
        ("ValidateAuthAppIDUrl", "ValidateAuthAppIDUrl"),
        ("ValidateAuthConfig", "ValidateAuthConfig"),
        ("ValidateAuthKey1", "ValidateAuthKey1"),
        ("ValidateAuthKey2", "ValidateAuthKey2"),
        ("Workers", "Workers"),
        // ("StorageDbEnabled", "StorageDbEnabled"),


        // ── Logging / Telemetry ──
        ("LOG_LEVEL", "LogLevel"),
        ("APPINSIGHTS_CONNECTIONSTRING", "AppInsightsConnectionString"),
        ("EVENT_LOGGERS", "EventLoggers"),
        ("EVENT_HEADERS", "EventHeaders"),
        ("EventModelLabels", "EventModelLabels"),
        ("ObserveRequestMetadata", "ObserveRequestMetadata"),
        ("ObservePassThroughUsage", "ObservePassThroughUsage"),
        ("ObservePassThroughModel", "ObservePassThroughModel"),
        ("EventResponseModelMap", "EventResponseModelMap"),
        ("EventUserAliasKey", "EventUserAliasKey"),
        ("EventUserAliasDelegated", "EventUserAliasDelegated"),
        ("EventEndUserAppIds", "EventEndUserAppIds"),
        ("EventFeatureLabels", "EventFeatureLabels"),
        ("EventItemKinds", "EventItemKinds"),
        ("LocalEventDebug", "LocalEventDebug"),
        ("EventBackendHostLabels", "EventBackendHostLabels"),
        ("LOGTOFILE", "LogToFile"),
        ("LOGFILE_NAME", "LogFileName"),
        ("LOGDATETIME", "LogDateTime"),
        ("ReuseEvents", "ReuseEvents"),
        
        // ── EventHub ──
        ("EVENTHUB_CONNECTIONSTRING", "EventHubConnectionString"),
        ("EVENTHUB_NAME", "EventHubName"),
        ("EVENTHUB_NAMESPACE", "EventHubNamespace"),
        ("EVENTHUB_STARTUP_SECONDS", "EventHubStartupSeconds"),
        ("EVENTHUB_MAX_RECONNECT_ATTEMPTS", "EventHubMaxReconnectAttempts"),
        ("EVENTHUB_MAX_UNDRAINED_EVENTS", "MaxUndrainedEvents"),

        // ── Transport / Keep-Alive ──
        ("KeepAliveInitialDelaySecs", "KeepAliveInitialDelaySecs"),
        ("KeepAlivePingIntervalSecs", "KeepAlivePingIntervalSecs"),
        ("KeepAliveIdleTimeoutSecs", "KeepAliveIdleTimeoutSecs"),
        ("EnableMultipleHttp2Connections", "EnableMultipleHttp2Connections"),
        ("MultiConnLifetimeSecs", "MultiConnLifetimeSecs"),
        ("MultiConnIdleTimeoutSecs", "MultiConnIdleTimeoutSecs"),
        ("MultiConnMaxConns", "MultiConnMaxConns"),

        // ── Internal ──
        ("GC2InternalSecs", "GC2InternalSecs"),
        ("StreamFlushInterval", "StreamFlushInterval"),

        // ── Security ──
        ("IgnoreSSLCert", "IgnoreSSLCert"),

        // ── Identity ──
        ("Hostname", "HostName"),
        ("RequestIDPrefix", "IDStr"),
    ];

    public static void ApplyConfigPlugin(IConfigPlugin plugin, ProxyConfig defaults)
    {
        defaults.ContainerApp = plugin?.ContainerName?.Trim() ?? "N/A";
        defaults.ReplicaName = plugin?.InstanceID?.Trim() ?? "N/A";
        defaults.Revision = plugin?.ConfigInstanceID?.Trim() ?? "N/A";
   }

    /// <summary>Parses JSON validation rules or the legacy SourceHeader=AllowlistHeader format.</summary>
    public static List<HeaderValidationRule> ParseHeaderValidationRules(string? rawValue)
    {
        var value = rawValue?.Trim();
        if (string.IsNullOrEmpty(value) || value == ConfigMetadata.DefaultPlaceholder)
        {
            return [];
        }

        List<HeaderValidationRule> rules;
        if (value.StartsWith('['))
        {
            try
            {
                rules = JsonSerializer.Deserialize<List<HeaderValidationRule>>(value, s_headerValidationJsonOptions)
                    ?? throw new FormatException("Header validation rules must be a JSON array.");
            }
            catch (JsonException ex)
            {
                throw new FormatException("Header validation rules contain invalid JSON.", ex);
            }
        }
        else
        {
            rules = [];
            foreach (var item in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var separatorIndex = item.IndexOf('=');
                if (separatorIndex < 0)
                {
                    separatorIndex = item.IndexOf(':');
                }

                if (separatorIndex <= 0 || separatorIndex == item.Length - 1)
                {
                    throw new FormatException(
                        $"Header validation mapping '{item}' must use SourceHeader=AllowlistHeader.");
                }

                rules.Add(new HeaderValidationRule
                {
                    HeaderName = item[..separatorIndex],
                    MatchType = HeaderValidationMatchType.PrefixWildcard,
                    AllowedValuesHeader = item[(separatorIndex + 1)..]
                });
            }
        }

        return NormalizeHeaderValidationRules(rules);
    }

    /// <summary>Serializes header validation rules into the canonical JSON configuration format.</summary>
    public static string SerializeHeaderValidationRules(IEnumerable<HeaderValidationRule> rules)
    {
        var normalizedRules = NormalizeHeaderValidationRules(rules);
        return JsonSerializer.Serialize(normalizedRules, s_headerValidationJsonOptions);
    }

    /// <summary>Returns whether a value is a valid HTTP header name.</summary>
    public static bool IsValidHeaderName(string? value)
    {
        const string punctuation = "!#$%&'*+-.^_`|~";
        return !string.IsNullOrEmpty(value)
            && value.All(character => char.IsAsciiLetterOrDigit(character) || punctuation.Contains(character));
    }

    private static List<HeaderValidationRule> NormalizeHeaderValidationRules(
        IEnumerable<HeaderValidationRule> rules)
    {
        var normalizedRules = new List<HeaderValidationRule>();
        var headerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in rules)
        {
            var headerName = rule.HeaderName?.Trim() ?? string.Empty;
            if (!IsValidHeaderName(headerName))
            {
                throw new FormatException(
                    $"Header validation rule '{headerName}' must use a valid HTTP header name.");
            }

            if (!headerNames.Add(headerName))
            {
                throw new FormatException(
                    $"Header validation header '{headerName}' is configured more than once.");
            }

            if (!Enum.IsDefined(rule.MatchType))
            {
                throw new FormatException(
                    $"Header validation rule '{headerName}' has an unsupported match type.");
            }

            var allowedValues = (rule.AllowedValues ?? [])
                .Select(allowedValue => allowedValue.Trim())
                .Where(allowedValue => allowedValue.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (rule.MatchType == HeaderValidationMatchType.PrefixWildcard)
            {
                var invalidWildcard = allowedValues.FirstOrDefault(allowedValue =>
                {
                    var firstWildcard = allowedValue.IndexOf('*');
                    return firstWildcard >= 0
                        && (firstWildcard != allowedValue.Length - 1
                            || allowedValue.LastIndexOf('*') != firstWildcard);
                });
                if (invalidWildcard is not null)
                {
                    throw new FormatException(
                        $"Allowed value '{invalidWildcard}' may use one wildcard only at the end.");
                }
            }

            var allowedValuesHeader = string.IsNullOrWhiteSpace(rule.AllowedValuesHeader)
                ? null
                : rule.AllowedValuesHeader.Trim();
            if (allowedValuesHeader is not null && !IsValidHeaderName(allowedValuesHeader))
            {
                throw new FormatException(
                    $"Allowlist header '{allowedValuesHeader}' must use a valid HTTP header name.");
            }
            if (string.Equals(headerName, allowedValuesHeader, StringComparison.OrdinalIgnoreCase))
            {
                throw new FormatException(
                    $"Header validation rule '{headerName}' cannot use itself as its allowlist header.");
            }
            if (allowedValues.Count == 0 && allowedValuesHeader is null)
            {
                throw new FormatException(
                    $"Header validation rule '{headerName}' must define allowed values or an allowlist header.");
            }

            normalizedRules.Add(new HeaderValidationRule
            {
                HeaderName = headerName,
                MatchType = rule.MatchType,
                AllowedValues = allowedValues,
                AllowedValuesHeader = allowedValuesHeader
            });
        }

        return normalizedRules;
    }


    // public static void NonAzureOverrides(string ifExistsEnvVar, string propertyName)
    // {
    //     var overrideEnvVarName = Environment.GetEnvironmentVariable(ifExistsEnvVar);
    //     if (string.IsNullOrWhiteSpace(overrideEnvVarName) || string.IsNullOrWhiteSpace(propertyName))
    //     {
    //         return;
    //     }

    //     // find the propertyName in the SimpleFields list
    //     for (var i = 0; i < SimpleFields.Length; i++)
    //     {
    //         if (string.Equals(SimpleFields[i].property, propertyName, StringComparison.OrdinalIgnoreCase))
    //         {
    //             SimpleFields[i] = (ifExistsEnvVar, SimpleFields[i].property);
    //         }
    //     }
    // }

    // Creates a BackendOptions instance by applying environment variable overrides on top of the defaults
    public static ProxyConfig ApplyEnv(Dictionary<string, string> incoming, ProxyConfig defaults)
    {
        // Start from a copy of the defaults; the loop only overwrites keys present in incoming.
        var opts = defaults.DeepClone();


        foreach (var (envVarName, propertyName) in SimpleFields)
        {
            opts.ApplyFieldFromEnv(incoming, envVarName, propertyName);
        }

        opts.AcceptableStatusCodes = ReadEnvironmentVariableOrDefault(incoming, "AcceptableStatusCodes", defaults.AcceptableStatusCodes);
        if (incoming.TryGetValue(nameof(ProxyConfig.RequireRouteCallerBinding), out var requireBinding) &&
            requireBinding != ConfigMetadata.DefaultPlaceholder)
        {
            if (!bool.TryParse(requireBinding, out var required))
                throw new FormatException("RequireRouteCallerBinding must be true or false.");
            opts.RequireRouteCallerBinding = required;
        }
        opts.IterationMode = ReadEnvironmentVariableOrDefault(incoming, "IterationMode", defaults.IterationMode);

        // Seed from ProxyConfig defaults, then let incoming "PriorityWorkers" override if present.
        var defaultPriorityWorkers = string.Join(",", defaults.PriorityWorkerDict.Select(kvp => $"{kvp.Key}:{kvp.Value}"));
        opts.PriorityWorkerDict = ReadEnvironmentVariableOrDefault(incoming, "PriorityWorkers", defaultPriorityWorkers)
            .ToListOfString()
            .KVIntPairs();

        var defaultValidateHeaders = SerializeHeaderValidationRules(defaults.ValidateHeaders);
        opts.ValidateHeaders = ParseHeaderValidationRules(
            ReadEnvironmentVariableOrDefault(incoming, "ValidateHeaders", defaultValidateHeaders));

        ApplyAsyncServiceBusOverrides(incoming, opts, defaults);
        ApplyAsyncBlobStorageOverrides(incoming, opts, defaults);

        // IDStr uses the replica identity for request tracing.
        // Prefer the container-app replica ID over the resolved HostName,
        // since Hostname may be explicitly overridden to a user-friendly value.
        var replicaId = !string.IsNullOrEmpty(opts.ReplicaName) ? opts.ReplicaName : opts.HostName;
        opts.CompleteIDstr = $"{opts.IDStr}{replicaId}-";

        ApplyDerivedSettingsFromConfigNames(
            opts,
            nameof(ProxyConfig.HealthProbeSidecar),
            nameof(ProxyConfig.LoadBalanceMode),
            nameof(ProxyConfig.PriorityKeys),
            nameof(ProxyConfig.PriorityValues),
            nameof(ProxyConfig.ValidateHeaders),
            nameof(ProxyConfig.ValidateAuthConfig),
            nameof(ProxyConfig.ValidateAuthKey1),
            nameof(ProxyConfig.ValidateAuthKey2));

        return opts;
    }

    /// <summary>
    /// <summary>
    /// Forwards to <see cref="ProxyConfig.ApplyFieldFromEnv"/>. Kept for backward compatibility.
    /// </summary>
    // public static void ApplyFieldFromEnv(Dictionary<string, string> incomingSettings, ProxyConfig target, string configKey, string propertyName)
    // {
    //     target.ApplyFieldFromEnv(incomingSettings, configKey, propertyName);
    // }

    public static void ApplyDerivedSettings(ProxyConfig backendOptions, params PropertyInfo[] changedProperties)
    {
        if (changedProperties.Length == 0)
        {
            return;
        }

        var changedPropertyNames = new HashSet<string>(
            changedProperties.Select(p => p.Name),
            StringComparer.OrdinalIgnoreCase);

        bool shouldValidatePrioritySettings = false;
        bool shouldValidateHeaderSettings = false;

        foreach (var changedPropertyName in changedPropertyNames)
        {
            switch (changedPropertyName)
            {
                case nameof(ProxyConfig.HealthProbeSidecar):
                    ParseHealthProbeSidecarSettings(backendOptions);
                    break;
                case nameof(ProxyConfig.LoadBalanceMode):
                    ValidateLoadBalanceMode(backendOptions);
                    break;
                case nameof(ProxyConfig.PriorityKeys):
                case nameof(ProxyConfig.PriorityValues):
                    shouldValidatePrioritySettings = true;
                    break;
                case nameof(ProxyConfig.ValidateHeaders):
                case nameof(ProxyConfig.RequiredHeaders):
                case nameof(ProxyConfig.DisallowedHeaders):
                    shouldValidateHeaderSettings = true;
                    break;
                    //case nameof(ProxyConfig.ValidateAuthConfig):
                    //    ValidateAuthSettings(backendOptions);
                    //    break;
            }
        }

        if (shouldValidatePrioritySettings)
        {
            ValidatePrioritySettings(backendOptions, s_defaults);
        }
        if (shouldValidateHeaderSettings)
        {
            ValidateHeaderSettings(backendOptions);
        }

    }

    public static void ApplyDerivedSettingsFromConfigNames(
        ProxyConfig backendOptions,
        params string[] changedConfigNames)
    {
        if (changedConfigNames.Length == 0)
        {
            return;
        }

        var descriptorByConfigName = ConfigMetadata.GetDescriptors()
            .ToDictionary(d => d.ConfigName, d => d.Property, StringComparer.OrdinalIgnoreCase);

        var changedProperties = new List<PropertyInfo>(changedConfigNames.Length);

        foreach (var changedConfigName in changedConfigNames)
        {
            if (string.IsNullOrWhiteSpace(changedConfigName))
            {
                continue;
            }

            if (descriptorByConfigName.TryGetValue(changedConfigName, out var property))
            {
                changedProperties.Add(property);
            }
        }

        if (changedProperties.Count > 0)
        {
            ApplyDerivedSettings(backendOptions, [.. changedProperties]);
        }
    }

    public static bool IsBackendHostConfigName(string configName)
    {
        if (string.IsNullOrWhiteSpace(configName))
        {
            return false;
        }

        var normalized = configName;
        if (normalized.StartsWith("Warm:", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["Warm:".Length..];
        }
        else if (normalized.StartsWith("Cold:", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["Cold:".Length..];
        }

        static bool IsIndexedKey(string value, string prefix)
        {
            if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var suffix = value[prefix.Length..];
            return int.TryParse(suffix, out _);
        }

        static bool IsHostIndexedVariant(string value)
        {
            if (!value.StartsWith("Host", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Strip a recognized api-key suffix (e.g. "Host1-api-key", "Host-eastus-api-key").
            var core = value;
            string[] apiKeySuffixes = ["-api-key", "_api_key", "-api_key", "_api-key"];
            foreach (var apiKeySuffix in apiKeySuffixes)
            {
                if (core.EndsWith(apiKeySuffix, StringComparison.OrdinalIgnoreCase))
                {
                    core = core[..^apiKeySuffix.Length];
                    break;
                }
            }

            var token = core["Host".Length..];
            if (token.Length == 0)
            {
                return false; // bare "Host" (or "Host-api-key") is not a host variant
            }

            // HostN: numeric index immediately after "Host".
            if (token.All(char.IsDigit))
            {
                return true;
            }

            // Host-<name> / Host_<name>: a leading separator distinguishes a named host
            // from the unrelated "Hostname" setting.
            return (token[0] == '-' || token[0] == '_') && token.Length > 1;
        }

        static bool IsNamedPathVariant(string value)
        {
            if (!value.StartsWith("Path", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var token = value["Path".Length..];
            return token.Length > 1 && (token[0] == '-' || token[0] == '_');
        }

        return IsHostIndexedVariant(normalized)
            || IsNamedPathVariant(normalized)
            || IsIndexedKey(normalized, "IP")
            || IsIndexedKey(normalized, "Api_Key")
            || IsIndexedKey(normalized, "Probe_path")
            || normalized.Equals("APPENDHOSTSFILE", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("AppendHostsFile", StringComparison.OrdinalIgnoreCase);
    }

    private static void ApplyAsyncServiceBusOverrides(Dictionary<string, string> env, ProxyConfig opts, ProxyConfig defaults)
    {
        var configStr = ReadEnvironmentVariableOrDefault(env, "AsyncSBConfig", defaults.AsyncSBConfig);
        var (connStr, ns, queue, useMi) = ParseServiceBusConfig(configStr);
        opts.AsyncSBConfig = configStr;
        opts.AsyncSBConnectionString = ReadEnvironmentVariableOrDefault(env, "AsyncSBConnectionString", connStr);
        opts.AsyncSBNamespace = ReadEnvironmentVariableOrDefault(env, "AsyncSBNamespace", ns);
        opts.AsyncSBQueue = ReadEnvironmentVariableOrDefault(env, "AsyncSBQueue", queue);
        opts.AsyncSBUseMI = ReadEnvironmentVariableOrDefault(env, "AsyncSBUseMI", useMi);
    }

    private static void ApplyAsyncBlobStorageOverrides(Dictionary<string, string> env, ProxyConfig opts, ProxyConfig defaults)
    {
        var configStr = ReadEnvironmentVariableOrDefault(env, "AsyncBlobStorageConfig", defaults.AsyncBlobStorageConfig);
        var (connStr, accountUri, useMi) = ParseBlobStorageConfig(configStr);
        opts.AsyncBlobStorageConfig = configStr;
        opts.AsyncBlobStorageAccountUri = ReadEnvironmentVariableOrDefault(env, "AsyncBlobStorageAccountUri", accountUri);
        opts.AsyncBlobStorageConnectionString = ReadEnvironmentVariableOrDefault(env, "AsyncBlobStorageConnectionString", connStr);
        opts.AsyncBlobStorageUseMI = ReadEnvironmentVariableOrDefault(env, "AsyncBlobStorageUseMI", useMi);
    }

    private static void ParseHealthProbeSidecarSettings(ProxyConfig backendOptions)
    {
        var healthSettings = backendOptions.HealthProbeSidecar.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var setting in healthSettings)
        {
            var kvp = setting.Split('=', 2);
            if (kvp.Length != 2) continue;

            var key = kvp[0].Trim().ToLowerInvariant();
            var value = kvp[1].Trim().ToLowerInvariant();
            if (key == "enabled")
            {
                backendOptions.HealthProbeSidecarEnabled = value == "true";
            }
            else if (key == "url" && !string.IsNullOrEmpty(value))
            {
                backendOptions.HealthProbeSidecarUrl = value;
            }
        }
    }

    private static void ValidatePrioritySettings(ProxyConfig backendOptions, ProxyConfig defaults)
    {
        if (backendOptions.PriorityKeys.Count != backendOptions.PriorityValues.Count)
        {
            backendOptions.PriorityValues = Enumerable.Repeat(defaults.DefaultPriority, backendOptions.PriorityKeys.Count).ToList();
        }

        int workerAllocation = 0;
        foreach (var key in backendOptions.PriorityWorkerDict.Keys)
        {
            workerAllocation += backendOptions.PriorityWorkerDict[key];
        }

        if (workerAllocation > backendOptions.Workers)
        {
            backendOptions.Workers = workerAllocation;
        }
    }

    private static void ValidateHeaderSettings(ProxyConfig backendOptions)
    {
        backendOptions.RequiredHeaders.RemoveAll(header =>
            backendOptions.ValidationRequiredHeaders.Contains(header));
        backendOptions.DisallowedHeaders.RemoveAll(header =>
            backendOptions.ValidationDisallowedHeaders.Contains(header));
        backendOptions.ValidationRequiredHeaders.Clear();
        backendOptions.ValidationDisallowedHeaders.Clear();

        foreach (var rule in backendOptions.ValidateHeaders)
        {
            if (!backendOptions.RequiredHeaders.Contains(rule.HeaderName, StringComparer.OrdinalIgnoreCase))
            {
                backendOptions.RequiredHeaders.Add(rule.HeaderName);
                backendOptions.ValidationRequiredHeaders.Add(rule.HeaderName);
            }

            if (rule.AllowedValuesHeader is null)
            {
                continue;
            }

            if (!backendOptions.RequiredHeaders.Contains(rule.AllowedValuesHeader, StringComparer.OrdinalIgnoreCase))
            {
                backendOptions.RequiredHeaders.Add(rule.AllowedValuesHeader);
                backendOptions.ValidationRequiredHeaders.Add(rule.AllowedValuesHeader);
            }
            if (!backendOptions.DisallowedHeaders.Contains(rule.AllowedValuesHeader, StringComparer.OrdinalIgnoreCase))
            {
                backendOptions.DisallowedHeaders.Add(rule.AllowedValuesHeader);
                backendOptions.ValidationDisallowedHeaders.Add(rule.AllowedValuesHeader);
            }
        }
    }

    private static void ValidateLoadBalanceMode(ProxyConfig backendOptions)
    {
        backendOptions.LoadBalanceMode = backendOptions.LoadBalanceMode.Trim().ToLowerInvariant();
        if (backendOptions.LoadBalanceMode != Constants.Latency &&
            backendOptions.LoadBalanceMode != Constants.TimeToFirstByte &&
            backendOptions.LoadBalanceMode != Constants.RoundRobin &&
            backendOptions.LoadBalanceMode != Constants.PriorityGroup &&
            backendOptions.LoadBalanceMode != Constants.Random)
        {
            backendOptions.LoadBalanceMode = Constants.Latency;
        }
    }

    private static void ValidateAuthSettings(ProxyConfig backendOptions)
    {
        // Keep derived key values in sync with top-level key settings.
        backendOptions.ValidateAuthKey1 = backendOptions.ValidateAuthKey1.ToLowerInvariant();
        backendOptions.ValidateAuthKey2 = backendOptions.ValidateAuthKey2.ToLowerInvariant();
    }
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
        catch
        {
            return false;
        }
    }

    public static int ReadEnvironmentVariableOrDefault(Dictionary<string, string> env, string variableName, int defaultValue)
    {
        return ReadEnvironmentVariableOrDefaultCore(env, variableName, defaultValue);
    }

    public static long ReadEnvironmentVariableOrDefault(Dictionary<string, string> env, string variableName, long defaultValue)
    {
        return ReadEnvironmentVariableOrDefaultCore(env, variableName, defaultValue);
    }

    public static int[] ReadEnvironmentVariableOrDefault(Dictionary<string, string> env, string variableName, int[] defaultValues)
    {
        return ReadEnvironmentVariableOrDefaultCore(env, variableName, defaultValues);
    }

    public static float ReadEnvironmentVariableOrDefault(Dictionary<string, string> env, string variableName, float defaultValue)
    {
        return ReadEnvironmentVariableOrDefaultCore(env, variableName, defaultValue);
    }

    public static string ReadEnvironmentVariableOrDefault(Dictionary<string, string> env, string variableName, string defaultValue)
    {
        return ReadEnvironmentVariableOrDefaultCore(env, variableName, defaultValue);
    }

    public static IterationModeEnum ReadEnvironmentVariableOrDefault(Dictionary<string, string> env, string variableName, IterationModeEnum defaultValue)
    {
        string? envValue = env.GetValueOrDefault(variableName)?.Trim();
        if (string.IsNullOrEmpty(envValue) || envValue == ConfigMetadata.DefaultPlaceholder || !Enum.TryParse(envValue, true, out IterationModeEnum value))
        {
            return defaultValue;
        }

        return value;
    }

    public static bool ReadEnvironmentVariableOrDefault(Dictionary<string, string> env, string variableName, bool defaultValue)
    {
        return ReadEnvironmentVariableOrDefaultCore(env, variableName, defaultValue);
    }

    private static int ReadEnvironmentVariableOrDefaultCore(Dictionary<string, string> env, string variableName, int defaultValue)
    {
        var envValue = env.GetValueOrDefault(variableName);
        if (envValue?.Trim() == ConfigMetadata.DefaultPlaceholder) envValue = null;

        if (!int.TryParse(envValue, out var value))
        {
            if (TryEvaluateMathExpression(envValue ?? string.Empty, out var mathResult))
            {
                return (int)mathResult;
            }
            return defaultValue;
        }

        return value;
    }

    private static long ReadEnvironmentVariableOrDefaultCore(Dictionary<string, string> env, string variableName, long defaultValue)
    {
        var envValue = env.GetValueOrDefault(variableName);
        if (envValue?.Trim() == ConfigMetadata.DefaultPlaceholder) envValue = null;

        if (!long.TryParse(envValue, out var value))
        {
            if (TryEvaluateMathExpression(envValue ?? string.Empty, out var mathResult))
            {
                return (long)mathResult;
            }
            return defaultValue;
        }

        return value;
    }

    private static int[] ReadEnvironmentVariableOrDefaultCore(Dictionary<string, string> env, string variableName, int[] defaultValues)
    {
        var envValue = env.GetValueOrDefault(variableName);
        if (string.IsNullOrEmpty(envValue) || envValue.Trim() == ConfigMetadata.DefaultPlaceholder)
        {
            return defaultValues;
        }

        try
        {
            var trimmed = envValue.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                trimmed = trimmed[1..^1];
            }

            return trimmed.Split(',').Select(s => int.Parse(s.Trim())).ToArray();
        }
        catch
        {
            return defaultValues;
        }
    }

    private static float ReadEnvironmentVariableOrDefaultCore(Dictionary<string, string> env, string variableName, float defaultValue)
    {
        var envValue = env.GetValueOrDefault(variableName);
        if (envValue?.Trim() == ConfigMetadata.DefaultPlaceholder) envValue = null;

        if (!float.TryParse(envValue, out var value))
        {
            if (TryEvaluateMathExpression(envValue ?? string.Empty, out var mathResult))
            {
                return (float)mathResult;
            }
            return defaultValue;
        }

        return value;
    }

    private static string ReadEnvironmentVariableOrDefaultCore(Dictionary<string, string> env, string variableName, string defaultValue)
    {
        var envValue = env.GetValueOrDefault(variableName);
        if (string.IsNullOrEmpty(envValue) || envValue.Trim() == ConfigMetadata.DefaultPlaceholder)
        {
            return defaultValue;
        }

        return envValue.Trim();
    }

    private static bool ReadEnvironmentVariableOrDefaultCore(Dictionary<string, string> env, string variableName, bool defaultValue)
    {
        var envValue = env.GetValueOrDefault(variableName);
        if (string.IsNullOrEmpty(envValue) || envValue.Trim() == ConfigMetadata.DefaultPlaceholder)
        {
            return defaultValue;
        }

        return envValue.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string> ParseConfigString(string config, Dictionary<string, string[]> keyAliases)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(config))
        {
            return result;
        }

        var parts = config.Split(',').Select(p => p.Trim()).ToArray();
        if (parts.Length == 0 || !parts[0].Contains('='))
        {
            return result;
        }

        foreach (var part in parts)
        {
            var kvp = part.Split('=', 2);
            if (kvp.Length != 2)
            {
                continue;
            }

            var key = kvp[0].Trim().ToLowerInvariant();
            var value = kvp[1].Trim();

            string? canonicalKey = null;
            foreach (var (canonical, aliases) in keyAliases)
            {
                if (aliases.Any(alias => alias.Equals(key, StringComparison.OrdinalIgnoreCase)))
                {
                    canonicalKey = canonical;
                    break;
                }
            }

            if (canonicalKey != null)
            {
                result[canonicalKey] = value;
            }
        }

        return result;
    }

    private static bool IsNamedKeyValueFormat(string[] parts, Dictionary<string, string[]> keyAliases)
    {
        if (parts.Length == 0)
        {
            return false;
        }

        var kvp = parts[0].Split('=', 2);
        if (kvp.Length != 2)
        {
            return false;
        }

        var firstKey = kvp[0].Trim();
        return keyAliases.Values.SelectMany(v => v).Any(alias => alias.Equals(firstKey, StringComparison.OrdinalIgnoreCase));
    }

    private static (string connectionString, string namespace_, string queue, bool useMI) ParseServiceBusConfig(string config)
    {
        string connectionString = "example-sb-connection-string";
        string namespace_ = "";
        string queue = "requeststatus";
        bool useMI = false;

        if (string.IsNullOrEmpty(config))
        {
            return (connectionString, namespace_, queue, useMI);
        }

        var parts = config.Split(',').Select(p => p.Trim()).ToArray();
        var keyAliases = new Dictionary<string, string[]>
        {
            { "connectionString", ["connectionstring", "cs"] },
            { "namespace", ["namespace", "ns"] },
            { "queue", ["queue", "q"] },
            { "useMI", ["usemi", "mi"] }
        };

        if (IsNamedKeyValueFormat(parts, keyAliases))
        {
            var parsed = ParseConfigString(config, keyAliases);
            if (parsed.TryGetValue("connectionString", out var cs)) connectionString = cs;
            if (parsed.TryGetValue("namespace", out var ns)) namespace_ = ns;
            if (parsed.TryGetValue("queue", out var q)) queue = q;
            if (parsed.TryGetValue("useMI", out var mi)) useMI = mi.Equals("true", StringComparison.OrdinalIgnoreCase);
            return (connectionString, namespace_, queue, useMI);
        }

        if (parts.Length == 4)
        {
            useMI = parts[3].Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
            return (parts[0], parts[1], parts[2], useMI);
        }

        return (connectionString, namespace_, queue, useMI);
    }

    private static (string connectionString, string accountUri, bool useMI) ParseBlobStorageConfig(string config)
    {
        string connectionString = "";
        string accountUri = "https://mystorageaccount.blob.core.windows.net/";
        bool useMI = false;

        if (string.IsNullOrEmpty(config))
        {
            return (connectionString, accountUri, useMI);
        }

        // Accept a raw Azure Storage connection string copied from the portal, e.g.
        // "DefaultEndpointsProtocol=https;AccountName=acct;AccountKey=...;EndpointSuffix=core.windows.net".
        // These use ';' as separators (no commas), so the cs/uri/mi composite parser would
        // otherwise treat the whole thing as a single positional value.
        if (LooksLikeRawConnectionString(config))
        {
            connectionString = config.Trim();
            accountUri = TryDeriveBlobEndpointFromConnectionString(connectionString) ?? accountUri;
            return (connectionString, accountUri, useMI: false);
        }

        var parts = config.Split(',').Select(p => p.Trim()).ToArray();
        var keyAliases = new Dictionary<string, string[]>
        {
            { "connectionString", ["connectionstring", "cs"] },
            { "accountUri", ["accounturi", "uri"] },
            { "useMI", ["usemi", "mi"] }
        };

        if (IsNamedKeyValueFormat(parts, keyAliases))
        {
            var parsed = ParseConfigString(config, keyAliases);
            if (parsed.TryGetValue("connectionString", out var cs)) connectionString = cs;
            if (parsed.TryGetValue("accountUri", out var uri)) accountUri = uri;
            if (parsed.TryGetValue("useMI", out var mi)) useMI = mi.Equals("true", StringComparison.OrdinalIgnoreCase);
            return (connectionString, accountUri, useMI);
        }

        if (parts.Length == 3)
        {
            useMI = parts[2].Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
            return (parts[0], parts[1], useMI);
        }

        return (connectionString, accountUri, useMI);
    }

    private static bool LooksLikeRawConnectionString(string value)
    {
        // Heuristic: a raw storage connection string contains semicolon-delimited
        // key=value pairs and at least one of the well-known keys.
        if (value.IndexOf(';') < 0) return false;
        return value.Contains("AccountName=", StringComparison.OrdinalIgnoreCase)
            || value.Contains("DefaultEndpointsProtocol=", StringComparison.OrdinalIgnoreCase)
            || value.Contains("BlobEndpoint=", StringComparison.OrdinalIgnoreCase)
            || value.Contains("SharedAccessSignature=", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryDeriveBlobEndpointFromConnectionString(string connectionString)
    {
        string? accountName = null;
        string? endpointSuffix = null;
        string? protocol = null;
        string? blobEndpoint = null;

        foreach (var raw in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = raw.IndexOf('=');
            if (idx <= 0) continue;
            var key = raw[..idx].Trim();
            var val = raw[(idx + 1)..].Trim();

            if (key.Equals("AccountName", StringComparison.OrdinalIgnoreCase)) accountName = val;
            else if (key.Equals("EndpointSuffix", StringComparison.OrdinalIgnoreCase)) endpointSuffix = val;
            else if (key.Equals("DefaultEndpointsProtocol", StringComparison.OrdinalIgnoreCase)) protocol = val;
            else if (key.Equals("BlobEndpoint", StringComparison.OrdinalIgnoreCase)) blobEndpoint = val;
        }

        if (!string.IsNullOrEmpty(blobEndpoint))
        {
            return blobEndpoint!.EndsWith('/') ? blobEndpoint : blobEndpoint + "/";
        }

        if (!string.IsNullOrEmpty(accountName))
        {
            var scheme = string.IsNullOrEmpty(protocol) ? "https" : protocol;
            var suffix = string.IsNullOrEmpty(endpointSuffix) ? "core.windows.net" : endpointSuffix;
            return $"{scheme}://{accountName}.blob.{suffix}/";
        }

        return null;
    }

    /// <summary>
    /// Creates and assigns an <see cref="HttpClient"/> on this <see cref="ProxyConfig"/>
    /// instance, configured from the transport-related properties (keep-alive, HTTP/2, SSL).
    /// </summary>
    public static void ConfigureHttpClient(ProxyConfig backendOptions)
    {
        backendOptions.Client = CreateHttpClient(backendOptions, protectedRouting: false);
        backendOptions.CallerBoundClient = CreateHttpClient(backendOptions, protectedRouting: true);
    }

    private static HttpClient CreateHttpClient(ProxyConfig backendOptions, bool protectedRouting)
    {
        var safeKeepAliveInitialDelaySecs = Math.Max(1, backendOptions.KeepAliveInitialDelaySecs);
        var safeKeepAlivePingIntervalSecs = Math.Max(1, backendOptions.KeepAlivePingIntervalSecs);

        var retryCount = Math.Max(1, backendOptions.KeepAliveIdleTimeoutSecs / safeKeepAlivePingIntervalSecs);
        var handler = CreateSocketsHandler(safeKeepAliveInitialDelaySecs, safeKeepAlivePingIntervalSecs, retryCount);
        handler.AllowAutoRedirect = !protectedRouting;
        handler.UseCookies = !protectedRouting;

        if (backendOptions.EnableMultipleHttp2Connections)
        {
            handler.EnableMultipleHttp2Connections = true;
            handler.PooledConnectionLifetime = TimeSpan.FromSeconds(backendOptions.MultiConnLifetimeSecs);
            handler.PooledConnectionIdleTimeout = TimeSpan.FromSeconds(backendOptions.MultiConnIdleTimeoutSecs);
            handler.MaxConnectionsPerServer = backendOptions.MultiConnMaxConns;
            handler.ResponseDrainTimeout = TimeSpan.FromSeconds(backendOptions.KeepAliveIdleTimeoutSecs);
            if (!protectedRouting) Console.WriteLine("Multiple HTTP/2 connections enabled.");
        }
        else
        {
            handler.EnableMultipleHttp2Connections = false;
            if (!protectedRouting) Console.WriteLine("Multiple HTTP/2 connections disabled.");
        }

        // Configure SSL handling
        if (backendOptions.IgnoreSSLCert)
        {
            handler.SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (sender, cert, chain, errors) => true
            };
            if (!protectedRouting) Console.WriteLine("Ignoring SSL certificate validation errors.");
        }

        return new HttpClient(handler)
        {
            // set timeout to large to disable it at HttpClient level. Will use token cancellation for timeout instead.
            Timeout = Timeout.InfiniteTimeSpan
        };

    }

    private static SocketsHttpHandler CreateSocketsHandler(int initialDelaySecs, int intervalSecs, int linuxRetryCount)
    {
        SocketsHttpHandler handler = new SocketsHttpHandler();
        handler.ConnectCallback = async (ctx, ct) =>
        {
            DnsEndPoint dnsEndPoint = ctx.DnsEndPoint;
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(dnsEndPoint.Host, dnsEndPoint.AddressFamily, ct).ConfigureAwait(false);
            var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                bool linuxKeepAliveConfigured = false;

                // Basic keep-alive setting - should work on all platforms
                s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        // Windows-specific approach using IOControl
                        byte[] keepAliveValues = new byte[12];
                        BitConverter.GetBytes((uint)1).CopyTo(keepAliveValues, 0);           // Turn keep-alive on
                        BitConverter.GetBytes((uint)(initialDelaySecs * 1000)).CopyTo(keepAliveValues, 4);
                        BitConverter.GetBytes((uint)(intervalSecs * 1000)).CopyTo(keepAliveValues, 8);

                        s.IOControl(IOControlCode.KeepAliveValues, keepAliveValues, null);
                    }
                    else if (OperatingSystem.IsLinux())
                    {
                        s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, initialDelaySecs);
                        s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, intervalSecs);
                        s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, linuxRetryCount);
                        linuxKeepAliveConfigured = true;
                    }
                }
                catch (Exception ex)
                {
                    ProxyEvent pe = new()
                    {
                        Type = EventType.Exception,
                        Exception = ex,
                        ["Message"] = "Failed to set TCP keep-alive parameters",
                        ["Host"] = dnsEndPoint.Host,
                        ["Port"] = dnsEndPoint.Port.ToString(),
                        ["InitialDelaySecs"] = initialDelaySecs.ToString(),
                        ["IntervalSecs"] = intervalSecs.ToString(),
                        ["LinuxRetryCount"] = linuxRetryCount.ToString(),
                        ["linuxKeepAliveConfigured"] = linuxKeepAliveConfigured.ToString()
                    };
                    pe.SendEvent();
                }

                // Connect to the endpoint
                await s.ConnectAsync(addresses, dnsEndPoint.Port, ct).ConfigureAwait(false);
                return new NetworkStream(s, ownsSocket: true);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Connection Establishment: socket error: {ex.Message}");
                s.Dispose();
                throw;
            }
        };

        return handler;
    }
}
