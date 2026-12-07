using System.Collections.Concurrent;

namespace Hyperion.Windows;

// A configuration change closes admission before cancelling the current work.
// The state-store mutation is executed only after every admitted lease joined.
internal sealed class WindowsMappingWorkCoordinator
{
    internal sealed class Entry
    {
        internal readonly object Gate = new();
        internal readonly SemaphoreSlim Configuration = new(1, 1);
        internal CancellationTokenSource Stop = new();
        internal TaskCompletionSource Drained = Completed();
        internal bool Open = true;
        internal long Generation;
        internal int Active;
        private static TaskCompletionSource Completed()
        {
            var value = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            value.SetResult();
            return value;
        }
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    internal long Generation(string mappingId)
    {
        if (!_entries.TryGetValue(mappingId, out var entry)) return 0;
        lock (entry.Gate) return entry.Generation;
    }

    internal Lease? TryEnter(string mappingId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = _entries.GetOrAdd(mappingId, _ => new());
        lock (entry.Gate)
        {
            if (!entry.Open) return null;
            var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, entry.Stop.Token);
            if (entry.Active++ == 0)
                entry.Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return new(entry, stop, entry.Generation);
        }
    }

    internal async Task ReconfigureAsync(string mappingId, bool resumeAfter,
        Func<CancellationToken, Task> change, CancellationToken cancellationToken)
    {
        var entry = _entries.GetOrAdd(mappingId, _ => new());
        await entry.Configuration.WaitAsync(cancellationToken);
        try
        {
            CancellationTokenSource stop;
            Task drained;
            lock (entry.Gate)
            {
                entry.Open = false;
                entry.Generation++;
                stop = entry.Stop;
                drained = entry.Drained.Task;
            }
            await stop.CancelAsync();
            await drained.WaitAsync(cancellationToken);
            await change(cancellationToken);
            if (resumeAfter)
            {
                lock (entry.Gate)
                {
                    entry.Stop = new();
                    entry.Open = true;
                }
                stop.Dispose();
            }
        }
        finally { entry.Configuration.Release(); }
    }

    internal sealed class Lease : IDisposable
    {
        private readonly Entry _entry;
        private CancellationTokenSource? _stop;
        private readonly long _generation;
        internal Lease(Entry entry, CancellationTokenSource stop, long generation)
            => (_entry, _stop, _generation) = (entry, stop, generation);
        internal CancellationToken Token => _stop?.Token ?? throw new ObjectDisposedException(nameof(Lease));
        internal long Generation => _generation;
        internal bool IsCurrent
        {
            get { lock (_entry.Gate) return _stop is not null && _entry.Open && _entry.Generation == _generation; }
        }
        public void Dispose()
        {
            var stop = Interlocked.Exchange(ref _stop, null);
            if (stop is null) return;
            stop.Dispose();
            lock (_entry.Gate)
            {
                if (--_entry.Active == 0) _entry.Drained.TrySetResult();
            }
        }
    }
}
