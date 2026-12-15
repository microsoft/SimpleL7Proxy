using System.Diagnostics;
using System.Globalization;
using System.Net;
using Microsoft.Extensions.Options;
using System.Text;
using Azure.Core;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using System.Threading;
using System.Collections.Concurrent;

using SimpleL7Proxy.Config;
using SimpleL7Proxy.Events;
using SimpleL7Proxy.Backend.Iterators;

namespace SimpleL7Proxy.Backend;

// This code has 3 objectives:  
// * Check the status of each backend host and measure its latency
// * Filter the active hosts based on the success rate
// * Fetch the OAuth2 token and refresh it 100ms minutes before it expires
public class EndpointMonitorService : BackgroundService, IEndpointMonitorService, IReadinessParticipant
{
  public ReadinessParticipantEnum Participant => ReadinessParticipantEnum.Backends;
  public ReadinessRegistry Readiness { get; }
  private List<BaseHostHealth> _activeHosts;
  private readonly IHostHealthCollection _backendHostCollection;

  /// <summary>
  /// All registered hosts from the current snapshot.
  /// Always reads the latest snapshot — safe for concurrent access.
  /// </summary>
  private List<BaseHostHealth> _backendHosts => _backendHostCollection.Current.Hosts;

  private readonly ProxyConfig _options;
  private static readonly bool _debug = false;

  private static double _successRate;
  private static DateTime _lastStatusDisplay = DateTime.Now - TimeSpan.FromMinutes(10);  // Force display on first run
  private static DateTime _lastGCTime = DateTime.Now;
  private readonly ICircuitBreaker _circuitBreaker;

  private CancellationTokenSource _cancellationTokenSource;
  private CancellationToken _cancellationToken;

  public int EMSGetBackpressureDelay() => _circuitBreaker.GetBackpressureDelay();

  private readonly IEventClient _eventClient;
  private readonly ISharedIteratorRegistry? _sharedIteratorRegistry;
  private List<Guid> _lastLatencyOrder = new();

  // Reusable ProxyEvent instances for backend poller to reduce allocations
  private readonly ProxyEvent _statusEvent = new ProxyEvent(25);  // 4 fixed (Timestamp, LoadBalanceMode, ActiveHostsCount, SuccessRate) + 7*N per host (assumes ~3 hosts)
  private readonly ProxyEvent _probeEvent = new ProxyEvent(6);  // ProxyHost, Backend-Host, Port, Path, Code, Latency/Timeout


  //CancellationTokenSource workerCancelTokenSource = new CancellationTokenSource();
  private readonly ILogger<EndpointMonitorService> _logger;
  private static readonly ProxyEvent staticEvent = new ProxyEvent() { Type = EventType.Backend };
  //public Backends(List<BackendHost> hosts, HttpClient client, int interval, int successRate)
  public EndpointMonitorService(
      IOptions<ProxyConfig> options,
      [FromKeyedServices(nameof(EndpointMonitorService))]
      ICircuitBreaker circuitBreaker,
      IHostHealthCollection backendHostCollection, //
      IHostApplicationLifetime appLifetime,               //
      IEventClient? eventClient,
      CancellationTokenSource cancellationTokenSource,    //
      ILogger<EndpointMonitorService> logger,
      ReadinessRegistry readiness,
      ISharedIteratorRegistry? sharedIteratorRegistry = null)
  {
    if (options == null) throw new ArgumentNullException(nameof(options));
    if (options.Value == null) throw new ArgumentNullException(nameof(options.Value));
    if (options.Value.Hosts == null) throw new ArgumentNullException(nameof(options.Value.Hosts));
    if (options.Value.Client == null) throw new ArgumentNullException(nameof(options.Value.Client));
    ArgumentNullException.ThrowIfNull(backendHostCollection, nameof(backendHostCollection));
    ArgumentNullException.ThrowIfNull(appLifetime, nameof(appLifetime));
    ArgumentNullException.ThrowIfNull(cancellationTokenSource, nameof(cancellationTokenSource));
    ArgumentNullException.ThrowIfNull(logger, nameof(logger));
    ArgumentNullException.ThrowIfNull(eventClient, nameof(eventClient));
    ArgumentNullException.ThrowIfNull(circuitBreaker, nameof(circuitBreaker));
    ArgumentNullException.ThrowIfNull(readiness, nameof(readiness));

    Readiness = readiness;

    //    appLifetime.ApplicationStopping.Register(OnApplicationStopping);

    _eventClient = eventClient;
    _circuitBreaker = circuitBreaker;
    _sharedIteratorRegistry = sharedIteratorRegistry;
    _backendHostCollection = backendHostCollection;
    _options = options.Value;
    _logger = logger;

    _cancellationTokenSource = cancellationTokenSource;
    _cancellationToken = _cancellationTokenSource.Token;


    var bo = options.Value; // Access the IBackendOptions instance

    _options = bo;
    _activeHosts = [];
    _successRate = bo.SuccessRate / 100.0;

    // Hosts are staged and activated by ConfigBootstrapper.RegisterBackends

    _logger.LogDebug("[STARTUP] Backend health-polling service created");

  }

  public Task Stop()
  {
    _logger.LogInformation("[SHUTDOWN] ⏹  Backend health poller stopping");
    _cancellationTokenSource.Cancel();

    return ExecuteTask ?? Task.CompletedTask;
  }


  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    await Run();
  }

  public List<BaseHostHealth> GetActiveHosts() => _activeHosts;
  public int ActiveHostCount() => _activeHosts.Count;
  public int EnabledHostCount() => _backendHosts.Count;
  public List<BaseHostHealth> GetHosts() => _backendHosts;
  public HostCollectionSnapshot RoutingSnapshot => _backendHostCollection.Current;

  public List<BaseHostHealth> GetSpecificPathHosts()
  {
    return _backendHostCollection.Current.SpecificPathHosts;
  }

  public List<BaseHostHealth> GetCatchAllHosts()
  {
    return _backendHostCollection.Current.CatchAllHosts;
  }
  public PathRouteMatch? MatchRoute(string requestPath)
  {
    return _backendHostCollection.Current.MatchRoute(requestPath);
  }
  public Task WaitForStartupAsync()
  {
    var start = DateTime.Now;
    var startTimer = DateTime.Now;

    // Wait for the backend poller to start or until the timeout is reached. Make sure that if a token is required, it is available.
    var tasksToWait = _backendHosts.Select(host => host.Config.OAuth2Token()).ToArray();

    // await all tasks to complete or timeout after 10 seconds

    return Task.WhenAll(tasksToWait);
  }

  private readonly Dictionary<string, bool> currentHostStatus = [];
  private bool _readyOnce;
  private async Task Run()
  {
    try
    {
      using var _client = CreateHttpClient();
      var intervalTime = TimeSpan.FromMilliseconds(_options.PollInterval).ToString(@"hh\:mm\:ss");
      var timeoutTime = TimeSpan.FromMilliseconds(_options.PollTimeout).ToString(@"hh\:mm\:ss\.fff");
      _logger.LogInformation($"[POLLER ] ✓ Backend health poller started — polling every {intervalTime}, healthy threshold: {_successRate}, probe timeout: {timeoutTime}");

      _client.Timeout = TimeSpan.FromMilliseconds(_options.PollTimeout);

      using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_options.PollInterval));
      // Run first poll immediately, then wait on timer
      bool firstRun = true;
      while (!_cancellationToken.IsCancellationRequested)
      {
        try
        {
          if (!firstRun)
          {
            if (!await timer.WaitForNextTickAsync(_cancellationToken).ConfigureAwait(false))
              break;
          }
          firstRun = false;

          await UpdateHostStatus(_client);
          FilterActiveHosts();

          if (!_readyOnce && _activeHosts.Count > 0)
          {
            this.RegisterReady();
            _readyOnce = true;
          }

          if ((DateTime.Now - _lastStatusDisplay).TotalSeconds > 60)
          {
            DisplayHostStatus();
          }
        }
        catch (OperationCanceledException)
        {
          _logger.LogInformation("[SHUTDOWN] ⏹  Backend health poller cancelled — draining");
          break;
        }
        catch (Exception e)
        {
          _logger.LogError(e, "[POLLER ] ⚠ Backend health poller hit an error — retrying next cycle");
        }
      }

      _logger.LogInformation("[SHUTDOWN] ⏹  Backend health poller stopped");
    }
    catch (Exception ex)
    {
      // Catch any unhandled exceptions to prevent background service from crashing the host
      _logger.LogError(ex, "[SERVICE] ✗ Backend health poller crashed — service stopping");
      throw; // Rethrow to let the host know the background service failed, but at least we logged it
    }
  }

  private HttpClient CreateHttpClient()
  {
    if (Environment.GetEnvironmentVariable("IgnoreSSLCert")?.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) == true)
    {
      var handler = new HttpClientHandler
      {
        ServerCertificateCustomValidationCallback = (message, cert, chain, errors) => true
      };
      return new HttpClient(handler);
    }
    else
    {
      return new HttpClient();
    }
  }

  private async Task<bool> UpdateHostStatus(HttpClient _client)
  {
    var _statusChanged = false;

    if (_backendHosts == null || _backendHosts.Count == 0)
    {
      return _statusChanged;
    }

    foreach (var host in _backendHosts)
    {
      host.ResetStatus();
      var currentStatus = await GetHostStatus(host, _client);
      bool statusChanged = !currentHostStatus.ContainsKey(host.Host) || currentHostStatus[host.Host] != currentStatus;

      currentHostStatus[host.Host] = currentStatus;
      host.AddCallSuccess(currentStatus);

      if (statusChanged)
      {
        _statusChanged = true;
      }
    }

    if (_debug)
      _logger.LogDebug("Returning status changed: " + _statusChanged);

    return _statusChanged;
  }

  private async Task<bool> GetHostStatus(BaseHostHealth host, HttpClient client)
  {
    // Skip probing for non-probeable hosts
    if (!host.SupportsProbing)
    {
      // Non-probeable hosts are always considered healthy
      return true;
    }

    // Cast to probeable host to access probe-specific properties
    var probeableHost = (ProbeableHostHealth)host;

    double latency = 0;
    _probeEvent.Clear();
    _probeEvent["ProxyHost"] = _options.HostName;
    _probeEvent["Backend-Host"] = host.Host;
    _probeEvent["Port"] = host.Port.ToString();
    _probeEvent["Path"] = probeableHost.ProbePath;
    _probeEvent.Type = EventType.Poller;

    try
    {
      if (_debug)
      {
        string eventMessage = $"Checking host: {host.Host} Hostname: {host.Hostname}  Probe: {probeableHost.ProbeUrl}";
        staticEvent.WriteOutput(eventMessage);
      }

      using var request = new HttpRequestMessage(HttpMethod.Get, probeableHost.ProbeUrl);
      switch (host.Config.AuthMode)
      {
        case AuthModeEnum.OAuth2:
          string token = await host.Config.OAuth2Token().ConfigureAwait(false);
          request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
          break;
        case AuthModeEnum.ApiKey:
          request.Headers.Add(host.Config.ApiKeyHeader, host.Config.ApiKey);
          break;
      }

      var stopwatch = Stopwatch.StartNew();

      try
      {
        // send and read the entire response
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _cancellationToken);

        _probeEvent["Code"] = response.StatusCode.ToString();

        // CRITICAL: Drain the response body to allow connection reuse
        // Without this, undrained responses accumulate and leak memory
        if (response.Content != null)
        {
          await response.Content.ReadAsByteArrayAsync(_cancellationToken);
        }

        // If the response is successful, add the host to the active hosts
        _probeEvent["Success"] = response.IsSuccessStatusCode.ToString();
        return response.IsSuccessStatusCode;
      }
      finally
      {
        stopwatch.Stop();
        latency = stopwatch.Elapsed.TotalMilliseconds;

        // Update the host with the new latency
        host.AddLatency(latency);
        _probeEvent["Latency"] = latency.ToString() + " ms";
      }
    }
    catch (UriFormatException e)
    {
      // WriteOutput($"Poller: Could not check probe: {e.Message}");
      _probeEvent.Type = EventType.Exception;
      _probeEvent.Exception = e;
      //"S7P-Uri Format Exception";
      _probeEvent["Code"] = "-";
    }
    catch (System.Threading.Tasks.TaskCanceledException)
    {
      // Probe timeout is a normal operational signal — host is slow/down.
      // Not an exception; the circuit breaker handles it via AddCallSuccess(false).
      _probeEvent.Type = EventType.Poller;
      _probeEvent["Code"] = "Timeout";
      _probeEvent["Timeout"] = client.Timeout.TotalMilliseconds.ToString();
 

      _circuitBreaker.TrackStatus(408, true, "ProbeTimeout");
    }
    catch (HttpRequestException e)
    {
      // WriteOutput($"Poller: Host {host.host} is down with exception: {e.Message}");
      _probeEvent.Type = EventType.Exception;
      _probeEvent.Exception = e;
      _probeEvent["Code"] = "-";
    }
    catch (OperationCanceledException)
    {
      // Handle the cancellation request (e.g., break the loop, log the cancellation, etc.)
      staticEvent.WriteOutput("Poller: Stopping the server.");
      throw; // Exit the loop
    }
    catch (System.Net.Sockets.SocketException e)
    {
      // WriteOutput($"Poller: Host {host.host} is down:  {e.Message}");
      _probeEvent.Type = EventType.Exception;
      _probeEvent.Exception = e;
      _probeEvent["Code"] = "-";
    }
    catch (Exception e)
    {
      // Program.telemetryClient?.TrackException(e);
      // WriteErrorOutput($"Poller: Error: {e.Message}");
      _probeEvent.Type = EventType.Exception;
      _probeEvent.Exception = e;
      _probeEvent["Code"] = "-";
    }
    finally
    {
      _probeEvent.SendEvent();
    }

    return false;
  }

  // Filter the active hosts based on the success rate
  private void FilterActiveHosts()
  {
    var newActiveHosts = _backendHosts
            .Where(h => h.SuccessRate() >= _successRate)
            .Select(h =>
            {
              h.AverageLatencyMs = h.AverageLatency();
              return h;
            })
            .ToList();

    // Check if the host list actually changed before invalidating cache
    bool hostsChanged = !AreHostListsEqual(_activeHosts, newActiveHosts);

    _activeHosts = newActiveHosts;

    if (hostsChanged)
    {
      InvalidateIteratorCache();
      _lastLatencyOrder = newActiveHosts.OrderBy(h => h.AverageLatencyMs).Select(h => h.guid).ToList();
    }
    else if (string.Equals(_options.LoadBalanceMode, Constants.Latency, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(_options.LoadBalanceMode, Constants.TimeToFirstByte, StringComparison.OrdinalIgnoreCase))
    {
      // Only invalidate shared iterators when the ordering actually changed for latency- or TTFB-based selection
      var newOrder = string.Equals(_options.LoadBalanceMode, Constants.TimeToFirstByte, StringComparison.OrdinalIgnoreCase)
          ? newActiveHosts.OrderBy(h => h.TimeToFirstByteMs).Select(h => h.guid).ToList()
          : newActiveHosts.OrderBy(h => h.AverageLatencyMs).Select(h => h.guid).ToList();

      if (!newOrder.SequenceEqual(_lastLatencyOrder))
      {
        _sharedIteratorRegistry?.InvalidateAll();
        _lastLatencyOrder = newOrder;
      }
    }
    // For roundrobin/random modes with unchanged host list, no invalidation needed
  }

  /// <summary>
  /// Compares two host lists to determine if they contain the same hosts.
  /// </summary>
  private bool AreHostListsEqual(List<BaseHostHealth> list1, List<BaseHostHealth> list2)
  {
    if (list1.Count != list2.Count)
      return false;

    var guids1 = new HashSet<Guid>(list1.Select(h => h.guid));
    var guids2 = new HashSet<Guid>(list2.Select(h => h.guid));

    return guids1.SetEquals(guids2);
  }

  public string HostStatus { get; set; } = "-";

  // Hosts whose configured key could not be exported; each is logged once, by ordinal only.
  private readonly HashSet<Guid> _unlabelledHostsLogged = [];

  // Display the status of the hosts
  internal void DisplayHostStatus()
  {
    // Reuse and clear the status event instance
    _statusEvent.Clear();
    _statusEvent.Type = EventType.Backend;
    _statusEvent["Timestamp"] = DateTime.UtcNow.ToString("o");
    _statusEvent["LoadBalanceMode"] = _options.LoadBalanceMode;
    _statusEvent["ActiveHostsCount"] = ActiveHostCount().ToString();
    _statusEvent["SuccessRate"] = _successRate.ToString(CultureInfo.InvariantCulture);

    StringBuilder sb = new StringBuilder();
    sb.Append("\n\n============ Host Status =========\n");

    int txActivity = 0;
    int counter = 0;

    var statusIndicator = string.Empty;
    var hosts = _backendHosts;
    if (hosts != null)
      foreach (var host in hosts.OrderBy(h => h.AverageLatency()))
      {
        statusIndicator = host.SuccessRate() >= _successRate ? "✓ Active" : "✗ Below threshold";
        var roundedLatency = Math.Round(host.AverageLatency(), 3);
        var successRatePercentage = Math.Round(host.SuccessRate() * 100, 2);
        var hoststatus = host.GetStatus(out int calls, out int errors, out double average);

        counter++;
        txActivity += calls;
        txActivity += errors;

        sb.Append($"{statusIndicator} Host: {host.Url} Lat: {roundedLatency}ms Succ: {successRatePercentage}% {hoststatus}\n");

        _statusEvent[$"{counter}-Host"] = host.ToString();
        _statusEvent[$"{counter}-Latency"] = roundedLatency.ToString(CultureInfo.InvariantCulture);
        _statusEvent[$"{counter}-SuccessRate"] = successRatePercentage.ToString(CultureInfo.InvariantCulture);
        _statusEvent[$"{counter}-Calls"] = calls.ToString();
        _statusEvent[$"{counter}-Errors"] = errors.ToString();
        _statusEvent[$"{counter}-Average"] = average.ToString();
        _statusEvent[$"{counter}-Status"] = statusIndicator;
        if (_options.EventBackendHostLabels)
          _statusEvent[$"{counter}-Label"] = ExportHostLabel(host, hosts.IndexOf(host) + 1);
      }

    _statusEvent.SendEvent();

    _lastStatusDisplay = DateTime.Now;
    HostStatus = sb.ToString();

    //Console.WriteLine($"Total Transactions: {txActivity}   Time to go: {DateTime.Now - _lastGCTime}" );
    if (txActivity == 0 && (DateTime.Now - _lastGCTime).TotalSeconds > (60 * 15))
    {
      // Force garbage collection
      //Console.WriteLine("Running garbage collection");
      GC.Collect();
      GC.WaitForPendingFinalizers();
      _lastGCTime = DateTime.Now;
    }
  }

  // Exports the operator-configured host key, or host-<ordinal> when the key is missing or could reveal the endpoint.
  private string ExportHostLabel(BaseHostHealth host, int ordinal)
  {
    if (IsExportableHostLabel(host.Config))
      return host.Config.ConfigKey;
    if (host.Config.ConfigKey.Length > 0 && _unlabelledHostsLogged.Add(host.guid))
      _logger.LogWarning("[POLLER ] A backend host key is not an exportable label; backend events use host-{Ordinal}", ordinal);
    return $"host-{ordinal}";
  }

  internal static bool IsExportableHostLabel(HostConfig config)
  {
    var label = config.ConfigKey;
    if (!EventExportPolicy.IsLabel(label) || IPAddress.TryParse(label, out _))
      return false;
    var dnsHost = Uri.TryCreate(config.Host, UriKind.Absolute, out var uri) ? uri.IdnHost : string.Empty;
    return !Embeds(label, dnsHost) && !Embeds(label, config.IpAddr);

    static bool Embeds(string label, string? value) =>
      !string.IsNullOrEmpty(value) && label.Contains(value, StringComparison.OrdinalIgnoreCase);
  }

  // Fetches the OAuth2 Token as a seperate task. The token is fetched and updated 100ms before it expires. 

  public static string FormatMilliseconds(double milliseconds)
  {
    var timeSpan = TimeSpan.FromMilliseconds(milliseconds);
    return string.Format("{0:D2}:{1:D2}:{2:D2} {3:D3} milliseconds",
                         timeSpan.Hours,
                         timeSpan.Minutes,
                         timeSpan.Seconds,
                         timeSpan.Milliseconds);
  }



  private void InvalidateIteratorCache()
  {
    _sharedIteratorRegistry?.InvalidateAll();
  }

}
