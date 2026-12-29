using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Hyperion.Core;

public sealed partial class HyperionStateStore
{
    // This adapter has no writer authority. Recovery changes only its active
    // subscription; it never treats an old gap as continuity. Separately
    // certified, older read-only generations may use bounded retention.
    private static void RequireChangeReaderBinding(LocalSourceBinding actual, LocalSourceBinding native)
    {
        ValidateLocalBinding(native);
        if (native.RulesVersion != "legacy-change-reader-v1" || native.NameCodec != "windows-raw-nfc-v1"
            || actual != native with { SubscriptionGeneration = actual.SubscriptionGeneration })
            throw new InvalidDataException("Read-only recovery requires the exact profile, mapping and native root incarnation.");
    }

    private async Task RefuseChangeReaderWriterAsync(SqliteConnection c, SqliteTransaction t, CancellationToken ct)
    {
        if (await PreflightCycleAsync(ct) == 0) return;
        using var q = SyncCommand(c, t, "SELECT 1 FROM local_cycle_scopes LIMIT 1");
        if (await q.ExecuteScalarAsync(ct) is not null)
            throw new InvalidOperationException("Retained writer scopes cannot be recovered by a read-only change consumer.");
    }

    internal async Task<LocalSourceBinding> ResolveReadOnlyChangeBindingAsync(LocalSourceBinding native, CancellationToken ct)
    {
        RequireChangeReaderBinding(native, native);
        if (await PreflightLocalSourceAsync(ct) == 0) return native;
        await using var c = new SqliteConnection(LocalSourceCurrentReadOnlyConnectionString());
        await c.OpenAsync(ct); using var t = c.BeginTransaction(deferred: true);
        await RefuseChangeReaderWriterAsync(c, t, ct);
        using var q = SyncCommand(c, t, "SELECT r.binding_json,r.read_mode FROM local_source_roots r JOIN local_source_active a ON a.root_key=r.root_key WHERE a.mapping_id=$mapping");
        q.Parameters.AddWithValue("$mapping", native.MappingId);
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return native;
        var prior = JsonSerializer.Deserialize<LocalSourceBinding>(r.GetString(0), SyncStateJson)!;
        RequireChangeReaderBinding(prior, native);
        if (r.GetInt32(1) != (int)LocalJournalReadMode.IdentityOnly)
            throw new InvalidOperationException("Read-only recovery cannot replace a differently qualified journal consumer.");
        return prior;
    }

    internal async Task<bool> NeedsFreshReadOnlyIndexAsync(CancellationToken ct)
    {
        if (await PreflightCoherenceAsync(ct) == 0) return false;
        await using var db = new SqliteConnection(LocalSourceCurrentReadOnlyConnectionString());
        await db.OpenAsync(ct);
        using var transaction = db.BeginTransaction(deferred: true);
        using var check = SyncCommand(db, transaction, """
            SELECT bytes >= $threshold
                AND EXISTS (SELECT 1 FROM local_coherence_roots WHERE status = 2)
                AND NOT EXISTS (SELECT 1 FROM local_coherence_roots WHERE status = 1)
            FROM local_coherence_format WHERE singleton=1
            """);
        check.Parameters.AddWithValue("$threshold", new LocalCoherenceAdmission().MaximumEvidenceBytes * 3 / 4);
        return await check.ExecuteScalarAsync(ct) is 1L;
    }

    internal async Task<bool> HasReadOnlyChangeAnchorAsync(string root, string owner, CancellationToken ct)
    {
        if (await PreflightNamespaceAsync(ct) == 0) return false;
        await using var c = await OpenLocalSourceConnectionAsync(ct); using var t = c.BeginTransaction(deferred: true);
        _ = await ReadLocalStateAsync(c, t, root, owner, ct);
        using var q = SyncCommand(c, t, "SELECT 1 FROM local_namespace_candidates WHERE root_key=$root LIMIT 1");
        q.Parameters.AddWithValue("$root", root); return await q.ExecuteScalarAsync(ct) is not null;
    }

    internal async Task<string> RecoverReadOnlyChangeSubscriptionAsync(string root, string owner,
        LocalSourceBinding native, LocalJournalBounds bounds, LocalJournalAdmission admission, CancellationToken ct)
    {
        WindowsUsnJournalReader.ValidateBounds(bounds);
        await CheckLocalAdmissionAsync(admission, 16 * 1024, NamespaceReserve(4), ct);
        await using var c = await OpenLocalSourceConnectionAsync(ct); using var t = c.BeginTransaction(deferred: false);
        await RefuseChangeReaderWriterAsync(c, t, ct);
        var state = await ReadLocalStateAsync(c, t, root, owner, ct);
        RequireChangeReaderBinding(state.Binding, native);
        if (state.ReadMode != LocalJournalReadMode.IdentityOnly || state.LegacyRevision != await LocalRevisionAsync(c, t, ct))
            throw new InvalidOperationException("Read-only recovery cannot clear a changed legacy owner or read mode.");
        if (!state.Cursor.Valid && state.GapCode is not ("JournalGap" or "ReadOnlyNamespaceUncertain"))
            throw new LocalSourceGapException(state.GapCode ?? "InvalidCursor", "This source gap requires explicit review; original evidence retained.");
        if (state.Cursor.Valid)
        {
            // A failed/cancelled native anchor cannot become valid through a
            // successful DAV audit. A fresh generation must prove a new cut.
            if (await PreflightNamespaceAsync(ct) == 0)
                throw new InvalidOperationException("A valid reader without retained anchor work does not need recovery.");
            using var anchor = SyncCommand(c, t, "SELECT 1 FROM local_namespace_candidates WHERE root_key=$root LIMIT 1");
            anchor.Parameters.AddWithValue("$root", root);
            if (await anchor.ExecuteScalarAsync(ct) is null)
                throw new InvalidOperationException("A valid reader without retained anchor work does not need recovery.");
            if (await PreflightCoherenceAsync(ct) != 0)
            {
                using var clean = SyncCommand(c, t, "SELECT r.coherence_id FROM local_coherence_roots r JOIN local_coherence_active a ON a.coherence_id=r.coherence_id WHERE a.root_key=$root AND r.status=1 LIMIT 1");
                clean.Parameters.AddWithValue("$root", root);
                if (await clean.ExecuteScalarAsync(ct) is string qualified
                    && await IsReadOnlyCoherenceQualified(c, t, root, state, (await ReadCoherenceAsync(c, t, qualified, ct)).State, ct))
                    throw new InvalidOperationException("A qualified live native reader must be resumed, not replaced.");
            }
            await LocalGapAsync(c, t, root, "ReadOnlyNamespaceUncertain", ct);
        }
        using (var count = SyncCommand(c, t, $"SELECT COUNT(*) FROM (SELECT 1 FROM local_source_roots LIMIT {SubscriptionRetention.MaximumSubscriptions})"))
            if (Convert.ToInt64(await count.ExecuteScalarAsync(ct)) >= SubscriptionRetention.MaximumSubscriptions)
                throw new LocalSourceGapException("SubscriptionCapacity", "Recovery history is full; original evidence retained.");
        var binding = state.Binding with { SubscriptionGeneration = checked(state.Binding.SubscriptionGeneration + 1) };
        var json = JsonSerializer.Serialize(binding, SyncStateJson); var next = LocalHash(json);
        using (var insert = SyncCommand(c, t, "INSERT INTO local_source_roots(root_key,mapping_id,binding_json,volume_key,journal_id,cursor,owner_token,owner_epoch,valid,legacy_revision,read_mode) VALUES($root,$mapping,$binding,$volume,$journal,$start,$owner,1,1,$revision,1)"))
        {
            insert.Parameters.AddWithValue("$root", next); insert.Parameters.AddWithValue("$mapping", binding.MappingId);
            insert.Parameters.AddWithValue("$binding", json); insert.Parameters.AddWithValue("$volume", LocalHash(binding.VolumeGuid + "/" + binding.VolumeSerial));
            insert.Parameters.AddWithValue("$journal", bounds.JournalIdHex); insert.Parameters.AddWithValue("$start", bounds.NextUsn);
            insert.Parameters.AddWithValue("$owner", owner); insert.Parameters.AddWithValue("$revision", state.LegacyRevision);
            await insert.ExecuteNonQueryAsync(ct);
        }
        using (var activate = SyncCommand(c, t, "UPDATE local_source_active SET root_key=$next WHERE root_key=$old AND mapping_id=$mapping"))
        {
            activate.Parameters.AddWithValue("$next", next); activate.Parameters.AddWithValue("$old", root); activate.Parameters.AddWithValue("$mapping", binding.MappingId);
            if (await activate.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Read-only recovery owner changed.");
        }
        await t.CommitAsync(ct); return next;
    }
}

public sealed partial class LocalSourceJournalSession
{
    internal Task<bool> HasReadOnlyChangeAnchorAsync(CancellationToken ct)
        => SerialAsync(() => _store.HasReadOnlyChangeAnchorAsync(_root, _owner, ct), ct);

    internal Task<bool> RecoverReadOnlyChangeSubscriptionAsync(LocalSourceBinding native, LocalJournalBounds bounds, CancellationToken ct)
        => SerialAsync(async () =>
        {
            if (await _store.ReadOnlyRetentionDueAsync(ct))
                for (var batch = 0; batch < SubscriptionRetention.MaintenanceBatches; batch++)
                    if (await _store.RetireVerifiedReadOnlySubscriptionBatchAsync(_root, _owner, _admission, ct) == 0) break;
            // The same lifetime OS lock remains held across the atomic active
            // root switch; old root-bound proofs and cursors are fenced.
            _root = await _store.RecoverReadOnlyChangeSubscriptionAsync(_root, _owner, native, bounds, _admission, ct);
            return true;
        }, ct);
}
