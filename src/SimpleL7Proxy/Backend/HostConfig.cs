using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;

using SimpleL7Proxy.Auth;
using SimpleL7Proxy.Config;

namespace SimpleL7Proxy.Backend
{

  /// <summary>
  /// Handles configuration and token management for a single backend host.
  /// </summary>
  public class HostConfig
  {
    private static ILogger? _logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    private static IServiceProvider? _serviceProvider;
    public IBackendTokenProvider? _tokenProvider;
    private ICircuitBreaker? _circuitBreaker;
    public Guid Guid { get; } = Guid.NewGuid();
    public string ConfigKey { get; }
    public System.Collections.Frozen.FrozenSet<Guid>? Callers => ParsedConfig.Callers;
    private ParsedConfig ParsedConfig { get; set; }
    public string Audience => ParsedConfig.Audience;
    public string AuthProvider => ParsedConfig.AuthProvider;
    public string ApiKey => ParsedConfig.ApiKey;
    public string ApiKeyHeader => ParsedConfig.ApiKeyHeader;
    public IReadOnlyList<int> AcceptablePriorities => ParsedConfig.AcceptablePriorities;

    public HostModeEnum Mode => ParsedConfig.Mode;
    public bool DirectMode => Mode == HostModeEnum.Direct;
    public bool IndirectMode => Mode == HostModeEnum.Indirect;
    public string Host => ParsedConfig.Host;
    public string Hostname => ParsedConfig.Hostname;
    public string? IpAddr => ParsedConfig.IpAddr;
    public string PartialPath => ParsedConfig.PartialPath;
    public int PriorityGroup => ParsedConfig.PriorityGroup;
    public string ProbePath => ParsedConfig.ProbePath;
    public string Processor => ParsedConfig.Processor;
    public bool StripPrefix => ParsedConfig.StripPrefix;
    public AuthModeEnum AuthMode => ParsedConfig.AuthMode;
    public bool UsesRetryAfter => ParsedConfig.UsesRetryAfter;
    public string Via => ParsedConfig.Via;
    public string Protocol { get; private set; }
    public int Port { get; private set; }
    // Cached path matching properties for performance
    private readonly bool _isCatchAllPath;
    private readonly string? _normalizedPartialPath;
    private readonly bool _isWildcardPath;
    private readonly string? _wildcardPrefix;

    public string Url => ParsedConfig.Host;
    public string ProbeUrl { get; set; }
    private string? _frozenHash;

    /// <summary>
    /// Computes a deterministic SHA256 hash over all configuration-relevant fields.
    /// Two <see cref="HostConfig"/> instances with identical configuration will
    /// produce the same hash regardless of runtime state (Guid, circuit breaker, etc.).
    /// </summary>
    public string Hash()
    {
        // Order must stay stable — append every ParsedConfig field.
        var sb = new StringBuilder(512);
        sb.Append(ConfigKey).Append('|');
        sb.Append(Audience).Append('|');
        sb.Append(AuthProvider).Append('|');
        sb.Append(Mode).Append('|');
        sb.Append(Host).Append('|');
        sb.Append(Hostname).Append('|');
        sb.Append(IpAddr ?? string.Empty).Append('|');
        sb.AppendJoin(':', AcceptablePriorities).Append('|');
        sb.Append(PartialPath).Append('|');
        sb.Append(PriorityGroup).Append('|');
        sb.Append(ProbePath).Append('|');
        sb.Append(Processor ?? string.Empty).Append('|');
        sb.Append(StripPrefix).Append('|');
        sb.Append(AuthMode).Append('|');
        sb.Append(ApiKey ?? string.Empty).Append('|');
        sb.Append(ApiKeyHeader ?? string.Empty).Append('|');
        sb.Append(UsesRetryAfter).Append('|');
        sb.Append(Via);
        if (Callers is not null)
          sb.Append("|callers=").AppendJoin('|', Callers.Order());

        Span<byte> hashBytes = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()), hashBytes);
        return Convert.ToHexStringLower(hashBytes);
    }

    /// <summary>
    /// Snapshots the current <see cref="Hash"/> so it can be retrieved later
    /// via <see cref="FrozenHash"/> without recomputing.
    /// Call this once after construction when the configuration is final.
    /// </summary>
    public void FreezeHash() => _frozenHash = Hash();

    /// <summary>
    /// Returns the hash captured by <see cref="FreezeHash"/>, or <c>null</c>
    /// if <see cref="FreezeHash"/> has not been called yet.
    /// </summary>
    public string? FrozenHash => _frozenHash;

    /// <summary>
    /// Whether <see cref="Activate"/> has been called (circuit breaker created).
    /// </summary>
    public bool IsActivated => _circuitBreaker is not null;

    /// <summary>
    /// Whether this host has been marked for spin-down.
    /// A spinning-down host is no longer part of the active snapshot but may
    /// still be referenced by in-flight workers holding an old snapshot.
    /// Once all in-flight work drains, the host can be reclaimed by GC.
    /// </summary>
    public bool IsSpinningDown { get; private set; }

    /// <summary>
    /// UTC timestamp when <see cref="SpinDown"/> was called, or <c>null</c>
    /// if the host is still active.
    /// </summary>
    public DateTime? SpinDownTime { get; private set; }

    /// <summary>
    /// Marks this host for graceful spin-down. The circuit breaker stops
    /// accepting new status tracking, and the host will no longer be selected
    /// for new requests.  In-flight requests on old snapshots continue
    /// to completion.
    /// </summary>
    public void SpinDown()
    {
        if (IsSpinningDown) return;
        IsSpinningDown = true;
        SpinDownTime = DateTime.UtcNow;

        // Remove this host's circuit breaker from global counters.
        // Deregister() is itself idempotent, but we only reach here once
        // because of the IsSpinningDown guard above.
        _circuitBreaker?.Deregister();
    }

    /// <summary>
    /// Creates the circuit breaker and other expensive runtime resources.
    /// Call this after the dedup check — only for configs that will actually
    /// be used.  Safe to call multiple times (no-op after first call).
    /// </summary>
    public void Activate()
    {
        if (_circuitBreaker is not null) return;

        if (_serviceProvider == null)
            throw new InvalidOperationException("HostConfig service provider not initialized. Call Initialize first.");

        _tokenProvider = _serviceProvider.GetServices<IBackendTokenProvider>()
            .FirstOrDefault(provider => provider.GetType().Name.Equals(AuthProvider, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"IBackendTokenProvider '{AuthProvider}' is not registered in the DI container.");

        RegisterWithTokenProvider();
        OAuth2Token().ConfigureAwait(false).GetAwaiter().GetResult();

        _circuitBreaker = _serviceProvider.GetService<ICircuitBreaker>()
            ?? throw new InvalidOperationException("ICircuitBreaker service not registered in DI container.");

        _circuitBreaker.ID = ParsedConfig.Host;
        _circuitBreaker.TrackRetryAfter = UsesRetryAfter;
    }

    private ICircuitBreaker CircuitBreaker =>
        _circuitBreaker ?? throw new InvalidOperationException(
            $"HostConfig for '{Host}' has not been activated. Call Activate() before using circuit breaker.");

    /// <summary>
    /// Tracks status for circuit breaker
    /// </summary>
    public void TrackStatus(int code, bool wasFailure, string state, HttpResponseHeaders? responseHeaders = null) =>
      CircuitBreaker.TrackStatus(code, wasFailure, state, responseHeaders);

    /// <summary>
    /// Checks if this host's circuit breaker is in failed state
    /// </summary>
    public int HCGetBackpressureDelay() => CircuitBreaker.GetBackpressureDelay();
    public int GetMsToNextRetry() => CircuitBreaker.GetMsToNextRetry();
    public string GetCircuitBreakerStatusString() => CircuitBreaker.GetCircuitBreakerStatusString();

    /// <summary>
    /// Initializes the HostConfig with required dependencies
    /// </summary>
    public static void Initialize(ILogger logger, IServiceProvider serviceProvider)
    {
      //_tokenProvider = tokenProvider;
      _logger = logger;
      _serviceProvider = serviceProvider;
    }

    // Can pass in hostname  and probepath
    // or
    // hostname=host=<host:port>;probe=<path>;mode=<direct|apim|indirect>;ipaddress=<ipaddress>;path=<partialpath>;usesretryafter=<true|false>
    // Comma-delimited key/value pairs are also accepted.
    /// <summary>
    /// Constructs a BackendHostConfig from a hostname and optional probe path.
    /// </summary>
    public HostConfig(string hostname, string? probepath = "", string? ip = null, string? configKey = null)//, string? audience = "")
    {
      ConfigKey = configKey?.Trim() ?? string.Empty;

      // were legacy oauth settings set?
      var envUseOauth = Environment.GetEnvironmentVariable("UseOAuth")?.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) ?? false;
      var envAudience = Environment.GetEnvironmentVariable("OAuthAudience")?.Trim();

      _logger?.LogDebug("[CONFIGS] Configuring backend host: {hostname}", hostname);
      ParsedConfig = TryParseConfig(hostname, probepath, ip, envUseOauth, envAudience ?? string.Empty);

      if (!ParsedConfig.Enabled)
      {
        _logger?.LogDebug("[CONFIGS] Host {Host} is disabled", ParsedConfig.Host);
        throw new HostConfigDisabledException(ParsedConfig.Host);
      }

      // parse the host, protocol and port
      Uri uri = new Uri(ParsedConfig.Host);
      Protocol = uri.Scheme;
      Port = uri.Port;

      // Pre-compute path matching properties for performance
      var trimmedPath = PartialPath?.Trim();
      _isCatchAllPath = string.IsNullOrEmpty(trimmedPath) || trimmedPath == "/" || trimmedPath == "/*";

      if (Mode == HostModeEnum.Apim)
      {
        string hostOrIp = string.IsNullOrEmpty(IpAddr) ? Hostname : IpAddr;
        _logger?.LogDebug("Making probe url with Protocol: {Protocol} Host: {Host} Port: {Port} ProbePath: {ProbePath}",
            Protocol, hostOrIp, Port, ProbePath);
        ProbeUrl = WebUtility.UrlDecode(new UriBuilder(Protocol, hostOrIp, Port, ProbePath).Uri.AbsoluteUri);
      }
      else
      {
        ProbeUrl = String.Empty;
      }

      if (!_isCatchAllPath)
      {
        _normalizedPartialPath = trimmedPath!.TrimStart('/');
        _isWildcardPath = _normalizedPartialPath.EndsWith("/*");
        _wildcardPrefix = _isWildcardPath ? _normalizedPartialPath.Substring(0, _normalizedPartialPath.Length - 2) : null;
      }

      if (DirectMode)
      {
        _logger?.LogDebug("[CONFIGS] ✓ Direct host configured: {Host} | Path: {PartialPath}", Host, PartialPath);
        probepath = String.Empty;
      }
      else if (IndirectMode)
      {
        _logger?.LogDebug("[CONFIGS] ✓ Indirect host configured: {Host} | Via: {Via}", Host, Via);
      }
      else
      {
        _logger?.LogDebug("[CONFIGS] ✓ APIM  host configured: {Host} | Probe: /{ProbePath}", Host, ProbePath);
      }
    }


    private static ParsedConfig TryParseConfig(string hostname, string? probepath, string? ip, bool useOauth, string audience = "")
    /// <summary>
    /// Parses a backend configuration string into a ParsedConfig struct.
    /// </summary>
    {
      var result = new ParsedConfig
      {
        Host = hostname,
        ProbePath = probepath?.TrimStart('/') ?? "echo/resource?param1=sample",
        Mode = HostModeEnum.Apim,
        Enabled = true,
        IpAddr = ip ?? "",
        AcceptablePriorities = [],
        PartialPath = "/",
        PriorityGroup = 1,
        StripPrefix = true,
        AuthMode = useOauth ? AuthModeEnum.OAuth2 : AuthModeEnum.None,
        Audience = audience,
        AuthProvider = "AzureProvider",
        ApiKey = "",
        ApiKeyHeader = "api-key",
        UsesRetryAfter = true,
        Via = ""
      };

      if (hostname.Contains(';') || hostname.Contains(','))
      {
        var configDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var part in hostname.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
          var splitIndex = part.IndexOf('=');
          if (splitIndex <= 0 || splitIndex >= part.Length - 1)
            throw new UriFormatException($"Invalid backend host configuration part: {part}");

          var key = part[..splitIndex].Trim();
          var value = part[(splitIndex + 1)..].Trim();
          if (key.Equals("callers", StringComparison.OrdinalIgnoreCase) && configDict.ContainsKey(key))
            throw new UriFormatException("Duplicate callers setting.");
          configDict[key] = value;
        }

        foreach (var kvp in configDict)
        {
          switch (kvp.Key.ToLowerInvariant())
          {
            case "callers":
              result.Callers = PathRouteDefinition.ParseCallers(kvp.Value);
              break;
            case "acceptablepriorities":
              if (kvp.Value == "*")
              {
                result.AcceptablePriorities = [];
                break;
              }

              var priorities = new SortedSet<int>();
              foreach (var priorityValue in kvp.Value.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
              {
                if (!int.TryParse(priorityValue, out var priority) || priority <= 0)
                  throw new UriFormatException($"Invalid acceptablePriorities value: {kvp.Value}");
                priorities.Add(priority);
              }

              if (priorities.Count == 0)
                throw new UriFormatException($"Invalid acceptablePriorities value: {kvp.Value}");
              result.AcceptablePriorities = [.. priorities];
              break;
            case "audience":
              result.Audience = kvp.Value;
              break;
            case "authprovider":
              result.AuthProvider = kvp.Value;
              break;
            case "api_key":
            case "api-key":
              result.ApiKey = kvp.Value;
              result.AuthMode = AuthModeEnum.ApiKey;
              break;
            case "api-key-header":
              result.ApiKeyHeader = kvp.Value;
              break;
            case "enabled":
                result.Enabled = kvp.Value.Equals("true", StringComparison.OrdinalIgnoreCase);
              break;
            case "host":
              result.Host = NormalizeHostUrl(kvp.Value);
              break;
            case "ipaddress":
              result.IpAddr = kvp.Value;
              break;
            case "mode":
              result.Mode = kvp.Value.ToLowerInvariant() switch
              {
                "apim" => HostModeEnum.Apim,
                "direct" => HostModeEnum.Direct,
                "indirect" => HostModeEnum.Indirect,
                _ => throw new UriFormatException($"Invalid backend host mode: {kvp.Value}")
              };
              break;
            case "path":
              result.PartialPath = kvp.Value;
              break;
            case "prioritygroup":
              if (!int.TryParse(kvp.Value, out var priorityGroup) || priorityGroup <= 0)
                throw new UriFormatException($"Invalid priorityGroup value: {kvp.Value}");
              result.PriorityGroup = priorityGroup;
              break;
            case "probe":
              result.ProbePath = kvp.Value;
              break;
            case "processor":
              result.Processor = kvp.Value;
              break;
            case "stripprefix":
            case "strippathprefix":
              result.StripPrefix = kvp.Value.Equals("true", StringComparison.OrdinalIgnoreCase);
              break;
            case "useoauth":
            case "usemi":
              if (kvp.Value.Equals("true", StringComparison.OrdinalIgnoreCase))
              {
                result.AuthMode = AuthModeEnum.OAuth2;
              }
              break;
            case "useretryafter":
            case "retryafter":
              result.UsesRetryAfter = kvp.Value.Equals("true", StringComparison.OrdinalIgnoreCase);
              break;
            case "via":
              result.Via = kvp.Value.Trim();
              break;
            default:
              throw new UriFormatException($"Invalid backend host configuration key: {kvp.Key}");
          }

        }
      }

      if (result.Mode == HostModeEnum.Indirect && string.IsNullOrWhiteSpace(result.Via))
        throw new UriFormatException("mode=indirect requires via=Host_<gateway>.");
      if (result.Mode != HostModeEnum.Indirect && !string.IsNullOrWhiteSpace(result.Via))
        throw new UriFormatException("via is only valid when mode=indirect.");

      result.Hostname = result.Host;
      if (result.Mode != HostModeEnum.Apim)
        result.ProbePath = "";

      if (result.Mode == HostModeEnum.Direct)
      {
        if (string.IsNullOrEmpty(result.Processor))
        {
          result.Processor = StreamProcessor.StreamProcessorFactory.DEFAULT_PROCESSOR;
        }
      }
      
      return result;
    }

    public bool AcceptsPriority(int priority) =>
      ParsedConfig.AcceptablePriorities.Length == 0 || Array.BinarySearch(ParsedConfig.AcceptablePriorities, priority) >= 0;

    public void RegisterWithTokenProvider()
    {
      if (AuthMode == AuthModeEnum.OAuth2 && !string.IsNullOrEmpty(Audience))
      {
        _tokenProvider!.AddAudience(Audience);
      }
    }

    /// <summary>
    /// Normalizes a host URL by ensuring it has a protocol and removing trailing slashes.
    /// </summary>
    /// <param name="hostValue">The raw host value from configuration</param>
    /// <returns>Normalized host URL</returns>
    private static string NormalizeHostUrl(string hostValue)
    {
      ArgumentException.ThrowIfNullOrWhiteSpace(hostValue, nameof(hostValue));

      ReadOnlySpan<char> normalized = hostValue.AsSpan().Trim();

      // Ensure protocol is present
      if (!normalized.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
          !normalized.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
      {
        return string.Concat("https://", normalized.TrimEnd('/'));
      }

      // Remove trailing slashes using span
      return normalized.TrimEnd('/').ToString();
    }
    
    /// <summary>
    /// Gets the current OAuth2 token for this backend host.
    /// </summary>
    public async Task<string> OAuth2Token()
    {
      if (AuthMode != AuthModeEnum.OAuth2 || string.IsNullOrEmpty(Audience) || _tokenProvider == null)
        return string.Empty;

      return await _tokenProvider.OAuth2Token(Audience).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds the destination URL for a request to this backend host.
    /// </summary>
    public string BuildDestinationUrl(string requestPath, bool preserveEscapedQuery = false)
    {
      if (preserveEscapedQuery)
      {
        var index = requestPath.IndexOf('?');
        return new UriBuilder(Url) {
          Path = index < 0 ? requestPath : requestPath[..index],
          Query = index < 0 ? string.Empty : requestPath[index..]
        }.Uri.AbsoluteUri;
      }
      var urlWithPath = new UriBuilder(Url) { Path = requestPath }.Uri.AbsoluteUri;
      return WebUtility.UrlDecode(urlWithPath);
    }

    /// <summary>
    /// Determines if this host supports the given request path and returns the path with prefix removed.
    /// This method is used for specific path matching only - catch-all paths are handled separately.
    /// - Exact paths like "/api" match exactly and as prefixes (e.g., "/api/c1/foo")
    /// - Paths ending with "/*" like "/api/*" match as prefixes
    /// </summary>
    /// <param name="requestPath">The request path to check against this host's PartialPath</param>
    /// <param name="strippedPath">Output: the request path with the matched prefix removed</param>
    /// <returns>True if this host supports the request path, false otherwise</returns>
    public PathMatchResult SupportsPath(string requestPath)
    {
        // Skip catch-all paths - these are handled separately in FilterHostsByPath
        if (_isCatchAllPath)
        {
            return PathMatchResult.NoMatch(requestPath);
        }

        // Split path and query using span to avoid allocations
        ReadOnlySpan<char> pathSpan = requestPath.AsSpan();
        int queryIndex = pathSpan.IndexOf('?');
        ReadOnlySpan<char> path = queryIndex >= 0 ? pathSpan.Slice(0, queryIndex) : pathSpan;
        ReadOnlySpan<char> query = queryIndex >= 0 ? pathSpan.Slice(queryIndex) : ReadOnlySpan<char>.Empty;
        
        // Normalize request path for comparison (trim leading slashes)
        ReadOnlySpan<char> normalizedPath = path.TrimStart('/');

        // If host path ends with /*, treat it as a prefix match
        if (_isWildcardPath)
        {
            if (string.IsNullOrEmpty(_wildcardPrefix) || 
                normalizedPath.StartsWith(_wildcardPrefix.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                // When StripPrefix is false, match but keep the original path
                if (!StripPrefix)
                {
                    return PathMatchResult.Match(requestPath);
                }
                // Strip the wildcard prefix
                if (!string.IsNullOrEmpty(_wildcardPrefix))
                {
                    var remaining = normalizedPath.Slice(_wildcardPrefix.Length).TrimStart('/');
                    return PathMatchResult.Match(string.Concat("/", remaining, query));
                }
                return PathMatchResult.Match(requestPath);
            }
            return PathMatchResult.NoMatch(requestPath);
        }

        // Exact path match
        if (normalizedPath.Equals(_normalizedPartialPath.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            if (!StripPrefix)
            {
                return PathMatchResult.Match(requestPath);
            }
            return PathMatchResult.Match(query.IsEmpty ? "/" : string.Concat("/", query));
        }

        // Prefix match: "/api" should match "/api/c1/foo" 
        if (!string.IsNullOrEmpty(_normalizedPartialPath))
        {
            var prefixSpan = _normalizedPartialPath.AsSpan();
            
            if (normalizedPath.StartsWith(prefixSpan, StringComparison.OrdinalIgnoreCase))
            {
                if (normalizedPath.Length == prefixSpan.Length || 
                    normalizedPath[prefixSpan.Length] == '/')
                {
                    if (!StripPrefix)
                    {
                        return PathMatchResult.Match(requestPath);
                    }
                    var remaining = normalizedPath.Slice(prefixSpan.Length).TrimStart('/');
                    return PathMatchResult.Match(string.Concat("/", remaining, query));
                }
            }
        }

        return PathMatchResult.NoMatch(requestPath);
    }
  }
}
