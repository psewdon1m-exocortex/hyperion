using Hyperion.Core;

namespace Hyperion.Windows;

public sealed partial class WindowsSyncService
{
    private WindowsIncrementalSyncScheduler? _incremental;
    internal event Action<string, WindowsSyncDelay?>? DelayChanged;
    internal void PublishDelay(string id, WindowsSyncDelay? value)
    {
        foreach (var handler in DelayChanged?.GetInvocationList() ?? [])
            try { ((Action<string, WindowsSyncDelay?>)handler)(id, value); }
            catch (Exception) { System.Diagnostics.Debug.WriteLine("Sync delay subscriber failed."); }
    }
    public bool HasIncrementalScheduler => _incremental is not null;
    public long MappingGeneration(string mappingId) => _mappingWork.Generation(mappingId);
    internal void NotifyIncrementalWork() => MappingWorkAvailable?.Invoke("");

    internal async Task ResetIncrementalSchedulerAsync()
    {
        var current = Interlocked.Exchange(ref _incremental, null);
        if (current is not null) await current.DisposeAsync();
    }

    public async Task NotifyMappingsChangedAsync(CancellationToken ct = default)
    {
        if (_admissionPaused) return;
        if (new WindowsPreferencesStore(profile.StateDirectory).Read().ProtectedSynchronizationEnabled)
            await ResetIncrementalSchedulerAsync();
        else if (_incremental is { } scheduler)
            await Task.Run(() => scheduler.RefreshAsync(ct), ct);
        NotifyIncrementalWork();
    }

    public Task<WindowsSyncResult> SyncIncrementalAsync(string clientId, IReadOnlyList<SyncMapping> mappings,
        WindowsConnection connection, IProgress<string>? progress = null, CancellationToken ct = default,
        IProgress<WindowsSyncProgress>? detailed = null, bool forceAudit = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (mappings.Any(mapping => mapping.Enabled && mapping.SyncDelaySeconds > 0)
            && new WindowsPreferencesStore(profile.StateDirectory).Read().ProtectedSynchronizationEnabled)
            return Task.Run(() => SyncCoreAsync(clientId, mappings, connection, progress, ct, detailed, null, forceAudit), CancellationToken.None);
        _incremental ??= new(this, profile);
        var scheduler = _incremental;
        return Task.Run(() => scheduler.RunAsync(clientId, mappings, connection, progress, ct, detailed, forceAudit), CancellationToken.None);
    }
}
