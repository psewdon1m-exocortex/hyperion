using System.Threading.Channels;

namespace Hyperion.Core;

public sealed class NetworkUnavailableException(string message = "Waiting for network; queued operations are retained.",
    NetworkFailureInfo? failure = null) : IOException(message)
{
    public NetworkFailureInfo? Failure { get; } = failure;
}

// One probe/route generation. Diagnostics observe this state machine; they
// cannot admit writes, bypass an authenticated probe or reset Retry-After.
public sealed class NetworkRecoveryCoordinator : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Func<CancellationToken, Task> _probe;
    private readonly Channel<bool> _signals = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource _shutdown = new();
    private CancellationTokenSource _route = new();
    private CancellationTokenSource? _probeAttempt;
    private readonly Task _worker;
    private readonly TimeSpan _debounce, _retry;
    private long _generation, _sequence;
    private int _attempt;
    private bool _waiting, _disposed;
    private DateTimeOffset _notBefore;
    private NetworkFailureInfo? _failure;
    public event Action? WorkAvailable;
    public event Action<NetworkRecoveryNotice>? DiagnosticChanged;
    public string State { get; private set; } = "Online";
    public NetworkFailureInfo? Failure { get { lock (_gate) return _failure; } }
    public NetworkRecoveryCoordinator(Func<CancellationToken, Task> probe, TimeSpan? debounce = null, TimeSpan? retry = null)
    { _probe = probe; _debounce = debounce ?? TimeSpan.FromMilliseconds(750); _retry = retry ?? TimeSpan.FromSeconds(30); _worker = RunAsync(); }
    public CancellationToken Admit()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_waiting) throw new NetworkUnavailableException(_failure?.Display ?? State, _failure);
            return _route.Token;
        }
    }
    public void Invalidate(string state = "Waiting for network", TimeSpan? retryAfter = null)
        => InvalidateCore(state, null, retryAfter);
    public void Invalidate(Exception error, TimeSpan? retryAfter = null)
    {
        retryAfter ??= (error as GuardedCycleRemoteException)?.RetryAfter ?? (error as KernelRateLimitException)?.RetryAfter;
        var info = NetworkFailure.Describe(error);
        InvalidateCore(NetworkFailure.State(error) ?? info.State, info, retryAfter);
    }
    private void InvalidateCore(string state, NetworkFailureInfo? failure, TimeSpan? retryAfter)
    {
        CancellationTokenSource route; CancellationTokenSource? probe; NetworkRecoveryNotice? notice = null;
        lock (_gate)
        {
            if (_disposed) return;
            // OS hints never erase the last concrete cause while admission is closed.
            failure ??= _waiting && _failure is not null && state == "Waiting for network" ? _failure : NetworkFailure.RouteHint(state);
            if (!_waiting || _failure != failure)
            { _attempt = 0; _failure = failure; notice = Notice(NetworkRecoveryStage.Waiting); }
            _waiting = true; State = failure.State; _generation++; route = _route; probe = _probeAttempt;
            ExtendNotBefore(retryAfter);
            if (notice is not null) notice = notice with { NextAttempt = NextAttempt() };
        }
        try { route.Cancel(); } catch (ObjectDisposedException) { }
        try { probe?.Cancel(); } catch (ObjectDisposedException) { }
        Publish(notice);
        _signals.Writer.TryWrite(true);
    }
    public void Recovered()
    {
        NetworkRecoveryNotice? notice = null;
        lock (_gate) if (!_waiting)
        { if (State != "Online" && _failure is not null) notice = Notice(NetworkRecoveryStage.Recovered); State = "Online"; _failure = null; }
        Publish(notice);
    }
    private NetworkRecoveryNotice Notice(NetworkRecoveryStage stage)
        => new(++_sequence, stage, _failure!, _attempt, DateTimeOffset.UtcNow, stage is NetworkRecoveryStage.Waiting or NetworkRecoveryStage.ProbeFailed ? NextAttempt() : null);
    private DateTimeOffset? NextAttempt() => _notBefore > DateTimeOffset.UtcNow ? _notBefore : null;
    private void Publish(NetworkRecoveryNotice? notice)
    {
        if (notice is null) return;
        foreach (var handler in DiagnosticChanged?.GetInvocationList() ?? [])
            try { ((Action<NetworkRecoveryNotice>)handler)(notice); }
            catch (Exception) { System.Diagnostics.Debug.WriteLine("Network diagnostic observer failed."); }
    }
    private void Wake()
    {
        foreach (var handler in WorkAvailable?.GetInvocationList() ?? [])
            try { ((Action)handler)(); }
            catch (Exception) { System.Diagnostics.Debug.WriteLine("Network recovery observer failed."); }
    }
    private void ExtendNotBefore(TimeSpan? delay)
    {
        if (delay is not { } value || value <= TimeSpan.Zero) return;
        var now = DateTimeOffset.UtcNow;
        var until = value >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + value;
        if (until > _notBefore) _notBefore = until;
    }
    private async Task RunAsync()
    {
        var ct = _shutdown.Token;
        try
        {
            while (await _signals.Reader.WaitToReadAsync(ct))
            {
                await Task.Delay(_debounce, ct);
                while (_signals.Reader.TryRead(out _)) { }
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    long generation; DateTimeOffset notBefore;
                    lock (_gate) { if (!_waiting) break; generation = _generation; notBefore = _notBefore; }
                    var remaining = notBefore - DateTimeOffset.UtcNow;
                    if (remaining > TimeSpan.Zero)
                    { await Task.Delay(remaining > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : remaining, ct); continue; }
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    lock (_gate) { if (generation != _generation || _disposed) continue; _probeAttempt = deadline; _attempt++; }
                    try
                    {
                        deadline.CancelAfter(SyncHttpPolicy.ControlTimeout);
                        await _probe(deadline.Token);
                        NetworkRecoveryNotice notice;
                        lock (_gate)
                        {
                            if (generation != _generation || _disposed) continue;
                            _route.Dispose(); _route = new(); _waiting = false; State = "Recovering operations"; _notBefore = default;
                            notice = Notice(NetworkRecoveryStage.ProbeSucceeded);
                        }
                        // Observers cannot turn a successful probe into a probe failure,
                        // deadlock the coordinator, or hold the route lock through UI dispatch.
                        Publish(notice); Wake(); break;
                    }
                    catch (Exception error) when (!ct.IsCancellationRequested)
                    {
                        NetworkRecoveryNotice notice;
                        lock (_gate)
                        {
                            if (generation != _generation || _disposed) continue;
                            _failure = NetworkFailure.Describe(error);
                            State = NetworkFailure.State(error) ?? "Waiting for connection recovery";
                            ExtendNotBefore(_retry);
                            ExtendNotBefore((error as GuardedCycleRemoteException)?.RetryAfter ?? (error as KernelRateLimitException)?.RetryAfter);
                            notice = Notice(NetworkRecoveryStage.ProbeFailed);
                        }
                        Publish(notice);
                    }
                    finally { lock (_gate) if (ReferenceEquals(_probeAttempt, deadline)) _probeAttempt = null; }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
    public async ValueTask DisposeAsync()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; }
        _shutdown.Cancel(); _route.Cancel(); await _worker;
        _route.Dispose(); _shutdown.Dispose();
    }
}
