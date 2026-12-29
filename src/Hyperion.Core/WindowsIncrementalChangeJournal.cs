using Microsoft.Data.Sqlite;

namespace Hyperion.Core;

internal sealed record ReadOnlyNativeDiagnostic(ReadOnlyNativeStatus Status,string Phase,string? Reason,int? Win32Error,
    long CapturedUsn,long QualifiedUsn,long PendingObservations);

// Adapts the existing native USN/coherence reader for a legacy DAV writer.
// It transfers dirty paths, never receipts, ABSENT, deletion authority, or a
// guarded-writer enrollment. Uncertainty requests a full audit explicitly.
public sealed class WindowsIncrementalChangeJournal : IAsyncDisposable
{
    // At one million paths the namespace tables and their indexes alone can
    // exceed 1 GiB. This is a disk budget for the read-only tracking database,
    // independent of the path, evidence, inbox and free-space limits.
    private const long NativeDatabaseBudget = 4L * 1024 * 1024 * 1024;
    private readonly WindowsLocalCoherenceCoordinator _coordinator;
    private readonly LocalSourceJournalSession _session;
    private readonly string _database;
    private readonly SemaphoreSlim _serial = new(1, 1);
    private string _coherence;
    private long _after = -1;
    private string _node = "";
    private bool _disposed;
    public bool Resumed { get; }
    internal ReadOnlyNativeDiagnostic? Diagnostic { get; private set; }
    private string _operationPhase="OpenCheckpoint";
    internal string OperationPhase=>_operationPhase=="QualifyMembership"?_coordinator.NativeProofPhase:_operationPhase;
    private async Task<ReadOnlyNativeStatus> Diagnose(ReadOnlyNativeStatus status,CancellationToken ct,string? reason=null)
    {
        var p=await _session.ReadOnlyReaderProgressAsync(_coherence,ct);
        Diagnostic=new(status,_coordinator.NativeProofPhase,reason??_coordinator.NativeProofReason,
            _coordinator.NativeProofWin32Error,p.Captured,p.Qualified,p.Pending);
        return status;
    }
    private WindowsIncrementalChangeJournal(WindowsLocalCoherenceCoordinator coordinator, LocalSourceJournalSession session,
        string database, string coherence, bool resumed) => (_coordinator, _session, _database, _coherence, Resumed) = (coordinator, session, database, coherence, resumed);

    public static async Task<WindowsIncrementalChangeJournal> OpenAsync(string database, string profileId, SyncMapping mapping,
        CancellationToken ct = default, Func<bool, CancellationToken, Task>? subscriptionReady = null)
        => await OpenReaderAsync(database, profileId, mapping, ct, subscriptionReady, allowReplacement: true);

    private static async Task<WindowsIncrementalChangeJournal> OpenReaderAsync(string database, string profileId,
        SyncMapping mapping, CancellationToken ct, Func<bool, CancellationToken, Task>? subscriptionReady, bool allowReplacement)
    {
        var store = new HyperionStateStore(database); await store.InitializeAsync(ct);
        var saved = (await store.ListMappingsAsync(ct)).SingleOrDefault();
        if (saved is null) await store.AddMappingAsync(mapping with { Enabled = true }, ct);
        else if (saved.MappingId != mapping.MappingId || saved.ClientInstanceId != mapping.ClientInstanceId
            || !string.Equals(Path.GetFullPath(saved.LocalPath), Path.GetFullPath(mapping.LocalPath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Native scheduling evidence belongs to a different mapping.");
        var coordinator = await WindowsLocalCoherenceCoordinator.OpenWithModeAsync(mapping.LocalPath, LocalJournalReadMode.IdentityOnly, ct);
        LocalSourceJournalSession? session = null;
        try
        {
            var proof = coordinator.RootProof; var bounds = await coordinator.QueryJournalAsync(ct);
            var binding = new LocalSourceBinding(profileId, mapping.ClientInstanceId, mapping.MappingId, Path.GetFullPath(mapping.LocalPath),
                proof.VolumeGuid, proof.Handle.LegacyVolumeSerial.ToString("x8"), "NTFS", proof.Handle.FileId128, proof.Handle.CreationTime, 1,
                "legacy-change-reader-v1", "windows-raw-nfc-v1");
            var nativeBinding = binding;
            binding = await store.ResolveReadOnlyChangeBindingAsync(nativeBinding, ct);
            // A failed anchor cannot certify its own retirement. Keep its evidence
            // and use one bounded replacement slot, never a chain of new databases.
            if (allowReplacement && await store.NeedsFreshReadOnlyIndexAsync(ct))
            {
                var directory = Path.GetDirectoryName(Path.GetFullPath(database))!;
                using var ancestry = WindowsBootstrapSourceCapture.HoldDirectoryPath(directory);
                var replacement = directory + "-reader-v2";
                Directory.CreateDirectory(replacement);
                using var held = WindowsBootstrapSourceCapture.HoldDirectoryPath(replacement);
                var candidate = Path.Combine(replacement, Path.GetFileName(database));
                if (File.Exists(candidate) && (File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Native replacement index must be a regular file.");
                await coordinator.DisposeAsync();
                return await OpenReaderAsync(candidate, profileId, mapping, ct, subscriptionReady, allowReplacement: false);
            }
            session = await store.OpenLocalJournalSessionAsync(binding, bounds, bounds.NextUsn,
                new(MaximumDatabaseBytes: NativeDatabaseBudget), LocalJournalReadMode.IdentityOnly, ct);
            var prior = await session.ResumeReadOnlyCoherenceAsync(ct);
            if (!(await session.ReadStateAsync(ct)).Cursor.Valid || prior is null && await session.HasReadOnlyChangeAnchorAsync(ct))
            {
                await session.RecoverReadOnlyChangeSubscriptionAsync(nativeBinding, await coordinator.QueryJournalAsync(ct), ct);
                prior = null;
            }
            if (subscriptionReady is not null) await subscriptionReady(prior is not null, ct);
            // A bounded admission pass can resume partially retired metadata;
            // it never clears the durable queue or old gapped subscriptions.
            for(var batch=0;batch<128;batch++)
                if((await session.RetireReadOnlyChangeHistoryBatchAsync(ct)).ChangedRows==0)break;
            var anchor = prior is null ? await coordinator.BuildAnchorAsync(session,
                new(MaximumProfileBytes: NativeDatabaseBudget),
                new(MaximumProfileBytes: NativeDatabaseBudget), ct) : null;
            if (anchor is not null && await coordinator.QualifyReadOnlyExternalAsync(session, anchor.CoherenceId, ct) == ReadOnlyNativeStatus.RequiresAudit)
                throw new LocalSourceGapException("ReadOnlyNamespaceUncertain", "A fresh native namespace is not yet qualified; full verification remains required.");
            var id = prior ?? anchor!.CoherenceId;
            var result = new WindowsIncrementalChangeJournal(coordinator, session, database, id, prior is not null);
            await result.OpenCheckpointAsync(ct); return result;
        }
        catch { if (session is not null) await session.DisposeAsync(); await coordinator.DisposeAsync(); throw; }
    }

    private SqliteConnection Connection() => new(new SqliteConnectionStringBuilder { DataSource = HyperionStateStore.NativeDatabasePath(_database),
        Cache = SqliteCacheMode.Private, Pooling = false }.ToString());
    private async Task OpenCheckpointAsync(CancellationToken ct)
    {
        await using var db = Connection(); await db.OpenAsync(ct);
        using var command = db.CreateCommand(); command.CommandText = """
            CREATE TABLE IF NOT EXISTS incremental_reader_checkpoint(singleton INTEGER PRIMARY KEY CHECK(singleton=1),coherence TEXT NOT NULL,after_usn INTEGER NOT NULL,after_node TEXT NOT NULL);
            SELECT coherence,after_usn,after_node FROM incremental_reader_checkpoint WHERE singleton=1
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct) && reader.GetString(0) == _coherence) { _after = reader.GetInt64(1); _node = reader.GetString(2); }
    }

    public async Task<bool> TransferAsync(Func<IReadOnlyList<string>, CancellationToken, Task<bool>> persistPaths, CancellationToken ct = default)
        => await TransferStatusAsync(persistPaths, ct) == ReadOnlyNativeStatus.Ready;

    internal async Task<ReadOnlyNativeStatus> TransferStatusAsync(Func<IReadOnlyList<string>, CancellationToken, Task<bool>> persistPaths, CancellationToken ct = default)
    {
        await _serial.WaitAsync(ct);
        try
        {
            if (_disposed) return ReadOnlyNativeStatus.RequiresAudit;
            _operationPhase="ObserveJournal";
            await _coordinator.ObserveAndRetireReadOnlyChangesAsync(_session, _coherence, ct);
            _operationPhase="QualifyMembership";
            var qualification = await _coordinator.QualifyReadOnlyExternalAsync(_session, _coherence, ct);
            if (qualification is ReadOnlyNativeStatus.Verifying or ReadOnlyNativeStatus.Advancing) return await Diagnose(qualification,ct);
            if (qualification == ReadOnlyNativeStatus.RequiresAudit)
            {
                await Diagnose(qualification,ct);
                await _session.MarkGapAsync("ReadOnlyNamespaceUncertain", ct);
                return ReadOnlyNativeStatus.RequiresAudit;
            }
            while (true)
            {
                _operationPhase="TransferDirtyPaths";
                var page = await _session.ReadChangedPathsAsync(_coherence, _after, _node, ct);
                if (page.Count == 0)
                {
                    _operationPhase="RetireVerifiedHistory";
                    await _session.RetireReadOnlyChangeHistoryBatchAsync(ct);
                    await _session.RetireVerifiedReadOnlySubscriptionBatchAsync(ct);
                    await _session.RetireReadOnlyExternalHistoryAsync(_coherence, ct);
                    return await Diagnose(ReadOnlyNativeStatus.Ready,ct);
                }
                if (page.Any(value => value.Directory || value.Path.Length == 0))
                {
                    // Replaying the same directory observation forever cannot
                    // restore this file-only consumer. Preserve the checkpoint,
                    // request the byte audit, and qualify a fresh generation.
                    await Diagnose(ReadOnlyNativeStatus.RequiresAudit,ct,"DirectoryChangesRequireAudit");
                    await _session.MarkGapAsync("ReadOnlyNamespaceUncertain", ct);
                    return ReadOnlyNativeStatus.RequiresAudit;
                }
                if (!await persistPaths(page.Select(value => value.Path).ToArray(), ct))
                    return await Diagnose(ReadOnlyNativeStatus.Verifying,ct,"DirtyPathQueueRejected");
                // Queue commit precedes this checkpoint. A crash can only
                // replay a path; it cannot lose a transferred observation.
                var last = page[^1];
                _operationPhase="CommitDirtyCheckpoint";
                await using var db = Connection(); await db.OpenAsync(ct);
                using var command = db.CreateCommand(); command.CommandText = "INSERT OR REPLACE INTO incremental_reader_checkpoint VALUES(1,$id,$after,$node)";
                command.Parameters.AddWithValue("$id", _coherence); command.Parameters.AddWithValue("$after", last.LastUsn); command.Parameters.AddWithValue("$node", last.NodeId);
                await command.ExecuteNonQueryAsync(ct); _after = last.LastUsn; _node = last.NodeId;
            }
        }
        finally { _serial.Release(); }
    }

    internal async Task<bool> CompleteVerifiedAuditAsync(long epoch, Func<CancellationToken, Task<bool>> durableAudit,
        CancellationToken ct)
    {
        await _serial.WaitAsync(ct);
        try
        {
            if (_disposed) return false;
            await _coordinator.ObserveAndRetireReadOnlyChangesAsync(_session, _coherence, ct);
            // New dirty paths must first reach the durable queue. A concurrent
            // edit or a changed anchor defers retention; it never drops work.
            if (await _coordinator.QualifyReadOnlyExternalAsync(_session, _coherence, ct) != ReadOnlyNativeStatus.Ready
                || (await _session.ReadChangedPathsAsync(_coherence, _after, _node, ct)).Count != 0
                || !await durableAudit(ct)) return false;
            await _session.CertifyReadOnlyAuditAsync(_coherence, epoch, ct);
            for (var batch = 0; batch < SubscriptionRetention.MaintenanceBatches; batch++)
                if (await _session.RetireVerifiedReadOnlySubscriptionBatchAsync(ct) == 0) break;
            return true;
        }
        finally { _serial.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _serial.WaitAsync();
        try { if (_disposed) return; _disposed = true; await _session.DisposeAsync(); await _coordinator.DisposeAsync(); }
        finally { _serial.Release(); }
    }
}
