using Hyperion.Core;

namespace Hyperion.Windows;

public sealed partial class WindowsSyncService
{
    internal string OriginalOwner(SyncMapping mapping) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { profile.ProfileId, mapping.MappingId, mapping.ClientInstanceId,
            source = Path.GetFullPath(mapping.LocalPath).ToUpperInvariant() })));
    private static string MappingName(SyncMapping mapping) => Path.GetFileName(Path.TrimEndingDirectorySeparator(mapping.LocalPath)) is { Length: > 0 } name ? name : "root";
    private readonly WindowsMappingWorkCoordinator _mappingWork = new();

    public Task SetMappingEnabledAsync(string mappingId, string clientId, bool enabled, CancellationToken ct = default)
        => ChangeMappingAsync(mappingId, clientId, enabled, false, ct);

    public Task RemoveMappingAsync(string mappingId, string clientId, CancellationToken ct = default)
        => ChangeMappingAsync(mappingId, clientId, false, true, ct);

    public async Task SetSyncDelayAsync(string mappingId, string clientId, int seconds, CancellationToken ct = default)
    {
        await _syncGate.WaitAsync(ct);
        try
        {
            await JoinSelectedDataAsync(ct);
            ObjectDisposedException.ThrowIf(_disposed, this);
            var preferences = new WindowsPreferencesStore(profile.StateDirectory);
            if (seconds > 0 && (preferences.Read().ProtectedSynchronizationEnabled || preferences.HasRetainedProtectedState()))
                throw new InvalidOperationException("Sync delay is available in ordinary synchronization only.");
            var state = new HyperionStateStore(Path.Combine(profile.StateDirectory, "hyperion.db"));
            await state.SetSyncDelayAsync(mappingId, clientId, seconds, ct);
        }
        finally { _syncGate.Release(); }
        await NotifyMappingsChangedAsync(ct);
    }

    public async Task SetExactMirrorEnabledAsync(string mappingId, string clientId, bool enabled, CancellationToken ct = default)
    {
        await _syncGate.WaitAsync(ct);
        try
        {
            await JoinSelectedDataAsync(ct);
            ObjectDisposedException.ThrowIf(_disposed, this);
            var state = new HyperionStateStore(Path.Combine(profile.StateDirectory, "hyperion.db"));
            await state.SetExactMirrorEnabledAsync(mappingId, clientId, enabled, ct);
        }
        finally { _syncGate.Release(); }
        await NotifyMappingsChangedAsync(ct);
    }

    private async Task ChangeMappingAsync(string mappingId, string clientId, bool enabled, bool remove, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var state = new HyperionStateStore(Path.Combine(profile.StateDirectory, "hyperion.db"));
        var mapping = (await state.ListMappingsAsync(ct)).SingleOrDefault(value => value.MappingId == mappingId && value.ClientInstanceId == clientId)
            ?? throw new InvalidOperationException("The synchronized folder no longer belongs to this profile.");
        await _mappingWork.ReconfigureAsync(mapping.MappingId, enabled && !remove, async token =>
        {
            if (_incremental is not null) await _incremental.StopMappingAsync(mapping.MappingId);
            // Taking the session out of the dictionary gives exactly one
            // disposer, also when network recovery retires sessions concurrently.
            if (_guardedSessions.TryRemove(mapping.MappingId, out var session)) await session.DisposeAsync();
            if (remove) await state.RetireWindowsMappingAsync(mapping.MappingId, clientId, WebDavSyncClient.CanonicalPathKey(MappingName(mapping)), token);
            else await state.SetMappingEnabledAsync(mapping.MappingId, clientId, enabled, token);
        }, ct);
        if (enabled && !remove) await NotifyMappingsChangedAsync(ct);
    }
}
