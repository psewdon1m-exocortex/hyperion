using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hyperion.Core;

internal static class SubscriptionRetention
{
    internal const int MaximumSubscriptions = 1024;
    internal const int CleanupTrigger = 256;
    internal const int PreviousGenerations = 2;
    internal const int MaintenanceBatches = 128;
}

public sealed partial class HyperionStateStore
{
    private static readonly Dictionary<string, string> ReaderRetentionSchema = new(StringComparer.Ordinal)
    {
        ["incremental_reader_retention"] = "CREATE TABLE incremental_reader_retention(singleton INTEGER PRIMARY KEY CHECK(singleton=1),binding_json TEXT NOT NULL,coherence TEXT NOT NULL,audit_epoch INTEGER NOT NULL CHECK(audit_epoch>0),verified_at TEXT NOT NULL)",
        ["incremental_reader_retired"] = "CREATE TABLE incremental_reader_retired(slot INTEGER PRIMARY KEY CHECK(slot IN(0,1)),generation INTEGER NOT NULL,gap_code TEXT,observations INTEGER NOT NULL,reason TEXT NOT NULL CHECK(reason='SupersededByVerifiedAudit'))"
    };

    private static async Task<bool> ReaderRetentionFormatAsync(SqliteConnection c, SqliteTransaction t, bool create, CancellationToken ct)
    {
        using var q = SyncCommand(c, t, """
            SELECT name,sql FROM sqlite_schema WHERE (name IN('incremental_reader_retention','incremental_reader_retired')
              OR tbl_name IN('incremental_reader_retention','incremental_reader_retired')) AND name NOT LIKE 'sqlite_autoindex_%'
            """);
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var r = await q.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) found.Add(r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1));
        if (found.Count == 0)
        {
            if (create) foreach (var sql in ReaderRetentionSchema.Values) await ExecuteSyncAsync(c, t, sql, ct);
            return create;
        }
        if (found.Count != ReaderRetentionSchema.Count || ReaderRetentionSchema.Any(pair => !found.TryGetValue(pair.Key, out var sql) || !SchemaText.Equivalent(sql, pair.Value)))
            throw new InvalidDataException("Unknown reader retention format; original evidence is retained.");
        return true;
    }

    // This certificate closes optional scheduling observations, never a DAV
    // UNKNOWN intent, upload checkpoint, writer scope, or recovery receipt.
    // Its caller must first commit the full byte audit and hand off dirty paths.
    internal async Task CertifyReadOnlyAuditAsync(string root, string owner, string coherence, long auditEpoch,
        LocalJournalAdmission admission, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(auditEpoch);
        await CheckLocalAdmissionAsync(admission, 4096, NamespaceReserve(8), ct);
        await using var c = await OpenLocalSourceConnectionAsync(ct);
        using var t = c.BeginTransaction(deferred: false);
        var state = await ReadLocalStateAsync(c, t, root, owner, ct);
        RequireChangeReaderBinding(state.Binding, state.Binding);
        if (state.ReadMode != LocalJournalReadMode.IdentityOnly || !state.Cursor.Valid)
            throw new InvalidOperationException("A live read-only subscription is required to close scheduling history.");
        await RefuseRetentionConsumersAsync(c, t, ct);
        var anchor = await RequireCoherenceAsync(c, t, root, owner, coherence, false, ct);
        if (!await IsReadOnlyCoherenceQualified(c, t, root, state, anchor.State, ct))
            throw new InvalidOperationException("Uncertain current observations cannot certify retirement.");
        if (await ReaderExternalFormat(c, t, false, ct))
        {
            using var q = SyncCommand(c, t, "UPDATE incremental_reader_external_cut SET audited_through=cut_usn WHERE singleton=1 AND root_key=$root AND coherence=$id AND journal=$journal AND revision=$revision AND gap=$gap");
            q.Parameters.AddWithValue("$root", root); q.Parameters.AddWithValue("$id", coherence);
            q.Parameters.AddWithValue("$journal", state.Cursor.JournalIdHex); q.Parameters.AddWithValue("$revision", state.LegacyRevision);
            q.Parameters.AddWithValue("$gap", state.GapEpoch); await q.ExecuteNonQueryAsync(ct);
        }
        await ReaderRetentionFormatAsync(c, t, true, ct);
        using (var q = SyncCommand(c, t, "INSERT OR REPLACE INTO incremental_reader_retention VALUES(1,$binding,$coherence,$epoch,$at)"))
        {
            q.Parameters.AddWithValue("$binding", JsonSerializer.Serialize(state.Binding, SyncStateJson));
            q.Parameters.AddWithValue("$coherence", coherence); q.Parameters.AddWithValue("$epoch", auditEpoch);
            q.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            await q.ExecuteNonQueryAsync(ct);
        }
        await t.CommitAsync(ct);
    }

    private static async Task RefuseRetentionConsumersAsync(SqliteConnection c, SqliteTransaction t, CancellationToken ct)
    {
        // A native hint database has no other local consumers. Refuse even an
        // empty foreign module: later writes must not acquire a partly erased base.
        using var q = SyncCommand(c, t, """
            SELECT 1 FROM sqlite_schema WHERE type='table' AND
            (name GLOB 'local_cycle_*' OR name GLOB 'local_projection_*' OR name GLOB 'local_parent_reconcile_*') LIMIT 1
            """);
        if (await q.ExecuteScalarAsync(ct) is not null)
            throw new InvalidOperationException("Writer/projection/reconciliation evidence prevents automatic reader retention.");
    }

    internal async Task<bool> ReadOnlyRetentionDueAsync(CancellationToken ct)
    {
        await using var c = await OpenLocalSourceConnectionAsync(ct);
        using var q = c.CreateCommand();
        // Called before admission: start at 255, so creating generation 256
        // cannot postpone the first cleanup attempt until generation 257.
        q.CommandText = $"SELECT COUNT(*) FROM (SELECT 1 FROM local_source_roots LIMIT {SubscriptionRetention.CleanupTrigger - 1})";
        return Convert.ToInt64(await q.ExecuteScalarAsync(ct)) >= SubscriptionRetention.CleanupTrigger - 1;
    }

    private static async Task RequireReadOnlyRetirementAsync(SqliteConnection c, SqliteTransaction t,
        string root, string owner, string previous, CancellationToken ct)
    {
        var state = await ReadLocalStateAsync(c, t, root, owner, ct);
        await RefuseRetentionConsumersAsync(c, t, ct);
        if (!await ReaderRetentionFormatAsync(c, t, false, ct)) throw new InvalidOperationException("No durable reader retention certificate.");
        using var q = SyncCommand(c, t, """
            SELECT r.binding_json,v.binding_json FROM local_source_roots r CROSS JOIN incremental_reader_retention v
            WHERE r.root_key=$old AND r.valid=0 AND r.read_mode=1 AND v.singleton=1
              AND NOT EXISTS(SELECT 1 FROM local_source_active a WHERE a.root_key=r.root_key)
            """);
        q.Parameters.AddWithValue("$old", previous); using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new InvalidOperationException("No verified inactive subscription may retire.");
        var old = JsonSerializer.Deserialize<LocalSourceBinding>(r.GetString(0), SyncStateJson)!;
        var verified = JsonSerializer.Deserialize<LocalSourceBinding>(r.GetString(1), SyncStateJson)!;
        RequireChangeReaderBinding(state.Binding, verified); RequireChangeReaderBinding(old, verified);
        if (state.ReadMode != LocalJournalReadMode.IdentityOnly || verified.SubscriptionGeneration > state.Binding.SubscriptionGeneration
            || old.SubscriptionGeneration >= verified.SubscriptionGeneration - SubscriptionRetention.PreviousGenerations)
            throw new InvalidOperationException("Subscription lies outside the verified retention cut.");
    }

    internal async Task<long> RetireVerifiedReadOnlySubscriptionBatchAsync(string root, string owner,
        LocalJournalAdmission admission, CancellationToken ct)
    {
        string? previous = null, coherence = null, candidate = null;
        LocalSourceBinding? oldBinding = null;
        await CheckLocalAdmissionAsync(admission, 0, NamespaceReserve(20), ct);
        await using (var c = await OpenLocalSourceConnectionAsync(ct))
        {
            using var t = c.BeginTransaction(deferred: false);
            var state = await ReadLocalStateAsync(c, t, root, owner, ct);
            if (state.ReadMode != LocalJournalReadMode.IdentityOnly || state.Binding.RulesVersion != "legacy-change-reader-v1") return 0;
            await RefuseRetentionConsumersAsync(c, t, ct);
            if (!await ReaderRetentionFormatAsync(c, t, false, ct)) return 0;
            LocalSourceBinding verified;
            using (var q = SyncCommand(c, t, "SELECT binding_json FROM incremental_reader_retention WHERE singleton=1"))
            {
                if (await q.ExecuteScalarAsync(ct) is not string json) return 0;
                verified = JsonSerializer.Deserialize<LocalSourceBinding>(json, SyncStateJson)!;
                RequireChangeReaderBinding(state.Binding, verified);
                if (verified.SubscriptionGeneration > state.Binding.SubscriptionGeneration) throw new InvalidDataException("Retention cut is ahead of its native owner.");
            }
            // Keep the certified generation and its two predecessors. A new
            // uncertain generation cannot expand an old certificate's cut.
            using (var q = SyncCommand(c, t, """
                SELECT r.root_key,r.binding_json FROM local_source_roots r
                WHERE r.read_mode=1 AND r.valid=0 AND r.mapping_id=$mapping
                AND NOT EXISTS(SELECT 1 FROM local_source_active a WHERE a.root_key=r.root_key)
                ORDER BY r.rowid LIMIT 1024
                """))
            {
                q.Parameters.AddWithValue("$mapping", state.Binding.MappingId);
                using var r = await q.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var binding = JsonSerializer.Deserialize<LocalSourceBinding>(r.GetString(1), SyncStateJson)!;
                    if (binding != verified with { SubscriptionGeneration = binding.SubscriptionGeneration }
                        || binding.SubscriptionGeneration >= verified.SubscriptionGeneration - SubscriptionRetention.PreviousGenerations) continue;
                    previous = r.GetString(0); oldBinding = binding; break;
                }
            }
            if (previous is null) return 0;
            using (var q = SyncCommand(c, t, "SELECT coherence_id FROM local_coherence_roots WHERE root_key=$old ORDER BY coherence_id LIMIT 1"))
            { q.Parameters.AddWithValue("$old", previous); coherence = await q.ExecuteScalarAsync(ct) as string; }
            if (coherence is null)
                using (var q = SyncCommand(c, t, "SELECT candidate_id FROM local_namespace_candidates WHERE root_key=$old ORDER BY candidate_id LIMIT 1"))
                { q.Parameters.AddWithValue("$old", previous); candidate = await q.ExecuteScalarAsync(ct) as string; }
            // No current graph may be detached, even if its source row is stale.
            using (var pin = SyncCommand(c, t, """
                SELECT 1 FROM local_namespace_active a JOIN local_namespace_candidates n ON n.candidate_id=a.candidate_id WHERE n.root_key=$old
                """))
            {
                pin.Parameters.AddWithValue("$old", previous);
                if (await pin.ExecuteScalarAsync(ct) is not null) return 0;
            }
            // Record an explicit supersession, not a successful replay of old
            // UNKNOWN observations. The business queue is a different database.
            using (var q = SyncCommand(c, t, """
                INSERT INTO incremental_reader_retired
                SELECT $slot,$generation,r.gap_code,r.inbox_records+COALESCE((SELECT SUM(h.unresolved_count) FROM local_coherence_roots h WHERE h.root_key=r.root_key),0),'SupersededByVerifiedAudit'
                FROM local_source_roots r WHERE r.root_key=$old
                ON CONFLICT(slot) DO UPDATE SET generation=excluded.generation,gap_code=excluded.gap_code,observations=excluded.observations
                WHERE excluded.generation>generation;
                DELETE FROM local_coherence_active WHERE root_key=$old AND coherence_id=$coherence;
                UPDATE local_coherence_roots SET status=3,error='SupersededByVerifiedAudit' WHERE root_key=$old AND coherence_id=$coherence AND status<>3;
                UPDATE local_namespace_candidates SET status=3,error='SupersededByVerifiedAudit' WHERE root_key=$old AND candidate_id=$candidate AND status<>3;
                """))
            {
                q.Parameters.AddWithValue("$slot", oldBinding!.SubscriptionGeneration % 2);
                q.Parameters.AddWithValue("$generation", oldBinding.SubscriptionGeneration);
                q.Parameters.AddWithValue("$old", previous);
                q.Parameters.AddWithValue("$coherence", (object?)coherence ?? DBNull.Value);
                q.Parameters.AddWithValue("$candidate", (object?)candidate ?? DBNull.Value);
                await q.ExecuteNonQueryAsync(ct);
            }
            await t.CommitAsync(ct);
        }
        // Existing retirement uses persistent phases, exact keys, byte-counter
        // accounting and bounded WAL admission. Restart resumes the same phase.
        if (coherence is not null) return (await RetireOwnedCoherenceAsync(root, owner, coherence, admission, ct, previous)).ChangedRows;
        if (candidate is not null) return (await RetireOwnedNamespaceAsync(root, owner, candidate, admission, ct, previous)).ChangedRows;
        return (await RetireSupersededLocalInboxAsync(root, owner, oldBinding!, admission, ct)).ChangedRows;
    }
}

public sealed partial class LocalSourceJournalSession
{
    internal Task CertifyReadOnlyAuditAsync(string coherence, long auditEpoch, CancellationToken ct)
        => SerialAsync(async () => { await _store.CertifyReadOnlyAuditAsync(_root, _owner, coherence, auditEpoch, _admission, ct); return true; }, ct);
    internal Task<bool> ReadOnlyRetentionDueAsync(CancellationToken ct)
        => SerialAsync(() => _store.ReadOnlyRetentionDueAsync(ct), ct);
    internal Task<long> RetireVerifiedReadOnlySubscriptionBatchAsync(CancellationToken ct)
        => SerialAsync(() => _store.RetireVerifiedReadOnlySubscriptionBatchAsync(_root, _owner, _admission, ct), ct);
}
