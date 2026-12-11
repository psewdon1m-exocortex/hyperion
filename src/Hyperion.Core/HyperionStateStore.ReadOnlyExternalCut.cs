using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hyperion.Core;

internal sealed record ReadOnlyExternalClaims(string Root, string Coherence, string Journal, long Revision,
    long Gap, long Anchor, long Cut, string Digest, IReadOnlyList<WindowsOutsideHardlinkProof.Claim> Files);

public sealed partial class HyperionStateStore
{
    internal async Task<(long Captured,long Qualified,long Pending)> ReadOnlyReaderProgress(string root,string owner,string id,CancellationToken ct)
    {
        await using var c=await OpenCoherenceAsync(ct);using var t=c.BeginTransaction(deferred:true);
        var source=await ReadLocalStateAsync(c,t,root,owner,ct);
        var row=await RequireCoherenceAsync(c,t,root,owner,id,false,ct);
        var cut=await ReaderExternalCut(c,t,root,source,row.State,ct);
        using var q=SyncCommand(c,t,"SELECT COUNT(*) FROM local_coherence_unresolved WHERE coherence_id=$id AND usn>=$cut");
        q.Parameters.AddWithValue("$id",id);q.Parameters.AddWithValue("$cut",cut);
        return(source.Cursor.NextReadUsn,cut,Convert.ToInt64(await q.ExecuteScalarAsync(ct)));
    }
    private const string ReaderExternalTable = "incremental_reader_external_cut";
    private const string ReaderExternalDdl = "CREATE TABLE incremental_reader_external_cut(singleton INTEGER PRIMARY KEY CHECK(singleton=1),root_key TEXT NOT NULL,coherence TEXT NOT NULL,journal TEXT NOT NULL,revision INTEGER NOT NULL,gap INTEGER NOT NULL,cut_usn INTEGER NOT NULL,audited_through INTEGER NOT NULL DEFAULT 0,witness TEXT NOT NULL,retired_observations INTEGER NOT NULL DEFAULT 0)";

    private static async Task<bool> ReaderExternalFormat(SqliteConnection c, SqliteTransaction t, bool create, CancellationToken ct)
    {
        using var q = SyncCommand(c, t, "SELECT name,sql FROM sqlite_schema WHERE (name=$name OR tbl_name=$name) AND name NOT LIKE 'sqlite_autoindex_%'");
        q.Parameters.AddWithValue("$name", ReaderExternalTable);
        var rows = new List<(string Name, string Sql)>();
        using (var r = await q.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) rows.Add((r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1)));
        if (rows.Count == 0)
        {
            if (create) await ExecuteSyncAsync(c, t, ReaderExternalDdl, ct);
            return create;
        }
        if (rows.Count != 1 || rows[0].Name != ReaderExternalTable || !SchemaText.Equivalent(rows[0].Sql, ReaderExternalDdl))
            throw new InvalidDataException("Unknown read-only external-cut format; retained evidence is unchanged.");
        return true;
    }

    private static async Task RequirePureReadOnlyHintConsumer(SqliteConnection c, SqliteTransaction t,
        LocalSourceContinuityState source, CancellationToken ct)
    {
        RequireChangeReaderBinding(source.Binding, source.Binding);
        if (source.ReadMode != LocalJournalReadMode.IdentityOnly || !source.Cursor.Valid)
            throw new InvalidOperationException("A live identity-only legacy hint reader is required.");
        await RefuseRetentionConsumersAsync(c, t, ct);
    }

    private static async Task<long> ReaderExternalCut(SqliteConnection c, SqliteTransaction t, string root,
        LocalSourceContinuityState source, LocalCoherenceState state, CancellationToken ct)
    {
        if (!await ReaderExternalFormat(c, t, false, ct)) return state.StartUsn;
        using var q = SyncCommand(c, t, """
            SELECT cut_usn,witness,audited_through,retired_observations FROM incremental_reader_external_cut WHERE singleton=1 AND root_key=$root AND coherence=$id
            AND journal=$journal AND revision=$revision AND gap=$gap
            """);
        q.Parameters.AddWithValue("$root", root); q.Parameters.AddWithValue("$id", state.CoherenceId);
        q.Parameters.AddWithValue("$journal", source.Cursor.JournalIdHex); q.Parameters.AddWithValue("$revision", source.LegacyRevision);
        q.Parameters.AddWithValue("$gap", source.GapEpoch);
        using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return state.StartUsn;
        var cut = r.GetInt64(0); var witness = r.GetString(1);
        if (cut <= state.StartUsn || cut > state.AppliedUsn || r.GetInt64(2) < 0 || r.GetInt64(2) > cut
            || r.GetInt64(3) < 0 || Encoding.UTF8.GetByteCount(witness) > 65536)
            throw new InvalidDataException("Retained read-only witness is outside its native cut.");
        try
        {
            using var json = JsonDocument.Parse(witness); var e = json.RootElement;
            if (e.GetProperty("schema").GetString() != "hyperion.readonly-current-external-cut.v1"
                || e.GetProperty("root").GetString() != root || e.GetProperty("coherence").GetString() != state.CoherenceId
                || e.GetProperty("journal").GetString() != state.JournalId || e.GetProperty("revision").GetInt64() != source.LegacyRevision
                || e.GetProperty("gap").GetInt64() != source.GapEpoch || e.GetProperty("cut").GetInt64() != cut
                || e.GetProperty("anchor").GetInt64() < state.StartUsn || e.GetProperty("anchor").GetInt64() >= cut
                || e.GetProperty("digest").GetString() is not { Length: 64 } hash || hash.Any(x => !char.IsAsciiHexDigitLower(x)))
                throw new InvalidDataException("Read-only witness no longer binds its original native prefix.");
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { throw new InvalidDataException("Unrecognized retained read-only witness; evidence is unchanged.", error); }
        return cut;
    }

    private static async Task<bool> IsReadOnlyCoherenceQualified(SqliteConnection c, SqliteTransaction t,
        string root, LocalSourceContinuityState source, LocalCoherenceState state, CancellationToken ct)
    {
        if (state.Status != LocalCoherenceStatus.Anchored) return false;
        await RequirePureReadOnlyHintConsumer(c, t, source, ct);
        if (state.Unresolved == 0)
        {
            using var empty = SyncCommand(c, t, "SELECT 1 FROM local_coherence_unresolved WHERE coherence_id=$id LIMIT 1");
            empty.Parameters.AddWithValue("$id", state.CoherenceId);
            if (await empty.ExecuteScalarAsync(ct) is not null) throw new InvalidDataException("Unresolved observation counter disagrees with retained evidence.");
            return true;
        }
        var cut = await ReaderExternalCut(c, t, root, source, state, ct);
        if (cut <= state.StartUsn) return false;
        using var q = SyncCommand(c, t, "SELECT 1 FROM local_coherence_unresolved WHERE coherence_id=$id AND usn>=$cut LIMIT 1");
        q.Parameters.AddWithValue("$id", state.CoherenceId); q.Parameters.AddWithValue("$cut", cut);
        return await q.ExecuteScalarAsync(ct) is null;
    }

    internal async Task<bool> IsReadOnlyCoherenceQualified(string root, string owner, string id, CancellationToken ct)
    {
        await using var c = await OpenCoherenceAsync(ct); using var t = c.BeginTransaction(deferred: true);
        var source = await ReadLocalStateAsync(c, t, root, owner, ct);
        var row = await RequireCoherenceAsync(c, t, root, owner, id, false, ct);
        return await IsReadOnlyCoherenceQualified(c, t, root, source, row.State, ct);
    }

    internal async Task<ReadOnlyExternalClaims?> ReadOnlyExternalClaims(string root, string owner, string id,
        long maximumCut, CancellationToken ct,int maximumFiles=128)
    {
        await using var c = await OpenCoherenceAsync(ct); using var t = c.BeginTransaction(deferred: true);
        return await ReadOnlyExternalClaims(c, t, root, owner, id, maximumCut, ct,maximumFiles);
    }

    private async Task<ReadOnlyExternalClaims?> ReadOnlyExternalClaims(SqliteConnection c, SqliteTransaction t,
        string root, string owner, string id, long maximumCut, CancellationToken ct,int maximumFiles=128)
    {
        if(maximumFiles is <1 or >128)throw new ArgumentOutOfRangeException(nameof(maximumFiles));
        var source = await ReadLocalStateAsync(c, t, root, owner, ct);
        await RequirePureReadOnlyHintConsumer(c, t, source, ct);
        var row = await RequireCoherenceAsync(c, t, root, owner, id, false, ct);
        var state = row.State;
        if (state.Status != LocalCoherenceStatus.Uncertain || state.Error != "HardlinkMembershipUnresolved"
            || state.AppliedUsn != source.Cursor.NextReadUsn) return null;
        var ns = await ReadNamespaceAsync(c, t, state.CandidateId, ct);
        if (ns.State.Status != LocalNamespaceStatus.EnumerationComplete || ns.State.Exclusions != 0
            || state.MatchedEntries != ns.State.Entries || state.VerifiedParents != ns.State.ValidatedParents) return null;
        var anchor = await ReaderExternalCut(c, t, root, source, state, ct);
        var limit = Math.Min(state.AppliedUsn, maximumCut);
        var records = new List<(long Usn, byte[] Raw, string Hash, string Code)>();
        using (var q = SyncCommand(c, t, "SELECT usn,payload,sha256,code FROM local_coherence_unresolved WHERE coherence_id=$id AND usn>=$start AND usn<$cut ORDER BY usn LIMIT 513"))
        {
            q.Parameters.AddWithValue("$id", id); q.Parameters.AddWithValue("$start", anchor); q.Parameters.AddWithValue("$cut", limit);
            using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) records.Add((r.GetInt64(0), (byte[])r.GetValue(1), r.GetString(2), r.GetString(3)));
        }
        if (records.Count == 0) return null;
        var cut = records.Count > 512 ? records[512].Usn : limit;
        var files = new Dictionary<(ushort, string), WindowsOutsideHardlinkProof.Claim>();
        var digest = new StringBuilder();
        foreach (var item in records.Take(512))
        {
            if (ProjectionHash(item.Raw) != item.Hash) throw new InvalidDataException("Original hardlink observation hash changed.");
            if (item.Code is not ("HardlinkMembershipUnresolved" or "PriorMembershipUncertainty" or "HistoricalBeforeAnchor")) return null;
            var record = ProjectionRecord(state.JournalId, item.Usn, state.AppliedUsn, item.Raw);
            var node = await CoherenceNodeAsync(c, t, id, record.MajorVersion, record.FileIdHex, ct);
            var parent = await CoherenceNodeAsync(c, t, id, record.MajorVersion, record.ParentIdHex, ct);
            var hardlink = (record.Reason & 0x10000) != 0;
            if (hardlink)
            {
                // An outside parent name alone is not absence. A held writer
                // can create an inside alias while its USN still names outside.
                if (node is not null || parent is not null) return null;
                var key = (record.MajorVersion, record.FileIdHex);
                if (!files.ContainsKey(key) && files.Count == maximumFiles) { cut = item.Usn; break; }
                files[key] = new(record.MajorVersion, record.FileIdHex, record.Usn);
            }
            else if ((node is not null || parent is not null)
                && ((record.Reason & (NamespaceTransition | 0x100000)) != 0
                    || node is null || node.Kind != ((record.FileAttributes & 0x10) != 0 ? 1 : 0)
                    || node.Kind == 1 || (record.FileAttributes & (0x400 | 0x1000 | 0x40000 | 0x400000)) != 0)) return null;
            digest.Append(item.Usn).Append(':').Append(item.Hash).Append(';');
        }
        if (cut <= anchor) return null;
        // The current witness may use a terminal DELETE|CLOSE from the already
        // applied suffix. Restricting it to the smaller classification prefix
        // strands retired IDs whose deletion follows the 129th identity. This
        // does not classify that suffix or move the acknowledged prefix cut.
        if (files.Count > 0 && !await RefreshParentExternalTerminals(c, t, id, state.JournalId, state.AppliedUsn, files, ct)) return null;
        return new(root, id, state.JournalId, source.LegacyRevision, source.GapEpoch, anchor, cut, LocalHash(digest.ToString()), files.Values.ToArray());
    }

    internal async Task<bool> InstallReadOnlyExternalCut(string root, string owner, ReadOnlyExternalClaims initial,
        WindowsOutsideHardlinkProof? proof, LocalJournalAdmission admission, CancellationToken ct)
    {
        await CheckLocalAdmissionAsync(admission, 65536, NamespaceReserve(8), ct);
        await using var c = await OpenCoherenceAsync(ct); using var t = c.BeginTransaction(deferred: false);
        var current = await ReadOnlyExternalClaims(c, t, root, owner, initial.Coherence, initial.Cut, ct);
        if (current is null || current != (initial with { Files = current.Files })
            || current.Files.Any(x => proof is null || !proof.Covers(x))) return false;
        proof?.Validate(ct);
        var receipt = JsonSerializer.Serialize(new { schema = "hyperion.readonly-current-external-cut.v1", current.Root, current.Coherence,
            current.Revision, current.Gap, current.Digest, current.Anchor, current.Cut, current.Journal, evidence = proof?.Evidence }, SyncStateJson);
        if (Encoding.UTF8.GetByteCount(receipt) > 65536) throw new InvalidDataException("Unbounded read-only native witness.");
        await ReaderExternalFormat(c, t, true, ct);
        using (var q = SyncCommand(c, t, """
            INSERT INTO incremental_reader_external_cut VALUES(1,$root,$id,$journal,$revision,$gap,$cut,0,$witness,0)
            ON CONFLICT(singleton) DO UPDATE SET root_key=$root,coherence=$id,journal=$journal,revision=$revision,gap=$gap,cut_usn=$cut,witness=$witness,
              audited_through=CASE WHEN root_key=$root AND coherence=$id AND journal=$journal AND revision=$revision AND gap=$gap THEN audited_through ELSE 0 END,
              retired_observations=CASE WHEN root_key=$root AND coherence=$id AND journal=$journal AND revision=$revision AND gap=$gap THEN retired_observations ELSE 0 END;
            UPDATE local_coherence_roots SET status=CASE WHEN NOT EXISTS(SELECT 1 FROM local_coherence_unresolved WHERE coherence_id=$id AND usn>=$cut) THEN 1 ELSE 2 END,
              error=CASE WHEN NOT EXISTS(SELECT 1 FROM local_coherence_unresolved WHERE coherence_id=$id AND usn>=$cut) THEN NULL ELSE error END WHERE coherence_id=$id;
            """))
        {
            q.Parameters.AddWithValue("$root", root); q.Parameters.AddWithValue("$id", current.Coherence); q.Parameters.AddWithValue("$journal", current.Journal);
            q.Parameters.AddWithValue("$revision", current.Revision); q.Parameters.AddWithValue("$gap", current.Gap);
            q.Parameters.AddWithValue("$cut", current.Cut); q.Parameters.AddWithValue("$witness", receipt);
            await q.ExecuteNonQueryAsync(ct);
        }
        await t.CommitAsync(ct); return true;
    }
}

public sealed partial class LocalSourceJournalSession
{
    internal Task<(long Captured,long Qualified,long Pending)> ReadOnlyReaderProgressAsync(string id,CancellationToken ct)
        =>SerialAsync(()=>_store.ReadOnlyReaderProgress(_root,_owner,id,ct),ct);
    internal Task<bool> IsReadOnlyCoherenceQualifiedAsync(string id, CancellationToken ct)
        => SerialAsync(() => _store.IsReadOnlyCoherenceQualified(_root, _owner, id, ct), ct);
    internal Task<ReadOnlyExternalClaims?> ReadOnlyExternalClaimsAsync(string id, long maximumCut, CancellationToken ct,int maximumFiles=128)
        => SerialAsync(() => _store.ReadOnlyExternalClaims(_root, _owner, id, maximumCut, ct,maximumFiles), ct);
    internal Task<bool> InstallReadOnlyExternalCutAsync(ReadOnlyExternalClaims claims, WindowsOutsideHardlinkProof? proof, CancellationToken ct)
        => SerialAsync(() => _store.InstallReadOnlyExternalCut(_root, _owner, claims, proof, _admission, ct), ct);
}
