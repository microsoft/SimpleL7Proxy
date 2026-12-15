using Azure.Messaging.EventHubs.Producer;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using SimpleL7Proxy.Config;
using SimpleL7Proxy.Messaging;

namespace SimpleL7Proxy.Events;

public class EventHubClient : IEventClient, IHostedService, IDisposable
{
    private bool _disposed = false;

    private readonly EventHubConfig? _config;
    private readonly IBatchMessageTransport<EventDataBatch, BatchMessageEnvelope>? _transport;
    private readonly BatchMessagePump<EventDataBatch, BatchMessageEnvelope>? _pump;
    private readonly ILogger<EventHubClient> _logger;
    private readonly CompositeEventClient _composite;
    private const string DefaultDestination = "eventhub";

    public static int ReconnectCount = 0;

    public EventHubClient(CompositeEventClient composite, 
        IOptions<ProxyConfig> options, 
        ILogger<EventHubClient> logger,
        DefaultCredential defaultCredential)
        : this(composite, options, logger, defaultCredential, null)
    {
    }

    internal EventHubClient(CompositeEventClient composite, IOptions<ProxyConfig> options,
        ILogger<EventHubClient> logger, DefaultCredential defaultCredential,
        IBatchMessageTransport<EventDataBatch, BatchMessageEnvelope>? batchTransport)
    {
        var BackendOptions = options?.Value ?? throw new ArgumentNullException(nameof(options));
        ArgumentNullException.ThrowIfNull(defaultCredential);

        try {
            _config = new EventHubConfig(BackendOptions);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to initialize EventHubConfig. EventHubClient will be disabled.");
            _config = null;
        }

        _composite = composite ?? throw new ArgumentNullException(nameof(composite));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        if (_config is not null)
        {
            var transport = batchTransport ?? new EventHubBatchTransport(_config, defaultCredential, _logger);
            _transport = transport;
            _pump = new BatchMessagePump<EventDataBatch, BatchMessageEnvelope>(
                destination: DefaultDestination,
                transport: transport,
                createBatchAsync: cancellationToken => transport.CreateBatchAsync(DefaultDestination, cancellationToken),
                recoverBatchAsync: RecoverBatchAsync,
                options: new BatchMessagePumpOptions
                {
                    FlushCountThreshold = 10,
                    FlushInterval = TimeSpan.FromSeconds(2),
                    WaitThreshold = BackendOptions.MaxUndrainedEvents / 4,
                    ShutdownDrainTimeout = TimeSpan.FromSeconds(30),
                    RecoveryLogger = _logger,
                });
        }
    }

    public int Count => _pump?.Count ?? 0;
    public int FlushedLastMinute => _pump?.FlushedLastMinute ?? 0;
    public string ClientType => _pump?.IsRunning == true ? "EventHub" : "EventHub (Disabled)";

    public bool IsHealthy()
    {
        return _pump is { IsRunning: true, IsRecovering: false, IsShuttingDown: false };
    }

    public void BeginShutdown()
    {
        _pump?.BeginShutdown();
    }

    public async Task StartAsync(CancellationToken cancellationToken) {
        if (_config == null)
        {
            _logger.LogInformation("EventHubClient configuration is null. EventHub will not be started.");
            return;
        }

        if (_pump == null)
        {
            _logger.LogInformation("EventHubClient pump is null. EventHub will not be started.");
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(_config.StartupSeconds));
        try {
            await _pump.StartAsync(cancellationToken, cts.Token).ConfigureAwait(false);
            
            _composite.Add(this);
            var ConnString = string.IsNullOrEmpty(_config.ConnectionString) ? "Not Set" : "Set";
            _logger.LogInformation("[EVENTHB] ✓ EventHub Client started: ConnectionString: {ConnString}, Name: {EventHubName}, Namespace: {EventHubNamespace}", ConnString, _config.EventHubName, _config.EventHubNamespace);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
            _logger.LogError("EventHubClient setup timed out before the writer started.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
            _logger.LogError("Failed to start EventHubClient ({ErrorType}).", ex.GetType().Name);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        // Shutdown is owned by CompositeEventClient to preserve ordering during coordinated stop.
        return Task.CompletedTask;
    }

    public async Task StopTimerAsync()
    {
        if (_pump == null)
        {
            return;
        }

        await _pump.StopAsync().ConfigureAwait(false);

        if (_pump.Count > 0)
        {
            _logger.LogWarning("[SHUTDOWN] EventHubClient stopped with {Count} items still in queue.", _pump.Count);
        }
    }

    public void SendData(string? value)
    {
        if (value != null)
        {
            _pump?.Enqueue(new BatchMessageEnvelope(DefaultDestination, value));
        }
    }

    private async ValueTask<EventDataBatch> RecoverBatchAsync(CancellationToken cancellationToken)
    {
        if (_transport == null || _config == null)
        {
            throw new InvalidOperationException("EventHub transport is not initialized.");
        }

        try
        {
            await _transport.CloseAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("EventHubClient: close before reconnect failed ({ErrorType}).", ex.GetType().Name);
        }

        Interlocked.Exchange(ref ReconnectCount, 0);

        var maxAttempts = Math.Max(1, _config.MaxReconnectAttempts);
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            Interlocked.Increment(ref ReconnectCount);
            try
            {
                await _transport.OpenAsync(cancellationToken).ConfigureAwait(false);
                var batch = await _transport.CreateBatchAsync(DefaultDestination, cancellationToken).ConfigureAwait(false);

                Interlocked.Exchange(ref ReconnectCount, 0);
                return batch;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("EventHubClient: Reconnect attempt {Attempt} failed ({ErrorType}).", attempt, ex.GetType().Name);
                if (attempt < maxAttempts)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(8000L, 500L * attempt)), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        throw new InvalidOperationException("EventHubClient: reconnect attempts exhausted.");
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                _pump?.Dispose();
            }
            _disposed = true;
        }
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}
