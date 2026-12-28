using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Hyperion.Core;

namespace Hyperion.Windows;

// The ingress pump persists events independently of an audit or a slow HTTP
// request. One dispatcher chooses bounded work, favouring changes with a
// reserved audit turn. There is never a second audit for an active root.
internal sealed class WindowsIncrementalSyncScheduler(WindowsSyncService service, WindowsProfileContext profile) : IAsyncDisposable
{
    internal static readonly TimeSpan AuditInterval = TimeSpan.FromMinutes(30);
    private sealed class Root(SyncMapping mapping, long generation, MappingSyncPolicy policy)
    {
        internal readonly SyncMapping Mapping = mapping;
        internal readonly long Generation = generation;
        internal readonly MappingSyncPolicy Policy = policy;
        internal readonly CancellationTokenSource Stop = new();
        internal FileSystemWatcher? Watcher;
        internal Task? Native;
        internal WindowsIncrementalChangeJournal? NativeReader;
        internal object? NativeAttempt;
        internal object? AuditNativeAttempt;
        internal Task? Build;
        internal Exception? BuildError;
        internal bool InitialWork;
        internal TaskCompletionSource SubscriptionReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource NativeReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool RearmNative;
        internal bool NativeAuditVerified;
        internal int NativeUncertainties;
        internal long NativeHealthySince;
        internal readonly object NamesLock = new();
        internal Dictionary<string, string> Names = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, long> NameTouches = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, long> AliasKeys = new(StringComparer.Ordinal);
        internal long NameSequence;
        internal readonly object ProgressLock = new();
        internal readonly HashSet<string> AuditFiles = new(StringComparer.Ordinal);
        internal readonly HashSet<string> AuditDone = new(StringComparer.Ordinal);
        internal long AuditRevision;
        internal long AdmissionGeneration;
        internal string? RecoveryMessage;
        internal string? TrackingNotice;
        internal readonly NativeTrackingMonitor Tracking=new();
        internal long ObservationRevision;
        internal int PendingObservations;
        internal bool Finishing;
        internal int Uploaded;
        internal readonly SemaphoreSlim Data = new(2, 2);
        internal readonly SemaphoreSlim DataAdmission = new(1, 1);
    }
    private readonly ConcurrentDictionary<string, Root> _roots = new(StringComparer.Ordinal);
    private readonly Channel<(string Id, long Generation, string Path)> _events = Channel.CreateBounded<(string, long, string)>(
        new BoundedChannelOptions(256) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly ConcurrentDictionary<string, byte> _overflow = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _configuration = new(1, 1);
    private readonly SemaphoreSlim _run = new(1, 1);
    private readonly SemaphoreSlim _buildSlots = new(1, 1);
    private readonly SemaphoreSlim _anchorSlots = new(1, 1);
    private IncrementalSyncQueue? _queue;
    private int _periodicMinutes = 30;
    private TimeSpan? PeriodicInterval
    {
        get { var minutes = Volatile.Read(ref _periodicMinutes); return minutes > 0 ? TimeSpan.FromMinutes(minutes) : null; }
    }
    private Task? _pump;
    private long _urgent;
    private volatile bool _guarded;
    private sealed record ConfigurationContext(string Client, WindowsConnection Connection);
    private volatile ConfigurationContext? _configurationContext;
    private int _foregroundActive;
    private WindowsSyncResult? _last;
    private readonly ConcurrentDictionary<(string MappingId, string Path), byte> _auditInFlight = new();

    internal async Task<WindowsSyncResult> RunAsync(string clientId, IReadOnlyList<SyncMapping> requested, WindowsConnection connection,
        IProgress<string>? progress, CancellationToken ct, IProgress<WindowsSyncProgress>? detailed, bool forceAudit)
    {
        await _run.WaitAsync(ct);
        using var runStop = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        ct = runStop.Token;
        Task<WindowsSyncResult?>? auditTask = null;
        try
        {
            _configurationContext = new(clientId, connection);
            await ConfigureAsync(clientId, connection, ct);
            if (_guarded)
            {
                if (_roots.Values.Any(root => root.Mapping.SyncDelaySeconds > 0))
                    throw new InvalidOperationException("Sync delay requires ordinary synchronization.");
                return await service.SyncAsync(clientId, requested, connection, progress, ct, detailed);
            }
            // A manual check applies only to the policies present when it
            // started. A replacement root has a new delay and exclusion list.
            var forced = forceAudit ? _roots.Values.ToHashSet() : [];
            foreach (var root in forced)
            {
                if (root.Mapping.SyncDelaySeconds > 0)
                {
                    await root.NativeReady.Task.WaitAsync(ct);
                    if (!root.Stop.IsCancellationRequested) await _queue!.RunNowAsync(root.Mapping.MappingId, ct);
                }
                else await _queue!.RequireAuditAsync(root.Mapping.MappingId, ct);
            }
            var uploaded = 0; var turns = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (_pump is { IsFaulted: true }) await _pump;
                if (auditTask is { IsCompleted: true })
                {
                    var completed = await auditTask; auditTask = null;
                    if (completed is not null)
                    {
                        _last = completed; uploaded += completed.UploadedFiles;
                        if (completed.Guarded) { _guarded = true; foreach (var root in _roots.Values) await StopRootAsync(root); return completed; }
                    }
                }
                var roots = await _queue!.RootsAsync(ct);
                foreach (var state in roots.Where(value => value.Enabled))
                {
                    if (!_roots.TryGetValue(state.MappingId, out var root) || root.Stop.IsCancellationRequested) continue;
                    if (root.Generation != state.Generation || state.BlockReason == "RecoveryRequired") continue;
                    TryRearmNative(root);
                    if (root.Native is { IsFaulted: true }) await root.Native;
                    if (root.BuildError is { } error)
                    {
                        root.BuildError = null;
                        if (error is not (IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException))
                            throw new IOException("Background audit state failed for " + root.Mapping.LocalPath, error);
                        await _queue.FailAuditBuildAsync(state.MappingId, state.Generation, TimeSpan.FromSeconds(30), ct);
                        detailed?.Report(RootProgress(root,new(SyncProgressStage.Waiting, CurrentPath: error.Message)));
                        continue;
                    }
                    if (root.Finishing || root.Build is { IsCompleted: false }) continue;
                    // A new folder policy has its own deadline. An unrelated
                    // path can still be waiting when the inventory becomes due.
                    var manual = forced.Contains(root);
                    var scheduledAudit = root.Mapping.SyncDelaySeconds > 0 && state.AuditDueMilliseconds > 0
                        && state.BlockReason is null;
                    if (state.AuditDueMilliseconds <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                        && (state.AuditBuilding || state.AuditRequired && (state.Pending == 0 || scheduledAudit || manual) || state.AuditEpoch <= 0))
                        root.Build = Task.Run(() => BuildAuditAsync(root, detailed, manual));
                }
                var batch = await _queue.PeekAsync(auditTurn: ++turns % 8 == 0 && auditTask is null,
                    limit: auditTask is null ? 128 : 32, ct: ct,
                    auditKind: auditTask is null ? null : false, excluded: _auditInFlight.Keys.ToArray());
                if (batch.Count != 0)
                {
                    if (batch[0].Audit)
                    {
                        foreach (var item in batch) _auditInFlight.TryAdd((item.MappingId, item.Path), 1);
                        auditTask = ProcessBatchAsync(clientId, connection, batch, progress, ct, detailed, forced);
                    }
                    else
                    {
                        var completed = await ProcessBatchAsync(clientId, connection, batch, progress, ct, detailed, forced);
                        if (completed is not null)
                        {
                            _last = completed; uploaded += completed.UploadedFiles;
                            if (completed.Guarded) { _guarded = true; foreach (var root in _roots.Values) await StopRootAsync(root); return completed; }
                        }
                    }
                    continue;
                }
                if (auditTask is not null) { await Task.WhenAny(auditTask, Task.Delay(100, ct)); continue; }
                roots = await _queue.RootsAsync(ct);
                var finished = roots.FirstOrDefault(value => value.Enabled && value.Pending == 0 && value.AuditEpoch > 0 && !value.AuditBuilding && !value.AuditRequired
                    && value.AuditDueMilliseconds <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    && _roots.TryGetValue(value.MappingId, out var candidate) && candidate.NativeReady.Task.IsCompleted);
                if (finished is not null && _roots.TryGetValue(finished.MappingId, out var finishedRoot) && !finishedRoot.Stop.IsCancellationRequested)
                {
                    finishedRoot.Finishing = true;
                    auditTask = FinishAuditAsync(clientId, connection, finishedRoot, finished.AuditEpoch,
                        Volatile.Read(ref finishedRoot.ObservationRevision), progress, ct, detailed);
                    continue;
                }
                if (_roots.Values.Any(value => value.Build is { IsCompleted: false } || !value.NativeReady.Task.IsCompleted
                    || value.RearmNative && value.NativeAuditVerified
                    || Volatile.Read(ref value.PendingObservations) > 0 || _overflow.ContainsKey(value.Mapping.MappingId))) { await Task.Delay(50, ct); continue; }
                break;
            }
            // A folder being paused can still have a queue entry while its
            // native reader is draining. Only report the live generation.
            var currentRoots = (await _queue!.RootsAsync(ct)).Where(state =>
                state.Enabled && _roots.TryGetValue(state.MappingId, out var root)
                && root.Generation == state.Generation && !root.Stop.IsCancellationRequested).ToArray();
            var scheduled = new List<WindowsSyncDelay>();
            long pending = 0;
            foreach (var state in currentRoots)
            {
                var waiting = await WaitingAsync(state, ct);
                if (waiting is not null) scheduled.Add(waiting);
                else pending += state.Pending + (state.AuditRequired || state.AuditEpoch > 0 ? 1 : 0);
            }
            var recovery = currentRoots.Where(root => root.BlockReason == "RecoveryRequired").Select(root => root.MappingId).ToArray();
            var stats = await new HyperionStateStore(Path.Combine(profile.StateDirectory, "hyperion.db")).ListSyncMappingStatsAsync(clientId, ct);
            return new(uploaded, checked((int)Math.Min(pending, int.MaxValue)), _last?.Palette ?? SaturnPalette.Default, stats)
            { Scheduled = scheduled, RecoveryRequiredMappings = recovery, Notices = recovery.Select(id => _roots.GetValueOrDefault(id)?.RecoveryMessage ?? "A retired original upload requires review before this folder can write.")
                .ToArray() };
        }
        finally
        {
            await runStop.CancelAsync();
            try { if (auditTask is not null) await auditTask; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally { _run.Release(); }
        }
    }

    private async Task<WindowsSyncDelay?> WaitingAsync(IncrementalRootWork state, CancellationToken ct)
    {
        if (!_roots.TryGetValue(state.MappingId, out var root) || root.Mapping.SyncDelaySeconds == 0
            || state.BlockReason is not null) return null;
        var next = await _queue!.NextPathDueAsync(state.MappingId, ct);
        if (state.AuditRequired && (next is null || state.AuditDueMilliseconds > 0))
            next = Math.Min(next ?? long.MaxValue, state.AuditDueMilliseconds);
        return next > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            ? new(state.MappingId, state.Pending, DateTimeOffset.FromUnixTimeMilliseconds(next.Value))
            : null;
    }

    private async Task<WindowsSyncResult?> ProcessBatchAsync(string clientId, WindowsConnection connection,
        IReadOnlyList<IncrementalPathWork> batch, IProgress<string>? progress, CancellationToken ct, IProgress<WindowsSyncProgress>? detailed, IReadOnlySet<Root> forced)
    {
        if (!_roots.TryGetValue(batch[0].MappingId, out var root) || root.Generation != batch[0].Generation || root.Stop.IsCancellationRequested)
        {
            foreach (var item in batch) _auditInFlight.TryRemove((item.MappingId, item.Path), out _);
            return null;
        }
        var isAudit = batch[0].Audit;
        if (!isAudit) Interlocked.Increment(ref _foregroundActive);
        var confirmedAudit = new List<IncrementalPathWork>(batch.Count);
        using var workStop = CancellationTokenSource.CreateLinkedTokenSource(ct, root.Stop.Token);
        try
        {
            if (!isAudit) Interlocked.Increment(ref root.ObservationRevision);
            await using var data = await EnterDataAsync(root, exclusive: false, workStop.Token);
            if (!isAudit)
            {
                HashSet<string> aliases;
                lock (root.NamesLock)
                {
                    aliases = batch.Where(item => !root.Policy.Excludes(item.Path))
                        .Select(item => (item.Path, Key: WebDavSyncClient.CanonicalPathKey(item.Path)))
                        .Where(item => root.AliasKeys.ContainsKey(item.Key) || root.Names.TryGetValue(item.Key, out var prior) && prior != item.Path)
                        .Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
                    foreach (var key in aliases) root.AliasKeys[key] = ++root.NameSequence;
                }
                if (aliases.Count != 0)
                {
                    // A watcher also reports the old spelling of a case/NFC
                    // rename. On NTFS that old path can still open the new name.
                    // Revalidate the current namespace before publishing either
                    // spelling; an actual two-name collision still fails closed.
                    await _queue!.RequireAuditAsync(root.Mapping.MappingId, workStop.Token, settled: true);
                    foreach (var item in batch.Where(item => aliases.Contains(WebDavSyncClient.CanonicalPathKey(item.Path))))
                        await _queue.AcknowledgeAsync(item, workStop.Token);
                    batch = batch.Where(item => !aliases.Contains(WebDavSyncClient.CanonicalPathKey(item.Path))).ToArray();
                    if (batch.Count == 0) return null;
                }
            }
            var newNamespace = false;
            if (!isAudit)
                lock (root.NamesLock)
                    if (batch.Any(item => !root.Policy.Excludes(item.Path) && !root.Names.ContainsKey(WebDavSyncClient.CanonicalPathKey(item.Path)) ))
                        newNamespace = true;
            if (newNamespace)
                await _queue!.RequireAuditAsync(root.Mapping.MappingId, workStop.Token, settled: true);
            var snapshot = SelectPaths(root, batch);
            if (root.Mapping.SyncDelaySeconds > 0 && !forced.Contains(root))
            {
                // A restart can miss a watcher event. Do not read newly written
                // bytes just because an older entry is already due.
                var now = DateTimeOffset.UtcNow;
                var quiet = TimeSpan.FromSeconds(root.Mapping.SyncDelaySeconds);
                var waiting = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in snapshot.Entries.Where(entry => !entry.IsDirectory))
                {
                    var changed = File.GetLastWriteTimeUtc(entry.FullPath);
                    if (changed > now.UtcDateTime || now.UtcDateTime - changed >= quiet) continue;
                    var item = batch.First(value => value.Path == entry.RelativePath);
                    await _queue!.DeferAsync(item, quiet - (now.UtcDateTime - changed) + TimeSpan.FromMilliseconds(1), workStop.Token);
                    _auditInFlight.TryRemove((item.MappingId, item.Path), out _);
                    waiting.Add(item.Path);
                }
                if (waiting.Count > 0)
                {
                    batch = batch.Where(item => !waiting.Contains(item.Path)).ToArray();
                    if (batch.Count == 0) return null;
                    snapshot = SelectPaths(root, batch);
                }
            }
            var selected = batch.ToDictionary(value => value.Path, StringComparer.Ordinal);
            foreach (var item in batch.Where(item => !snapshot.Entries.Any(entry => entry.RelativePath == item.Path)))
            {
                if (!root.Policy.Excludes(item.Path)) await _queue!.RequireAuditAsync(item.MappingId, ct, settled: true);
                await _queue!.AcknowledgeAsync(item, ct);
                _auditInFlight.TryRemove((item.MappingId, item.Path), out _);
            }
            foreach (var item in batch.Where(item => !item.Audit && snapshot.Entries.Any(entry => entry.IsDirectory && entry.RelativePath == item.Path)))
            {
                await _queue!.RequireAuditAsync(item.MappingId, ct, settled: true);
                // A moved-in populated directory can produce only one watcher
                // event. Persist its descendants as urgent work before retiring
                // that event; they must not wait behind the existing audit.
                var childRoot = Path.Combine(root.Mapping.LocalPath, item.Path.Replace('/', Path.DirectorySeparatorChar));
                var prefix = item.Path.TrimEnd('/') + "/";
                var childPolicy = new MappingSyncPolicy("legacy", root.Policy.ExcludedPrefixes
                    .Where(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Select(path => path[prefix.Length..]).ToArray());
                var children = await Task.Run(() => WindowsLocalSnapshot.Read(childRoot, workStop.Token,
                    childPolicy, IncrementalSyncQueue.MaximumPaths), workStop.Token);
                if (!children.CanReconcileRemote) throw new IOException("Changed directory cannot be enumerated completely.");
                // Files and empty leaves prepare all ancestors themselves.
                // Re-enqueuing every nonempty directory would recursively
                // enumerate the same moved subtree once per ancestor.
                var parents = children.Entries.Select(entry => entry.RelativePath.Contains('/') ? entry.RelativePath[..entry.RelativePath.LastIndexOf('/')] : "").ToHashSet(StringComparer.Ordinal);
                foreach (var page in children.Entries.Where(entry => !entry.IsDirectory || !parents.Contains(entry.RelativePath)).Select(entry => prefix + entry.RelativePath)
                    .Where(path => !root.Policy.Excludes(path)).Chunk(500))
                    if (!await _queue!.EnqueueAsync(item.MappingId, item.Generation, page, ct: workStop.Token))
                        throw new IOException("Changed directory exceeds durable queue capacity; full verification remains required.");
            }
            var selection = new WindowsSyncSelection(root.Mapping.MappingId, root.Policy.Hash, snapshot, false,
                async path =>
                {
                    if (selected.TryGetValue(path, out var item))
                    {
                        var confirmed = item.Audit;
                        if (item.Audit) confirmedAudit.Add(item);
                        else confirmed = await _queue!.AcknowledgeAsync(item, workStop.Token);
                        if (confirmed)
                            lock (root.ProgressLock) if (root.AuditFiles.Contains(path)) root.AuditDone.Add(path);
                        _auditInFlight.TryRemove((item.MappingId, item.Path), out _);
                    }
                });
            var active = _roots.Values.Where(value => !value.Stop.IsCancellationRequested).Select(value => value.Mapping).ToArray();
            var scopedDetailed = detailed is null ? null : new SyncProgressCallback<WindowsSyncProgress>(value =>
            {
                if (_guarded || value.Activity=="protected") { detailed.Report(value); return; }
                if (root.Stop.IsCancellationRequested) return;
                var ordered = _roots.Values.Where(item => !item.Stop.IsCancellationRequested).OrderBy(item => item.Mapping.CreatedAt).ThenBy(item => item.Mapping.MappingId, StringComparer.Ordinal).ToArray();
                var work = value.Work;
                if (isAudit || root.InitialWork)
                    lock (root.ProgressLock)
                        work = work with { Stage = work.Stage is SyncProgressStage.Waiting or SyncProgressStage.Failed or SyncProgressStage.Cancelled ? work.Stage : SyncProgressStage.Syncing,
                            TotalItems = root.AuditFiles.Count == 0 ? null : root.AuditFiles.Count, CompletedItems = root.AuditDone.Count,
                            CompletedUnits = root.AuditDone.Count, Revision = root.AuditRevision };
                detailed.Report(value with { MappingId = root.Mapping.MappingId, MappingGeneration = root.AdmissionGeneration,
                    MappingName = Path.GetFileName(Path.TrimEndingDirectorySeparator(root.Mapping.LocalPath)),
                    MappingIndex = Array.IndexOf(ordered, root) + 1, MappingCount = ordered.Length,
                    Activity = root.InitialWork ? "initial" : isAudit ? "audit" : "changes", Work = work,
                    ActivityOnly = isAudit && Volatile.Read(ref _foregroundActive)>0 });
            });
            var result = await service.SyncSelectedAsync(clientId, active, connection, selection, progress, workStop.Token, scopedDetailed);
            if (result.PolicyChanged)
            {
                await ConfigureAsync(clientId, connection, ct);
                return null;
            }
            Interlocked.Add(ref root.Uploaded,result.UploadedFiles);
            await RecordRecoveryAsync(result, ct);
            foreach (var item in batch.Where(item => snapshot.Entries.Any(entry => entry.IsDirectory && entry.RelativePath == item.Path)))
                await _queue!.AcknowledgeAsync(item, ct);
            if (result.DeferredFiles > 0)
                foreach (var item in batch)
                    await _queue!.DeferAsync(item, TimeSpan.FromSeconds(Math.Max(30, root.Mapping.SyncDelaySeconds)), ct);
            if (!result.Guarded && !isAudit && !root.InitialWork) detailed?.Report(RootProgress(root,
                new(result.DeferredFiles>0?SyncProgressStage.Waiting:SyncProgressStage.Completed)) with
                { Activity="changes", Event=WindowsSyncEvent.FolderCompleted, UploadedFiles=result.UploadedFiles, DeferredFiles=result.DeferredFiles });
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && root.Stop.IsCancellationRequested) { return null; }
        catch
        {
            foreach (var item in batch) await _queue!.DeferAsync(item, TimeSpan.FromSeconds(30), CancellationToken.None);
            throw;
        }
        finally
        {
            try
            {
                // Only files already confirmed by the service enter this list.
                // Joining a bounded local transaction is safe after cancellation;
                // exact revisions/generations fence newer observations. A crash
                // before it commits merely replays already verified work.
                if (confirmedAudit.Count > 0) await _queue!.AcknowledgeBatchAsync(confirmedAudit, CancellationToken.None);
            }
            finally
            {
                if (!isAudit) Interlocked.Decrement(ref _foregroundActive);
                foreach (var item in batch) _auditInFlight.TryRemove((item.MappingId, item.Path), out _);
            }
        }
    }

    // Read-only remote traversal occupies the audit lane, not the dispatcher.
    // Mutations obtain both root permits, so an old DELETE can never overlap a
    // newly admitted upload. A newer observation invalidates the cleanup plan.
    private async Task<WindowsSyncResult?> FinishAuditAsync(string clientId, WindowsConnection connection, Root root,
        long epoch, long revision, IProgress<string>? progress, CancellationToken ct, IProgress<WindowsSyncProgress>? detailed)
    {
        using var workStop = CancellationTokenSource.CreateLinkedTokenSource(ct, root.Stop.Token);
        var token = workStop.Token;
        bool Changed() => Volatile.Read(ref root.ObservationRevision) != revision || Volatile.Read(ref root.PendingObservations) > 0
            || _overflow.ContainsKey(root.Mapping.MappingId);
        try
        {
            detailed?.Report(RootProgress(root,new(SyncProgressStage.CheckingRemoteFolders)));
            var entries = new List<WindowsLocalEntry>(); string after = "";
            while (true)
            {
                var page = await _queue!.ReadAuditMembersAsync(root.Mapping.MappingId, epoch, after, token);
                if (page.Count == 0) break;
                foreach (var (path, directory) in page) entries.Add(new(Path.Combine(root.Mapping.LocalPath, path.Replace('/', Path.DirectorySeparatorChar)), path, directory));
                after = page[^1].Path;
            }
            var scoped = detailed is null ? null : new SyncProgressCallback<WindowsSyncProgress>(value =>
            {
                if (root.Stop.IsCancellationRequested) return;
                detailed.Report(RootProgress(root,value.Work with
                    { Stage=value.Work.Stage is SyncProgressStage.Waiting or SyncProgressStage.Failed or SyncProgressStage.Cancelled
                        ?value.Work.Stage:SyncProgressStage.CheckingRemoteFolders,
                      TotalItems=null,CompletedItems=0,CompletedUnits=0,CurrentPath=null }) with
                    { Event=value.Event,Message=value.Message });
            });
            var result = await service.SyncSelectedAsync(clientId, _roots.Values.Select(value => value.Mapping).ToArray(), connection,
                new(root.Mapping.MappingId, root.Policy.Hash, new(entries.ToArray(), []), true, YieldToChanges: Changed,
                    EnterMirrorMutation: cancellation => EnterDataAsync(root, exclusive: true, cancellation)), progress, token, scoped);
            if (result.PolicyChanged)
            {
                await ConfigureAsync(clientId, connection, ct);
                return null;
            }
            await RecordRecoveryAsync(result, token);
            if (result.AuditRestartRequired) { await _queue!.RequireAuditAsync(root.Mapping.MappingId, token);
                detailed?.Report(RootProgress(root,new(SyncProgressStage.Waiting,CurrentPath:"Local tree changed; verification will retry."))); }
            else if (result.YieldedToChanges || Changed()) {
                detailed?.Report(RootProgress(root,new(SyncProgressStage.Waiting,CurrentPath:"New changes take priority; verification will resume."))); }
            else if (result.DeferredFiles != 0)
            {
                await _queue!.DeferAuditAsync(root.Mapping.MappingId, root.Generation, epoch, WindowsSyncService.LegacyMissingFileGrace, token);
                detailed?.Report(RootProgress(root,new(SyncProgressStage.Waiting,CurrentPath:"Deferred work retained; retry scheduled.")) with
                    { Event=WindowsSyncEvent.FolderCompleted, UploadedFiles=Volatile.Read(ref root.Uploaded),DeferredFiles=result.DeferredFiles });
            }
            else if (await _queue!.CompleteAuditAsync(root.Mapping.MappingId, root.Generation, epoch, PeriodicInterval, token))
            {
                detailed?.Report(RootProgress(root,new(SyncProgressStage.Completed)) with
                    { Event=WindowsSyncEvent.FolderCompleted,UploadedFiles=Volatile.Read(ref root.Uploaded),DeferredFiles=0 });
                root.InitialWork = false;
                lock (root.NamesLock) root.Names = entries.ToDictionary(entry => WebDavSyncClient.CanonicalPathKey(entry.RelativePath), entry => entry.RelativePath, StringComparer.Ordinal);
                lock (root.ProgressLock) { root.AuditFiles.Clear(); root.AuditDone.Clear(); root.AuditRevision = 0; }
                root.NativeAuditVerified = true;
                var reader = Volatile.Read(ref root.NativeReader);
                if (reader is not null && ReferenceEquals(root.AuditNativeAttempt, Volatile.Read(ref root.NativeAttempt)))
                    await reader.CompleteVerifiedAuditAsync(epoch,
                        cancel => _queue.IsCompletedAuditAsync(root.Mapping.MappingId, root.Generation, epoch, cancel), token);
                TryRearmNative(root);
            }
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && root.Stop.IsCancellationRequested) { return null; }
        finally { root.Finishing = false; }
    }

    private static async Task<IAsyncDisposable> EnterDataAsync(Root root, bool exclusive, CancellationToken ct)
    {
        var permits = exclusive ? 2 : 1;
        await root.DataAdmission.WaitAsync(ct);
        var acquired = 0;
        try
        {
            for (; acquired < permits; acquired++) await root.Data.WaitAsync(ct);
            return new DataLease(root.Data, permits);
        }
        catch { if (acquired != 0) root.Data.Release(acquired); throw; }
        finally { root.DataAdmission.Release(); }
    }
    private sealed class DataLease(SemaphoreSlim data, int permits) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { data.Release(permits); return ValueTask.CompletedTask; }
    }

    private async Task RecordRecoveryAsync(WindowsSyncResult result, CancellationToken ct)
    {
        foreach (var id in result.RecoveryRequiredMappings)
            if (_roots.TryGetValue(id, out var blocked))
            {
                blocked.RecoveryMessage = string.Join(" ", result.Notices);
                await _queue!.RequireOriginalRecoveryAsync(id, blocked.Generation, ct);
            }
    }

    private async Task ConfigureAsync(string clientId, WindowsConnection connection, CancellationToken ct)
    {
        await _configuration.WaitAsync(ct);
        try
        {
            if (_stop.IsCancellationRequested) return;
            _queue ??= await IncrementalSyncQueue.OpenAsync(Path.Combine(profile.StateDirectory, "incremental-sync", "queue.db"), ct: ct);
            var state = new HyperionStateStore(Path.Combine(profile.StateDirectory, "hyperion.db")); await state.InitializeAsync(ct);
            var mappings = (await state.ListMappingsAsync(ct)).Where(value => value.ClientInstanceId == clientId).ToArray();
            var stats = (await state.ListSyncMappingStatsAsync(clientId, ct)).ToDictionary(value => value.MappingId, StringComparer.Ordinal);
            var confirmed = stats.Keys.ToHashSet(StringComparer.Ordinal);
            var preferences = new WindowsPreferencesStore(profile.StateDirectory).Read();
            Volatile.Write(ref _periodicMinutes, preferences.AutomaticVerification ? preferences.VerificationIntervalMinutes : -1);
            if (preferences.ProtectedSynchronizationEnabled && mappings.Any(mapping => mapping.Enabled && mapping.SyncDelaySeconds > 0))
                throw new InvalidOperationException("Disable folder sync delays before using Protected mode.");
            var desired = new Dictionary<string, (string Fingerprint, bool Enabled)>(StringComparer.Ordinal);
            var policies = new Dictionary<string, MappingSyncPolicy>(StringComparer.Ordinal);
            foreach (var mapping in mappings)
            {
                var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mapping.LocalPath));
                var statePath = Path.GetFullPath(profile.StateDirectory);
                if (source.Equals(statePath, StringComparison.OrdinalIgnoreCase) || statePath.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Synchronization state must remain outside a watched source tree.");
                var paths = await service.ReadExcludedFoldersAsync(mapping, ct);
                var policy = new MappingSyncPolicy("legacy", paths); policies.Add(mapping.MappingId, policy);
                // Credential rotation changes the remote scope even when its
                // human-facing folder and Kernel URL remain the same. Only the
                // digest is persisted; tokens never enter the queue database.
                var fingerprint = Convert.ToHexStringLower(SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                {
                    clientId, source = Path.GetFullPath(mapping.LocalPath), origin = connection.KernelOrigin.AbsoluteUri,
                    connection.RemoteFolder, connection.KernelCredentialKind, connection.KernelToken, connection.SaturnToken, policy.Hash
                })));
                // Preserve existing queue identities for the default policy. An opt-out
                // still fences work admitted by the previous cleanup policy.
                if (!mapping.ExactMirrorEnabled) fingerprint += ":preserve-server-files";
                desired.Add(mapping.MappingId, (fingerprint, mapping.Enabled));
            }
            await _queue.ConfigureAsync(desired, ct,
                mappings.ToDictionary(mapping => mapping.MappingId, mapping => mapping.SyncDelaySeconds, StringComparer.Ordinal));
            var queueRoots = await _queue.RootsAsync(ct);
            foreach (var root in queueRoots.Where(root => root.Enabled))
                if (stats.TryGetValue(root.MappingId, out var prior))
                    await _queue.SetPeriodicAuditDueAsync(root.MappingId, root.Generation,
                        PeriodicInterval is { } interval ? (prior.LastSuccessfulSyncAt + interval).ToUnixTimeMilliseconds() : long.MaxValue, ct);
            foreach (var old in _roots.ToArray())
            {
                var current = queueRoots.SingleOrDefault(value => value.MappingId == old.Key);
                if (current is { Enabled: true } && current.Generation == old.Value.Generation) continue;
                if (_roots.TryRemove(old.Key, out var removed)) await StopRootAsync(removed);
            }
            foreach (var mapping in mappings.Where(value => value.Enabled))
            {
                if (_roots.ContainsKey(mapping.MappingId)) continue;
                var root = new Root(mapping, queueRoots.Single(value => value.MappingId == mapping.MappingId).Generation, policies[mapping.MappingId]);
                root.InitialWork = !confirmed.Contains(mapping.MappingId);
                // Namespace continuity is not a byte seal. An open writer can
                // coalesce USN reasons while this process is down. Reuse its
                // retained change cursor, but require a byte audit after every
                // dispatcher restart/resume before reporting clean.
                await _queue.RequireAuditAsync(mapping.MappingId, ct);
                root.AdmissionGeneration = service.MappingGeneration(mapping.MappingId);
                foreach (var record in await state.ListSyncFilesAsync(mapping.MappingId, ct))
                    if (record.State != "removed") root.Names.TryAdd(WebDavSyncClient.CanonicalPathKey(record.RelativePath), record.RelativePath);
                _roots[mapping.MappingId] = root;
                StartWatcher(root);
                root.Native = Task.Run(() => NativeAsync(root));
            }
            _pump ??= Task.Run(PumpAsync);
        }
        finally { _configuration.Release(); }
    }

    private void Hint(Root root, string? name)
    {
        if (root.Stop.IsCancellationRequested) return;
        var path = (name ?? "").Replace('\\', '/');
        if (root.Policy.Excludes(path)) return;
        Interlocked.Increment(ref root.ObservationRevision);
        Interlocked.Increment(ref root.PendingObservations);
        if (!_events.Writer.TryWrite((root.Mapping.MappingId, root.Generation, path)))
        { _overflow[root.Mapping.MappingId] = 1; Interlocked.Decrement(ref root.PendingObservations); }
    }
    private void StartWatcher(Root root)
    {
        if (!Directory.Exists(root.Mapping.LocalPath)) { _overflow[root.Mapping.MappingId] = 1; return; }
        var watcher = new FileSystemWatcher(root.Mapping.LocalPath) { IncludeSubdirectories = true, InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
        watcher.Changed += (_, change) => Hint(root, change.Name);
        watcher.Created += (_, change) => Hint(root, change.Name);
        watcher.Deleted += (_, change) => Hint(root, change.Name);
        watcher.Renamed += (_, change) => { Hint(root, change.OldName); Hint(root, change.Name); };
        watcher.Error += (_, _) => _overflow[root.Mapping.MappingId] = 1;
        root.Watcher = watcher; watcher.EnableRaisingEvents = true;
    }
    private async Task PumpAsync()
    {
        long announced = long.MinValue; long checkedAt = 0;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var changed = false;
                var paths = new Dictionary<(string, long), HashSet<string>>();
                var observations = new Dictionary<(string, long), int>();
                for (var index = 0; index < 256 && _events.Reader.TryRead(out var item); index++)
                {
                    if (!paths.TryGetValue((item.Id, item.Generation), out var set)) paths.Add((item.Id, item.Generation), set = new(StringComparer.Ordinal));
                    set.Add(item.Path);
                    observations[(item.Id, item.Generation)] = observations.GetValueOrDefault((item.Id, item.Generation)) + 1;
                }
                foreach (var (key, set) in paths)
                {
                    var saved = await _queue!.EnqueueAsync(key.Item1, key.Item2, set.ToArray(), ct: _stop.Token);
                    if (!saved) changed = true;
                    if (_roots.TryGetValue(key.Item1, out var root) && root.Generation == key.Item2)
                    {
                        Interlocked.Add(ref root.PendingObservations, -observations[key]);
                        if (root.Mapping.SyncDelaySeconds == 0) changed = true;
                        lock (root.ProgressLock) foreach (var path in set) root.AuditDone.Remove(path);
                    }
                }
                foreach (var id in _overflow.Keys)
                    if (_overflow.TryRemove(id, out _))
                    {
                        await _queue!.RequireAuditAsync(id, _stop.Token);
                        if (_roots.TryGetValue(id, out var root) && root.Mapping.SyncDelaySeconds == 0) changed = true;
                    }
                if (changed) { Interlocked.Increment(ref _urgent); service.NotifyIncrementalWork(); }
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (now - checkedAt >= 1000)
                {
                    checkedAt = now;
                    var next = await _queue!.NextDueAsync(_stop.Token);
                    if (next is { } due && due <= now && due != announced) { announced = due; service.NotifyIncrementalWork(); }
                    if (next is null || next > now) announced = long.MinValue;
                    if (_roots.Values.Any(root => root.Mapping.SyncDelaySeconds > 0))
                    {
                        foreach (var state in await _queue.RootsAsync(_stop.Token))
                            if (state.Enabled && _roots.TryGetValue(state.MappingId, out var root) && root.Mapping.SyncDelaySeconds > 0)
                                service.PublishDelay(state.MappingId, await WaitingAsync(state, _stop.Token));
                    }
                }
                await Task.Delay(100, _stop.Token);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }
    private async Task NativeAsync(Root root)
    {
        try
        {
            Volatile.Write(ref root.NativeAttempt, new object());
            root.Tracking.Reset();
            var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(root.Mapping.MappingId)));
            await _anchorSlots.WaitAsync(root.Stop.Token);
            WindowsIncrementalChangeJournal journal;
            try { journal = await WindowsIncrementalChangeJournal.OpenAsync(Path.Combine(profile.StateDirectory, "incremental-sync", key, "native.db"),
                profile.ProfileId, root.Mapping, root.Stop.Token, async (resumed, ct) =>
                {
                    // Begin byte audit only after the real native subscription
                    // boundary. Its index can build concurrently. A retained
                    // namespace cursor never removes the restart byte audit.
                    if (!resumed)
                    {
                        root.NativeAuditVerified = false;
                        await _queue!.RequireAuditAsync(root.Mapping.MappingId, ct);
                        // Initial setup already has a running owner waiting on
                        // SubscriptionReady. A delayed recovery must wake an
                        // owner whose fallback sync may have finished.
                        if (root.NativeUncertainties > 0) service.NotifyIncrementalWork();
                    }
                    root.SubscriptionReady.TrySetResult();
                }); }
            finally { _anchorSlots.Release(); }
            await using var journalLease = journal;
            Volatile.Write(ref root.NativeReader, journal);
            while (!root.Stop.IsCancellationRequested)
            {
                var status = await journal.TransferStatusAsync(async (paths, ct) =>
                {
                    var relevant = paths.Any(path => !root.Policy.Excludes(path));
                    if (relevant) { Interlocked.Increment(ref root.PendingObservations); Interlocked.Increment(ref root.ObservationRevision); }
                    try
                    {
                    var saved = await _queue!.EnqueueAsync(root.Mapping.MappingId, root.Generation, paths.Where(path => !root.Policy.Excludes(path)).ToArray(), ct: ct);
                    if (saved) lock (root.ProgressLock) foreach (var path in paths) root.AuditDone.Remove(path);
                    if (saved && relevant && root.Mapping.SyncDelaySeconds == 0)
                    {
                        Interlocked.Increment(ref _urgent);
                        service.NotifyIncrementalWork();
                    }
                    return saved;
                    }
                    finally { if (relevant) Interlocked.Decrement(ref root.PendingObservations); }
                }, root.Stop.Token);
                if(journal.Diagnostic is { } diagnostic)
                {
                    var report=root.Tracking.Update(root.Mapping.MappingId,MappingLabel(root),diagnostic);
                    root.TrackingNotice=report.Notice.Footer;
                    if(report.Publish)service.PublishNativeTracking(report.Notice);
                }
                if (status is ReadOnlyNativeStatus.Verifying or ReadOnlyNativeStatus.Advancing)
                {
                    root.NativeHealthySince = 0;
                    root.NativeReady.TrySetResult();
                    await Task.Delay(status == ReadOnlyNativeStatus.Advancing ? TimeSpan.FromMilliseconds(25) : TimeSpan.FromSeconds(2), root.Stop.Token);
                    continue;
                }
                if (status == ReadOnlyNativeStatus.RequiresAudit)
                {
                    root.NativeHealthySince = 0;
                    root.NativeUncertainties = Math.Min(3, root.NativeUncertainties + 1);
                    root.RearmNative = true;
                    root.NativeAuditVerified = false;
                    await _queue!.RequireAuditAsync(root.Mapping.MappingId, root.Stop.Token); service.NotifyIncrementalWork(); return;
                }
                root.TrackingNotice = null;
                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                if (root.NativeHealthySince == 0) root.NativeHealthySince = now;
                else if (System.Diagnostics.Stopwatch.GetElapsedTime(root.NativeHealthySince, now) >= TimeSpan.FromSeconds(30)) root.NativeUncertainties = 0;
                root.NativeReady.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(2), root.Stop.Token);
            }
        }
        catch (OperationCanceledException) when (root.Stop.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            // Optional native acceleration fails conservatively. Watcher paths
            // stay live; a complete audit is mandatory before reporting clean.
            if (!root.Stop.IsCancellationRequested)
            {
                var failure=NativeTrackingFailure.Describe(error,Volatile.Read(ref root.NativeReader)?.OperationPhase??"OpenNativeReader");
                root.NativeHealthySince=0;
                root.RearmNative=failure.RetryAfterAudit;
                // An audit from BEFORE this failure cannot authorize recovery.
                root.NativeAuditVerified=false;
                if(root.RearmNative)root.NativeUncertainties=Math.Min(3,root.NativeUncertainties+1);
                var notice=failure.Notice(root.Mapping.MappingId,MappingLabel(root));
                root.TrackingNotice=notice.Footer;service.PublishNativeTracking(notice);
                await _queue!.RequireAuditAsync(root.Mapping.MappingId, root.Stop.Token); service.NotifyIncrementalWork();
            }
        }
        finally { Volatile.Write(ref root.NativeReader, null); root.SubscriptionReady.TrySetResult(); root.NativeReady.TrySetResult(); }
    }
    private void TryRearmNative(Root root)
    {
        if (!root.RearmNative || !root.NativeAuditVerified || root.Stop.IsCancellationRequested || root.Native is not { IsCompleted: true }) return;
        root.RearmNative = false;
        // A completed full audit gates each retry. After two short retries,
        // repeated failures enter a bounded-rate cooldown, not a permanent
        // fallback. A healthy30s interval resets that failure streak.
        var delay = NativeRetryDelay(root.NativeUncertainties);
        var waiting=MappingLabel(root)+": native tracking recovery scheduled after completed full verification; retry in "+delay.TotalSeconds+"s. Folder events remain enabled.";
        root.TrackingNotice=waiting;
        service.PublishNativeTracking(new(root.Mapping.MappingId,MappingLabel(root),waiting,waiting,false,true));
        root.Native = Task.Run(async () =>
        {
            try
            {
                // Optional tracking cooldown must not keep a completed sync
                // session busy. Reset readiness only when the attempt starts.
                await Task.Delay(delay, root.Stop.Token);
                root.SubscriptionReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
                root.NativeReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var restarting=MappingLabel(root)+": restarting native tracking after completed full verification. Pending work retained.";
                root.TrackingNotice=restarting;
                service.PublishNativeTracking(new(root.Mapping.MappingId,MappingLabel(root),restarting,restarting,false,true));
                await NativeAsync(root);
            }
            catch (OperationCanceledException) when (root.Stop.IsCancellationRequested) { }
            finally { root.SubscriptionReady.TrySetResult(); root.NativeReady.TrySetResult(); }
        });
    }
    internal static TimeSpan NativeRetryDelay(int failures)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(failures, 1);
        return failures < 3 ? TimeSpan.FromSeconds(1 << failures) : TimeSpan.FromMinutes(5);
    }
    private static string MappingLabel(Root root) => Path.GetFileName(Path.TrimEndingDirectorySeparator(root.Mapping.LocalPath));
    private WindowsSyncProgress RootProgress(Root root,SyncWorkProgressSnapshot work)
    {
        var ordered=_roots.Values.Where(item=>!item.Stop.IsCancellationRequested).OrderBy(item=>item.Mapping.CreatedAt)
            .ThenBy(item=>item.Mapping.MappingId,StringComparer.Ordinal).ToArray();
        return new(Path.GetFileName(Path.TrimEndingDirectorySeparator(root.Mapping.LocalPath)),Array.IndexOf(ordered,root)+1,ordered.Length,work)
        { MappingId=root.Mapping.MappingId,MappingGeneration=root.AdmissionGeneration,Activity=root.InitialWork?"initial":"audit",
            ActivityOnly=Volatile.Read(ref _foregroundActive)>0 };
    }

    private async Task BuildAuditAsync(Root root, IProgress<WindowsSyncProgress>? detailed, bool forceAudit)
    {
        var admitted = false;
        try
        {
            var ct = root.Stop.Token;
            await root.SubscriptionReady.Task.WaitAsync(ct);
            await _buildSlots.WaitAsync(ct); admitted = true;
            root.AuditNativeAttempt = Volatile.Read(ref root.NativeAttempt);
            var epoch = await _queue!.BeginAuditAsync(root.Mapping.MappingId, root.Generation, ct);
            Interlocked.Exchange(ref root.Uploaded,0);
            detailed?.Report(RootProgress(root,new(SyncProgressStage.Scanning,Revision:epoch)) with { Event=WindowsSyncEvent.FolderStarted });
            long namesAtStart;
            lock (root.NamesLock) namesAtStart = root.NameSequence;
            var snapshot = await Task.Run(() => WindowsLocalSnapshot.Read(root.Mapping.LocalPath, ct, root.Policy, IncrementalSyncQueue.MaximumPaths), ct);
            if (!snapshot.CanReconcileRemote) throw new IOException("Source namespace was incomplete; audit cannot authorize cleanup.");
            if (snapshot.Entries.Length > IncrementalSyncQueue.MaximumPaths) throw new IOException("Audit exceeds bounded incremental inventory capacity.");
            WindowsSyncService.EnsureCanonicalPathsAreUnique(snapshot.Entries);
            string[] urgentAliases;
            lock (root.NamesLock)
            {
                var current = snapshot.Entries.ToDictionary(entry => WebDavSyncClient.CanonicalPathKey(entry.RelativePath), entry => entry.RelativePath, StringComparer.Ordinal);
                // Keep names admitted while enumeration was in flight. Dropping
                // this overlay could hide a newly created canonical collision.
                foreach (var (key, sequence) in root.NameTouches)
                    if (sequence > namesAtStart && root.Names.TryGetValue(key, out var path)) RegisterName(current, path);
                urgentAliases = root.AliasKeys.Keys.Where(current.ContainsKey).Select(key => current[key]).ToArray();
                foreach (var (key, sequence) in root.AliasKeys.ToArray())
                    if (current.ContainsKey(key) || sequence <= namesAtStart) root.AliasKeys.Remove(key);
                root.Names = current;
                foreach (var key in root.NameTouches.Keys.Where(key => !current.ContainsKey(key)).ToArray()) root.NameTouches.Remove(key);
            }
            if (urgentAliases.Length != 0 && !await _queue.EnqueueAsync(root.Mapping.MappingId, root.Generation, urgentAliases, ct: ct))
                throw new IOException("Renamed paths exceed durable queue capacity; full verification remains required.");
            lock (root.ProgressLock)
            {
                root.AuditFiles.Clear(); root.AuditDone.Clear(); root.AuditRevision = epoch;
                foreach (var entry in snapshot.Entries.Where(entry => !entry.IsDirectory)) root.AuditFiles.Add(entry.RelativePath);
            }
            var firstPage = true;
            foreach (var batch in snapshot.Entries.Chunk(500))
            {
                if (!await _queue.SaveAuditMembersAsync(root.Mapping.MappingId, root.Generation, epoch, batch.Select(entry => (entry.RelativePath, entry.IsDirectory)).ToArray(), ct)) return;
                var foregroundBootstrap = firstPage && root.InitialWork && _auditInFlight.Count > 0 && root.Mapping.SyncDelaySeconds == 0;
                firstPage = false;
                if (!await _queue.EnqueueAsync(root.Mapping.MappingId, root.Generation, batch.Select(entry => entry.RelativePath).ToArray(), audit: !foregroundBootstrap, ct: ct, forceAudit: forceAudit))
                    throw new IOException("Durable change queue capacity reached; audit obligation retained.");
            }
            await _queue.FinishAuditBuildAsync(root.Mapping.MappingId, root.Generation, epoch, ct);
        }
        catch (OperationCanceledException) when (root.Stop.IsCancellationRequested) { }
        catch (Exception error) { root.BuildError = error; }
        finally { if (admitted) _buildSlots.Release(); }
    }

    private static WindowsLocalSnapshot SelectPaths(Root root, IReadOnlyList<IncrementalPathWork> batch)
    {
        var entries = new Dictionary<string, WindowsLocalEntry>(StringComparer.Ordinal);
        foreach (var item in batch)
        {
            if (root.Policy.Excludes(item.Path)) continue;
            var full = Path.GetFullPath(Path.Combine(root.Mapping.LocalPath, item.Path.Replace('/', Path.DirectorySeparatorChar)));
            var relative = Path.GetRelativePath(root.Mapping.LocalPath, full).Replace('\\', '/');
            if (relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathFullyQualified(relative)) throw new InvalidDataException("Queued path escaped its mapping.");
            if (!File.Exists(full) && !Directory.Exists(full)) continue;
            if (File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint)) continue;
            if (relative != ".") entries.TryAdd(relative, new(full, relative, Directory.Exists(full)));
            if (relative != ".") lock (root.NamesLock) BindPath(root, relative);
            while (relative.Contains('/'))
            {
                relative = relative[..relative.LastIndexOf('/')];
                entries.TryAdd(relative, new(Path.Combine(root.Mapping.LocalPath, relative.Replace('/', Path.DirectorySeparatorChar)), relative, true));
            }
        }
        return new(entries.Values.ToArray(), []);
    }

    private static void BindPath(Root root, string relative)
    {
        RegisterName(root.Names, relative);
        root.NameTouches[WebDavSyncClient.CanonicalPathKey(relative)] = ++root.NameSequence;
    }

    private static void RegisterName(Dictionary<string, string> names, string relative)
    {
        var canonical = WebDavSyncClient.CanonicalPathKey(relative);
        if (names.TryGetValue(canonical, out var prior) && prior != relative)
            throw new InvalidDataException($"Local paths '{prior}' and '{relative}' collide in the Saturn namespace; explicit reconciliation is required.");
        if (!names.ContainsKey(canonical) && names.Count >= IncrementalSyncQueue.MaximumPaths * 2)
            throw new IOException("Incremental name registry capacity reached; reconcile before admitting another source path.");
        names[canonical] = relative;
    }

    internal async Task StopMappingAsync(string id)
    {
        await _configuration.WaitAsync();
        try
        {
            if (_roots.TryRemove(id, out var root)) await StopRootAsync(root);
            if (_queue is not null)
            {
                // ConfigureAsync on the next run restores canonical fingerprints.
                // Immediately tombstone only this root without rebinding neighbors.
                await _queue.DisableAsync(id);
            }
        }
        finally { _configuration.Release(); }
    }
    internal Task RefreshAsync(CancellationToken ct)
        => _configurationContext is { } current ? ConfigureAsync(current.Client, current.Connection, ct) : Task.CompletedTask;
    internal void UseGuarded() => _guarded = true;
    private async Task StopRootAsync(Root root)
    {
        await root.Stop.CancelAsync(); root.Watcher?.Dispose();
        if (root.Native is not null) await root.Native;
        if (root.Build is not null) await root.Build;
        service.PublishNativeTracking(new(root.Mapping.MappingId,MappingLabel(root),null,"Native change tracking stopped for this folder.",false));
    }
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        // Join any policy refresh before closing readers and checkpointing.
        await _configuration.WaitAsync();
        try
        {
            foreach (var root in _roots.Values) await StopRootAsync(root);
        }
        finally { _configuration.Release(); }
        if (_pump is not null) await _pump;
        await _run.WaitAsync();
        try { if (_queue is not null) await _queue.DisposeAsync(); }
        finally { _run.Release(); }
    }
}
