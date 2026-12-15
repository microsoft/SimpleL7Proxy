using System.Collections.Concurrent;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shared.HealthProbe;
using SimpleL7Proxy.Backend;
using SimpleL7Proxy.Config;
using SimpleL7Proxy.Events;
using SimpleL7Proxy.Messaging;

namespace SimpleL7Proxy.Test;

[TestClass, DoNotParallelize]
public sealed class EventHubRecoveryTests
{
    private const string PrivateText = "synthetic-payload-must-not-be-logged";

    [TestMethod]
    [DataRow("create")]
    [DataRow("send-sync")]
    [DataRow("send-async")]
    [DataRow("late-sends")]
    [DataRow("startup")]
    public async Task OutageRecoversReadinessAndDeliversTheBacklog(string fault)
    {
        var config = new ProxyConfig { EventHubName = "fixture", EventHubNamespace = "fixture",
            EventHubMaxReconnectAttempts = 1, MaxUndrainedEvents = 12 };
        var options = Options.Create(config);
        var registry = new ReadinessRegistry(options, NullLogger<ReadinessRegistry>.Instance);
        var clients = new CompositeEventClient(registry);
        var credential = new DefaultCredential(config);
        var logger = new RecordingLogger();
        var transport = new FaultTransport();
        using var client = new EventHubClient(clients, options, logger, credential, transport);
        var health = new HealthCheckService(new HealthyBackend(), options, null, null, clients,
            NullLogger<HealthCheckService>.Instance, new AppConfigService(NullLogger<AppConfigService>.Instance, config, credential), registry);
        foreach (var gate in registry.Snapshot().Where(g => g.Participant != ReadinessParticipantEnum.EventClient))
            registry.MarkReady(gate.Participant);

        var startupFault = fault == "startup";
        transport.Fault = startupFault ? "create" : null;
        await client.StartAsync(CancellationToken.None);
        var expected = new List<string>();
        void Enqueue(int count)
        {
            for (var i = 0; i < count; ++i)
            {
                var item = $"{PrivateText}-{expected.Count}";
                clients.SendData(item);
                expected.Add(item);
            }
        }

        try
        {
            if (!startupFault)
            {
                await UntilAsync(() => health.GetStatus().Item2 == HealthStatusEnum.ReadinessReady);
                transport.Fault = fault;
                if (fault == "late-sends")
                {
                    for (var batch = 1; batch <= 6; ++batch)
                    {
                        Enqueue(10);
                        await UntilAsync(() => Volatile.Read(ref transport.Pending) == batch);
                    }
                    await Task.Delay(50);
                    transport.FailPending();
                }
                else
                {
                    Enqueue(10);
                }
            }
            await UntilAsync(() => Volatile.Read(ref transport.Failures) >= 2 &&
                health.GetStatus().Item2 == HealthStatusEnum.ReadinessFailedHosts);
            Assert.IsFalse(clients.IsHealthy());
            Enqueue(config.MaxUndrainedEvents + 1);
            Assert.AreEqual(config.MaxUndrainedEvents + 1, clients.Count);
            Assert.AreEqual(HealthStatusEnum.ReadinessZeroHosts, health.GetStatus().Item2);

            transport.Fault = null;
            if (fault == "late-sends")
            {
                // Only the probe can finish. The other sends and new work must still get dispatched.
                await UntilAsync(() => clients.Count == 0 && Volatile.Read(ref transport.Resends) >= 7 &&
                    health.GetStatus().Item2 == HealthStatusEnum.ReadinessReady, timeoutMs: 1250);
                Assert.AreEqual(1, logger.Lines.Count(line => line.Contains("retry delay", StringComparison.Ordinal)));
                transport.Replay.TrySetResult();
            }
            await UntilAsync(() => transport.Delivered.Count == expected.Count && clients.Count == 0 &&
                health.GetStatus().Item2 == HealthStatusEnum.ReadinessReady);
            Assert.IsTrue(clients.IsHealthy());
            CollectionAssert.AreEquivalent(expected, transport.Delivered.ToArray());
            Assert.IsTrue(logger.Lines.Any(line => line.Contains("retry delay", StringComparison.Ordinal)));
            Assert.IsFalse(logger.Lines.Any(line => line.Contains(PrivateText, StringComparison.Ordinal)));
        }
        finally
        {
            transport.Fault = null;
            transport.Replay.TrySetResult();
            transport.PendingFailure.TrySetCanceled();
            await clients.StopTimerAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.AreEqual(transport.Created, transport.Disposed);
    }

    [TestMethod]
    public async Task ShutdownCancelsRecoveryAndReportsUndeliveredItems()
    {
        var transport = new FaultTransport();
        using var pump = new BatchMessagePump<EventDataBatch, BatchMessageEnvelope>("test", transport,
            ct => transport.CreateBatchAsync("test", ct), ct => transport.CreateBatchAsync("test", ct),
            new BatchMessagePumpOptions { FlushCountThreshold = 1, RecoveryLogger = new RecordingLogger(),
                ShutdownDrainTimeout = TimeSpan.FromMilliseconds(100) });
        await pump.StartAsync(CancellationToken.None);
        transport.Fault = "send-async";
        pump.Enqueue(new("test", PrivateText));
        await UntilAsync(() => pump.IsRecovering);
        await pump.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsFalse(pump.IsRunning);
        Assert.AreEqual(1, pump.Count);
        Assert.AreEqual(transport.Created, transport.Disposed);
    }

    private static async Task UntilAsync(Func<bool> condition, int timeoutMs = 15_000)
    {
        using var deadline = new CancellationTokenSource(timeoutMs);
        while (!condition()) await Task.Delay(20, deadline.Token);
    }

    private sealed class FaultTransport : IBatchMessageTransport<EventDataBatch, BatchMessageEnvelope>
    {
        private readonly Dictionary<EventDataBatch, List<EventData>> _batches = [];
        public readonly ConcurrentQueue<string> Delivered = new();
        public readonly TaskCompletionSource PendingFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Replay = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile string? Fault;
        public int Failures, Created, Disposed, Pending, Resends;

        public void FailPending()
        {
            Interlocked.Add(ref Failures, Pending);
            PendingFailure.SetException(new IOException(PrivateText));
        }

        public Task OpenAsync(CancellationToken token) => Task.CompletedTask;
        public Task CloseAsync(CancellationToken token) => Task.CompletedTask;
        public ValueTask<EventDataBatch> CreateBatchAsync(string destination, CancellationToken token)
        {
            if (Fault == "create") throw Failure();
            var events = new List<EventData>();
            var batch = EventHubsModelFactory.EventDataBatch(1000, events);
            _batches.Add(batch, events);
            Created++;
            return ValueTask.FromResult(batch);
        }
        public bool TryAdd(EventDataBatch batch, BatchMessageEnvelope item) => batch.TryAdd(new EventData(item.Payload));
        public int GetCount(EventDataBatch batch) => batch.Count;
        public Task SendAsync(string destination, EventDataBatch batch, CancellationToken token)
        {
            if (Fault == "send-sync") throw Failure();
            if (Fault == "send-async") return Task.FromException(Failure());
            if (Fault == "late-sends")
            {
                Interlocked.Increment(ref Pending);
                return PendingFailure.Task;
            }
            if (Pending > 0 && Interlocked.Increment(ref Resends) > 1)
                return DeliverAfterReleaseAsync(_batches[batch], token);
            foreach (var item in _batches[batch]) Delivered.Enqueue(item.EventBody.ToString());
            return Task.CompletedTask;
        }
        private async Task DeliverAfterReleaseAsync(List<EventData> events, CancellationToken token)
        {
            await Replay.Task.WaitAsync(token);
            foreach (var item in events) Delivered.Enqueue(item.EventBody.ToString());
        }
        public void DisposeBatch(EventDataBatch batch)
        {
            Assert.IsTrue(_batches.Remove(batch), "Each batch must have exactly one owner.");
            batch.Dispose();
            Disposed++;
        }
        private Exception Failure()
        {
            Interlocked.Increment(ref Failures);
            return new IOException(PrivateText);
        }
    }

    private sealed class RecordingLogger : ILogger<EventHubClient>
    {
        public readonly ConcurrentQueue<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format) =>
            Lines.Enqueue(format(state, ex) + ex);
    }

    private sealed class HealthyBackend : IEndpointMonitorService
    {
        public int ActiveHostCount() => 1;
        public int EMSGetBackpressureDelay() => 0;
        public HostCollectionSnapshot RoutingSnapshot => throw new NotSupportedException();
        public string HostStatus => throw new NotSupportedException();
        public List<BaseHostHealth> GetHosts() => throw new NotSupportedException();
        public List<BaseHostHealth> GetActiveHosts() => throw new NotSupportedException();
        public List<BaseHostHealth> GetSpecificPathHosts() => throw new NotSupportedException();
        public List<BaseHostHealth> GetCatchAllHosts() => throw new NotSupportedException();
        public Task WaitForStartupAsync() => throw new NotSupportedException();
        public Task Stop() => throw new NotSupportedException();
    }
}
