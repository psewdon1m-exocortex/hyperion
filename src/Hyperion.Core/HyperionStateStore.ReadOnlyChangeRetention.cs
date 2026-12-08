using Microsoft.Data.Sqlite;

namespace Hyperion.Core;

public sealed partial class HyperionStateStore
{
    // Only optional legacy change readers own this maintenance. Archived gaps,
    // their raw inboxes and incomplete/uncertain anchors remain untouched.
    internal async Task<LocalNamespaceRetirement> RetireReadOnlyChangeHistoryBatchAsync(string root,string owner,
        LocalJournalAdmission admission,CancellationToken ct)
    {
        if(await PreflightNamespaceAsync(ct)==0)return new(0,0,false,0);
        string? candidate=null,coherence=null;
        var hasCoherence=await PreflightCoherenceAsync(ct)!=0;
        await using(var c=await OpenLocalSourceConnectionAsync(ct))
        {
            using var t=c.BeginTransaction(deferred:true);
            var state=await ReadLocalStateAsync(c,t,root,owner,ct);
            if(state.ReadMode!=LocalJournalReadMode.IdentityOnly||state.Binding.RulesVersion!="legacy-change-reader-v1")
                return new(0,0,false,0);
            await RefuseChangeReaderWriterAsync(c,t,ct);
            // Projection consumers have their own evidence lifecycle; this
            // reader must not retire a graph which could be their base.
            if(await PreflightProjectionAsync(ct)!=0)
            {using var pin=SyncCommand(c,t,"SELECT 1 FROM local_projection_roots LIMIT 1");if(await pin.ExecuteScalarAsync(ct)is not null)return new(0,0,false,0);}
            var coherencePin=hasCoherence?" AND NOT EXISTS(SELECT 1 FROM local_coherence_roots h WHERE h.candidate_id=n.candidate_id)":"";
            using(var q=SyncCommand(c,t,"SELECT n.candidate_id FROM local_namespace_candidates n WHERE n.root_key=$root AND n.status=3 AND NOT EXISTS(SELECT 1 FROM local_namespace_active a WHERE a.candidate_id=n.candidate_id)"+coherencePin+" ORDER BY n.candidate_id LIMIT 1"))
            {q.Parameters.AddWithValue("$root",root);candidate=await q.ExecuteScalarAsync(ct) as string;}
            if(candidate is null&&hasCoherence)
            {
                using var q=SyncCommand(c,t,"""
                    SELECT h.coherence_id,n.candidate_id FROM local_coherence_roots h
                    JOIN local_namespace_candidates n ON n.candidate_id=h.candidate_id
                    WHERE h.root_key=$root AND n.root_key=$root AND h.status=3 AND n.status=3
                    AND h.unresolved_count=0
                    AND NOT EXISTS(SELECT 1 FROM local_coherence_unresolved u WHERE u.coherence_id=h.coherence_id)
                    AND NOT EXISTS(SELECT 1 FROM local_coherence_active a WHERE a.coherence_id=h.coherence_id)
                    AND NOT EXISTS(SELECT 1 FROM local_namespace_active a WHERE a.candidate_id=n.candidate_id)
                    ORDER BY h.coherence_id LIMIT 1
                    """);
                q.Parameters.AddWithValue("$root",root);using var r=await q.ExecuteReaderAsync(ct);
                if(await r.ReadAsync(ct)){coherence=r.GetString(0);candidate=r.GetString(1);}
            }
        }
        if(candidate is null)return new(0,0,false,0);
        if(coherence is null)return await RetireOwnedNamespaceAsync(root,owner,candidate,admission,ct);
        // Existing bounded retirement revalidates the lifetime owner, active
        // identity, quotas and writer pins before its transaction commits.
        var retired=await RetireOwnedCoherenceAsync(root,owner,coherence,admission,ct);
        return new(retired.Rows,retired.Bytes,false,retired.ChangedRows);
    }
}

public sealed partial class LocalSourceJournalSession
{
    internal Task<LocalNamespaceRetirement> RetireReadOnlyChangeHistoryBatchAsync(CancellationToken ct)
        =>SerialAsync(()=>_store.RetireReadOnlyChangeHistoryBatchAsync(_root,_owner,_admission,ct),ct);
}
