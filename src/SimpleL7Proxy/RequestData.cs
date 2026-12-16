using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Threading.Tasks;

using Microsoft.Extensions.ObjectPool;
using Shared.RequestAPI.Models;
using SimpleL7Proxy.Async.ServiceBus.SBQueue;
using SimpleL7Proxy.Async.ServiceBus.SBTopic;
using SimpleL7Proxy.Backend.Iterators;
using SimpleL7Proxy.Config;
using SimpleL7Proxy.DTO;
using SimpleL7Proxy.Events;
using SimpleL7Proxy.Async.Jobs;
using SimpleL7Proxy.Proxy;
using SimpleL7Proxy.Async.ServiceBus;
using SimpleL7Proxy.User;
using SimpleL7Proxy.Tokenomics;
using SharedParser.Tokenomics.LLM.Catalog;
using SharedParser.Tokenomics.LLM.Usage;


// Review DISPOSAL_ARCHITECTURE.MD in the root for details on disposal flow
// This class represents the request received from the upstream client.
public class RequestData : IDisposable, IAsyncDisposable  
{
    public int WordCount { get; set; }

    // Static variable to hold the ISBTopicService instance
    public static ISBTopicService? SBTopicService { get; private set; }
    public static ISBQueueService? SBQueueService { get; private set; }
    public static IUserPriorityService? UserPriorityService { get; private set; }
    public static ProxyConfig? BackendOptionsStatic { get; private set; }


    // STATIC POOL FOR PROXYEVENT OBJECTS TO REDUCE ALLOCATIONS
    // Pool of ProxyEvent (EventData) objects to reduce allocations
    private const int EventDataPoolSize = 1000;
    private static readonly ObjectPool<ProxyEvent> _eventDataPool =
        new DefaultObjectPool<ProxyEvent>(new ProxyEventPooledObjectPolicy(), EventDataPoolSize);
    private static int _eventDataPoolCheckedOut;
    public static int EventDataPoolCheckedOut => Volatile.Read(ref _eventDataPoolCheckedOut);
    public static int EventDataPoolMaxSize => EventDataPoolSize;

    private sealed class ProxyEventPooledObjectPolicy : PooledObjectPolicy<ProxyEvent>
    {
        public override ProxyEvent Create() => new ProxyEvent();

        public override bool Return(ProxyEvent obj)
        {
            obj.Reset();
            Interlocked.Decrement(ref _eventDataPoolCheckedOut);
            return true;
        }
    }

    private static ProxyEvent RentEventFromPool()
    {
        var ev = _eventDataPool.Get();
        Interlocked.Increment(ref _eventDataPoolCheckedOut);
        return ev;
    }

    private static void ReturnEventToPool(ProxyEvent ev)
    {
        _eventDataPool.Return(ev);
    }

    private static ProxyEvent RentEventBypass()
    {
        return new ProxyEvent();
    }

    private static void ReturnEventBypass(ProxyEvent ev)
    {
       ev.Clear();
    }

    // Delegate pointers — set once during initialization based on ReuseEvents config
    private static Func<ProxyEvent> RentEvent = RentEventFromPool;
    private static Action<ProxyEvent> ReturnEvent = ReturnEventToPool;



    // -- ASYNC RELATED PARAMS --

    private ServiceBusMessageStatusEnum _sbStatus = ServiceBusMessageStatusEnum.None;
    public int AsyncBlobAccessTimeoutSecs { get; set; } = 3600; // 1 hour
    public AsyncWorker? asyncWorker { get; set; } = null;
    public bool AsyncTriggered { get; set; } = false;
    public bool AsyncHydrated { get; set; } = false;
    public string BlobContainerName { get; set; } = "";
    public bool runAsync { get; set; } = false;
    public string SBTopicName { get; set; } = "";
    public AsyncClientInfo? AsyncClientConfig { get; set; } = null;

    private string _backgroundRequestId = "";
    public string BackgroundRequestId
    {
        get => _backgroundRequestId;
        set {
            _backgroundRequestId = value;
            _requestAPIDocument ??= RequestDataConverter.ToRequestAPIDocument(this);
            _requestAPIDocument.backgroundRequestId = value;

        }
    }

    private bool _isBackground = false;
    public bool IsBackground
    {
        get => _isBackground;
        set
        {
            _isBackground = value;
            _requestAPIDocument ??= RequestDataConverter.ToRequestAPIDocument(this);
            _requestAPIDocument.isBackground = value;
        }
    }
    public bool IsBackgroundCheck { get; set; } = false;
    public bool BackgroundRequestCompleted { get; set; } = false;
    
    /// <summary>
    /// Computed request type based on async flags and background state.
    /// Determines processing mode: Sync, Async, AsyncBackground, or AsyncBackgroundCheck.
    /// </summary>
    public RequestType Type
    {
        get
        {
            if (!runAsync)
            {
                return RequestType.Sync;
            }

            if (IsStatusCheck)
            {
                return RequestType.StatusCheck;
            }

            if (IsBackgroundCheck)
            {
                return RequestType.AsyncBackgroundCheck;
            }

            if (IsBackground)
            {
                return RequestType.AsyncBackground;
            }

            return RequestType.Async;
        }
    }

    /// <summary>
    /// Indicates the incoming request is a status-check poll for a previously submitted async request
    /// (identified by the Guid header). Set by the worker after header inspection.
    /// </summary>
    public bool IsStatusCheck { get; set; } = false;
    
    public RequestAPIDocument? _requestAPIDocument; // For tracking async and background status updates
    public RequestAPIStatusEnum RequestAPIStatus
    {
        get => _requestAPIDocument?.status ?? RequestAPIStatusEnum.New;
        set
        {
            _requestAPIDocument ??= RequestDataConverter.ToRequestAPIDocument(this);

            if (_requestAPIDocument != null)
            {
                _requestAPIDocument.status = value;
                if (runAsync)
                {
                    SBQueueService!.UpdateStatus(_requestAPIDocument);
                }
            }
        }
    }

    public ServiceBusMessageStatusEnum SBStatus
    {
        get => _sbStatus;
        set
        {
            _sbStatus = value;
            if (runAsync)
            {
                SBTopicService?.updateStatus(this);
            }
        }
    }

    public IRequestProcessor? RecoveryProcessor { get; set; } = null;

    // -- END ASYNC RELATED PARAMS --


    // Number of times Proxy calls the backend
    public int BackendAttempts { get; set; } = 0;
    public int LifetimeBackendAttempts { get; set; } = 0;
    public double RequeueDelayMs { get; set; } = 0;
    /// <summary>Routing mode captured from the current proxy configuration when the request is created.</summary>
    public IterationModeEnum IterationMode { get; set; } =
        BackendOptionsStatic?.IterationMode ?? IterationModeEnum.SinglePass;
    
    // APIM policy cycles, including retries performed by the policy
    public int LifetimeAPIMPolicyCycleCounter { get; set; } = 0;
    public int APIMPolicyCycleCounter { get; set; } = 0;

    public bool Debug { get; private set; }
    internal bool DebugStream { get; private set; }

    internal void ApplyDebugPolicy(IReadOnlyList<string> allowedCallerAppIds) {
        Debug = allowedCallerAppIds.Count != 0 && ValidatedCallerAppId is { } caller && caller != Guid.Empty &&
            string.Equals(Headers["S7PDEBUG"], "true", StringComparison.OrdinalIgnoreCase) &&
            allowedCallerAppIds.Contains(caller.ToString("D"), StringComparer.OrdinalIgnoreCase);
        DebugStream = Debug && string.Equals(Headers["S7PDEBUGSTREAM"], "true", StringComparison.OrdinalIgnoreCase);
        foreach (var header in ProxyHelperUtils.DebugControlHeaders)
            Headers.Remove(header);
    }

    public bool SkipDispose { get; set; } = false;
    public ReadOnlyMemory<byte>? BodyBytes { get; set; } = null;
    public DateTime DequeueTime { get; set; }
    public DateTime EnqueueTime { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime Timestamp { get; private set; }
    public Guid Guid { get; set; }
    public HttpListenerContext? Context { get; private set; }
    public int defaultTimeout { get; set; } = 0; // header timeout or default timeout in milliseconds
    public int Priority { get; set; }
    public int Priority2 { get; set; }
    public short S7PHash { get; set; }
    public int S7PInputTokens { get; set; }
    public int S7POutputTokens { get; set; }
    /// <summary>Gets or sets whether abuse detection has marked this request for rejection.</summary>
    public bool IsAbusive { get; set; }
    public int Timeout { get; set; }  // calculated timeout in milliseconds
    public List<Dictionary<string, string>> incompleteRequests = new();
    public ProxyEvent EventData;
    public Stream? OutputStream { get; set; }
    public Stream? Body { get; private set; }
    public string ExpireReason { get; set; } = "";
    public string ExpiresAtString { get; set; } = "";
    public string FullURL { get; set; }
    public string Method { get; set; }
    public string MID { get; set; } = "";
    // Null means no validated bearer. Empty means the signed token has no usable application ID.
    internal Guid? ValidatedCallerAppId { get; set; }
    internal bool IsAppOnly { get; set; }
    public string ParentId { get; set; } = "";
    public string Path { get; set; }
    public bool Requeued { get; set; } = false;
    public string UserID { get; set; } = "";
    public string profileUserId { get; set; } = "";
    public WebHeaderCollection Headers { get; private set; }

    // Tokenomics related
    public bool ModelReplacementAllowed { get; set; }   
    public TokenomicsSummaryEvent? TokenomicsSummary {
        get;
        set {
            field = value;
            if (value is not null) {
                value.ExportCaller = EventData.ExportCaller;
                value.ExportAttribution = EventData.ExportAttribution;
                value.ExportRoute = EventData.ExportRoute;
            }
        }
    }
    public int EvaluationSequence { get; set; } = 0;   
    public string EffectiveModel { get; set; } = "";
    // Observation must never become routing or model-transformation state.
    internal string ObservedModel { get; set; } = "";
    internal bool RequestModelAbsent { get; private set; }

    internal void ObserveMetadata(ProxyConfig options, ReadOnlyMemory<byte> body)
    {
        if (options.TokenomicsEnable || !options.ObserveRequestMetadata) return;
        var parsed = RequestTransformer.ParseModel(body, options.ObservePassThroughUsage && options.ObservePassThroughModel &&
            !string.IsNullOrEmpty(options.EventResponseModelMap));
        ObservedModel = parsed.SourceModel ?? "";
        RequestModelAbsent = parsed.ModelAbsent;
        EventData.ExportResponseModel = null;
        TokenomicsSummary ??= new TokenomicsSummaryEvent { Type = EventType.Tokenomics, MID = MID, Method = Method };
        TokenomicsSummary.ExportResponseModel = null;
        if (ObservedModel.Length > 0) TokenomicsSummary["Model"] = ObservedModel;
        else TokenomicsSummary.TryRemove("Model", out _);
    }

    public LLMApiEnum EffectiveAPIName { get; set; } = LLMApiEnum.Unknown;
    public string OriginalModel { get; set; } = "";
    public LLMApiEnum OriginalAPIName { get; set; } = LLMApiEnum.Unknown;
    public bool ModelReplaced { get; set; } = false;
    public bool IsPremiumWorkload { get; set; } = false;
    public bool IsCriticalWorkload { get; set; } = false;
    public bool IsOverride { get; set; } = false;
    public string Workload { get; set; } = "";

    // Admission reservation state; null when admission is off or the request was rehydrated.
    internal SimpleL7Proxy.Admission.AdmissionTicket? Admission { get; set; }

    // Method to initialize the static variable from DI
    public static void InitializeServiceBusRequestService(ISBTopicService sbTopicService,
                                                          ISBQueueService sbQueueService,
                                                          IUserPriorityService userPriorityService,
                                                          ProxyConfig backendOptions)
    {
        SBTopicService ??= sbTopicService;
        SBQueueService ??= sbQueueService;
        UserPriorityService ??= userPriorityService;
        BackendOptionsStatic ??= backendOptions;

        if ( backendOptions.ReuseEvents )
        {
            RentEvent = RentEventFromPool;
            ReturnEvent = ReturnEventToPool;

            // Pre-allocate pool objects so the first N requests don't pay allocation cost
            for (int i = 0; i < EventDataPoolSize; i++)
            {
                ReturnEventToPool(RentEventFromPool());
            }
        }
        else
        {
            RentEvent = RentEventBypass;
            ReturnEvent = ReturnEventBypass;
        }
    }

    /// <summary>
    /// Parameterless constructor for pre-allocation (used by ProbeData)
    /// </summary>
    public RequestData()
    {
        EventData = RentEvent();
        Path = string.Empty;
        Method = string.Empty;
        Headers = new WebHeaderCollection();
        Body = null;
        Context = null;
        Timestamp = DateTime.UtcNow;
        ExpiresAt = DateTime.MinValue;
        FullURL = string.Empty;
        Debug = false;
        MID = string.Empty;
        OutputStream = null;
    }

    // Used by AsyncFeeder
    public RequestData(string id, Guid guid, string mid, string path, string method, DateTime enqueueTime, Dictionary<string, string> headers)
    {
        if (string.IsNullOrEmpty(path))
        {
            throw new ArgumentNullException("RequestData");
        }

        EventData = RentEvent();
        Path = path;
        Timestamp = enqueueTime;
        EnqueueTime = enqueueTime;
        Method = method;
        Headers = new WebHeaderCollection();
        Body = null;
        Context = null;
        ExpiresAt = DateTime.MinValue;  // Set it after reading the headers
        FullURL = "";
        Debug = false;
        MID = mid;
        Guid = guid;

        // restore the headers
        foreach (var kvp in headers)
        {
            Headers[kvp.Key] = kvp.Value;
        }

        // ASYNC
        OutputStream = null; // Will be set when processing the request
    }

    public void Populate(string id, Guid guid, string mid, string path, string method, DateTime enqueueTime, Dictionary<string, string> headers)
    {
        ValidatedCallerAppId = null;
        IsAppOnly = false;
        RequestModelAbsent = false;
        Admission = null;
        EventData.ExportCaller = null;
        EventData.ExportSubject = null;
        EventData.ExportAttribution = default;
        EventData.ExportResponseModel = null;
        EventData.ExportRoute = null;
        DebugStream = false;
        Path = path;
        Timestamp = enqueueTime;
        EnqueueTime = enqueueTime;
        Method = method;
        Headers = new WebHeaderCollection();
        Context = null;
        FullURL = "";
        Debug = false;
        MID = mid;
        Guid = guid;

        // restore the headers
        foreach (var kvp in headers)
        {
            Headers[kvp.Key] = kvp.Value;
        }

        // ASYNC
        OutputStream = null; // Will be set when processing the request
    }

    public void setBody(ReadOnlyMemory<byte> bytes)
    {
        BodyBytes = bytes;
        if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(bytes, out var segment)
            && segment.Array != null)
        {
            Body = new MemoryStream(segment.Array, segment.Offset, segment.Count, writable: false, publiclyVisible: true);
        }
        else
        {
            Body = new MemoryStream(bytes.ToArray(), writable: false);
        }
    }


    public RequestData(HttpListenerContext context, string mid)
    {
        if (context.Request.Url?.PathAndQuery == null)
        {
            throw new ArgumentNullException("RequestData");
        }

        EventData = RentEvent();
        Path = context.Request.Url.PathAndQuery;
        Method = context.Request.HttpMethod;
        Headers = (WebHeaderCollection)context.Request.Headers;
        Body = context.Request.InputStream;
        Context = context;
        Timestamp = DateTime.UtcNow;
        ExpiresAt = DateTime.MinValue;  // Set it after reading the headers
        FullURL = "";
        Debug = false;
        MID = mid;

        // ASYNC
        try
        {
            // Initialize the OutputStream with the context's response output stream
            //OutputStream = new AsyncOutputStream(context.Response.OutputStream);
            OutputStream = context.Response.OutputStream;

        }
        catch (Exception ex)
        {
            throw new IOException("Failed to initialize OutputStream for the request.", ex);
        }
    }

    public Task<ReadOnlyMemory<byte>> CacheBodyAsync(out bool wasCached)
    {
        if (BodyBytes != null)
        {
            wasCached = true;
            return Task.FromResult(BodyBytes.Value);
        }

        wasCached = false;

        if (Body is null)
        {
            return Task.FromResult(ReadOnlyMemory<byte>.Empty);
        }

        return ReadAndCacheBodyAsync();

        async Task<ReadOnlyMemory<byte>> ReadAndCacheBodyAsync()
        {
            long contentLength = Context?.Request.ContentLength64 ?? -1;

            if (contentLength == 0)
            {
                BodyBytes = ReadOnlyMemory<byte>.Empty;
                return BodyBytes.Value;
            }

            if (contentLength > 0 && contentLength <= int.MaxValue)
            {
                var bodyBytes = GC.AllocateUninitializedArray<byte>((int)contentLength);
                await Body.ReadExactlyAsync(bodyBytes).ConfigureAwait(false);
                BodyBytes = bodyBytes;
                return BodyBytes.Value;
            }

            // Unknown-length bodies, such as chunked requests, still need a growable buffer.
            using (MemoryStream ms = new())
            {
                await Body.CopyToAsync(ms).ConfigureAwait(false);
                BodyBytes = ms.ToArray();
            }

            return BodyBytes.Value;
        }
    }

    public void CalculateExpiration(int defaultTTLSecs, string TtlHeaderName)
    {
        //Console.WriteLine($"Calculating TTL for {request.Headers["S7PTTL"]} {request.TTLSeconds}");

        string ttlString = Headers.Get(TtlHeaderName)!;

        if (!string.IsNullOrWhiteSpace(ttlString))
        {
            ExpireReason = "TTL Header: " + ttlString;

            // TTL can be specified as 300 ( 300 seconds from now ) or +nnnn as an absolute number of seconds
            if (ttlString.StartsWith('+') && long.TryParse(ttlString.Substring(1), out long absoluteSeconds))
            {
                // Absolute TTL in seconds
                ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(absoluteSeconds).UtcDateTime;
            }
            else if (float.TryParse(ttlString, out float relativeSeconds))
            {
                // Relative TTL in seconds ( e.g.  2.5s => 2500 ms)
                ExpiresAt = EnqueueTime.AddMilliseconds(relativeSeconds * 1000);
            }
            else if (DateTimeOffset.TryParse(ttlString, out var ttlOffset))
            {
                // If the offset is zero, treat as UTC; otherwise, convert to UTC
                if (ttlOffset.Offset == TimeSpan.Zero)
                {
                    ExpiresAt = ttlOffset.UtcDateTime;
                }
                else
                {
                    // Handles cases where the string specifies a local time or a non-UTC offset
                    ExpiresAt = ttlOffset.ToUniversalTime().UtcDateTime;
                }
            }
            else
            {
                throw new ProxyErrorException(ProxyErrorException.ErrorType.InvalidTTL,
                                              HttpStatusCode.BadRequest,
                                              $"Invalid TTL format: '{ttlString}'");
            }
        }
        else
        {
            int ttlMsToUse = (defaultTTLSecs > 0) ? defaultTTLSecs * 1000 : defaultTimeout;
            ExpireReason = (defaultTTLSecs > 0) ? $"Default TTL: {defaultTTLSecs} secs" : $"Default Timeout: {defaultTimeout} ms";
            ExpiresAt = EnqueueTime.AddMilliseconds(ttlMsToUse);
        }

        ExpiresAtString = ExpiresAt.ToString("o");
    }

    public void Cleanup()
    {
        EventData.SendEvent();
        ReturnEvent(EventData);
        EventData = null!;

        if (BackendOptionsStatic?.UseProfiles == true)
        {
            UserPriorityService?.removeRequest(UserID, Guid.NewGuid());
        }
    }

    // Implement IDisposable
    public void Dispose()
    {

        if (SkipDispose)
        {
            //Console.WriteLine("RequestData: Dispose called but SkipDispose is true. ----------------");
            return;
        }

        Dispose(true);
        GC.SuppressFinalize(this);

    }

    protected virtual void Dispose(bool disposing)
    {
        if (SkipDispose)
        {
            return;
        }

        if (disposing)
        {
            // Dispose managed resources
            FullURL = Path = Method = "";

            try
            {
                Body?.Dispose();
            }
            catch (Exception)
            {
                Console.WriteLine("Failed to dispose of request body stream.");
            }
            finally
            {
                Body = null;
            }

            try
            {
                Context?.Request?.InputStream?.Dispose();
            }
            catch (Exception)
            {
                Console.WriteLine("Failed to dispose of request input stream.");
            }

            try
            {
                Context?.Response?.OutputStream?.Dispose();
            }
            catch (Exception)
            {
                // Ignore exceptions during dispose
            }

            try
            {
                Context?.Response?.Close();
            }
            catch (Exception)
            {
                Console.WriteLine("Failed to close response context.");
            }

            try
            {
                if (OutputStream != null && OutputStream != Context?.Response?.OutputStream)
                {
                    OutputStream.Flush();
                    OutputStream.Dispose();
                }
            }
            catch (ObjectDisposedException)
            {
                // Ignore if the stream was already disposed
            }
            catch (Exception)
            {
                Console.WriteLine("Failed to dispose output stream.");
            }
            finally
            {
                OutputStream = null;
            }

            Context = null;
        }
    }

    // Implement IAsyncDisposable
    public async ValueTask DisposeAsync()
    {
        if (SkipDispose)
        {
            return;
        }

        await DisposeAsyncCore();

        GC.SuppressFinalize(this);
    }

    protected virtual async ValueTask DisposeAsyncCore()
    {
        if (SkipDispose)
        {
            return;
        }

        // Always dispose AsyncWorker if it was created
        if (asyncWorker != null)
        {
            try
            {
                await asyncWorker.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to dispose AsyncWorker: {ex.Message}");
            }
            finally
            {
                asyncWorker = null;
            }
        }

        // Dispose Body stream
        if (Body != null)
        {
            try
            {
                await Body.DisposeAsync();
            }
            catch (Exception)
            {
                Console.WriteLine("Failed to dispose of request body stream.");
            }
            finally
            {
                Body = null;
            }
        }

        // Dispose Context streams
        if (Context != null)
        {
            try
            {
                if (Context.Request?.InputStream != null)
                {
                    await Context.Request.InputStream.DisposeAsync();
                }
            }
            catch (Exception)
            {
                Console.WriteLine("Failed to dispose of request input stream.");
            }

            try
            {
                if (Context.Response?.OutputStream != null)
                {
                    await Context.Response.OutputStream.DisposeAsync();
                }
            }
            catch (Exception)
            {
                // Ignore exceptions during dispose
            }

            try
            {
                Context.Response?.Close();
            }
            catch (Exception)
            {
                Console.WriteLine("Failed to close response context.");
            }

            Context = null;
        }

        // Dispose OutputStream if different from Context.Response.OutputStream
        if (OutputStream != null && OutputStream != Context?.Response?.OutputStream)
        {
            try
            {
                await OutputStream.FlushAsync();
                await OutputStream.DisposeAsync();
            }
            catch (ObjectDisposedException)
            {
                // Ignore if the stream was already disposed
            }
            catch (Exception)
            {
                Console.WriteLine("Failed to dispose output stream.");
            }
            finally
            {
                OutputStream = null;
            }
        }
    }

    // Destructor to ensure resources are released
    ~RequestData()
    {
        Dispose(false);
    }
}