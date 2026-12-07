using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class WindowsEnrollmentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FreshEditDuringReadonlyRemoteCleanupDoesNotWaitForWholeCleanup(bool newLeaf)
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "neptune-cleanup-change-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(directory, "source"); Directory.CreateDirectory(source);
        var file = Path.Combine(source, "urgent.md"); await File.WriteAllTextAsync(file, "old!", ct);
        var digest = Convert.ToHexStringLower(SHA256.HashData("old!"u8));
        var remote = new ConcurrentDictionary<string, CorpusItem>(StringComparer.Ordinal);
        remote["source"] = new(true, [], null); remote["source/urgent.md"] = new(false, "old!"u8.ToArray(), digest);
        var state = new HyperionStateStore(Path.Combine(directory, "hyperion.db")); await state.InitializeAsync(ct);
        var mapping = new SyncMapping("source", "client", source, true, DateTimeOffset.UtcNow); await state.AddMappingAsync(mapping, ct);
        await state.UpsertSyncFileAsync(new(mapping.MappingId, "urgent.md", 4, new(File.GetLastWriteTimeUtc(file)), digest,
            $"\"sha256-{digest}\"", "synced", DateTimeOffset.UtcNow, null), ct);
        using var corpus = new CorpusMetadataHandler(new Handler("Assigned"), remote);
        using var barrier = new CleanupReadBarrier(corpus); using var http = new HttpClient(barrier);
        await using var service = new WindowsSyncService(new("cleanupfixture", directory, false), http);
        var sync = service.SyncIncrementalAsync("client", [mapping], new(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned"), ct: ct);
        try
        {
            await barrier.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            if (newLeaf) file = Path.Combine(source, "new.md");
            var publication = corpus.Publication("source/" + Path.GetFileName(file));
            await File.WriteAllTextAsync(file, "new!", ct);
            await publication.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(barrier.Release.Task.IsCompleted);
            Assert.Equal("new!"u8.ToArray(), remote["source/" + Path.GetFileName(file)].Bytes);
            Assert.Equal(0, corpus.Deletes);
            if (!newLeaf) await service.SetMappingEnabledAsync(mapping.MappingId, "client", false, ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
        finally { barrier.Release.TrySetResult(); await sync.WaitAsync(TimeSpan.FromSeconds(20), ct); }
        if (newLeaf) Assert.Equal(0, (await sync).DeferredFiles);
        Assert.Equal("new!", await File.ReadAllTextAsync(file, ct));
    }

    [Fact]
    public async Task AdmittedCleanupDeleteFinishesBeforeNewUploadOfRecreatedLeaf()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "neptune-delete-change-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(directory, "source"); Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "keep.md"), "keep", ct);
        var hash = Convert.ToHexStringLower(SHA256.HashData("keep"u8));
        var remote = new ConcurrentDictionary<string, CorpusItem>(StringComparer.Ordinal);
        remote["source"] = new(true, [], null); remote["source/keep.md"] = new(false, "keep"u8.ToArray(), hash);
        remote["source/recreated.md"] = new(false, "obsolete"u8.ToArray(), Convert.ToHexStringLower(SHA256.HashData("obsolete"u8)));
        var state = new HyperionStateStore(Path.Combine(directory, "hyperion.db")); await state.InitializeAsync(ct);
        var mapping = new SyncMapping("source", "client", source, true, DateTimeOffset.UtcNow); await state.AddMappingAsync(mapping, ct);
        using var corpus = new CorpusMetadataHandler(new Handler("Assigned"), remote);
        using var barrier = new CleanupDeleteBarrier(corpus, remote); using var http = new HttpClient(barrier);
        await using var service = new WindowsSyncService(new("deletefixture", directory, false), http);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var messages = new ConcurrentQueue<string>();
        var sync = service.SyncIncrementalAsync("client", [mapping], new(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned"), progress: new SyncProgressCallback<string>(messages.Enqueue), ct: stop.Token);
        try
        {
            await barrier.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            var published = corpus.Publication("source/recreated.md");
            await File.WriteAllTextAsync(Path.Combine(source, "recreated.md"), "fresh", ct);
            await Task.Delay(400, ct);
            Assert.False(published.IsCompleted);
            barrier.Release.TrySetResult();
            await published.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.False(barrier.Overlapped);
            Assert.Equal(1, barrier.Deletes);
            Assert.Equal("fresh"u8.ToArray(), remote["source/recreated.md"].Bytes);
            Assert.Equal(0, (await sync.WaitAsync(TimeSpan.FromSeconds(20), ct)).DeferredFiles);
        }
        finally
        {
            barrier.Release.TrySetResult(); await stop.CancelAsync();
            try { await sync; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception error) { throw new IOException(string.Join(Environment.NewLine, messages), error); }
        }
        Assert.Equal("fresh", await File.ReadAllTextAsync(Path.Combine(source, "recreated.md"), ct));
    }

    private sealed class CleanupDeleteBarrier(HttpMessageHandler inner, ConcurrentDictionary<string, CorpusItem> corpus) : DelegatingHandler(inner)
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Deletes;
        internal volatile bool Overlapped;
        private volatile bool deleting;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method.Method == "PROPFIND" && request.RequestUri!.AbsolutePath == "/webdav/sync/Assigned/source/")
            {
                var rows = corpus.Keys.Where(path => path.StartsWith("source/", StringComparison.Ordinal)).Select(path =>
                    $"<d:response><d:href>/webdav/sync/Assigned/{path}</d:href><d:propstat><d:prop><d:displayname>{path.Split('/')[^1]}</d:displayname><d:resourcetype/></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>");
                return new((HttpStatusCode)207) { Content = new StringContent("<d:multistatus xmlns:d=\"DAV:\">" + string.Concat(rows) + "</d:multistatus>") };
            }
            if (request.Method == HttpMethod.Delete)
            {
                deleting = true; Entered.TrySetResult();
                try { await Release.Task.WaitAsync(ct); corpus.TryRemove("source/recreated.md", out _); Interlocked.Increment(ref Deletes); return new(HttpStatusCode.NoContent); }
                finally { deleting = false; }
            }
            if (request.Method == HttpMethod.Put && deleting) Overlapped = true;
            return await base.SendAsync(request, ct);
        }
    }

    private sealed class CleanupReadBarrier(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method.Method == "PROPFIND" && request.RequestUri!.AbsolutePath == "/webdav/sync/Assigned/source/")
            { Entered.TrySetResult(); await Release.Task.WaitAsync(ct); }
            return await base.SendAsync(request, ct);
        }
    }
}
