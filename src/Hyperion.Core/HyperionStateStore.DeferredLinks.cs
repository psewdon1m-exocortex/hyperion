namespace Hyperion.Core;

// The initial cut preserves all names for a multiply linked file. Streaming
// seeding may have captured a first edge before finding the other names.
// Preserve only that exact existing ledger key and never choose a new one.
internal sealed class DeferredLinks
{
    private readonly HashSet<string> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, (LocalNamespaceEntry Entry,string Wire,bool Managed)>> _parents = new(StringComparer.Ordinal);
    private int _names;
    private long _nameBytes;

    internal void Add(string parent, LocalNamespaceEntry entry, string wire,bool managed)
    {
        _nameBytes+=System.Text.Encoding.UTF8.GetByteCount(entry.Name);
        if (entry.Excluded || entry.IsDirectory || ++_names > IncrementalSyncQueue.MaximumPaths
            || _nameBytes > IncrementalSyncQueue.MaximumPathBytes)
            throw new LocalSourceGapException("ParentAliasAmbiguity","Unsupported deferred link set.");
        _nodes.Add(entry.FileId128);
        if (!_parents.TryGetValue(parent, out var names))
            _parents.Add(parent, names = new(StringComparer.Ordinal));
        names.Add(entry.Name, (entry,wire,managed));
    }

    internal int Expected(string parent) => _parents.TryGetValue(parent, out var names) ? names.Count : 0;

    internal string? Match(string parent, LocalNamespaceEntry entry,ref int expected)
    {
        if (_parents.TryGetValue(parent, out var names) && names.TryGetValue(entry.Name, out var saved))
        {
            if (saved.Entry != entry)
                throw new LocalSourceGapException("ParentAliasRebound","Deferred link no longer matches its original edge.");
            expected--;
            return saved.Managed ? null : saved.Wire;
        }
        if (_nodes.Contains(entry.FileId128))
            throw new LocalSourceGapException("ParentAliasAmbiguity","Unexpected path for a deferred identity.");
        return null;
    }
}

public sealed partial class HyperionStateStore
{
    internal async Task<DeferredLinks> ReadDeferredLinks(string root,string owner,string scope,string id,CancellationToken ct)
    {
        await using var c=await OpenCycleConnection(ct);
        using var t=c.BeginTransaction(deferred:true);
        var plan=await RequireParentPlan(c,t,root,owner,scope,id,ct);
        var state=await ReadCoherenceAsync(c,t,plan.CoherenceId,ct);
        await using var q=SyncCommand(c,t,"""
            WITH shared AS (
                SELECT node_id FROM local_namespace_entries INDEXED BY local_namespace_node_edges
                WHERE candidate_id=$candidate GROUP BY node_id HAVING count(*)>1
            )
            SELECT e.parent_id,e.name,e.node_id,e.created,e.written,e.changed,e.size,e.attributes,e.tag,
                   n.wire64,e.excluded,e.kind,f.node_id,i.node_id,n.created,n.kind,
                   f.parent_id,f.name,f.created,f.kind
            FROM shared s CROSS JOIN local_namespace_entries e INDEXED BY local_namespace_node_edges
            LEFT JOIN local_coherence_nodes n ON n.coherence_id=$coherence AND n.node_id=e.node_id
            LEFT JOIN local_cycle_files f ON f.scope_id=$scope AND f.node_id=e.node_id
            LEFT JOIN local_parent_reconcile_incarnations i ON i.scope_id=$scope AND i.native_id=e.node_id
            WHERE e.candidate_id=$candidate AND e.node_id=s.node_id
            """);
        q.Parameters.AddWithValue("$candidate",state.State.CandidateId);
        q.Parameters.AddWithValue("$coherence",plan.CoherenceId);
        q.Parameters.AddWithValue("$scope",scope);
        var links=new DeferredLinks();
        var managed=new HashSet<string>(StringComparer.Ordinal);
        var matched=new HashSet<string>(StringComparer.Ordinal);
        await using var r=await q.ExecuteReaderAsync(ct);
        while(await r.ReadAsync(ct))
        {
            if(r.IsDBNull(9)||r.GetInt32(10)!=0||r.GetInt32(11)!=0||!r.IsDBNull(13)
                ||r.GetInt64(14)!=r.GetInt64(3)||r.GetInt32(15)!=0)
                throw new LocalSourceGapException("ParentAliasAmbiguity","Deferred link cannot replace a managed identity.");
            var keep=false;
            if(!r.IsDBNull(12))
            {
                managed.Add(r.GetString(2));
                keep=r.GetString(16)==r.GetString(0) && r.GetString(17)==r.GetString(1)
                    && r.GetInt64(18)==r.GetInt64(3) && r.GetInt32(19)==0;
                if(keep)matched.Add(r.GetString(2));
            }
            links.Add(r.GetString(0),new(r.GetString(1),r.GetString(2),r.GetInt64(3),r.GetInt64(4),
                r.GetInt64(5),r.GetInt64(6),checked((uint)r.GetInt64(7)),checked((uint)r.GetInt64(8))),r.GetString(9),keep);
        }
        if(!managed.SetEquals(matched))
            throw new LocalSourceGapException("ParentAliasRebound","Retained hardlink ledger edge is absent.");
        return links;
    }
}

public sealed partial class LocalSourceJournalSession
{
    internal Task<DeferredLinks> ReadDeferredLinksAsync(string scope,string id,CancellationToken ct)
        => SerialAsync(()=>_store.ReadDeferredLinks(_root,_owner,scope,id,ct),ct);
}
