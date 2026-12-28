using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.DataContracts;
using System.Net;

using SimpleL7Proxy.Config;
using SimpleL7Proxy.User;

namespace SimpleL7Proxy.Events
{

  public class ProxyEventInitializer : IConfigChangeSubscriber
  {
    public ProxyEventInitializer(
      IOptions<ProxyConfig> backendOptions,
      IEventClient eventClient,
      ICommonEventData commonEventData,
      ConfigChangeNotifier configChangeNotifier,
      TelemetryClient? telemetryClient = null)
    {
      ProxyEvent.Initialize(backendOptions, eventClient, commonEventData, telemetryClient);

      configChangeNotifier.Subscribe(this,
        o => o.LogToConsole,
        o => o.LogToEvents,
        o => o.LogToAI);
      InitVars();
    }

    public void InitVars()
    {
      var options = ProxyEvent.Options;
      ProxyEvent.ConAttr   = LogTargetAttr.From(options.Value.LogToConsole);
      ProxyEvent.EventAttr = LogTargetAttr.From(options.Value.LogToEvents);
      ProxyEvent.AIAttr    = LogTargetAttr.From(options.Value.LogToAI);

      // Console.WriteLine($"INIT  --- : ConAttr: {string.Join(", ", options.Value.LogToConsole)} - {ProxyEvent.ConAttr.ToString()}"); 
      // Console.WriteLine($"INIT  --- : EventAttr: {string.Join(", ", options.Value.LogToEvents)} - {ProxyEvent.EventAttr.ToString()}"); 
      // Console.WriteLine($"INIT  --- : AIAttr: {string.Join(", ", options.Value.LogToAI)} - {ProxyEvent.AIAttr.ToString()}"); 

    }

    public Task OnConfigChangedAsync(
      IReadOnlyList<ConfigChange> changes,
      ProxyConfig backendOptions,
      CancellationToken cancellationToken)
    {
      InitVars();
      return Task.CompletedTask;
    }
  } 

  public class ProxyEvent : ConcurrentDictionary<string, string>
  {
    private static IOptions<ProxyConfig> _options = null!;
    private static IEventClient? _eventClient;
    private static TelemetryClient? _telemetryClient;
    private static EventExportPolicy _exportPolicy = new();
    private static bool _localEventDebug;
    internal Guid? ExportCaller { get; set; }
    internal Guid? ExportSubject { get; set; }
    internal (Guid App, bool AppOnly, string? UserAlias, string? Feature, (string Kind, string Handle)? Item) ExportAttribution { get; set; }
    internal string? ExportResponseModel { get; set; }
    internal string? ExportRoute { get; set; }
    internal string? ExportBackendKey { get; set; }
    // Only dedicated admission events get this provenance, never request dictionaries or pooled copies.
    internal (string Kind, string? PolicyVersion)? ExportAdmission { get; init; }

    /// <summary>
    /// Exposes the options for <see cref="ProxyEventInitializer"/> to read during config refresh.
    /// </summary>
    internal static IOptions<ProxyConfig> Options => _options;
    /// <summary>The active export projection; logs reuse its opaque MID so they join exported events.</summary>
    internal static EventExportPolicy ExportPolicy => _exportPolicy;
    private static readonly Uri LOCALHOSTURI = new Uri("http://localhost");

    // ── Per-event-type log routing ──
    // Updated by UpdateLogTargets() from BackendOptions.LogToConsole / LogToEvents / LogToAI lists.
    public static LogTargetAttr ConAttr   = new();
    public static LogTargetAttr EventAttr = new();
    public static LogTargetAttr AIAttr    = new();

    public EventType Type { get; set; } = EventType.Console;
    public HttpStatusCode Status { get; set; } = 0;
    public Uri Uri { get; set; } = LOCALHOSTURI;
    public string? MID { get; set; } = "";
    public string? ParentId { get; set; } = "";
    public string? Method { get; set; } = "GET";
    public TimeSpan Duration { get; set; } = TimeSpan.Zero;
    public Exception? Exception { get; set; } = null;
    /// <summary>
    /// Optional numeric values emitted as App Insights metrics on the EventTelemetry.
    /// Use for metric-style events (e.g. <see cref="EventType.Metric"/>) so values are
    /// queryable/aggregatable in App Insights rather than parsed from string properties.
    /// </summary>
    public Dictionary<string, double>? MetricValues { get; set; }
    public static FrozenDictionary<string, string> DefaultParams { get; private set; } = FrozenDictionary<string, string>.Empty;

    public static void Initialize(
      IOptions<ProxyConfig> backendOptions,
      IEventClient? eventClient = null,
      ICommonEventData? commonEventData = null,
      TelemetryClient? telemetryClient = null)
    {
      _options = backendOptions ?? throw new ArgumentNullException(nameof(backendOptions));
      _exportPolicy = new(backendOptions.Value);
      _localEventDebug = backendOptions.Value.LocalEventDebug && !Console.IsOutputRedirected && !Console.IsErrorRedirected &&
        string.Equals(Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"), "Development", StringComparison.OrdinalIgnoreCase);
      _eventClient = eventClient ?? throw new ArgumentNullException(nameof(eventClient));
      _telemetryClient = telemetryClient; // null when APPINSIGHTS_CONNECTIONSTRING is not set

      // Set default parameters that should be included with every event (frozen = immutable + optimized reads)
      DefaultParams = commonEventData?.DefaultEventData() ?? DefaultParams;
    }

    public ProxyEvent() : base(1, 13, StringComparer.OrdinalIgnoreCase)
    {
    }

    public ProxyEvent(int capacity) : base(1, capacity, StringComparer.OrdinalIgnoreCase)
    {
    }

    /// <summary>
    /// Resets this instance to its default state so it can be returned to a pool.
    /// </summary>
    public void Reset()
    {
      Clear();
      ExportCaller = null;
      ExportSubject = null;
      ExportAttribution = default;
      ExportResponseModel = null;
      ExportRoute = null;
      ExportBackendKey = null;
      Type = EventType.Console;
      Status = 0;
      Uri = LOCALHOSTURI;
      MID = "";
      ParentId = "";
      Method = "GET";
      Duration = TimeSpan.Zero;
      Exception = null;
      MetricValues?.Clear();
    }

    public ProxyEvent(ProxyEvent other) : base(other, StringComparer.OrdinalIgnoreCase)
    {
      if (other == null) throw new ArgumentNullException(nameof(other));
      Type = other.Type;
      ExportCaller = other.ExportCaller;
      ExportAttribution = other.ExportAttribution;
      ExportRoute = other.ExportRoute;
      Status = other.Status;
      Uri = other.Uri;
      MID = other.MID;
      ParentId = other.ParentId;
      Method = other.Method;
      Duration = other.Duration;
      Exception = other.Exception;
    }

    /// <summary>
    /// Sends the event to the configured telemetry destinations
    /// </summary>
    public void SendEvent()
    {
      try
      {
        bool logToConsole     = ConAttr.IsEnabled(Type);
        bool logToEventClient = EventAttr.IsEnabled(Type);
        bool logToAI          = AIAttr.IsEnabled(Type);
        if (!logToConsole && !logToEventClient && !logToAI) return;
        var metadata = _exportPolicy.Project(this);

        // Determine AI telemetry shape based on event type
        if (logToAI && _telemetryClient is not null)
        {
          switch (Type)
          {
            case EventType.BackendRequest:
            case EventType.Poller:
              metadata.TrackDependancy();
              break;

            case EventType.Exception:
            case EventType.ServerError:
              metadata.TrackException();
              break;

            case EventType.ProxyError:
            case EventType.ProxyRequest:
            case EventType.ProxyRequestExpired:
            case EventType.ProxyRequestRequeued:
            case EventType.Tokenomics:
            case EventType.Probe:
              metadata.TrackRequest();
              break;

            default:
              metadata.TrackEvent();
              break;
          }
        }

        if (logToEventClient && _eventClient is not null)
        {
          _eventClient.SendData(ConvertToJson(metadata));
        }

        if (logToConsole)
        {
          StringBuilder sb = new StringBuilder();
          switch (Type)
          {
            case EventType.Exception:
            case EventType.ServerError:
            case EventType.ProxyError:
            default:
              // Console.WriteLine("Sending event data to the console .. type: " + Type);
              // break;

              foreach (var kvp in _localEventDebug ? this : metadata)
              {
                sb.Append($"{kvp.Key}: {kvp.Value} ");
              }
              Console.WriteLine($"[{Type}]: {sb} ");

              if (_localEventDebug && Type == EventType.Exception && Exception != null)
              {
                Console.WriteLine($"Exception: {Exception.Message}"); 
                Console.WriteLine($"Inner Exception: {Exception.InnerException?.Message}");
                //Console.WriteLine($"Stack Trace: {Exception.StackTrace}");
              }
              break;
          }
        }
      }
      catch (Exception ex)
      {
        Console.Error.WriteLine($"Error sending telemetry ({ex.GetType().Name}).");
      }
    }

    public static string ConvertToJson(ProxyEvent proxyEvent, IDictionary<string, string>? extraProperties = null)
    {
      // Use Utf8JsonWriter to merge proxyEvent + extraProperties into one JSON object
      // without allocating an intermediate merged dictionary
      var buffer = new ArrayBufferWriter<byte>(512);
      using (var writer = new Utf8JsonWriter(buffer))
      {
        writer.WriteStartObject();

        foreach (var kvp in proxyEvent)
        {
          writer.WriteString(kvp.Key, kvp.Value);
        }

        if (extraProperties is not null)
        {
          foreach (var kvp in extraProperties)
          {
            writer.WriteString(kvp.Key, kvp.Value);
          }
        }

        writer.WriteEndObject();
      }

      return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }


    private void TrackEvent()
    {
      string eventName = "S7P-" + Type.ToString();

      var eventTelemetry = new EventTelemetry(eventName);
      eventTelemetry.Metrics["Duration"] = Duration.TotalMilliseconds;
      // eventTelemetry.Name = eventName;

      // Merge any caller-supplied numeric metrics so they are queryable in App Insights.
      if (MetricValues is not null)
      {
        foreach (var kvp in MetricValues)
        {
          eventTelemetry.Metrics[kvp.Key] = kvp.Value;
        }
      }

      // Leaving the operation unset lets the SDK copy arbitrary ambient Activity baggage.
      eventTelemetry.Context.Operation.Id = MID ?? Guid.NewGuid().ToString("N");
      eventTelemetry.Context.Operation.ParentId = ParentId;

      // Add all properties except MID and ParentId (which go in the operation context)
      foreach (var kvp in this)
      {
        // Skip MID and ParentId as they belong in the operation context
        if (kvp.Key != "MID" && kvp.Key != "ParentId" && kvp.Key != "OperationId")
        {
          eventTelemetry.Properties[kvp.Key] = kvp.Value;
        }
      }

      _telemetryClient?.TrackEvent(eventTelemetry);
    }

    private void TrackDependancy()
    {
      // Create a dependency telemetry instance
      var dependencyTelemetry = new DependencyTelemetry
      {
        Name = Method + " " + this.GetValueOrDefault("MatchedRoute", Type.ToString()),
        Type = "HTTP", // Can be HTTP, SQL, Azure blob, etc.
        Target = this.GetValueOrDefault("MatchedRoute"),
        Duration = Duration,
        Success = (int)Status >= 200 && (int)Status < 400,
        ResultCode = ((int)Status).ToString()
      };

      // Set the timestamp
      dependencyTelemetry.Timestamp = DateTimeOffset.UtcNow.Subtract(Duration);
      dependencyTelemetry.Id = MID;
      dependencyTelemetry.Properties["CustomTracked"] = "true";

      // Add custom properties
      foreach (var kvp in this)
      {
        dependencyTelemetry.Properties[kvp.Key] = kvp.Value;
      }

      dependencyTelemetry.Context.Operation.Id = MID ?? Guid.NewGuid().ToString("N");
      dependencyTelemetry.Context.Operation.ParentId = ParentId;

      _telemetryClient?.TrackDependency(dependencyTelemetry);
    }

    private void TrackRequest()
    {
      // Check if we've already tracked this request using the MID as a key
      var requestId = MID ?? Guid.NewGuid().ToString();

      var success = (int)Status >= 200 && (int)Status < 400;
      var requestTelemetry = new RequestTelemetry
      {
        Name = Method + " " + this.GetValueOrDefault("MatchedRoute", Type.ToString()),
        ResponseCode = this["Status"],
        Success = success,
        Id = requestId, // Set a consistent ID to help identify duplicates
        Timestamp = DateTimeOffset.UtcNow.Subtract(Duration)
      };
      requestTelemetry.Properties["HttpMethod"] = Method ?? "GET";
      requestTelemetry.Source = "S7P"; // Custom source identifier
      requestTelemetry.Duration = Duration;
      requestTelemetry.Context.Operation.Id = requestId;
      requestTelemetry.Context.Operation.ParentId = ParentId;

      // Add a special flag to mark this as our custom telemetry
      requestTelemetry.Properties["CustomTracked"] = "true";

      foreach (var kvp in this)
      {
        requestTelemetry.Properties[kvp.Key] = kvp.Value;
      }

      _telemetryClient?.TrackRequest(requestTelemetry);
    }

    private void TrackException()
    {
      var telemetry = new ExceptionTelemetry(new Exception(this["ErrorClass"]));
      telemetry.Context.Operation.Id = MID ?? Guid.NewGuid().ToString("N");
      telemetry.Context.Operation.ParentId = ParentId;
      foreach (var (key, value) in this) telemetry.Properties[key] = value;
      _telemetryClient?.TrackException(telemetry);
    }

    // private void TrackAvailability()
    // {
    //     if (!TryGetValue("Probe", out string? probeName) ||
    //         !TryGetValue("ProbeStatus", out string? statusCode))
    //     {
    //         // Fall back to tracking as a custom event if required fields are missing
    //         TrackEvent();
    //         return;
    //     }

    //     var properties = GetTelemetryProperties();
    //     var success = statusCode == "200";
    //     var availabilityTelemetry = new AvailabilityTelemetry
    //     {
    //         Name = $"Probe-{probeName}",
    //         Success = success,
    //         RunLocation = TryGetValue("Region", out string? region) ? region : "Unknown",
    //         Message = TryGetValue("ProbeMessage", out string? message) ? message : null
    //     };

    //     if (TryGetValue("x-Total-Latency", out string? duration) && 
    //         double.TryParse(duration, out double durationMs))
    //     {
    //         availabilityTelemetry.Duration = TimeSpan.FromMilliseconds(durationMs);
    //     }

    //     foreach (var prop in properties)
    //     {
    //         availabilityTelemetry.Properties.Add(prop.Key, prop.Value);
    //     }

    //     _telemetryClient!.TrackAvailability(availabilityTelemetry);
    // }
    public void WriteOutput(string data = "")
    {

      try
      {
        // Log the data to the console
        if (!string.IsNullOrEmpty(data) && ConAttr.IsEnabled(EventType.Console))
        {
          Console.WriteLine(_localEventDebug ? data : "[Console]");
        }

        Type = EventType.Console;

        // Only send to event client if this event type is enabled for it
        if (EventAttr.Console)
        {
          _eventClient?.SendData(ConvertToJson(_exportPolicy.Project(this)));
        }
      }
      catch (Exception ex)
      {
        // Handle any exceptions that occur during logging
        Console.WriteLine($"Error writing output ({ex.GetType().Name}).");
      }
    }

    public void WriteErrorOutput(string data = "")
    {

      try
      {
        // Log the data to the console
        if (!string.IsNullOrEmpty(data))
        {
          Console.Error.WriteLine(_localEventDebug ? data : "[Console-Error]");
        }

        var metadata = _exportPolicy.Project(this);
        metadata["Type"] = "S7P-Console-Error";
        metadata["ErrorClass"] = "Error";
        _eventClient?.SendData(ConvertToJson(metadata));
      }
      catch (Exception ex)
      {
        // Handle any exceptions that occur during logging
        Console.Error.WriteLine($"Error writing output ({ex.GetType().Name}).");
      }
    }

    public Dictionary<string, string> ToDictionary(List<string>? keys = null)
    {
      // Create a new dictionary to hold the properties
      var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

      dict["Status"] = ((int)Status).ToString();
      dict["Reason"] = Status.ToString();
      dict["Duration"] = Duration.TotalMilliseconds.ToString();

      if (keys != null)
      {
        foreach (var key in keys)
        {
          if (TryGetValue(key, out var value))
          {
            dict[key] = value;
          }
        }

        return dict;
      }

      // Convert the ProxyEvent to a dictionary for telemetry
      return this.ToDictionary((kvp) => kvp.Key, (kvp) => kvp.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Clears all dictionary entries and resets properties to release memory.
    /// Call this after SendEvent() to prevent memory leaks.
    /// </summary>
    public void ClearEventData()
    {
      base.Clear();
      Exception = null;
    }
  }

}