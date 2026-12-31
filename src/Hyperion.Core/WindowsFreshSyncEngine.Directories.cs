using System.Text;
using System.Text.Json;
using Hyperion.Core.Sync.Protocol;

namespace Hyperion.Core;

public sealed partial class WindowsFreshSyncEngine
{
    private SmallFileBatchScheduler? _directoryBatches;

    private async Task<IReadOnlyDictionary<string, bool>> DispatchDirectories(
        IReadOnlyList<LocalCycleWork> group, CancellationToken ct)
    {
        var remote = (ICycleDirectoryBatchRemote)_remote;
        var originals = group.Select(w => JsonSerializer.Deserialize<CycleFolderInput>(
            w.InputJson!, LocalCycleWire.Json)!).ToArray();
        using var shared = await DataSlot(0, ct);
        using var lease = await AcquireRootMutation(null, ct);
        lease?.Attempt();
        IReadOnlyList<CycleFolderOutcome?> outcomes;
        try
        {
            outcomes = await Admission(() => remote.EnsureDirectoriesAsync(originals, ct), ct);
        }
        catch (GuardedCycleRemoteException e) when (e.StructuredWireCode &&
            e.Status is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.NotImplemented)
        {
            outcomes = new CycleFolderOutcome?[group.Count];
        }
        if (outcomes.Count != originals.Length) throw new InvalidDataException("Folder batch membership changed.");

        // Persist known outcomes first. A lost response retains all unresolved original IDs.
        var committed = new Dictionary<string, bool>(StringComparer.Ordinal);
        for (var n = 0; n < originals.Length; n++)
        {
            if (outcomes[n] is not { } outcome) continue;
            await SaveDirectoryOutcome(originals[n], outcome, ct);
            committed.Add(originals[n].OperationId, true);
        }
        for (var n = 0; n < originals.Length; n++)
        {
            if (outcomes[n] is not null) continue;
            var outcome = await Admission(() => _remote.EnsureDirectoryAsync(originals[n], ct), ct);
            await SaveDirectoryOutcome(originals[n], outcome, ct);
            committed.Add(originals[n].OperationId, true);
        }
        lease?.Complete();
        return committed;
    }

    private async Task SaveDirectoryOutcome(CycleFolderInput original, CycleFolderOutcome outcome, CancellationToken ct)
    {
        var description = outcome.Description;
        if (description.Type != "folder" || description.ParentId != original.ParentId || description.Name != original.Name)
            throw new InvalidDataException("Folder outcome rebinds original topology/type.");
        await _session.FinishCycleWorkAsync(ScopeId, original.OperationId, LocalCycleWorkPhase.Published, outcome.RawJson, null, ct);
        using var folder = SyncProtocolReader.Parse(Encoding.UTF8.GetBytes(outcome.RawJson));
        if (folder.RootElement.GetProperty("result").GetProperty("status").GetString() == "CREATED")
            Interlocked.Increment(ref _publishedDirectories);
    }
}
