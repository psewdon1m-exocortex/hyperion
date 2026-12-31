using Microsoft.Data.Sqlite;
using System.Text;
using System.Text.Json;

namespace Hyperion.Core;

public sealed partial class HyperionStateStore
{
    private const string InterruptedSeed = "Interrupted namespace seed with duplicate physical identity: ";
    private const string DuplicateIdentity = "SQLite Error 19: 'UNIQUE constraint failed: local_cycle_files.scope_id, local_cycle_files.node_id'.";

    // An interrupted enumeration has no complete anchor. Reopening the exclusive
    // owner file fences a former writer even if it left before recording cancellation.
    // The old candidate can only provide immutable receipts, never a baseline.
    private static async Task<bool> IsInterruptedSeed(SqliteConnection c, SqliteTransaction t, LocalCycleScope scope, LocalSourceBinding binding, LocalJournalCursor cursor, CancellationToken ct)
    {
        if (scope.SeedComplete || scope.CoherenceId is null || scope.Status != 0 ||
            scope.Error is not (null or InterruptedSeed)) return false;
        await using var q = SyncCommand(c,t,"""
            SELECT 1 FROM local_coherence_roots r JOIN local_namespace_candidates n ON n.candidate_id=r.candidate_id
            JOIN local_coherence_active a ON a.coherence_id=r.coherence_id AND a.root_key=r.root_key
            JOIN local_namespace_active m ON m.candidate_id=n.candidate_id
            WHERE r.coherence_id=$coherence AND r.root_key=$root AND n.root_key=$root
              AND r.gap_epoch=$gap AND n.owner_epoch=$epoch AND r.owner_epoch=$epoch
              AND r.legacy_revision=$revision AND n.legacy_revision=$revision
              AND n.root_created=$created AND n.mapping_id=$mapping AND n.client_id=$client
              AND r.journal_id=$journal
              AND ((r.status=0 AND n.status=0 AND r.error IS NULL AND n.error IS NULL
                    AND r.owner_epoch<$owner AND r.cut_usn=0 AND r.applied_usn=r.start_usn
                    AND r.start_usn<=$cursor AND r.unresolved_count=0 AND r.dirty_count=0)
                OR (r.status=2 AND n.status=2 AND ((r.error='Cancelled native scan; fresh candidate required.' AND n.error='Cancelled coherent scan.')
                OR (r.error=$error AND n.error=$error
                    AND EXISTS(SELECT 1 FROM local_namespace_entries e JOIN local_namespace_entries b
                               ON b.candidate_id=e.candidate_id AND b.node_id=e.node_id AND b.entry_id>e.entry_id
                               WHERE e.candidate_id=n.candidate_id AND e.kind=0 AND e.excluded=0 AND b.excluded=0)))))
            """);
        q.Parameters.AddWithValue("$coherence",scope.CoherenceId);
        q.Parameters.AddWithValue("$root",scope.Root);
        q.Parameters.AddWithValue("$error",DuplicateIdentity);
        q.Parameters.AddWithValue("$gap",scope.Gap);
        q.Parameters.AddWithValue("$epoch",scope.OwnerEpoch);
        q.Parameters.AddWithValue("$revision", scope.Revision);
        q.Parameters.AddWithValue("$created", binding.RootIncarnation);
        q.Parameters.AddWithValue("$mapping", binding.MappingId);
        q.Parameters.AddWithValue("$client", binding.ClientId);
        q.Parameters.AddWithValue("$journal", cursor.JournalIdHex);
        q.Parameters.AddWithValue("$owner", cursor.OwnerEpoch);
        q.Parameters.AddWithValue("$cursor", cursor.NextReadUsn);
        if (await q.ExecuteScalarAsync(ct) is null || await HasClientOriginals(c,t,scope.ScopeId,true,ct)) return false;
        await using var check = SyncCommand(c,t,"""
            SELECT 1 FROM local_cycle_work w JOIN local_cycle_files f ON f.scope_id=w.scope_id AND f.node_id=w.node_id
            WHERE w.scope_id=$scope AND w.active=1 AND NOT (
               (w.phase IN (0,8) AND w.input_json IS NULL AND w.upload_id IS NULL AND w.spool_path IS NULL)
               OR (w.phase IN (5,6) AND w.result_json IS NOT NULL)
               OR (w.phase IN (0,4) AND f.kind=1 AND w.input_json IS NOT NULL AND w.upload_id IS NULL))
            LIMIT 1
            """);
        CycleId(check,scope.ScopeId);
        return await check.ExecuteScalarAsync(ct) is null;
    }

    internal async Task<(string? Scope, string[] Folders)> InterruptedSeedRecovery(string root, string owner, string current, bool finish, CancellationToken ct)
    {
        await using var c=await OpenCycleConnection(ct);
        using var t=c.BeginTransaction(deferred:!finish);
        var live=await RequireCycle(c,t,root,owner,current,false,ct);
        await using var lookup=SyncCommand(c,t,"SELECT scope_id FROM local_cycle_scopes WHERE root_key=$root AND status=3 AND error=$marker");
        lookup.Parameters.AddWithValue("$root",root);
        lookup.Parameters.AddWithValue("$marker",InterruptedSeed+current);
        if(await lookup.ExecuteScalarAsync(ct) is not string previous) return (null,[]);
        var old=await RequireHistoricalCycle(c,t,root,owner,current,previous,ct);
        if(old.SeedComplete || old.CoherenceId is null || live.CoherenceId is not null ||
            old.Configuration!=live.Configuration || await HasClientOriginals(c,t,previous,true,ct))
            throw new InvalidDataException("Interrupted seed cannot replace a different or active namespace.");
        var folders=new List<string>();
        await using(var q=SyncCommand(c,t,$"SELECT {CycleWorkColumns} FROM local_cycle_work WHERE scope_id=$scope AND active=1 ORDER BY work_no"))
        {
            CycleId(q,previous);
            await using var r=await q.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct))
            {
                var w=CycleWork(r,c.DataSource);
                if(w.Phase is LocalCycleWorkPhase.Queued or LocalCycleWorkPhase.Deferred &&
                   w.InputJson is null && w.UploadId is null && w.SpoolPath is null) continue;
                if(w.Phase is LocalCycleWorkPhase.Queued or LocalCycleWorkPhase.OutcomeUnknown && w.Entry.Directory && w.InputJson is not null && !finish)
                {
                    folders.Add(w.OperationId);
                    continue;
                }
                if(w.Phase==LocalCycleWorkPhase.AdoptedEqual && w.ResultJson is not null) continue;
                if(w.Phase!=LocalCycleWorkPhase.Published || w.ResultJson is null || w.InputJson is null)
                    throw new InvalidDataException("Resolve the original operation before starting a fresh namespace scan.");
                if(w.Entry.Directory)
                {
                    var input=JsonSerializer.Deserialize<CycleFolderInput>(w.InputJson,LocalCycleWire.Json)!;
                    _=LocalCycleWire.Folder(Encoding.UTF8.GetBytes(w.ResultJson),input);
                }
                else
                {
                    var input=JsonSerializer.Deserialize<CycleUploadInput>(w.InputJson,LocalCycleWire.Json)!;
                    if(w.UploadId is null || w.Sha256!=input.Intent.Sha256 || w.IntentHash!=LocalCycleWire.IntentHash(input) ||
                       w.Size?.ToString(System.Globalization.CultureInfo.InvariantCulture)!=input.Intent.SizeBytes)
                        throw new InvalidDataException("Interrupted upload receipt differs from the original.");
                    _=HistoricalCycleDescription(w);
                }
            }
        }
        if(finish)
        {
            // Keep the original queue, attempts, receipts and bytes in the
            // superseded scope. Only the next complete scan can establish B.
            await using var retire=SyncCommand(c,t,"""
                UPDATE local_cycle_work SET active=NULL WHERE scope_id=$scope AND active=1;

                """);
            CycleId(retire,previous);

            await retire.ExecuteNonQueryAsync(ct);
            await t.CommitAsync(ct);
        }
        return (previous,folders.ToArray());
    }
}

public sealed partial class LocalSourceJournalSession
{
    internal Task<(string? Scope,string[] Folders)> InterruptedSeedRecoveryAsync(string current,bool finish,CancellationToken ct)
        => SerialAsync(()=>_store.InterruptedSeedRecovery(_root,_owner,current,finish,ct),ct);
}

public sealed partial class WindowsFreshSyncEngine
{
    private async Task ResumeInterruptedSeedAsync(CancellationToken ct)
    {
        var review=await _session.InterruptedSeedRecoveryAsync(ScopeId,false,ct);
        if(review.Scope is null) return;
        foreach(var operation in review.Folders)
        {
            var outcome=await RecoverOriginalDirectoryAsync(review.Scope,operation,ct);
            if(outcome.Status!="published")throw new InvalidDataException("Original directory outcome is unresolved.");
        }
        await _session.InterruptedSeedRecoveryAsync(ScopeId,true,ct);
    }
}
