using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Neptune.Core;

public sealed partial class NeptuneStateStore
{
    // Membership tables stay fixed while one apply transaction writes only
    // dirty, unresolved and disposition rows. Keep both hits and misses for
    // this page; never reuse them across transactions or reconciliation cuts.
    private sealed class CoherencePageNodes(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string coherenceId,
        bool parentVersions,
        CoherenceParentLookup? parents)
    {
        private readonly Dictionary<(ushort Major, string Wire), CoherenceNode?> _nodes = [];
        private readonly HashSet<(ushort Major, string Wire)> _ambiguities = [];

        public async Task PrimeAsync(IReadOnlyList<(ushort Major, string Wire)> identities, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (identities.Count > 512) throw new InvalidOperationException("Coherence replay identity page exceeded.");
            var keys = identities.Distinct().Where(key => !_nodes.ContainsKey(key)).ToArray();
            if (_nodes.Count + keys.Length > 512) throw new InvalidOperationException("Coherence replay identity page exceeded.");
            if (keys.Any(key => key.Major is not (2 or 3))) throw new InvalidDataException("Unsupported historical alias version.");
            var lookup = parentVersions ? parents ?? await ReadCoherenceParentLookup(connection, transaction, coherenceId, ct) : null;
            // A truncated list cannot prove absence. Retain the exact original
            // per-key lookup for fragmented histories rather than cache misses.
            if (parentVersions && lookup!.Plans is null) return;
            foreach (var major in new ushort[] { 2, 3 })
            {
                var wires = keys.Where(key => key.Major == major).Select(key => key.Wire).ToArray();
                if (wires.Length == 0) continue;
                var column = major == 2 ? "wire64" : "node_id";
                var plans = lookup?.Plans;
                var parentSql = plans is { Count: > 0 }
                    ? "(SELECT json_group_array(json_object('id',node_id,'created',created,'kind',kind)) FROM (" +
                      "SELECT e.node_id,e.created,e.kind FROM local_parent_reconcile_entries e " +
                      "CROSS JOIN local_parent_reconcile_versions v LEFT JOIN local_parent_reconcile_plans p ON p.plan_id=v.pending_plan " +
                      $"WHERE e.plan_id IN({string.Join(',', Enumerable.Range(0, plans.Count).Select(n => "$plan" + n))}) " +
                      $"AND e.{column}=keys.value AND v.coherence_id=$coherence AND v.parent_id=e.parent_id " +
                      "AND e.plan_id=CASE WHEN p.status=3 THEN v.pending_plan ELSE v.current_plan END LIMIT 2))"
                    : "'[]'";
                // Each correlated subquery retains the old exact index,
                // current/pending pointer and two-match ambiguity bound.
                // Running them in one SQLite command avoids a managed command
                // and provider transition for every distinct journal ID.
                await using var query = SyncCommand(connection, transaction,
                    "SELECT keys.value," + parentSql + "," +
                    "(SELECT json_group_array(json_object('id',node_id,'created',created,'kind',kind)) FROM (" +
                    $"SELECT node_id,created,kind FROM local_coherence_nodes WHERE coherence_id=$coherence AND {column}=keys.value LIMIT 1)) " +
                    "FROM json_each($keys) keys");
                CoherenceId(query, coherenceId);
                query.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(wires));
                if (plans is { Count: > 0 }) for (var n = 0; n < plans.Count; n++) query.Parameters.AddWithValue("$plan" + n, plans[n]);
                await using var reader = await query.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    ct.ThrowIfCancellationRequested();
                    var key = (major, reader.GetString(0));
                    using var currentParents = JsonDocument.Parse(reader.GetString(1));
                    using var originalNodes = JsonDocument.Parse(reader.GetString(2));
                    var candidates = currentParents.RootElement.GetArrayLength() > 0 ? currentParents.RootElement : originalNodes.RootElement;
                    if (currentParents.RootElement.GetArrayLength() > 1) _ambiguities.Add(key);
                    var found = candidates.GetArrayLength() == 0 ? null : new CoherenceNode(
                        candidates[0].GetProperty("id").GetString()!,
                        candidates[0].GetProperty("created").GetInt64(),
                        candidates[0].GetProperty("kind").GetInt32());
                    _nodes.Add(key, found);
                }
            }
        }

        public async ValueTask<CoherenceNode?> ReadAsync(ushort major, string wire, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var key = (major, wire);
            // The effect budget can stop before a prefetched key is consumed.
            // An ambiguity after that cut must not fail an earlier valid page.
            if (_ambiguities.Contains(key)) throw new LocalSourceGapException("ParentAliasAmbiguity", "Current version contains multiple hardlink/identity aliases.");
            if (_nodes.TryGetValue(key, out var known)) return known;
            // The caller processes at most 256 records, each with two IDs.
            if (_nodes.Count >= 512) throw new InvalidOperationException("Coherence replay identity page exceeded.");
            var node = await CoherenceNodeAsync(connection, transaction, coherenceId, major, wire, ct, parentVersions, parents);
            _nodes.Add(key, node);
            return node;
        }
    }
}
