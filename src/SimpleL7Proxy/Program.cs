using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.ApplicationInsights.WorkerService;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

using SimpleL7Proxy.Auth;
using SimpleL7Proxy.Backend;
using SimpleL7Proxy.Backend.Iterators;

using Azure.Messaging.ServiceBus;

using SimpleL7Proxy.Admission;
using SimpleL7Proxy.Async;
using SimpleL7Proxy.Config;
using SimpleL7Proxy.Events;
using SimpleL7Proxy.Proxy;
using SimpleL7Proxy.Plugin;
using SimpleL7Proxy.Queue;
using SimpleL7Proxy.StreamProcessor;
using SimpleL7Proxy.User;
using SimpleL7Proxy.Tokenomics;

//using SimpleL7Proxy.EventGrid;
using SimpleL7Proxy.Async.ServiceBus;
using SimpleL7Proxy.Async.BlobStorage;
using SimpleL7Proxy.DTO;
using SimpleL7Proxy.Async.ServiceBus.SBQueue;
using SimpleL7Proxy.Async.ServiceBus.SBTopic;
using SimpleL7Proxy.Async.Jobs;

using System.Net;
using System.Text;

namespace SimpleL7Proxy;


// This code serves as the entry point for the .NET application.
// It sets up the necessary configurations, including logging and telemetry.
// The Main method is asynchronous and initializes the application, 
// setting up logging and loading backend options for further processing.

// The reads all the environment variables and sets up dependency injection for the application.
// After reading the configuration, it starts up the backend pollers and eventhub client.
// Once the backend indicates that it is ready, it starts up the server listener and worker tasks.

// a single cancelation token is shared and used to signal the application to shut down.

public class Program
{

    public static async Task Main(string[] args)
    {

        DateTime StartTime = DateTime.UtcNow;
        var startupLoggerFactory = LoggerFactory.Create(ConfigureLogging);
        var startupLogger = startupLoggerFactory.CreateLogger<Program>();

        // Bootstrap the bootstrapper !!!!
        // We can't even connect to App Config unless we know this
        ProxyConfig defaultBackendOptions = new ProxyConfig
        {
            UseOAuthGov = string.Equals(
                Environment.GetEnvironmentVariable("UseOAuthGov"), "true", StringComparison.OrdinalIgnoreCase),
            AppConfigConnectionString = Environment.GetEnvironmentVariable("AZURE_APPCONFIG_CONNECTION_STRING"),
            AppConfigEndpoint = Environment.GetEnvironmentVariable("AZURE_APPCONFIG_ENDPOINT"),
            AppConfigLabel = Environment.GetEnvironmentVariable("AZURE_APPCONFIG_LABEL"),
            AppConfigRefreshIntervalSeconds = int.TryParse(Environment.GetEnvironmentVariable("AZURE_APPCONFIG_REFRESH_INTERVAL_SECONDS"), out var refreshInterval) ? refreshInterval : 30,
        };

        DefaultCredential defaultCredential = new DefaultCredential(defaultBackendOptions);

        var appConfigBootstrap = new AppConfigService(startupLoggerFactory.CreateLogger<AppConfigService>(), defaultBackendOptions, defaultCredential);
        // Fire off the download — CreateBackendOptions will await completion before reading Settings.
        appConfigBootstrap.Start();

        var hostBuilder = Host.CreateDefaultBuilder(args)
            // .ConfigureHostOptions(options =>
            // {
            // Keep the proxy alive when a client disconnects or a request-path
            // exception occurs during response handling; we already log and recover.
            // options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
            // })
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                ConfigureLogging(logging);
            })
            .ConfigureServices((hostContext, services) =>
            {
                ConfigureDI(services, startupLoggerFactory, appConfigBootstrap, defaultCredential);
            });

        var frameworkHost = hostBuilder.Build();
        var serviceProvider = frameworkHost.Services;
        var logger = await InitializeRuntimeAsync(serviceProvider, appConfigBootstrap).ConfigureAwait(false);

        try
        {
            await frameworkHost.RunAsync();
        }
        catch (OperationCanceledException)
        {
            logger.LogDebug("[SHUTDOWN] Application shutdown requested");
        }
        catch (Exception e)
        {
            // Log full exception details including inner exceptions
            logger.LogError(e, "[ERROR] ✗ Unexpected startup error: {Message}", e.Message);

            var pe = new ProxyEvent();
            pe.Type = EventType.Exception;
            pe.SendEvent();
        }

        // await for the coordinated shutdown to complete before exiting Main, ensuring all cleanup logic runs
        // (RunAsync may return early if the host's ShutdownTimeout expires before StopAsync finishes)
        try
        {
            var shutdownService = serviceProvider.GetRequiredService<CoordinatedShutdownService>();
            await shutdownService.ShutdownComplete;
        }
        catch (ObjectDisposedException)
        {
            //nop - Shutdown may have completed already or may have timed out, in which case we just exit
        }

        catch (Exception ex)
        {
            //nop - Shutdown may have completed already or may have timed out, in which case we just exit
            logger.LogWarning(ex, "[SHUTDOWN] Coordinated shutdown did not complete gracefully");
        }

        logger.LogInformation("[SHUTDOWN] ✅ SimpleL7Proxy Service Stopped.  Version: {Version}  Runtime: {Runtime}", Banner.VERSION, DateTime.UtcNow - StartTime);
    }

    private static void ConfigureLogging(ILoggingBuilder logging)
    {
        var logLevelString = Environment.GetEnvironmentVariable("LOG_LEVEL") ?? "Information";
        var logLevel = Enum.TryParse<LogLevel>(logLevelString, true, out var l) ? l : LogLevel.Information;

        logging.AddConsole(options => options.FormatterName = "custom");
        logging.AddConsoleFormatter<CustomConsoleFormatter, SimpleConsoleFormatterOptions>();
        logging.SetMinimumLevel(logLevel);
        logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Warning);
    }

    private static async Task<ILogger> InitializeRuntimeAsync(IServiceProvider serviceProvider, AppConfigService appConfigBootstrap)
    {
        var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();
        var logger = loggerFactory.CreateLogger("StreamProcessor");

        var options = serviceProvider.GetRequiredService<IOptions<ProxyConfig>>().Value;
        Banner.Display(options, appConfigBootstrap.Status());

        appConfigBootstrap.Notifier = serviceProvider.GetRequiredService<ConfigChangeNotifier>();
        appConfigBootstrap.HostCollection = serviceProvider.GetRequiredService<IHostHealthCollection>();


        BaseStreamProcessor.SetLogger(logger);

        serviceProvider.GetRequiredService<ICommonEventData>();
        serviceProvider.GetRequiredService<ProxyEventInitializer>();

        HostConfig.Initialize(logger, serviceProvider);

        var hostCollection = serviceProvider.GetRequiredService<IHostHealthCollection>();
        ConfigFactory.RegisterBackends(options, null, appConfigBootstrap.WarmSettings, hostCollection);

        var readiness = serviceProvider.GetRequiredService<ReadinessRegistry>();

        // Initialize AsyncWorker static dependencies (only if async mode is enabled).
        // SBTopicService, SBQueueService, AsyncFeeder, BlobWorkerPump are all
        // registered as IHostedService in RegisterAsyncDI — the host starts them
        // in registration order and stops them in reverse. Per-service shutdown
        // ordering is handled via IShutdownParticipant in CoordinatedShutdownService.
        if (options.AsyncModeEnabled)
        {
            var fileStore = serviceProvider.GetRequiredService<IAsyncFileStore>();
            var streamingStore = serviceProvider.GetRequiredService<IAsyncStreamingStore>();
            var asyncWorkerLogger = loggerFactory.CreateLogger<AsyncWorker>();
            var probeService = serviceProvider.GetRequiredService<ProbeServer>();
            var messages = serviceProvider.GetRequiredService<TemplateLoader>();
            AsyncWorker.Initialize(fileStore, streamingStore, asyncWorkerLogger, messages, options, probeService);
        }

        // ProbeServer is always started — must outlive every other service so the
        // container orchestrator continues to see healthy probes during drain.
        await serviceProvider.GetRequiredService<ProbeServer>().StartAsync(default).ConfigureAwait(false);

        var appLifetime = serviceProvider.GetRequiredService<IHostApplicationLifetime>();
        appLifetime.ApplicationStarted.Register(async () =>
        {
            var composite = serviceProvider.GetRequiredService<CompositeEventClient>();
            ConfigFactory.OutputEnvVars(options);

            await readiness.WaitForReadyAsync().ConfigureAwait(false);

            logger.LogInformation("[STARTUP] ✓ All hosted services started — active event loggers: {Loggers}",
                composite.ClientType);
        });

        return logger;
    }

    private static void ConfigureAppInsights(IServiceCollection services, ProxyConfig options, ILogger startupLogger)
    {
        var aiConnectionString = options.AppInsightsConnectionString;
        if (!string.IsNullOrEmpty(aiConnectionString))
        {
            // Register Application Insights — also adds the ILogger → App Insights provider,
            // so all ILogger output flows to both console and App Insights once the host starts.
            services.AddApplicationInsightsTelemetryWorkerService(options =>
            {
                options.ConnectionString = aiConnectionString;
                options.EnableAdaptiveSampling = false; // Disable sampling to ensure all your custom telemetry is sent
            });

            // Filter out duplicate request telemetry
            services.Configure<TelemetryConfiguration>(config =>
            {
                config.TelemetryProcessorChainBuilder.Use(next => new RequestFilterTelemetryProcessor(next));
                config.TelemetryProcessorChainBuilder.Build();
            });

            startupLogger.LogInformation("[STARTUP] ✓ AppInsights initialized with custom request tracking");
        }
    }
    private static void ConfigureDI(IServiceCollection services, ILoggerFactory startupLoggerFactory, AppConfigService appConfigBootstrap, DefaultCredential defaultCredential)
    {
        services.AddSingleton(appConfigBootstrap);
        services.AddSingleton(defaultCredential);
        TryAddCompositeEventClient(services);

        // register the backend options
        var result = ConfigFactory.CreateOptions(appConfigBootstrap).GetAwaiter().GetResult();

        // Load cloud specific config information
        RegisterConfigOverrides(result.envOptions);

        // create a new logger based on configs loaded from App Config
        var startupLogger = startupLoggerFactory.CreateLogger<Program>();


        // a copy of the defaults
        AppConfigService.DEFAULT_OPTIONS = result.baseOptions;
        var backendOptions = result.envOptions;

        Console.Out.Flush();

        ConfigureAppInsights(services, backendOptions, startupLogger);
        services.RegisterBackendOptions(startupLogger, backendOptions);

        // Register event headers and event loggers .. needed for AWS
        RegisterEventHeaders(services, startupLogger, backendOptions);
        RegisterEventLoggers(services, startupLogger, backendOptions, backendOptions.EventLoggers);
        RegisterRequestPreprocessorPlugins(services, startupLogger, backendOptions.RequestPreprocessorPlugins);

        // Register refresh services only if App Configuration was reachable.
        appConfigBootstrap.RegisterServices(services, backendOptions);

        // Buffer flusher is a helper to periodically flush the buffers of all active streams.
        services.AddSingleton<StreamFlusher>();
        services.AddHostedService<StreamFlusher>(sp => sp.GetRequiredService<StreamFlusher>());

        services.AddSingleton<WorkerContext>();

        // Profile reads need a blob client whether or not async mode is on.
        // The lazy pump is not resolved unless a queued writer is created.
        services.AddSingleton(sp => new Lazy<BlobWorkerPump>(() => sp.GetRequiredService<BlobWorkerPump>()));
        services.AddSingleton<BlobWriterFactory>();

        if (backendOptions.AsyncModeEnabled)
            RegisterAsyncDI(services, startupLogger, backendOptions);
        else
        {
            // No-op writer satisfies the queued-write contract so consumers that
            // depend on IQueuedBlobWriter can resolve in non-async mode.
            services.AddSingleton<NullBlobWriter>();
            services.AddSingleton<IQueuedBlobWriter>(sp => sp.GetRequiredService<NullBlobWriter>());
            services.AddSingleton<IRequestSerializerService, NullRequestSerializerService>();
            services.AddSingleton<IAsyncFeeder, NullAsyncFeeder>();
            // AsyncWorkerContext, IAsyncRequestStore, and TemplateLoader are intentionally
            // not registered when async mode is disabled — WorkerContext.AsyncWorkerContext
            // resolves to null and is never read because request.runAsync stays false.
        }

        services.AddSingleton<IUserPriorityService, UserPriority>();
        services.AddSingleton<UserProfile>();
        services.AddSingleton<IUserProfileService>(provider => provider.GetRequiredService<UserProfile>());
        services.AddHostedService<UserProfile>(provider => provider.GetRequiredService<UserProfile>());
        services.AddSingleton<ProfileEnricher>();

        // Register tokenomics-related services.
        services.AddSingleton<TokenRollupCollector>();
        services.AddHostedService<TokenRollupCollector>(sp => sp.GetRequiredService<TokenRollupCollector>());

        services.AddSingleton<LiveMetrics>();
        services.AddHostedService<LiveMetrics>(sp => sp.GetRequiredService<LiveMetrics>());

        services.AddSingleton<TokenomicsSettings>();
        services.AddSingleton<TokenMetricsCache>();
        services.AddHostedService<TokenMetricsCache>(sp => sp.GetRequiredService<TokenMetricsCache>());
        
        services.AddSingleton<TokenomicsHandler>();

        services.AddSingleton<IRequeueWorker, RequeueDelayWorker>();
        services.AddSingleton<IShutdownParticipant>(sp => (IShutdownParticipant)sp.GetRequiredService<IRequeueWorker>());

        // Each host gets a child breaker; the endpoint monitor owns the parent.
        services.AddTransient<ICircuitBreaker>(sp => new CircuitBreaker(
            sp.GetRequiredService<IOptions<ProxyConfig>>(),
            sp.GetRequiredService<ILogger<CircuitBreaker>>(),
            isParent: false));
        services.AddKeyedSingleton<ICircuitBreaker>(
            nameof(EndpointMonitorService),
            (sp, _) => new CircuitBreaker(
                sp.GetRequiredService<IOptions<ProxyConfig>>(),
                sp.GetRequiredService<ILogger<CircuitBreaker>>(),
                isParent: true));

        services.AddSingleton<ConfigChangeNotifier>();
        services.AddSingleton<ProxyEventInitializer>();
        services.AddSingleton<EndpointMonitorService>();
        services.AddSingleton<IEndpointMonitorService>(sp => sp.GetRequiredService<EndpointMonitorService>());
        services.AddHostedService<EndpointMonitorService>(sp => sp.GetRequiredService<EndpointMonitorService>());
        services.AddSingleton<Server>();
        services.AddSingleton<ConcurrentSignal<RequestData>>();
        services.AddSingleton<IConcurrentPriQueue<RequestData>, ConcurrentPriQueue<RequestData>>();
        //services.AddSingleton<ProxyStreamWriter>();
        services.AddSingleton<IHostHealthCollection, HostCollectionManager>();
        services.AddSingleton<ReadinessRegistry>();
        services.AddSingleton<HealthCheckService>();
        services.AddSingleton<RequestLifecycleManager>();
        services.AddSingleton<EventDataBuilder>();
        RegisterAdmissionLedger(services, startupLogger, backendOptions.AdmissionLedger);
        services.AddSingleton<AdmissionController>();

        foreach (var provider in backendOptions.AuthProviderClass.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var providerType = typeof(Program).Assembly.GetType(provider, throwOnError: false)
                ?? typeof(Program).Assembly.GetType($"{typeof(Program).Namespace}.{provider}", throwOnError: false);

            if (providerType == null || providerType.IsAbstract || providerType.IsInterface
                || !typeof(IBackendTokenProvider).IsAssignableFrom(providerType))
            {
                startupLogger.LogWarning(
                    "[AUTH] Auth provider '{Provider}' was not found or does not implement {Interface}. Skipping.",
                    provider,
                    nameof(IBackendTokenProvider));
                continue;
            }

            services.AddSingleton(providerType);
            services.AddSingleton(typeof(IBackendTokenProvider), sp => sp.GetRequiredService(providerType));

            if (typeof(IHostedService).IsAssignableFrom(providerType))
                services.AddSingleton(typeof(IHostedService), sp => (IHostedService)sp.GetRequiredService(providerType));
        }

        // services.AddSingleton<IBackgroundWorker, BackgroundWorker>();

        services.AddHostedService<Server>(provider => provider.GetRequiredService<Server>());

        // ProbeServer is managed explicitly by CoordinatedShutdownService to ensure
        // it keeps running until the very end of shutdown (container orchestrator needs healthy probes)
        services.AddSingleton<ProbeServer>();

        // ASYNC RELATED — minimal fallback bindings.
        // In async mode RegisterAsyncDI registers these via the interface→class loop,
        // shadowing the entries below. They're kept here so non-async startup can still
        // construct CoordinatedShutdownService (which takes ISBTopicService + ISBQueueService).
        // The classes themselves no-op when AsyncModeEnabled=false.
        services.AddSingleton<IServiceBusFactory, ServiceBusFactory>();
        services.AddSingleton<ISBTopicService, SBTopicService>();
        services.AddSingleton<ISBQueueService, SBQueueService>();

        services.AddSingleton<AsyncRequestHydrator>();
        services.AddSingleton<AsyncRequestStatus>();
        services.AddSingleton<Lazy<AsyncRequestStatus>>(sp =>
            new Lazy<AsyncRequestStatus>(() => sp.GetRequiredService<AsyncRequestStatus>()));
        services.AddSingleton<OpenAIBackgroundRequest>();

        // Stream processor factory - optimized singleton for high-throughput scenarios
        services.AddSingleton<StreamProcessorFactory>();

        // Shared Iterator Registry — requests to the same path share the same iterator for fair distribution
        services.AddSingleton<SharedIteratorRegistry>();
        services.AddSingleton<ISharedIteratorRegistry>(sp => sp.GetRequiredService<SharedIteratorRegistry>());
        services.AddSingleton<IShutdownParticipant>(sp => sp.GetRequiredService<SharedIteratorRegistry>());

        services.AddHostedService<WorkerFactory>();
        services.AddTransient(source => new CancellationTokenSource());
        services.AddSingleton<CoordinatedShutdownService>();
        services.AddHostedService<CoordinatedShutdownService>(sp => sp.GetRequiredService<CoordinatedShutdownService>());
    }

    private static void RegisterAsyncDI(IServiceCollection services, ILogger startupLogger, ProxyConfig backendOptions)
    {
        // ─────────────────────────────────────────────────────────────────────────────
        // Async DI map (interface → implementation), resolved by reflection below.
        //
        // Writer-path bindings (registered explicitly further down, not via this map):
        //   IQueuedBlobWriter  → QueuedBlobWriter   (small-blob writes funnel through
        //                                            BlobWriteQueue — used by Server,
        //                                            AsyncFileStore, HealthCheckService)
        //   IBlobWriterFactory → BlobWriterFactory  (raw writers for the pump itself
        //                                            and for AsyncStreamingStore, which
        //                                            bypasses the queue to stream
        //                                            multi-GB response bodies)
        //
        // No consumer takes IBlobWriter directly — always inject IQueuedBlobWriter or
        // call IBlobWriterFactory.CreateBlobWriter() at the call site.
        // ─────────────────────────────────────────────────────────────────────────────
        const string asyncClassesRaw =
            "IServiceBusFactory:ServiceBusFactory, " +
            "ISBTopicService:SBTopicService, " +
            "ISBQueueService:SBQueueService, " +
            "IBlobWriterFactory:BlobWriterFactory, " +
            "IAsyncFeeder:AsyncFeeder";


        var assembly = typeof(Program).Assembly;
        var assemblyTypes = assembly.GetTypes();
        var asyncClasses = new Dictionary<string, string>();
        var classConfig = backendOptions.AsyncClassNames == "" ? asyncClassesRaw : backendOptions.AsyncClassNames;

        // validate that each classname listed implements the corresponding interface and in same namespace.
        foreach (var entry in classConfig.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = entry.Split(':', 2);
            if (parts.Length != 2) continue;

            var interfaceName = parts[0].Trim();
            var className = parts[1].Trim();

            var interfaceType = Array.Find(assemblyTypes, t => t.Name == interfaceName && t.IsInterface);
            var classType = Array.Find(assemblyTypes, t => t.Name == className && !t.IsAbstract);

            if (classType == null || interfaceType == null || !interfaceType.IsAssignableFrom(classType)
                || classType.Namespace != interfaceType.Namespace)
            {
                startupLogger.LogWarning("[ASYNC] Invalid AsyncClasses entry '{Entry}': class or interface not found, or class does not implement interface.", entry);
                continue;
            }

            asyncClasses[interfaceName] = className;
        }

        // Verify that all interfaces from the default raw list are present in classConfig
        var requiredInterfaces = new HashSet<string>(
            asyncClassesRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(e => e.Split(':', 2)[0].Trim()));
        var missingInterfaces = requiredInterfaces.Except(asyncClasses.Keys);
        foreach (var missing in missingInterfaces)
            startupLogger.LogWarning("[ASYNC] Required interface '{InterfaceName}' is missing from AsyncClasses config.", missing);

        // Register each validated interface→class mapping as singleton, and
        // additionally as IHostedService when the class implements one. This lets
        // the .NET host own start/stop ordering driven by registration order, and
        // shutdown ordering by IShutdownParticipant (where implemented).
        foreach (var kvp in asyncClasses)
        {
            var iType = Array.Find(assemblyTypes, t => t.Name == kvp.Key && t.IsInterface)!;
            var cType = Array.Find(assemblyTypes, t => t.Name == kvp.Value && !t.IsAbstract)!;
            if (cType == typeof(BlobWriterFactory))
                services.AddSingleton(iType, sp => sp.GetRequiredService<BlobWriterFactory>());
            else
                services.AddSingleton(iType, cType);

            if (typeof(IHostedService).IsAssignableFrom(cType))
            {
                // AddHostedService<T> uses TryAddEnumerable, which rejects T=IHostedService
                // because it can't distinguish multiple registrations of the same closed type.
                // Register IHostedService directly with a factory keyed off the singleton.
                services.AddSingleton<IHostedService>(sp => (IHostedService)sp.GetRequiredService(iType));
            }
        }

        // BlobWriteQueue tuning (worker count, batch size, dedup) — consumed by
        // BlobWriteQueue's ctor below.
        services.AddSingleton(provider =>
        {
            return new BlobWriteQueueOptions
            {
                WorkerCount = backendOptions.AsyncBlobWorkerCount,
                MaxQueueSize = 10000,
                BatchWaitTimeMs = 100,
                MaxBatchSize = 25,
                EnableBatching = true,
                EnableDeduplication = true,
                MetricsIntervalSeconds = 30
            };
        });

        services.AddSingleton<BlobWorkerPump>();
        services.AddHostedService(sp => sp.GetRequiredService<BlobWorkerPump>());
        // Lazy<BlobWorkerPump> is registered before the async-mode check. CreateQueuedBlobWriter resolves it.

        // Distinct binding for consumers that explicitly want the queued write path.
        // Resolved through the factory so the wrapping logic lives in one place.
        services.AddSingleton<IQueuedBlobWriter>(sp => sp.GetRequiredService<IBlobWriterFactory>().CreateQueuedBlobWriter());

        // Two-store split:
        //   AsyncFileStore     → small one-shot blobs through the BlobWriteQueue (headers,
        //                        status messages, server-scope request snapshots). 1-RT
        //                        UploadAsync per item. Consumes IQueuedBlobWriter.
        //   AsyncStreamingStore → large/streamed response bodies bypassing the queue. Owns
        //                        a dedicated raw BlobWriter (from IBlobWriterFactory) whose
        //                        write path is BlobClient.OpenWriteAsync (~4 MiB transfer
        //                        buffer, no full-payload buffering — safe for multi-GB).
        services.AddSingleton<IAsyncFileStore, AsyncFileStore>();
        services.AddSingleton<IAsyncStreamingStore, AsyncStreamingStore>();

        services.AddSingleton<IRequestSerializerService, RequestSerializerService>();
        services.AddSingleton<AsyncWorkerContext>();
        services.AddSingleton<TemplateLoader>();
        services.AddHostedService<TemplateLoader>(sp => sp.GetRequiredService<TemplateLoader>());
    }


    /// <summary>
    /// Loads and applies the configured environment plugin so cloud-specific settings can override proxy options.
    /// </summary>
    
    private static void RegisterConfigOverrides(ProxyConfig envOptions)
    {
        try
        {
            var pluginClass = envOptions.EnvPluginClass;
            if (!string.IsNullOrEmpty(pluginClass))
            {
                var pluginType = typeof(Program).Assembly.GetType(pluginClass, throwOnError: false);
                if (pluginType != null && typeof(IConfigPlugin).IsAssignableFrom(pluginType))
                {
                    if (Activator.CreateInstance(pluginType) is IConfigPlugin plugin)
                    {
                        plugin.ProcessAsync().Wait();
                        ConfigParser.ApplyConfigPlugin(plugin, envOptions);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // Log the exception but don't let it crash the application
            Console.WriteLine($"Error occurred while processing config plugin: {ex.Message}");
        }
    }

    // Summary: Register the event headers for the proxy
    private static void RegisterEventHeaders(IServiceCollection services, ILogger startupLogger, ProxyConfig backendOptions)
    {
        var registered = false;
        var eventdataclass = backendOptions.EventHeaders;
        try
        {
            var dataType = string.IsNullOrEmpty(eventdataclass)
                ? null
                : typeof(Program).Assembly.GetType(eventdataclass, throwOnError: false);

            if (dataType != null && typeof(ICommonEventData).IsAssignableFrom(dataType))
            {
                var instance = (ICommonEventData)Activator.CreateInstance(dataType, Options.Create(backendOptions))!;
                services.AddSingleton(dataType, instance);
                services.AddSingleton<ICommonEventData>(instance);
                registered = true;
            }
        }
        catch (Exception ex)
        {
            startupLogger.LogWarning(ex, "[CONFIGS] Failed to register EventHeaders '{EventDataType}'.", eventdataclass);
        }
        finally
        {
            if (!registered)
            {
                startupLogger.LogWarning("[CONFIGS] EventHeaders '{EventDataType}' not found or invalid. Falling back to CommonEventHeaders.", eventdataclass);
                services.AddSingleton<ICommonEventData, CommonEventHeaders>();
            }
        }
    }

    private static void RegisterEventLoggers(IServiceCollection services, ILogger startupLogger, ProxyConfig backendOptions, string? eventLoggersRaw)
    {
        HashSet<string> enabledLoggers;
        if (!string.IsNullOrWhiteSpace(eventLoggersRaw))
        {
            enabledLoggers = new HashSet<string>(
                eventLoggersRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase);
            startupLogger.LogInformation("[CONFIGS] EVENT_LOGGERS: {EventLoggers}", string.Join(", ", enabledLoggers));
        }
        else
        {
            enabledLoggers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                backendOptions.LogToFile ? "file" : "eventhub"
            };
            startupLogger.LogInformation("[CONFIGS] EVENT_LOGGERS not set, falling back to legacy: {EventLoggers}", string.Join(", ", enabledLoggers));
        }

        foreach (var loggername in enabledLoggers)
        {
            if (loggername == "none")
            {
                startupLogger.LogInformation("[CONFIGS] Event logger 'none' specified, skipping event logger registration.");
                // No clients will ever call CompositeEventClient.Add() to satisfy the gate,
                // so close it via a startup hook.
                services.AddHostedService(svc => new ReadinessMarker(svc.GetRequiredService<CompositeEventClient>()));
                continue;

            }
            else if (loggername == "file")
            {
                services.AddSingleton<LogFileEventClient>(svc =>
                    new LogFileEventClient(backendOptions.LogFileName, svc.GetRequiredService<CompositeEventClient>(), svc.GetRequiredService<IOptions<ProxyConfig>>()));
                services.AddSingleton<IHostedService>(svc => (IHostedService)svc.GetRequiredService<LogFileEventClient>());
            }
            else if (loggername == "eventhub")
            {
                services.AddSingleton<EventHubClient>();
                services.AddSingleton<IHostedService>(svc => svc.GetRequiredService<EventHubClient>());
            }
            else
            {
                try
                {
                    var loggerType = typeof(Program).Assembly.GetType(loggername, throwOnError: false);
                    if (loggerType == null || !typeof(IEventClient).IsAssignableFrom(loggerType))
                    {
                        startupLogger.LogWarning("[CONFIGS] Event logger type '{LoggerType}' not found or does not implement IEventClient. Skipping.", loggername);
                        continue;
                    }

                    var capturedType = loggerType;
                    services.AddSingleton(capturedType, svc =>
                    {
                        var instance = ActivatorUtilities.CreateInstance(svc, capturedType);
                        startupLogger.LogInformation("[CONFIGS] ✓ Instantiated event logger: {LoggerType}", capturedType.Name);
                        return instance;
                    });

                    if (typeof(IHostedService).IsAssignableFrom(capturedType))
                    {
                        services.AddSingleton<IHostedService>(svc => (IHostedService)svc.GetRequiredService(capturedType));
                    }

                    startupLogger.LogInformation("[CONFIGS] Registered event logger: {LoggerType}", loggername);
                }
                catch (Exception ex)
                {
                    startupLogger.LogWarning(ex, "[CONFIGS] Failed to register event logger '{LoggerType}'. Skipping.", loggername);
                }
            }
        }
    }

    private static void RegisterRequestPreprocessorPlugins(IServiceCollection services, ILogger startupLogger, string? pluginsRaw)
    {
        var assembly = typeof(Program).Assembly;
        var assemblyTypes = assembly.GetTypes();
        var registeredCount = 0;

        if (!string.IsNullOrWhiteSpace(pluginsRaw))
        {
            foreach (var pluginName in pluginsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var pluginType = assembly.GetType(pluginName, throwOnError: false)
                        ?? Array.Find(assemblyTypes, t => t.Name.Equals(pluginName, StringComparison.Ordinal));

                    if (pluginType == null || pluginType.IsAbstract || !typeof(IRequestPreprocessorPlugin).IsAssignableFrom(pluginType))
                    {
                        startupLogger.LogWarning("[CONFIGS] Request preprocessor plugin '{PluginType}' not found or invalid. It must be a concrete type implementing IRequestPreprocessorPlugin.", pluginName);
                        continue;
                    }

                    var capturedType = pluginType;
                    services.AddSingleton(typeof(IRequestPreprocessorPlugin), svc =>
                    {
                        var instance = (IRequestPreprocessorPlugin)ActivatorUtilities.CreateInstance(svc, capturedType);
                        startupLogger.LogInformation("[CONFIGS] ✓ Instantiated request preprocessor plugin: {PluginType}", capturedType.FullName ?? capturedType.Name);
                        return instance;
                    });

                    if (typeof(IHostedService).IsAssignableFrom(capturedType))
                    {
                        services.AddSingleton(typeof(IHostedService), svc => (IHostedService)svc.GetRequiredService(capturedType));
                    }

                    startupLogger.LogInformation("[CONFIGS] Registered request preprocessor plugin: {PluginType}", pluginName);
                    registeredCount++;
                }
                catch (Exception ex)
                {
                    startupLogger.LogWarning(ex, "[CONFIGS] Failed to register request preprocessor plugin '{PluginType}'. Skipping.", pluginName);
                }
            }
        }

        if (registeredCount == 0)
        {
            services.AddSingleton<IRequestPreprocessorPlugin, AllowAllRequestPreprocessorPlugin>();
            startupLogger.LogInformation("[CONFIGS] No request preprocessor plugins configured. Using AllowAllRequestPreprocessorPlugin.");
        }
    }

    /// <summary>
    /// Registers the admission ledger named by Admission:Ledger. "memory" selects the process-local
    /// ledger; any other value names a type in this assembly implementing IAdmissionLedger. A ledger
    /// that cannot be found or created is replaced by one that refuses every reservation.
    /// </summary>
    private static void RegisterAdmissionLedger(IServiceCollection services, ILogger startupLogger, string? ledgerName)
    {
        var name = string.IsNullOrWhiteSpace(ledgerName) ? "memory" : ledgerName.Trim();
        if (name.Equals("memory", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<IAdmissionLedger>(_ => new InMemoryAdmissionLedger());
            return;
        }

        var assembly = typeof(Program).Assembly;
        var ledgerType = assembly.GetType(name, throwOnError: false)
            ?? Array.Find(assembly.GetTypes(), t => t.Name.Equals(name, StringComparison.Ordinal));
        if (ledgerType == null || ledgerType.IsAbstract || !typeof(IAdmissionLedger).IsAssignableFrom(ledgerType))
        {
            startupLogger.LogError("[CONFIGS] Admission ledger '{Ledger}' not found or invalid; admission reservations will be refused.", name);
            services.AddSingleton<IAdmissionLedger>(new UnavailableAdmissionLedger("ledger type not found"));
            return;
        }

        services.AddSingleton<IAdmissionLedger>(svc =>
        {
            try
            {
                return (IAdmissionLedger)ActivatorUtilities.CreateInstance(svc, ledgerType);
            }
            catch (Exception ex)
            {
                startupLogger.LogError("[CONFIGS] Admission ledger '{Ledger}' could not be created ({ErrorType}); admission reservations will be refused.", name, ex.GetType().Name);
                return new UnavailableAdmissionLedger("ledger creation failed");
            }
        });
    }

    /// <summary>
    /// Ensures CompositeEventClient is registered exactly once.
    /// </summary>
    private static void TryAddCompositeEventClient(IServiceCollection services)
    {
        if (services.Any(sd => sd.ServiceType == typeof(CompositeEventClient)))
            return;

        services.AddSingleton<CompositeEventClient>();
        services.AddSingleton<IEventClient>(svc => svc.GetRequiredService<CompositeEventClient>());
    }
}
