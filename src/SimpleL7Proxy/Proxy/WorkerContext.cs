namespace SimpleL7Proxy.Proxy;

using SimpleL7Proxy.Admission;
using SimpleL7Proxy.Async;
using SimpleL7Proxy.User;
using SimpleL7Proxy.Events;
using SimpleL7Proxy.Queue;
using SimpleL7Proxy.Backend;
using SimpleL7Proxy.Config;
using SimpleL7Proxy.StreamProcessor;
using Microsoft.Extensions.Logging;
using SimpleL7Proxy.Backend.Iterators;
using SimpleL7Proxy.Tokenomics;


public class WorkerContext
{
    //public ProxyStreamWriter ProxyStreamWriter { get; }
    public ProxyConfig BackendOptions { get; }
    public ConfigChangeNotifier ConfigChangeNotifier { get; }
    public EventDataBuilder EventDataBuilder { get; }
    public HealthCheckService HealthCheckService { get; }
    public AsyncWorkerContext? AsyncWorkerContext { get; }
    public IEndpointMonitorService Backends { get; }
    public IConcurrentPriQueue<RequestData> Queue { get; }
    public IEventClient EventClient { get; }
    public ILogger<ProxyRequestHandler> Logger { get; }
    public IRequeueWorker RequeueWorker { get; }
    public ISharedIteratorRegistry? SharedIteratorRegistry { get; }
    public IUserPriorityService UserPriorityService { get; }
    public IUserProfileService UserProfileService { get; }
    public RequestLifecycleManager LifecycleManager { get; }
    public StreamProcessorFactory StreamProcessorFactory { get; }
    public StreamFlusher StreamFlusher { get; }
    public TokenomicsHandler TokenomicsHandler { get; }
    public AdmissionController? Admission { get; }

    public WorkerContext(
        ProxyConfig backendOptions,
        IConcurrentPriQueue<RequestData> queue,
        IEndpointMonitorService backends,
        IUserPriorityService userPriorityService,
        IUserProfileService userProfileService,
        IRequeueWorker requeueWorker,
        IEventClient eventClient,
        ILogger<ProxyRequestHandler> logger,
        StreamProcessorFactory streamProcessorFactory,
        RequestLifecycleManager lifecycleManager,
        EventDataBuilder eventDataBuilder,
        HealthCheckService healthCheckService,
        ConfigChangeNotifier configChangeNotifier,
        StreamFlusher streamFlusher,
        AsyncWorkerContext? asyncWorkerContext = null,
        ISharedIteratorRegistry? sharedIteratorRegistry = null,
        TokenomicsHandler tokenomicsHandler = null!,
        AdmissionController? admission = null)
    {

        ArgumentNullException.ThrowIfNull(backendOptions);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(backends);
        ArgumentNullException.ThrowIfNull(userPriorityService);
        ArgumentNullException.ThrowIfNull(userProfileService);
        ArgumentNullException.ThrowIfNull(requeueWorker);
        ArgumentNullException.ThrowIfNull(eventClient);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(streamProcessorFactory);
        ArgumentNullException.ThrowIfNull(lifecycleManager);
        ArgumentNullException.ThrowIfNull(eventDataBuilder);
        ArgumentNullException.ThrowIfNull(healthCheckService);
        ArgumentNullException.ThrowIfNull(configChangeNotifier);
        ArgumentNullException.ThrowIfNull(streamFlusher);
        ArgumentNullException.ThrowIfNull(sharedIteratorRegistry);
        ArgumentNullException.ThrowIfNull(tokenomicsHandler);

        BackendOptions = backendOptions;
        Queue = queue;
        Backends = backends;
        UserPriorityService = userPriorityService;
        UserProfileService = userProfileService;
        RequeueWorker = requeueWorker;
        EventClient = eventClient;
        Logger = logger;
        AsyncWorkerContext = asyncWorkerContext;
        StreamProcessorFactory = streamProcessorFactory;
        LifecycleManager = lifecycleManager;
        EventDataBuilder = eventDataBuilder;
        HealthCheckService = healthCheckService;
        ConfigChangeNotifier = configChangeNotifier;
        SharedIteratorRegistry = sharedIteratorRegistry;
        StreamFlusher = streamFlusher;
        TokenomicsHandler = tokenomicsHandler;
        Admission = admission;
    }
}