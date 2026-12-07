using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class WindowsEnrollmentTests
{
    [Fact, Trait("Lane", "Live")]
    public async Task Incremental100kClientAuditsOnceThenLeavesCleanTreeUnread()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = Environment.GetEnvironmentVariable("INCREMENTAL_CLIENT100K_SOURCE");
        var audit = Environment.GetEnvironmentVariable("INCREMENTAL_CLIENT100K_AUDIT");
        if (!OperatingSystem.IsWindows() || source is null || audit is null) { Assert.Skip("Explicit owned native100k source and private profile directory required"); return; }
        source = Path.GetFullPath(source); audit = Path.GetFullPath(audit);
        var sourceResult = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(source)!, "result.json"), ct));
        Assert.Equal(source, sourceResult.RootElement.GetProperty("source").GetString());
        Assert.Equal(100000, sourceResult.RootElement.GetProperty("files").GetInt32());
        var directory = Path.Combine(audit, "client100k-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        var identity = await new ClientIdentityStore(directory).GetOrCreateAsync(ct);
        var mapping = new SyncMapping("source100k", identity, source, true, DateTimeOffset.UtcNow);
        var state = new HyperionStateStore(Path.Combine(directory, "hyperion.db")); await state.InitializeAsync(ct); await state.AddMappingAsync(mapping, ct);
        var remote = new ConcurrentDictionary<string, CorpusItem>(StringComparer.Ordinal);
        var known = new List<(string Path, string Hash, DateTime Modified)>(100000);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, file).Replace('\\', '/');
            var bytes = await File.ReadAllBytesAsync(file, ct); Assert.Equal(4, bytes.Length);
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            known.Add((relative, hash, File.GetLastWriteTimeUtc(file)));
            remote["source/" + relative] = new(false, bytes, hash);
        }
        Assert.Equal(100000, known.Count);
        remote["source"] = new(true, [], null);
        foreach (var directoryPath in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            remote["source/" + Path.GetRelativePath(source, directoryPath).Replace('\\', '/')] = new(true, [], null);
        // Real SQLite profile seeded as a previously confirmed mirror. The
        // server observation fixture independently owns its 100k digests.
        await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(directory, "hyperion.db"), Pooling = false }.ToString()))
        {
            await db.OpenAsync(ct); using var tx = db.BeginTransaction(); using var insert = db.CreateCommand(); insert.Transaction = tx;
            insert.CommandText = "INSERT INTO sync_files(mapping_id,relative_path,local_size,local_mtime_utc,sha256,remote_etag,state,updated_at,error) VALUES($id,$path,4,$modified,$hash,$etag,'synced',$at,NULL)";
            insert.Parameters.AddWithValue("$id", mapping.MappingId); var pathParameter = insert.Parameters.Add("$path", SqliteType.Text);
            var modifiedParameter = insert.Parameters.Add("$modified", SqliteType.Text); var hashParameter = insert.Parameters.Add("$hash", SqliteType.Text);
            var etagParameter = insert.Parameters.Add("$etag", SqliteType.Text); insert.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            foreach (var entry in known)
            {
                pathParameter.Value = entry.Path; modifiedParameter.Value = new DateTimeOffset(entry.Modified).ToString("O");
                hashParameter.Value = entry.Hash; etagParameter.Value = $"\"sha256-{entry.Hash}\""; await insert.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        await state.UpsertSyncMappingStatsAsync(new(mapping.MappingId, 400000, 100000, DateTimeOffset.UtcNow), ct);
        var connection = new WindowsConnection(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
        new WindowsConnectionStore(directory).Write(connection);
        var connectionBefore = SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(directory, "connection.json"), ct));
        using var backend = new CorpusMetadataHandler(new Handler("Assigned"), remote);
        using var http = new HttpClient(backend);
        await using var service = new WindowsSyncService(new("client100k", directory, false), http);
        var timer = Stopwatch.StartNew();
        var result = await service.SyncIncrementalAsync(identity, [mapping], connection, ct: ct);
        var auditMilliseconds = timer.ElapsedMilliseconds;
        Assert.Equal(0, result.UploadedFiles); Assert.Equal(0, result.DeferredFiles);
        var totals = Assert.Single(result.Mirrors); Assert.Equal(100000, totals.MirroredFiles); Assert.Equal(400000, totals.MirroredBytes);
        Assert.Equal(100000, service.LegacyContentReads.Files);
        Assert.Equal(400000, service.LegacyContentReads.Bytes);
        Assert.Equal(100000, backend.Observed.Count);
        Assert.Equal(0, backend.Heads); Assert.Equal(0, backend.Puts);
        Assert.InRange(backend.Batches, 200, 5000);
        var beforeReads = service.LegacyContentReads; var beforeRequests = backend.Requests;
        var clean = await service.SyncIncrementalAsync(identity, [mapping], connection, ct: ct);
        Assert.Equal(0, clean.UploadedFiles); Assert.Equal(0, clean.DeferredFiles);
        Assert.Equal(beforeReads, service.LegacyContentReads); Assert.Equal(beforeRequests, backend.Requests);
        var initialBatches = backend.Batches;
        backend.HoldNextFileBatch = true;
        var forced = service.SyncIncrementalAsync(identity, [mapping], connection, ct: ct, forceAudit: true);
        long changeLatency, folderLatency;
        try
        {
            await backend.Held.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            var changed = known.First(entry => !backend.HeldPaths.ContainsKey("source/" + entry.Path));
            var target = "source/" + changed.Path;
            var changedFile = Path.Combine(source, changed.Path.Replace('/', Path.DirectorySeparatorChar));
            var nextText = changed.Hash == Convert.ToHexStringLower(SHA256.HashData("late"u8)) ? "next" : "late";
            var changedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(nextText)));
            var publication = backend.Publication(target);
            var changeTimer = Stopwatch.StartNew();
            await File.WriteAllTextAsync(changedFile, nextText, ct); File.SetLastWriteTimeUtc(changedFile, changed.Modified);
            await publication.WaitAsync(TimeSpan.FromSeconds(10), ct);
            while ((await state.GetSyncFileAsync(mapping.MappingId, changed.Path, ct))?.Sha256 != changedHash)
            {
                if (forced.IsCompleted) await forced;
                if (changeTimer.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("Published change was not confirmed in the client profile.");
                await Task.Delay(25, ct);
            }
            changeLatency = changeTimer.ElapsedMilliseconds;
            Assert.False(forced.IsCompleted);
            Assert.Equal(changedHash, remote[target].Hash);
            var neighborPath = Path.Combine(Path.GetDirectoryName(source)!, "neighbor-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(neighborPath); await File.WriteAllTextAsync(Path.Combine(neighborPath, "note.md"), "hello", ct);
            var neighbor = new SyncMapping("neighbor-" + Guid.NewGuid().ToString("N"), identity, neighborPath, true, DateTimeOffset.UtcNow);
            await state.AddMappingAsync(neighbor, ct);
            var neighborPublication = backend.Publication(Path.GetFileName(neighborPath) + "/note.md");
            var folderTimer = Stopwatch.StartNew();
            await service.NotifyMappingsChangedAsync(ct);
            await neighborPublication.WaitAsync(TimeSpan.FromSeconds(10), ct);
            folderLatency = folderTimer.ElapsedMilliseconds;
            Assert.False(forced.IsCompleted);
            await service.SetMappingEnabledAsync(mapping.MappingId, identity, false, ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.True(backend.AuditCancelled);
            var settled = await forced.WaitAsync(TimeSpan.FromSeconds(15), ct);
            Assert.Equal(0, settled.DeferredFiles);
            Assert.False((await state.ListMappingsAsync(ct)).Single(value => value.MappingId == mapping.MappingId).Enabled);
            Assert.True((await state.ListMappingsAsync(ct)).Single(value => value.MappingId == neighbor.MappingId).Enabled);
            Assert.Contains(settled.Mirrors, value => value.MappingId == neighbor.MappingId && value.MirroredFiles == 1 && value.MirroredBytes == 5);
            Assert.Equal(100000, Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Count());
            Assert.Equal(0, backend.Deletes);
        }
        finally { backend.Release.TrySetResult(); await forced; }
        Assert.Equal(connectionBefore, SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(directory, "connection.json"), ct)));
        Assert.Equal(identity, await new ClientIdentityStore(directory).GetOrCreateAsync(ct));
        await File.WriteAllTextAsync(Path.Combine(directory, "result.json"), JsonSerializer.Serialize(new
        {
            source, profile = directory, files = 100000, auditMilliseconds, hashes = beforeReads.Files, hashedBytes = beforeReads.Bytes,
            metadataBatches = initialBatches, initialPerFileHeads = 0, initialPuts = 0, cleanContentReads = 0, cleanRequests = 0,
            changedFileLatencyMilliseconds = changeLatency, addedFolderLatencyMilliseconds = folderLatency,
            backgroundHttpStayedBlockedDuringBoth = true, stoppedAuditJoined = backend.AuditCancelled,
            totalPuts = backend.Puts, deletes = backend.Deletes,
            peakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64,
            scope = "actual NTFS + USN + SQLite client scheduler; injected read metadata observation fixture, not socket/server acceptance",
            observedAt = DateTimeOffset.UtcNow
        }), ct);
    }

    private sealed record CorpusItem(bool Directory, byte[] Bytes, string? Hash);
    private sealed class CorpusMetadataHandler(HttpMessageHandler fallback, ConcurrentDictionary<string, CorpusItem> corpus) : DelegatingHandler(fallback)
    {
        internal readonly ConcurrentDictionary<string, byte> Observed = new(StringComparer.Ordinal);
        internal int Requests, Batches, Heads, Puts, Deletes;
        internal volatile bool HoldNextFileBatch;
        internal readonly ConcurrentDictionary<string, byte> HeldPaths = new(StringComparer.Ordinal);
        internal readonly TaskCompletionSource Held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool AuditCancelled;
        private int _held;
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _publications = new(StringComparer.Ordinal);
        internal Task Publication(string path) => _publications.GetOrAdd(path, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var route = request.RequestUri!.AbsolutePath;
            if (route == $"/api/v1/sync/roots/{MetadataBatchHandler.Root}/capabilities")
                return Json(request, new { protocol = "saturn-sync-metadata/1", rootId = MetadataBatchHandler.Root, nameCodec = "legacy", features = new { batchResolve = true },
                    limits = new { metadataItems = 500, metadataUncompressedBytes = "4194304", concurrentMetadataBatchesPerProcess = 4 } });
            if (route.EndsWith("/metadata/resolve", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Batches);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
                var paths = body.RootElement.GetProperty("paths").EnumerateArray().Select(value => value.GetString()!).ToArray();
                if (HoldNextFileBatch && paths.Any(path => corpus.TryGetValue(path, out var value) && !value.Directory)
                    && Interlocked.CompareExchange(ref _held, 1, 0) == 0)
                {
                    foreach (var path in paths) HeldPaths.TryAdd(path, 1);
                    Held.TrySetResult();
                    try { await Release.Task.WaitAsync(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { AuditCancelled = true; throw; }
                }
                var results = new List<object>();
                foreach (var path in paths)
                {
                    if (!corpus.TryGetValue(path, out var item)) { results.Add(new { path, status = "not_found" }); continue; }
                    if (!item.Directory) Observed.TryAdd(path, 1);
                    var parent = path.Contains('/') ? Node(path[..path.LastIndexOf('/')]) : MetadataBatchHandler.Root;
                    results.Add(new { path, status = "found", metadata = new { nodeId = Node(path), parentId = parent, name = path.Split('/')[^1],
                        type = item.Directory ? "folder" : "file", sizeBytes = item.Bytes.LongLength.ToString(), sha256 = item.Hash,
                        legacyETag = item.Hash is null ? "\"folder\"" : $"\"sha256-{item.Hash}\"" } });
                }
                return Json(request, new { rootId = MetadataBatchHandler.Root, results });
            }
            if (route.StartsWith("/webdav/", StringComparison.Ordinal))
            {
                const string prefix = "/webdav/sync/Assigned/";
                Assert.StartsWith(prefix, route);
                var path = Uri.UnescapeDataString(route[prefix.Length..]).TrimEnd('/');
                if (request.Method == HttpMethod.Head)
                {
                    Interlocked.Increment(ref Heads);
                    var response = new HttpResponseMessage(corpus.TryGetValue(path, out var file) ? HttpStatusCode.OK : HttpStatusCode.NotFound);
                    if (file?.Hash is { } hash) response.Headers.ETag = new($"\"sha256-{hash}\"");
                    return response;
                }
                if (request.Method.Method == "MKCOL") { corpus.TryAdd(path, new(true, [], null)); return new(HttpStatusCode.Created); }
                if (request.Method == HttpMethod.Put)
                {
                    var bytes = await request.Content!.ReadAsByteArrayAsync(ct); var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                    if (corpus.TryGetValue(path, out var prior)) Assert.Equal($"\"sha256-{prior.Hash}\"", request.Headers.IfMatch.Single().Tag);
                    else Assert.Equal("*", request.Headers.IfNoneMatch.Single().Tag);
                    corpus[path] = new(false, bytes, hash); Interlocked.Increment(ref Puts);
                    var response = new HttpResponseMessage(HttpStatusCode.Created); response.Headers.ETag = new($"\"sha256-{hash}\"");
                    _publications.GetOrAdd(path, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                    return response;
                }
                if (request.Method == HttpMethod.Delete) { Interlocked.Increment(ref Deletes); throw new InvalidOperationException("Unexpected fixture deletion"); }
            }
            return await base.SendAsync(request, ct);
        }
        private static string Node(string path) => new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(path)).AsSpan(0, 16)).ToString("D");
        private static HttpResponseMessage Json(HttpRequestMessage request, object body) => new(HttpStatusCode.OK) { RequestMessage = request, Content = JsonContent.Create(body) };
    }
}
