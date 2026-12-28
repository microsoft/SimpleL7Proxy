using System.Net;
using System.Net.Sockets;
using System.Reflection;
using SimpleL7Proxy.Backend;
using SimpleL7Proxy.Backend.Iterators;
using SimpleL7Proxy.Extensions;
using SimpleL7Proxy.Tokenomics;

namespace SimpleL7Proxy.Config;

/// <summary>Defines how configured header validation values are matched.</summary>
public enum HeaderValidationMatchType
{
    Exact,
    PrefixWildcard
}

/// <summary>Defines one incoming request header validation rule.</summary>
public sealed class HeaderValidationRule
{
    public string HeaderName { get; set; } = string.Empty;
    public HeaderValidationMatchType MatchType { get; set; } = HeaderValidationMatchType.Exact;
    public List<string> AllowedValues { get; set; } = [];
    public string? AllowedValuesHeader { get; set; }
}

// Each parameter is available to use as a config setting with the following metadata:
// ConfigName is only needed when the env var / config key differs from the
// C# property name.  When omitted, the property name is used as-is.
// Sensitive (defaults to false) masks the value in configuration diagnostics.
//
// Mode (defaults to Warm):
//   Warm   — hot-reloaded from App Configuration (~30 s), no restart needed.
//   Cold   — published to App Configuration but requires a restart to take effect.
//   Hidden — runtime-derived, parsed, or sensitive; never published to App Configuration.
public class ProxyConfig
{
    // ════════════════════════════════════════════════════════════════════
    // Warm — published to App Configuration, hot-reloaded (~30 s)
    // ════════════════════════════════════════════════════════════════════

    // ── Async ──
    [ConfigOption("Async:ClientConfigFieldName", ConfigName = "AsyncClientConfigFieldName")]
    public string AsyncClientConfigFieldName { get; set; } = "async-config";
    [ConfigOption("Request:Headers:AsyncMode", ConfigName = "AsyncClientRequestHeader")]
    public string AsyncClientRequestHeader { get; set; } = "S7PAsyncMode";
    [ConfigOption("Async:Timeout", ConfigName = "AsyncTimeout")]
    public double AsyncTimeout { get; set; } = 30 * 60000; // 30 minutes
    [ConfigOption("Async:TriggerTimeout", ConfigName = "AsyncTriggerTimeout")]
    public int AsyncTriggerTimeout { get; set; } = 10000; // 10 seconds
    [ConfigOption("Async:TTLSecs", ConfigName = "AsyncTTLSecs")]
    public int AsyncTTLSecs { get; set; } = 24 * 60 * 60; // 24 hours

    // ── Circuit Breaker ──
    [ConfigOption("CircuitBreaker:ErrorThreshold", ConfigName = "CBErrorThreshold")]
    public int CircuitBreakerErrorThreshold { get; set; } = 50;
    [ConfigOption("CircuitBreaker:Timeslice", ConfigName = "CBTimeslice")]
    public int CircuitBreakerTimeslice { get; set; } = 60;

    // ── Health Probe ──
    [ConfigOption("HealthProbe:Sidecar", ConfigName = "HealthProbeSidecar")]
    public string HealthProbeSidecar { get; set; } = "Enabled=false;url=http://localhost:9000";

    // ── Load Balancing ──
    [ConfigOption("LoadBalancing:IterationMode")]
    public IterationModeEnum IterationMode { get; set; } = IterationModeEnum.MultiPass;
    [ConfigOption("LoadBalancing:Mode")]
    public string LoadBalanceMode { get; set; } = Constants.Latency;
    /// <summary>Maximum backend attempts in MultiPass mode. Set to 0 to disable the attempt-count limit.</summary>
    [ConfigOption("LoadBalancing:MultiPass:MaxAttempts")]
    public int MaxAttempts { get; set; } = 10;

    // ── Logging ──
    [ConfigOption("Logging:EventModelLabels", Mode = ConfigMode.Cold)]
    public List<string> EventModelLabels { get; set; } = [];
    [ConfigOption("Logging:EventUserAliasKey", Mode = ConfigMode.Cold, Sensitive = true)]
    public string EventUserAliasKey { get; set; } = "";
    /// <summary>Enables app-scoped aliases of verified delegated user subjects.</summary>
    [ConfigOption("Logging:EventUserAliasDelegated", Mode = ConfigMode.Cold)]
    public bool EventUserAliasDelegated { get; set; }
    /// <summary>Verified application IDs allowed to assert an end-user pseudonym for reporting.</summary>
    [ConfigOption("Logging:EventEndUserAppIds", Mode = ConfigMode.Cold)]
    public List<string> EventEndUserAppIds { get; set; } = [];
    /// <summary>Approved caller application ID/feature pairs for reporting.</summary>
    [ConfigOption("Logging:EventFeatureLabels", Mode = ConfigMode.Cold)]
    public List<string> EventFeatureLabels { get; set; } = [];
    /// <summary>Approved app-only caller application ID/feature/kind triples for opaque item references.</summary>
    [ConfigOption("Logging:EventItemKinds", Mode = ConfigMode.Cold)]
    public List<string> EventItemKinds { get; set; } = [];
    /// <summary>Exact comma-separated response spelling=canonical model pairs.</summary>
    [ConfigOption("Logging:EventResponseModelMap", Mode = ConfigMode.Cold)]
    public string EventResponseModelMap { get; set; } = "";
    [ConfigOption("Logging:LocalEventDebug", Mode = ConfigMode.Cold)]
    public bool LocalEventDebug { get; set; }
    /// <summary>Exports per-host backend health rows identified only by the operator-configured host key or an ordinal.</summary>
    [ConfigOption("Logging:EventBackendHostLabels", Mode = ConfigMode.Cold)]
    public bool EventBackendHostLabels { get; set; }
    [ConfigOption("Logging:LogAllRequestHeaders")]
    public bool LogAllRequestHeaders { get; set; } = false;
    [ConfigOption("Logging:LogAllRequestHeadersExcept")]
    public List<string> LogAllRequestHeadersExcept { get; set; } = ["Authorization"];
    [ConfigOption("Logging:LogAllResponseHeaders")]
    public bool LogAllResponseHeaders { get; set; } = false;
    [ConfigOption("Logging:LogAllResponseHeadersExcept")]
    public List<string> LogAllResponseHeadersExcept { get; set; } = ["Api-Key"];
    [ConfigOption("Logging:LogHeaders")]
    public List<string> LogHeaders { get; set; } = [];
    [ConfigOption("Logging:LogToAI")]
    public List<string> LogToAI { get; set; } = ["*"];
    [ConfigOption("Logging:LogToConsole")]
    public List<string> LogToConsole { get; set; } = ["*", "-custom"];
    [ConfigOption("Logging:LogToEvents")]
    public List<string> LogToEvents { get; set; } = ["async","backend","probe","circuitbreaker","custom","exception","profile","proxy","enqueued","auth", "tokenomics"];

    // ── Profiles ──
    [ConfigOption("Profiles:Auth:ConfigUrl")]
    public string ValidateAuthAppIDUrl { get; set; } = ""; // e.g. "file:authappids.json" or "http://configservice/authappids"
    [ConfigOption("Profiles:Auth:ValidateAppIDEnabled")]
    public bool ValidateAuthAppID { get; set; } = false;
    [ConfigOption("Profiles:Auth:RequireRouteCallerBinding", Mode = ConfigMode.Cold)]
    public bool RequireRouteCallerBinding { get; set; }
    [ConfigOption("Profiles:Auth:DebugCallerAppIds", Mode = ConfigMode.Cold)]
    public List<string> DebugCallerAppIds { get; set; } = [];
    [ConfigOption("Profiles:Auth:ValidateAppIDHeader")]
    public string ValidateAuthAppIDHeader { get; set; } = "X-MS-CLIENT-PRINCIPAL-ID";
    [ConfigOption("Profiles:Auth:ValidateFieldName")]
    public string ValidateAuthAppFieldName { get; set; } = "authAppID";

    [ConfigOption("Profiles:Auth:Config")]
    public string ValidateAuthConfig { get; set; } = "enabled=false, mode=none, header=S7P-KEY";
    [ConfigOption("Profiles:Auth:Key1", Sensitive = true)]
    public string ValidateAuthKey1 { get; set; } = "";
    [ConfigOption("Profiles:Auth:Key2", Sensitive = true)]
    public string ValidateAuthKey2 { get; set; } = "";

    [ConfigOption("Profiles:SuspendedUser:ConfigUrl")]
    public string SuspendedUserConfigUrl { get; set; } = ""; // e.g. "file:suspended.json" or "http://configservice/suspended"
    [ConfigOption("Profiles:User:ConfigRequired")]
    public bool UserConfigRequired { get; set; } = false;
    [ConfigOption("Profiles:User:IDFieldName")]
    public string UserIDFieldName { get; set; } = "userId";
    [ConfigOption("Profiles:User:ProfileHeader")]
    public string UserProfileHeader { get; set; } = "X-UserProfile";
    [ConfigOption("Profiles:User:UseProfiles")]
    public bool UseProfiles { get; set; } = false;
    [ConfigOption("Profiles:User:UserConfigUrl")]
    public string UserConfigUrl { get; set; } = ""; // e.g. "file:users.json" or "http://configservice/users"

    // ── Request ──
    [ConfigOption("Request:DefaultTimeout")]
    public int Timeout { get; set; } = 60*20*1000; // 20 minutes
    [ConfigOption("Request:DefaultTTLSecs")]
    public int DefaultTTLSecs { get; set; } = 300;
    [ConfigOption("Request:DependancyHeaders", ConfigName = "DependancyHeaders")]
    public List<string> DependancyHeaders { get; set; } = ["Backend-Host", "Host-URL", "Status", "Duration", "Error", "Message", "Request-Date", "backendLog", "retry-after"];
    [ConfigOption("Request:DetectModel", ConfigName = "DetectModel")]
    public bool DetectModel { get; set; } = true;
    [ConfigOption("Request:DisallowedHeaders")]
    public List<string> DisallowedHeaders { get; set; } = [];
    [ConfigOption("Request:Headers:PriorityKeyHeader")]
    public string PriorityKeyHeader { get; set; } = "S7PPriorityKey";
    [ConfigOption("Request:Headers:TimeoutHeader")]
    public string TimeoutHeader { get; set; } = "S7PTimeout";
    [ConfigOption("Request:Headers:TTLHeader")]
    public string TTLHeader { get; set; } = "S7PTTL";
    [ConfigOption("Request:Headers:UniqueUserHeaders")]
    public List<string> UniqueUserHeaders { get; set; } = ["X-UserID"];
    [ConfigOption("Request:Headers:ValidateHeaders")]
    public List<HeaderValidationRule> ValidateHeaders { get; set; } = [];
    [ConfigOption("Request:Priority:DefaultPriority")]
    public int DefaultPriority { get; set; } = 2;
    [ConfigOption("Request:Priority:GreedyUserThreshold")]
    public float UserPriorityThreshold { get; set; } = 0.1f;
    [ConfigOption("Request:Priority:PriorityKeys")]
    public List<string> PriorityKeys { get; set; } = ["high", "medium", "low"];
    [ConfigOption("Request:Priority:PriorityWorker", ConfigName = "PriorityWorker")]
    public string PriorityWorker { get; set; } = "2:1,3:1";
    [ConfigOption("Request:Priority:PriorityValues")]
    public List<int> PriorityValues { get; set; } = [1, 2, 3];
    [ConfigOption("Request:RequiredHeaders")]
    public List<string> RequiredHeaders { get; set; } = [];
    [ConfigOption("Request:StripRequestHeaders")]
    public List<string> StripRequestHeaders { get; set; } = [];

    // ── Response ──
    [ConfigOption("Response:AcceptableStatusCodes")]
    public int[] AcceptableStatusCodes { get; set; } = [200, 202, 401, 403, 404, 408, 410, 412, 417, 400];
    [ConfigOption("Response:StripResponseHeaders")]
    public List<string> StripResponseHeaders { get; set; } = [];

    // Tokenomics
    [ConfigOption("Tokenomics:Enable")]
    public bool TokenomicsEnable { get; set; } = true;
    [ConfigOption("Logging:ObserveRequestMetadata", Mode = ConfigMode.Cold)]
    public bool ObserveRequestMetadata { get; set; } = false;
    /// <summary>
    /// With <see cref="ObserveRequestMetadata"/> on and Tokenomics off, observes usage counts in successful JSON and
    /// event-stream responses copied by the default pass-through processor, without changing the response.
    /// </summary>
    [ConfigOption("Logging:ObservePassThroughUsage", Mode = ConfigMode.Cold)]
    public bool ObservePassThroughUsage { get; set; } = false;
    /// <summary>Reports a mapped response model only for observed requests without a model field.</summary>
    [ConfigOption("Logging:ObservePassThroughModel", Mode = ConfigMode.Cold)]
    public bool ObservePassThroughModel { get; set; }
    [ConfigOption("Tokenomics:Options")]
    public string TokenomicsOptions { get; set; } = new TokenomicsSettings().ToString();
    [ConfigOption("Tokenomics:MetricsServer")]
    public string TokenomicsMetricsServer { get; set; } = "";

    // ── Admission ──
    [ConfigOption("Admission:Policy")]
    public string AdmissionPolicy { get; set; } = "";

    // ── Sentinel ──
    [ConfigOption("Sentinel")]
    public string Sentinel { get; set; } = ""; // used for app configrefresh

    // ════════════════════════════════════════════════════════════════════
    // Cold — published to App Configuration, requires restart
    // ════════════════════════════════════════════════════════════════════

    // ── Admission ──
    [ConfigOption("Admission:Mode", Mode = ConfigMode.Cold)]
    public string AdmissionMode { get; set; } = "off";
    [ConfigOption("Admission:Ledger", Mode = ConfigMode.Cold)]
    public string AdmissionLedger { get; set; } = "memory";
    [ConfigOption("Admission:AllowEphemeralLedger", Mode = ConfigMode.Cold)]
    public bool AdmissionAllowEphemeralLedger { get; set; } = false;
    [ConfigOption("Admission:MaxBodyBytes", Mode = ConfigMode.Cold)]
    public int AdmissionMaxBodyBytes { get; set; } = 16 * 1024 * 1024;
    [ConfigOption("Admission:BodyReadTimeoutMs", Mode = ConfigMode.Cold)]
    public int AdmissionBodyReadTimeoutMs { get; set; } = 5000;

    // ── Async ──
    [ConfigOption("Async:Storage:BlobConfig", ConfigName = "AsyncBlobStorageConfig", Mode = ConfigMode.Cold, Sensitive = true)]
    public string AsyncBlobStorageConfig { get; set; } = "";//"uri=https://mystorageaccount.blob.core.windows.net,mi=true";
    [ConfigOption("Async:Storage:Workers", ConfigName = "AsyncBlobWorkerCount", Mode = ConfigMode.Cold)]
    public int AsyncBlobWorkerCount { get; set; } = 2;
    [ConfigOption("Async:Storage:MaxQueue", ConfigName = "AsyncBlobMaxQueue", Mode = ConfigMode.Cold)]
    public int AsyncBlobMaxQueue { get; set; } = 200;
    /// <summary>
    /// Transfer buffer size used by <c>BlobClient.OpenWriteAsync</c> in the streaming-store
    /// path (large/streamed response bodies). Larger buffer = fewer StageBlock round trips
    /// but more memory per concurrent worker. 0 = use SDK default (~4 MiB). Typical tuning:
    /// 8388608 (8 MiB) or 16777216 (16 MiB) for gigabyte-scale payloads.
    /// </summary>
    [ConfigOption("Async:Storage:StreamingBufferSizeBytes", ConfigName = "AsyncStreamingBufferSizeBytes", Mode = ConfigMode.Cold)]
    public long AsyncStreamingBufferSizeBytes { get; set; } = 0;
    [ConfigOption("Async:ClassNames", ConfigName = "AsyncClassNames", Mode = ConfigMode.Cold)]
    public string AsyncClassNames { get; set; } = "";
    [ConfigOption("Async:Enabled", ConfigName = "AsyncModeEnabled", Mode = ConfigMode.Cold)]
    public bool AsyncModeEnabled { get; set;  } = false;
    [ConfigOption("Async:ServiceBus:Config", ConfigName = "AsyncSBConfig", Mode = ConfigMode.Cold, Sensitive = true)]
    public string AsyncSBConfig { get; set; } = "cs=example-sb-connection-string,ns=example-namespace,q=requeststatus,mi=false";
    [ConfigOption("Async:Storage:ContainerName", ConfigName = "StorageDbContainerName", Mode = ConfigMode.Cold)]
    public string StorageDbContainerName { get; set; } = "Requests";
    // [ConfigOption("Async:Storage:Enabled", ConfigName = "StorageDbEnabled", Mode = ConfigMode.Cold)]
    // public bool StorageDbEnabled { get; set; } = false;

    [ConfigOption("Async:RequestAPIBaseUri", ConfigName = "RequestAPIBaseUri", Mode = ConfigMode.Cold)]
    public string RequestAPIBaseUri { get; set; } = "https://example-function.azurewebsites.net/api/";
    
    // ── Circuit Breaker ──
    [ConfigOption("CircuitBreaker:SuccessRate", Mode = ConfigMode.Cold)]
    public int SuccessRate { get; set; } = 80;

    // ── Logging ──
    [ConfigOption("Logging:AppInsightsConnectionString", ConfigName = "APPINSIGHTS_CONNECTIONSTRING", Mode = ConfigMode.Cold, Sensitive = true)]
    public string AppInsightsConnectionString { get; set; } = "";
    [ConfigOption("Logging:EventData", ConfigName = "EVENT_HEADERS", Mode = ConfigMode.Cold)]
    public string EventHeaders { get; set; } = "SimpleL7Proxy.Events.CommonEventHeaders";
    [ConfigOption("Logging:EventHub:ConnectionString", ConfigName = "EVENTHUB_CONNECTIONSTRING", Mode = ConfigMode.Cold, Sensitive = true)]
    public string EventHubConnectionString { get; set; } = "";
    [ConfigOption("Logging:EventHub:MaxReconnectAttempts", ConfigName = "EVENTHUB_MAX_RECONNECT_ATTEMPTS", Mode = ConfigMode.Cold)]
    public int EventHubMaxReconnectAttempts { get; set; } = 5;
    [ConfigOption("Logging:EventHub:Name", ConfigName = "EVENTHUB_NAME", Mode = ConfigMode.Cold)]
    public string EventHubName { get; set; } = "";
    [ConfigOption("Logging:EventHub:Namespace", ConfigName = "EVENTHUB_NAMESPACE", Mode = ConfigMode.Cold)]
    public string EventHubNamespace { get; set; } = "";
    [ConfigOption("Logging:EventHub:StartupSeconds", ConfigName = "EVENTHUB_STARTUP_SECONDS", Mode = ConfigMode.Cold)]
    public int EventHubStartupSeconds { get; set; } = 10;
    [ConfigOption("Logging:EventLoggers", ConfigName = "EVENT_LOGGERS", Mode = ConfigMode.Cold)]
    public string EventLoggers { get; set; } = "none";
    [ConfigOption("Logging:LogDateTime", ConfigName = "LOGDATETIME", Mode = ConfigMode.Cold)]
    public bool LogDateTime { get; set; } = false;
    [ConfigOption("Logging:LogFileName", ConfigName = "LOGFILE_NAME", Mode = ConfigMode.Cold)]
    public string LogFileName { get; set; } = "eventslog.json";
    [ConfigOption("Logging:ReuseEvents", Mode = ConfigMode.Cold)]
    public bool ReuseEvents { get; set; } = false;

    // ── Profiles ──
    [ConfigOption("Profiles:RefreshIntervalSecs", Mode = ConfigMode.Cold)]
    public int UserConfigRefreshIntervalSecs { get; set; } = 3600; // 1 hour
    [ConfigOption("Profiles:SoftDeleteTTLMinutes", Mode = ConfigMode.Cold)]
    public int UserSoftDeleteTTLMinutes { get; set; } = 360; // 6 hours

    // ── Security ──
    [ConfigOption("Security:IgnoreSSLCert", ConfigName = "IgnoreSSLCert", Mode = ConfigMode.Cold)]
    public bool IgnoreSSLCert { get; set; } = false;
    // [ConfigOption("Security:OAuthAudience", Mode = ConfigMode.Cold)]
    // public string OAuthAudience { get; set; } = "";
    // [ConfigOption("Security:UseOAuth", Mode = ConfigMode.Cold)]
    // public bool UseOAuth { get; set; } = false;

    // ── Server ──
    [ConfigOption("Server:AuthProviderClass", ConfigName = "AuthProviders", Mode = ConfigMode.Cold)]
    public string AuthProviderClass { get; set; } = "Auth.AzureProvider";
    [ConfigOption("Server:EnvPluginClass", ConfigName = "EnvPluginClass", Mode = ConfigMode.Cold)]
    public string EnvPluginClass { get; set; } = "SimpleL7Proxy.Plugin.AzureConfigPlugin";
    [ConfigOption("Server:GC2InternalSecs", ConfigName = "GC2InternalSecs", Mode = ConfigMode.Cold)]
    public int GC2InternalSecs { get; set; } = 300; // 5 minutes
    [ConfigOption("Server:StreamFlushInterval", ConfigName = "StreamFlushInterval", Mode = ConfigMode.Cold)]
    public int StreamFlushInterval { get; set; } = 250; // 250 milliseconds
    [ConfigOption("Server:MaxQueueLength", Mode = ConfigMode.Cold)]
    public int MaxQueueLength { get; set; } = 1000;
    [ConfigOption("Server:MaxUndrainedEvents", ConfigName = "EVENTHUB_MAX_UNDRAINED_EVENTS", Mode = ConfigMode.Cold)]
    public int MaxUndrainedEvents { get; set; } = 10000;
    [ConfigOption("Server:PollInterval", Mode = ConfigMode.Cold)]
    public int PollInterval { get; set; } = 15000;
    [ConfigOption("Server:PollTimeout", Mode = ConfigMode.Cold)]
    public int PollTimeout { get; set; } = 3000;
    [ConfigOption("Server:RequestPreprocessorPlugins", ConfigName = "RequestPreprocessorPlugins", Mode = ConfigMode.Cold)]
    public string RequestPreprocessorPlugins { get; set; } = "";
    [ConfigOption("Server:Port", Mode = ConfigMode.Cold)]
    public int Port { get; set; } = 8000;
    /// <summary>HttpListener host: <c>+</c> (default, all interfaces), <c>*</c>, <c>localhost</c>, or a canonical IPv4/IPv6 literal.</summary>
    [ConfigOption("Server:ListenerHost", Mode = ConfigMode.Cold)]
    public string ListenerHost { get; set; } = "+";

    /// <summary>
    /// Builds the HttpListener prefix for <paramref name="host"/> and <paramref name="port"/>.
    /// Throws <see cref="FormatException"/> for hosts outside the supported set instead of widening to a wildcard.
    /// </summary>
    public static string ListenerPrefix(string host, int port)
    {
        if (host is "+" or "*" || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return $"http://{host}:{port}/";
        if (IPAddress.TryParse(host, out var ip) &&
            (ip.AddressFamily != AddressFamily.InterNetworkV6 || ip.ScopeId == 0) &&
            string.Equals(ip.ToString(), host, StringComparison.OrdinalIgnoreCase))
            return ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"http://[{ip}]:{port}/" : $"http://{ip}:{port}/";
        throw new FormatException("ListenerHost must be '+', '*', 'localhost', or a canonical IPv4/IPv6 literal without brackets or scope.");
    }
    /// <summary>How often (in seconds) to run cleanup of stale shared iterators.</summary>
    [ConfigOption("Server:SharedIteratorCleanupIntervalSeconds", Mode = ConfigMode.Cold)]
    public int SharedIteratorCleanupIntervalSeconds { get; set; } = 30;
    /// <summary>How long (in seconds) an unused shared iterator lives before cleanup.</summary>
    [ConfigOption("Server:SharedIteratorTTLSeconds", Mode = ConfigMode.Cold)]
    public int SharedIteratorTTLSeconds { get; set; } = 60;
    [ConfigOption("Server:TerminationGracePeriodSeconds", ConfigName = "TERMINATION_GRACE_PERIOD_SECONDS", Mode = ConfigMode.Cold)]
    public int TerminationGracePeriodSeconds { get; set; } = 30;
    [ConfigOption("Server:Workers", Mode = ConfigMode.Cold)]
    public int Workers { get; set; } = 10;

    // ════════════════════════════════════════════════════════════════════
    // Hidden — not published (runtime-derived / parsed / composite)
    // ════════════════════════════════════════════════════════════════════

    // ── Security ──
    [ConfigOption("Security:UseOAuthGov", Mode = ConfigMode.Hidden)]
    public bool UseOAuthGov { get; set; } = false;

    // ── Server ──
    [ConfigOption("Server:UseSharedIterators", Mode = ConfigMode.Hidden)]
    public bool UseSharedIterators { get; set; } = true;

    // ── Parsed from AsyncBlobStorageConfig ──
    [ParsedConfig("AsyncBlobStorageConfig")]
    [ConfigOption("Async:BlobStorageConnectionString", Mode = ConfigMode.Hidden, Sensitive = true)]
    public string AsyncBlobStorageConnectionString { get; set; } = "example-connection-string";
    [ParsedConfig("AsyncBlobStorageConfig")]
    [ConfigOption("Async:BlobStorageUseMI", Mode = ConfigMode.Hidden)]
    public bool AsyncBlobStorageUseMI { get; set; } = true;
    [ParsedConfig("AsyncBlobStorageConfig")]
    [ConfigOption("Async:BlobStorageAccountUri", Mode = ConfigMode.Hidden)]
    public string AsyncBlobStorageAccountUri { get; set; } = "https://mystorageaccount.blob.core.windows.net";

    // ── Parsed from AsyncSBConfig ──
    [ParsedConfig("AsyncSBConfig")]
    [ConfigOption("Async:SBConnectionString", Mode = ConfigMode.Hidden, Sensitive = true)]
    public string AsyncSBConnectionString { get; set; } = "example-sb-connection-string";
    [ParsedConfig("AsyncSBConfig")]
    [ConfigOption("Async:SBQueue", Mode = ConfigMode.Hidden)]
    public string AsyncSBQueue { get; set; } = "requeststatus";
    [ParsedConfig("AsyncSBConfig")]
    [ConfigOption("Async:SBUseMI", Mode = ConfigMode.Hidden)]
    public bool AsyncSBUseMI { get; set; } = false;
    [ParsedConfig("AsyncSBConfig")]
    [ConfigOption("Async:SBNamespace", Mode = ConfigMode.Hidden)]
    public string AsyncSBNamespace { get; set; } = "example-namespace";

    // ── Logging / Telemetry ──
    [ConfigOption("Logging:Level", ConfigName = "LOG_LEVEL", Mode = ConfigMode.Hidden)]
    public string LogLevel { get; set; } = "Information";
    [ConfigOption("Logging:LogToFile", ConfigName = "LOGTOFILE", Mode = ConfigMode.Hidden)]
    public bool LogToFile { get; set; } = false;

    // ── App Config ──
    [ConfigOption("AppConfig:Endpoint", ConfigName = "AZURE_APPCONFIG_ENDPOINT", Mode = ConfigMode.Hidden)]
    public string? AppConfigEndpoint { get; set; }
    [ConfigOption("AppConfig:ConnectionString", ConfigName = "AZURE_APPCONFIG_CONNECTION_STRING", Mode = ConfigMode.Hidden, Sensitive = true)]
    public string? AppConfigConnectionString { get; set; }
    [ConfigOption("AppConfig:Label", ConfigName = "AZURE_APPCONFIG_LABEL", Mode = ConfigMode.Hidden)]
    public string? AppConfigLabel { get; set; }
    [ConfigOption("AppConfig:RefreshIntervalSeconds", ConfigName = "AZURE_APPCONFIG_REFRESH_INTERVAL_SECONDS", Mode = ConfigMode.Hidden)]
    public int AppConfigRefreshIntervalSeconds { get; set; } = 30;

    // ── Transport / Keep-Alive ──
    [ConfigOption("Transport:KeepAliveInitialDelaySecs", ConfigName = "KeepAliveInitialDelaySecs", Mode = ConfigMode.Hidden)]
    public int KeepAliveInitialDelaySecs { get; set; } = 60;
    [ConfigOption("Transport:KeepAlivePingIntervalSecs", ConfigName = "KeepAlivePingIntervalSecs", Mode = ConfigMode.Hidden)]
    public int KeepAlivePingIntervalSecs { get; set; } = 60;
    [ConfigOption("Transport:KeepAliveIdleTimeoutSecs", ConfigName = "KeepAliveIdleTimeoutSecs", Mode = ConfigMode.Hidden)]
    public int KeepAliveIdleTimeoutSecs { get; set; } = 1200;
    [ConfigOption("Transport:EnableMultipleHttp2Connections", ConfigName = "EnableMultipleHttp2Connections", Mode = ConfigMode.Hidden)]
    public bool EnableMultipleHttp2Connections { get; set; } = false;
    [ConfigOption("Transport:MultiConnLifetimeSecs", ConfigName = "MultiConnLifetimeSecs", Mode = ConfigMode.Hidden)]
    public int MultiConnLifetimeSecs { get; set; } = 3600;
    [ConfigOption("Transport:MultiConnIdleTimeoutSecs", ConfigName = "MultiConnIdleTimeoutSecs", Mode = ConfigMode.Hidden)]
    public int MultiConnIdleTimeoutSecs { get; set; } = 300;
    [ConfigOption("Transport:MultiConnMaxConns", ConfigName = "MultiConnMaxConns", Mode = ConfigMode.Hidden)]
    public int MultiConnMaxConns { get; set; } = 4000;

    // ── Metadata ──
    [ConfigOption("Metadata:ContainerApp", ConfigName = "CONTAINER_APP_NAME", Mode = ConfigMode.Hidden)]
    public string ContainerApp { get; set; } = "ContainerAppName";
    [ConfigOption("Metadata:HostName", ConfigName = "Hostname", Mode = ConfigMode.Hidden)]
    public string HostName { get; set; } = "";
    [ConfigOption("Metadata:IDStr", ConfigName = "RequestIDPrefix", Mode = ConfigMode.Hidden)]
    public string IDStr { get; set; } = "S7P";
    [ConfigOption("Metadata:ReplicaName", ConfigName = "CONTAINER_APP_REPLICA_NAME", Mode = ConfigMode.Hidden)]
    public string ReplicaName { get; set; } = "";
    [ConfigOption("Metadata:Revision", ConfigName = "CONTAINER_APP_REVISION", Mode = ConfigMode.Hidden)]
    public string Revision { get; set; } = "revisionID";

    // ── Runtime-derived (no attribute) ──
    public HttpClient? Client { get; set; }
    internal HttpClient? CallerBoundClient { get; set; }
    public bool HealthProbeSidecarEnabled { get; set; } = false;
    public string HealthProbeSidecarUrl { get; set; } = "http://localhost/9000";
    public List<HostConfig> Hosts { get; set; } = [];
    public Dictionary<int, int> PriorityWorkerDict { get; set; } = new() { { 2, 1 }, { 3, 1 } };
    public bool TrackWorkers { get; set; } = true;
    public string CompleteIDstr { get; set; } = "";
    internal HashSet<string> ValidationRequiredHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<string> ValidationDisallowedHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Creates a deep copy of this instance. Scalar properties are copied directly;
    /// collections (List, Dictionary, array) are cloned so the copy is fully independent.
    /// Note: <see cref="Client"/> (HttpClient) is shared, not cloned.
    /// </summary>
    public ProxyConfig DeepClone()
    {
        var clone = (ProxyConfig)MemberwiseClone();

        // Clone collection properties so mutations don't leak between instances.
        clone.AcceptableStatusCodes = (int[])AcceptableStatusCodes.Clone();
        clone.EventModelLabels = new List<string>(EventModelLabels);
        clone.EventEndUserAppIds = new List<string>(EventEndUserAppIds);
        clone.EventFeatureLabels = new List<string>(EventFeatureLabels);
        clone.EventItemKinds = new List<string>(EventItemKinds);
        clone.DebugCallerAppIds = new List<string>(DebugCallerAppIds);
        clone.DependancyHeaders = new List<string>(DependancyHeaders);
        clone.DisallowedHeaders = new List<string>(DisallowedHeaders);
        clone.LogAllRequestHeadersExcept = new List<string>(LogAllRequestHeadersExcept);
        clone.LogAllResponseHeadersExcept = new List<string>(LogAllResponseHeadersExcept);
        clone.LogHeaders = new List<string>(LogHeaders);
        clone.LogToConsole = new List<string>(LogToConsole);
        clone.LogToEvents = new List<string>(LogToEvents);
        clone.LogToAI = new List<string>(LogToAI);
        clone.PriorityKeys = new List<string>(PriorityKeys);
        clone.PriorityValues = new List<int>(PriorityValues);
        clone.RequiredHeaders = new List<string>(RequiredHeaders);
        clone.StripRequestHeaders = new List<string>(StripRequestHeaders);
        clone.StripResponseHeaders = new List<string>(StripResponseHeaders);
        clone.UniqueUserHeaders = new List<string>(UniqueUserHeaders);
        clone.ValidateHeaders = ValidateHeaders.Select(rule => new HeaderValidationRule
        {
            HeaderName = rule.HeaderName,
            MatchType = rule.MatchType,
            AllowedValues = new List<string>(rule.AllowedValues),
            AllowedValuesHeader = rule.AllowedValuesHeader
        }).ToList();
        clone.PriorityWorkerDict = new Dictionary<int, int>(PriorityWorkerDict);
        clone.Hosts = new List<HostConfig>(Hosts);
        clone.ValidationRequiredHeaders = new HashSet<string>(ValidationRequiredHeaders, StringComparer.OrdinalIgnoreCase);
        clone.ValidationDisallowedHeaders = new HashSet<string>(ValidationDisallowedHeaders, StringComparer.OrdinalIgnoreCase);

        return clone;
    }

    /// <summary>
    /// Applies a single configuration field from the incoming settings to this instance.
    /// Looks up <paramref name="configKey"/> in <paramref name="incomingSettings"/>; when absent
    /// or set to the default placeholder, the property is left unchanged.
    /// The caller is expected to seed this instance (e.g. via DeepClone) before calling.
    /// </summary>
    public void ApplyFieldFromEnv(Dictionary<string, string> incomingSettings, string configKey, string propertyName)
    {
        var prop = typeof(ProxyConfig).GetProperty(propertyName) ?? throw new InvalidOperationException($"Unknown ProxyConfig property: {propertyName}");
        var currentValue = prop.GetValue(this);
        var type = prop.PropertyType;

        var incoming = incomingSettings.GetValueOrDefault(configKey);
        var rawIncoming = incoming?.Trim();
        // The response spelling map is ordinal; never turn a malformed entry into a match by trimming it.
        if (propertyName == nameof(EventResponseModelMap) && incoming != null && rawIncoming != ConfigMetadata.DefaultPlaceholder) {
            EventResponseModelMap = incoming;
            return;
        }
        bool hasIncomingValue = !string.IsNullOrEmpty(rawIncoming) && rawIncoming != ConfigMetadata.DefaultPlaceholder;
        if (!hasIncomingValue)
            return;

        object? resolved = type switch
        {
            _ when type == typeof(int)
                => ConfigParser.ReadEnvironmentVariableOrDefault(incomingSettings, configKey, Convert.ToInt32(currentValue)),
            _ when type == typeof(long)
                => ConfigParser.ReadEnvironmentVariableOrDefault(incomingSettings, configKey, Convert.ToInt64(currentValue)),
            _ when type == typeof(double)
                => ConfigParser.ReadEnvironmentVariableOrDefault(incomingSettings, configKey, Convert.ToInt32(currentValue)),
            _ when type == typeof(float)
                => ConfigParser.ReadEnvironmentVariableOrDefault(incomingSettings, configKey, Convert.ToSingle(currentValue)),
            _ when type == typeof(string)
                => ConfigParser.ReadEnvironmentVariableOrDefault(incomingSettings, configKey, (string)currentValue!),
            _ when type == typeof(bool)
                => ConfigParser.ReadEnvironmentVariableOrDefault(incomingSettings, configKey, (bool)currentValue!),
            _ when type == typeof(Uri)
                => Uri.TryCreate(
                       ConfigParser.ReadEnvironmentVariableOrDefault(incomingSettings, configKey, ((Uri)currentValue!).ToString()),
                       UriKind.Absolute,
                       out var parsedUri)
                    ? parsedUri
                    : currentValue,
            _ when type == typeof(List<string>)
                  => ConfigParser.ReadEnvironmentVariableOrDefault(
                      incomingSettings, configKey, string.Join(",", (List<string>)currentValue!)).ToListOfString(),
            _ when type == typeof(List<int>)
                  => ConfigParser.ReadEnvironmentVariableOrDefault(
                      incomingSettings, configKey, string.Join(",", (List<int>)currentValue!)).ToListOfInt(),
            _ when type == typeof(int[])
                => ConfigParser.ReadEnvironmentVariableOrDefault(incomingSettings, configKey, (int[])currentValue!),
            _ when type == typeof(Dictionary<string, string>)
                  => ConfigParser.ReadEnvironmentVariableOrDefault(incomingSettings, configKey,
                      string.Join(",", ((Dictionary<string, string>)currentValue!).Select(kvp => $"{kvp.Key}={kvp.Value}")))
                     .ToListOfString()
                     .KVStringPairs(),
            _ when type == typeof(List<HeaderValidationRule>)
                  => ConfigParser.ParseHeaderValidationRules(
                      ConfigParser.ReadEnvironmentVariableOrDefault(
                          incomingSettings,
                          configKey,
                          ConfigParser.SerializeHeaderValidationRules((List<HeaderValidationRule>)currentValue!))),
            _ when type.IsEnum
                => Enum.TryParse(type, ConfigParser.ReadEnvironmentVariableOrDefault(incomingSettings, configKey, currentValue!.ToString()!), true, out var parsed)
                    ? parsed : currentValue,
            _ => throw new NotSupportedException($"ApplyFieldFromEnv: unsupported property type {type.Name} for {propertyName}")
        };

        if (propertyName == nameof(DebugCallerAppIds) && resolved is List<string> ids &&
            ids.Any(id => !Guid.TryParseExact(id, "D", out var parsed) || parsed == Guid.Empty))
            throw new FormatException("DebugCallerAppIds must contain only nonempty, hyphenated application GUIDs.");
        if (propertyName == nameof(ListenerHost) && resolved is string listenerHost)
            _ = ListenerPrefix(listenerHost, Port);

        prop.SetValue(this, resolved);
        if (string.Equals(propertyName, nameof(RequiredHeaders), StringComparison.Ordinal))
        {
            ValidationRequiredHeaders.Clear();
        }
        else if (string.Equals(propertyName, nameof(DisallowedHeaders), StringComparison.Ordinal))
        {
            ValidationDisallowedHeaders.Clear();
        }
    }
}