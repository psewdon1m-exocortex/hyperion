using Microsoft.Data.Sqlite;

namespace Hyperion.Core;

public sealed partial class HyperionStateStore
{
    // A current absence witness does not erase UNKNOWN. Only a later durable
    // full byte audit and drained dirty handoff supersede optional hint rows.
    // Keep the latest replay window and every writer/projection consumer pinned.
    internal async Task<int> RetireReadOnlyExternalHistory(string root, string owner, string id,
        LocalJournalAdmission admission, CancellationToken ct)
    {
        var limit = Math.Max(1, NamespaceMutationCapacity / 3);
        await CoherenceAdmission(root, owner, id, admission, limit * 2 + 4, ct);
        await using var c = await OpenCoherenceAsync(ct); using var t = c.BeginTransaction(deferred: false);
        var source = await ReadLocalStateAsync(c, t, root, owner, ct);
        await RequirePureReadOnlyHintConsumer(c, t, source, ct);
        var row = await RequireCoherenceAsync(c, t, root, owner, id, false, ct);
        if (!await IsReadOnlyCoherenceQualified(c, t, root, source, row.State, ct)
            || !await ReaderExternalFormat(c, t, false, ct)) return 0;
        long cut;
        using (var q = SyncCommand(c, t, """
            SELECT MIN(e.audited_through,e.cut_usn,COALESCE(h.last_start,h.start_usn))
            FROM incremental_reader_external_cut e JOIN local_coherence_roots h ON h.coherence_id=e.coherence
            WHERE e.singleton=1 AND e.root_key=$root AND e.coherence=$id AND e.journal=$journal AND e.revision=$revision AND e.gap=$gap
            """))
        {
            q.Parameters.AddWithValue("$root", root); q.Parameters.AddWithValue("$id", id);
            q.Parameters.AddWithValue("$journal", source.Cursor.JournalIdHex); q.Parameters.AddWithValue("$revision", source.LegacyRevision);
            q.Parameters.AddWithValue("$gap", source.GapEpoch);
            if (await q.ExecuteScalarAsync(ct) is not long value || value <= row.State.StartUsn) return 0;
            cut = value;
        }
        var records = new List<(long Usn, byte[] Raw, string Hash, long Bytes, string? Disposition, int? Kind, long DispositionBytes)>();
        using (var q = SyncCommand(c, t, """
            SELECT u.usn,u.payload,u.sha256,u.bytes,d.sha256,d.kind,d.bytes
            FROM local_coherence_unresolved u LEFT JOIN local_coherence_dispositions d ON d.coherence_id=u.coherence_id AND d.usn=u.usn
            WHERE u.coherence_id=$id AND u.usn<$cut ORDER BY u.usn LIMIT $limit
            """))
        {
            q.Parameters.AddWithValue("$id", id); q.Parameters.AddWithValue("$cut", cut); q.Parameters.AddWithValue("$limit", limit);
            using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) records.Add((r.GetInt64(0), (byte[])r.GetValue(1), r.GetString(2), r.GetInt64(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetInt32(5), r.IsDBNull(6) ? 0 : r.GetInt64(6)));
        }
        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            if (ProjectionHash(record.Raw) != record.Hash || record.Disposition != record.Hash || record.Kind != 2)
                throw new InvalidDataException("Audited hint retirement lost its exact original UNKNOWN disposition.");
            using var pin = SyncCommand(c, t, "SELECT 1 FROM local_source_inbox WHERE root_key=$root AND journal_id=$journal AND usn=$usn");
            pin.Parameters.AddWithValue("$root", root); pin.Parameters.AddWithValue("$journal", row.State.JournalId);
            pin.Parameters.AddWithValue("$usn", record.Usn);
            if (await pin.ExecuteScalarAsync(ct) is not null) return 0;
        }
        if (records.Count == 0) return 0;
        foreach (var record in records)
        {
            using var q = SyncCommand(c, t, "DELETE FROM local_coherence_unresolved WHERE coherence_id=$id AND usn=$usn; DELETE FROM local_coherence_dispositions WHERE coherence_id=$id AND usn=$usn");
            q.Parameters.AddWithValue("$id", id); q.Parameters.AddWithValue("$usn", record.Usn);
            if (await q.ExecuteNonQueryAsync(ct) != 2) throw new InvalidDataException("Audited UNKNOWN keys changed during retirement.");
        }
        var bytes = records.Sum(x => x.Bytes + x.DispositionBytes);
        using (var q = SyncCommand(c, t, """
            UPDATE local_coherence_roots SET bytes=bytes-$bytes,unresolved_count=unresolved_count-$count WHERE coherence_id=$id;
            UPDATE local_coherence_format SET bytes=bytes-$bytes WHERE singleton=1;
            UPDATE incremental_reader_external_cut SET retired_observations=retired_observations+$count WHERE singleton=1;
            """))
        {
            q.Parameters.AddWithValue("$id", id); q.Parameters.AddWithValue("$bytes", bytes); q.Parameters.AddWithValue("$count", records.Count);
            await q.ExecuteNonQueryAsync(ct);
        }
        await t.CommitAsync(ct); return records.Count;
    }
}

public sealed partial class LocalSourceJournalSession
{
    internal Task<int> RetireReadOnlyExternalHistoryAsync(string id, CancellationToken ct)
        => SerialAsync(() => _store.RetireReadOnlyExternalHistory(_root, _owner, id, _admission, ct), ct);
}
