namespace LeaseGateLite.Contracts;

/// <summary>
/// Cross-platform single-flight asynchronous poller with exponential backoff on failure,
/// immediate refresh coalescing, and clean cancellation/restart semantics.
/// </summary>
public sealed class SingleFlightPoller : IDisposable
{
    public static readonly TimeSpan DefaultBaseInterval = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan DefaultMaxBackoffInterval = TimeSpan.FromSeconds(16);

    private readonly Func<CancellationToken, Task<bool>> _pollAction;
    private readonly TimeSpan _baseInterval;
    private readonly TimeSpan _maxBackoffInterval;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly object _stateLock = new();
    private CancellationTokenSource? _loopCts;
    private CancellationTokenSource? _wakeCts;
    private Task? _loopTask;
    private int _disposed;

    public SingleFlightPoller(
        Func<CancellationToken, Task<bool>> pollAction,
        TimeSpan? baseInterval = null,
        TimeSpan? maxBackoffInterval = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _pollAction = pollAction ?? throw new ArgumentNullException(nameof(pollAction));
        _baseInterval = baseInterval is { } b && b > TimeSpan.Zero ? b : DefaultBaseInterval;
        _maxBackoffInterval = maxBackoffInterval is { } m && m >= _baseInterval
            ? m
            : TimeSpan.FromMilliseconds(Math.Max(_baseInterval.TotalMilliseconds, DefaultMaxBackoffInterval.TotalMilliseconds));
        _delayAsync = delayAsync ?? ((delay, ct) => Task.Delay(delay, ct));
    }

    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
            {
                return _loopCts is not null && _disposed == 0;
            }
        }
    }

    public void Start()
    {
        lock (_stateLock)
        {
            if (_disposed != 0 || _loopCts is not null)
            {
                return;
            }

            var cts = new CancellationTokenSource();
            _loopCts = cts;
            _loopTask = Task.Run(() => RunLoopAsync(cts.Token), CancellationToken.None);
        }
    }

    public void Stop()
    {
        CancellationTokenSource? loopCts;
        CancellationTokenSource? wakeCts;

        lock (_stateLock)
        {
            loopCts = _loopCts;
            _loopCts = null;
            wakeCts = _wakeCts;
            _wakeCts = null;
            _loopTask = null;
        }

        CancelAndDispose(wakeCts);
        CancelAndDispose(loopCts);
    }

    /// <summary>
    /// Runs a single-flight poll immediately (serializing cleanly behind any in-flight poll)
    /// and resets the background backoff wait timer.
    /// </summary>
    public async Task<bool> TriggerImmediateAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        SignalWake();
        return await ExecuteSingleFlightAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Task? loopTask;
        CancellationTokenSource? loopCts;
        CancellationTokenSource? wakeCts;

        lock (_stateLock)
        {
            loopTask = _loopTask;
            _loopTask = null;
            loopCts = _loopCts;
            _loopCts = null;
            wakeCts = _wakeCts;
            _wakeCts = null;
        }

        CancelAndDispose(wakeCts);
        CancelAndDispose(loopCts);

        if (loopTask is not null)
        {
            try
            {
                loopTask.Wait(TimeSpan.FromMilliseconds(500));
            }
            catch
            {
                // Best-effort wait during shutdown
            }
        }

        _runGate.Dispose();
    }

    private async Task RunLoopAsync(CancellationToken loopToken)
    {
        var currentDelay = _baseInterval;

        while (!loopToken.IsCancellationRequested)
        {
            var succeeded = await ExecuteSingleFlightAsync(loopToken).ConfigureAwait(false);
            if (loopToken.IsCancellationRequested)
            {
                break;
            }

            currentDelay = succeeded
                ? _baseInterval
                : TimeSpan.FromMilliseconds(Math.Min(
                    _maxBackoffInterval.TotalMilliseconds,
                    currentDelay.TotalMilliseconds * 2));

            var wakeCts = new CancellationTokenSource();
            lock (_stateLock)
            {
                if (loopToken.IsCancellationRequested || _disposed != 0)
                {
                    wakeCts.Dispose();
                    break;
                }

                _wakeCts = wakeCts;
            }

            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(loopToken, wakeCts.Token);
                await _delayAsync(currentDelay, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!loopToken.IsCancellationRequested)
            {
                currentDelay = _baseInterval;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            finally
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_wakeCts, wakeCts))
                    {
                        _wakeCts = null;
                    }
                }

                wakeCts.Dispose();
            }
        }
    }

    private async Task<bool> ExecuteSingleFlightAsync(CancellationToken cancellationToken)
    {
        var entered = false;
        try
        {
            await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;

            if (Volatile.Read(ref _disposed) != 0 || cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            return await _pollAction(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (entered)
            {
                try
                {
                    _runGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Disposed concurrently during shutdown
                }
            }
        }
    }

    private void SignalWake()
    {
        CancellationTokenSource? wakeCts;
        lock (_stateLock)
        {
            wakeCts = _wakeCts;
        }

        if (wakeCts is not null)
        {
            try
            {
                wakeCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already completed or disposed
            }
        }
    }

    private static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore duplicate disposal
        }
        finally
        {
            try
            {
                cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Ignore duplicate disposal
            }
        }
    }
}
