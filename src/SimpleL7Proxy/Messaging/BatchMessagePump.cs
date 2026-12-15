using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace SimpleL7Proxy.Messaging;

internal sealed class BatchMessagePumpOptions
{
    public int MaxBatchItems { get; init; } = 99;
    public int FlushCountThreshold { get; init; } = 1;
    public TimeSpan FlushInterval { get; init; } = TimeSpan.FromMilliseconds(500);
    public int WaitThreshold { get; init; } = int.MaxValue;
    public TimeSpan ShutdownDrainTimeout { get; init; } = TimeSpan.FromSeconds(30);
    // Only transports opting into persistent recovery use the retry loop.
    public ILogger? RecoveryLogger { get; init; }
}

internal sealed class BatchMessagePump<TBatch, TItem> : IDisposable
    where TBatch : class
{
    private static readonly TimeSpan NormalWaitInterval = TimeSpan.FromMilliseconds(500);

    private readonly string _destination;
    private readonly IBatchMessageTransport<TBatch, TItem> _transport;
    private readonly Func<CancellationToken, ValueTask<TBatch>> _createBatchAsync;
    private readonly Func<CancellationToken, ValueTask<TBatch>> _recoverBatchAsync;
    private readonly BatchMessagePumpOptions _options;
    private readonly ConcurrentQueue<TItem> _queue = new();
    private readonly CancellationTokenSource _cancellationTokenSource = new();
    private readonly SemaphoreSlim _startLock = new(1, 1);

    private Task? _writerTask;
    private TBatch? _batch;
    private volatile bool _isRunning;
    private volatile bool _isRecovering;
    private volatile bool _isShuttingDown;
    private volatile bool _beginShutdown;
    private int _entryCount;
    private int _flushedThisMinute;
    private int _flushedLastMinute;
    private long _currentMinuteTicks;
    private long _sendSequence;
    private long _lastSuccessfulSend;
    private bool _disposed;

    public BatchMessagePump(
        string destination,
        IBatchMessageTransport<TBatch, TItem> transport,
        Func<CancellationToken, ValueTask<TBatch>> createBatchAsync,
        Func<CancellationToken, ValueTask<TBatch>> recoverBatchAsync,
        BatchMessagePumpOptions? options = null)
    {
        _destination = destination ?? throw new ArgumentNullException(nameof(destination));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _createBatchAsync = createBatchAsync ?? throw new ArgumentNullException(nameof(createBatchAsync));
        _recoverBatchAsync = recoverBatchAsync ?? throw new ArgumentNullException(nameof(recoverBatchAsync));
        _options = options ?? new BatchMessagePumpOptions();
    }

    public int Count => _queue.Count;

    public int EntryCount => Volatile.Read(ref _entryCount);

    public int FlushedLastMinute => Volatile.Read(ref _flushedLastMinute);

    public bool IsRunning => _isRunning;
    public bool IsRecovering => _isRecovering;

    public bool IsShuttingDown => _isShuttingDown;

    public void BeginShutdown()
    {
        _beginShutdown = true;
    }

    public void Enqueue(TItem? item)
    {
        if (item == null || !_isRunning || _isShuttingDown)
        {
            return;
        }

        // For string items, trim leading newlines (backward compatibility)
        if (item is string str)
        {
            if (str.StartsWith("\n\n", StringComparison.Ordinal))
            {
                item = (TItem)(object)str.Substring(2);
            }
        }

        Interlocked.Increment(ref _entryCount);
        _queue.Enqueue(item);
    }

    public async Task StartAsync(CancellationToken cancellationToken, CancellationToken startupDeadline = default)
    {
        if (_isRunning)
        {
            return;
        }

        await _startLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isRunning)
            {
                return;
            }

            try
            {
                _batch = await _recoverBatchAsync(startupDeadline.CanBeCanceled ? startupDeadline : cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (_options.RecoveryLogger is not null && !cancellationToken.IsCancellationRequested)
            {
                // The startup deadline bounds host startup, not the lifetime of a configured exporter.
                _isRecovering = true;
                _options.RecoveryLogger.LogWarning("Initial batch unavailable ({ErrorType}); writer will retry.", ex.GetType().Name);
            }
            _isRunning = true;
            _writerTask = Task.Run(() => RunAsync(_cancellationTokenSource.Token), _cancellationTokenSource.Token);
        }
        finally
        {
            _startLock.Release();
        }
    }

    public async Task StopAsync()
    {
        if (_writerTask == null)
        {
            return;
        }

        _isShuttingDown = true;

        if (_options.RecoveryLogger is not null)
        {
            _beginShutdown = true;
            _cancellationTokenSource.CancelAfter(_options.ShutdownDrainTimeout);
            await _writerTask.ConfigureAwait(false);
            return;
        }

        var drainDeadline = DateTime.UtcNow.Add(_options.ShutdownDrainTimeout);
        while (_isRunning && Count > 0 && DateTime.UtcNow < drainDeadline)
        {
            await Task.Delay(100).ConfigureAwait(false);
        }

        _cancellationTokenSource.Cancel();
        await _writerTask.ConfigureAwait(false);
        _isRunning = false;
    }

    private async Task RunAsync(CancellationToken lifetimeToken)
    {
        var pendingTasks = new List<(Task Task, List<TItem> Items, int Count, TBatch Batch, long Attempt)>();
        var pendingItems = new List<TItem>();
        using var timer = new PeriodicTimer(NormalWaitInterval);
        var lastSendTime = DateTime.UtcNow;

        try
        {
            while (!lifetimeToken.IsCancellationRequested)
            {
                await HarvestCompletedSendsAsync(pendingTasks, lifetimeToken).ConfigureAwait(false);
                if (_options.RecoveryLogger is not null && _isShuttingDown && Count == 0 && pendingItems.Count == 0)
                {
                    if (pendingTasks.Count == 0) break;
                    await Task.WhenAny(pendingTasks.Select(p => p.Task)).ConfigureAwait(false);
                    continue;
                }

                if (_batch is null && _options.RecoveryLogger is not null)
                {
                    _batch = await RetryAsync("open", _recoverBatchAsync, lifetimeToken).ConfigureAwait(false);
                }
                FillCurrentBatch(_options.MaxBatchItems, pendingItems);

                var currentBatch = _batch;
                if (currentBatch is not null)
                {
                    var batchCount = _transport.GetCount(currentBatch);
                    if (ShouldFlush(batchCount, DateTime.UtcNow - lastSendTime) ||
                        (_options.RecoveryLogger is not null && _isShuttingDown && batchCount > 0))
                    {
                        var success = DispatchBatch(pendingTasks, ref pendingItems, lifetimeToken);
                        lastSendTime = DateTime.UtcNow;
                        if (_options.RecoveryLogger is not null && _isShuttingDown && Count == 0)
                        {
                            continue;
                        }
                        _batch = await NextBatchAsync(success, lifetimeToken).ConfigureAwait(false);
                        if (!success)
                        {
                            continue;
                        }
                    }
                }

                if (!_beginShutdown && EntryCount <= _options.WaitThreshold)
                {
                    try
                    {
                        await timer.WaitForNextTickAsync(lifetimeToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException ex) when (lifetimeToken.IsCancellationRequested ||
            (_options.RecoveryLogger is null && ex is TaskCanceledException))
        {
        }
        catch (Exception ex) when (_options.RecoveryLogger is not null)
        {
            _options.RecoveryLogger.LogError("Batch writer stopped unexpectedly ({ErrorType}).", ex.GetType().Name);
            throw;
        }
        finally
        {
            try
            {
                if (_options.RecoveryLogger is null)
                {
                    await DrainAndCloseAsync(pendingTasks, pendingItems).ConfigureAwait(false);
                }
                else
                {
                    ReEnqueueItems(pendingItems);
                    foreach (var (task, items, count, batch, _) in pendingTasks)
                    {
                        try
                        {
                            await task.ConfigureAwait(false);
                            UpdateFlushMetrics(count);
                        }
                        catch
                        {
                            ReEnqueueItems(items);
                        }
                        finally
                        {
                            _transport.DisposeBatch(batch);
                        }
                    }
                    if (_batch is not null) _transport.DisposeBatch(_batch);
                    try
                    {
                        await _transport.CloseAsync(lifetimeToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !lifetimeToken.IsCancellationRequested)
                    {
                        _options.RecoveryLogger.LogWarning("Transport close failed ({ErrorType}).", ex.GetType().Name);
                    }
                }
            }
            catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
            {
            }
            finally
            {
                _isRunning = false;
            }
        }
    }

    private async Task DrainAndCloseAsync(
        List<(Task Task, List<TItem> Items, int Count, TBatch Batch, long Attempt)> pendingTasks,
        List<TItem> pendingItems)
    {
        while (true)
        {
            await HarvestCompletedSendsAsync(pendingTasks, CancellationToken.None).ConfigureAwait(false);
            FillCurrentBatch(_options.MaxBatchItems, pendingItems);

            var currentBatch = _batch;
            if (currentBatch is not null && _transport.GetCount(currentBatch) > 0)
            {
                var success = DispatchBatch(pendingTasks, ref pendingItems, CancellationToken.None);
                _batch = await NextBatchAsync(success, CancellationToken.None).ConfigureAwait(false);
            }
            else if (pendingTasks.Count > 0)
            {
                foreach (var (task, items, _, batch, _) in pendingTasks)
                {
                    try
                    {
                        await task.ConfigureAwait(false);
                    }
                    catch
                    {
                        ReEnqueueItems(items);
                    }
                    finally
                    {
                        _transport.DisposeBatch(batch);
                    }
                }

                pendingTasks.Clear();
            }
            else
            {
                break;
            }
        }

        if (_batch is not null)
        {
            _transport.DisposeBatch(_batch);
            _batch = null;
        }

        try
        {
            await _transport.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private bool DispatchBatch(
        List<(Task Task, List<TItem> Items, int Count, TBatch Batch, long Attempt)> pendingTasks,
        ref List<TItem> pendingItems, CancellationToken token)
    {
        if (_batch is not { } sentBatch)
        {
            return true;
        }

        var flushedCount = _transport.GetCount(sentBatch);
        _batch = null;

        try
        {
            pendingTasks.Add((StartSend(sentBatch, token), pendingItems, flushedCount, sentBatch, ++_sendSequence));
        }
        catch
        {
            _transport.DisposeBatch(sentBatch);
            ReEnqueueItems(pendingItems);
            pendingItems = [];
            return false;
        }

        // Transfer ownership before allocating the next batch; a failed create must not replay a successful send.
        pendingItems = [];
        return true;
    }

    private Task StartSend(TBatch batch, CancellationToken token)
    {
        try
        {
            return _transport.SendAsync(_destination, batch, _options.RecoveryLogger is null ? CancellationToken.None : token);
        }
        catch (Exception ex) when (_options.RecoveryLogger is not null)
        {
            return Task.FromException(ex);
        }
    }

    private ValueTask<TBatch> NextBatchAsync(bool dispatched, CancellationToken token) =>
        _options.RecoveryLogger is not null ? RetryAsync("create", _createBatchAsync, token) :
        dispatched ? _createBatchAsync(CancellationToken.None) : _recoverBatchAsync(CancellationToken.None);

    private async ValueTask<T> RetryAsync<T>(string operation, Func<CancellationToken, ValueTask<T>> action,
        CancellationToken token, Exception? failure = null)
    {
        var delay = TimeSpan.FromMilliseconds(500);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (failure is not null)
            {
                _isRecovering = true;
                _options.RecoveryLogger!.LogWarning("Batch {Operation} failed ({ErrorType}); retry delay {DelayMs} ms.",
                    operation, failure.GetType().Name, delay.TotalMilliseconds);
                await Task.Delay(delay, token).ConfigureAwait(false);
                delay = TimeSpan.FromMilliseconds(Math.Min(8000, delay.TotalMilliseconds * 2));
            }
            try
            {
                var result = await action(token).ConfigureAwait(false);
                if (_isRecovering)
                    _options.RecoveryLogger!.LogInformation("Batch {Operation} recovered.", operation);
                _isRecovering = false;
                return result;
            }
            catch (Exception ex)
            {
                token.ThrowIfCancellationRequested();
                failure = ex;
            }
        }
    }

    private async ValueTask HarvestCompletedSendsAsync(List<(Task Task, List<TItem> Items, int Count, TBatch Batch, long Attempt)> pendingTasks,
        CancellationToken token)
    {
        for (int i = pendingTasks.Count - 1; i >= 0; i--)
        {
            var (task, items, count, batch, attempt) = pendingTasks[i];
            if (!task.IsCompleted)
            {
                continue;
            }

            // A later send already proved recovery, even if this older failure arrived on another tick.
            // Keep ownership in the pending list and pipeline the replay alongside new work.
            if (!task.IsCompletedSuccessfully && _options.RecoveryLogger is not null && attempt < _lastSuccessfulSend)
            {
                token.ThrowIfCancellationRequested();
                _options.RecoveryLogger.LogDebug("Replaying earlier failed batch ({ErrorType}).",
                    task.Exception?.GetBaseException().GetType().Name ?? nameof(OperationCanceledException));
                pendingTasks[i] = (StartSend(batch, token), items, count, batch, ++_sendSequence);
                continue;
            }

            pendingTasks.RemoveAt(i);
            try
            {
                if (!task.IsCompletedSuccessfully)
                {
                    var failure = task.Exception?.GetBaseException() ?? new OperationCanceledException();
                    if (_options.RecoveryLogger is null)
                    {
                        ReEnqueueItems(items);
                        continue;
                    }
                    // Only one probe backs off. While it fails the queue keeps signalling backpressure.
                    await RetryAsync("send", async ct =>
                    {
                        await _transport.SendAsync(_destination, batch, ct).ConfigureAwait(false);
                        return true;
                    }, token, failure).ConfigureAwait(false);
                    attempt = ++_sendSequence;
                }
                _lastSuccessfulSend = Math.Max(_lastSuccessfulSend, attempt);
                UpdateFlushMetrics(count);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                ReEnqueueItems(items);
                throw;
            }
            finally
            {
                _transport.DisposeBatch(batch);
            }
        }
    }

    private void FillCurrentBatch(int count, List<TItem> pendingItems)
    {
        if (_batch is not { } currentBatch)
        {
            return;
        }

        for (int i = 0; i < count; i++)
        {
            if (!_queue.TryDequeue(out var message))
            {
                break;
            }

            if (_transport.TryAdd(currentBatch, message))
            {
                Interlocked.Decrement(ref _entryCount);
                pendingItems.Add(message);
                continue;
            }

            if (_transport.GetCount(currentBatch) == 0)
            {
                Interlocked.Decrement(ref _entryCount);
            }
            else
            {
                _queue.Enqueue(message);
            }

            break;
        }
    }

    private void ReEnqueueItems(List<TItem> items)
    {
        foreach (var item in items)
        {
            _queue.Enqueue(item);
            Interlocked.Increment(ref _entryCount);
        }
    }

    private void UpdateFlushMetrics(int count)
    {
        var nowMinute = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMinute;
        if (nowMinute != _currentMinuteTicks)
        {
            _flushedLastMinute = _flushedThisMinute;
            _flushedThisMinute = count;
            _currentMinuteTicks = nowMinute;
        }
        else
        {
            _flushedThisMinute += count;
        }
    }

    private bool ShouldFlush(int batchCount, TimeSpan elapsed)
    {
        if (batchCount == 0)
        {
            return false;
        }

        if (batchCount >= _options.FlushCountThreshold)
        {
            return true;
        }

        return elapsed >= _options.FlushInterval;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _cancellationTokenSource.Dispose();
        _startLock.Dispose();
        _disposed = true;
    }
}