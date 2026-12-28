using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class WindowsEnrollmentTests
{
    [Fact]
    public async Task ChangingSyncDelayReschedulesPendingPathsWithoutWritingTheirIntermediateContents()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "hyperion-delay-change-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(directory, "source");
        Directory.CreateDirectory(source);
        var path = Path.Combine(source, "work.txt");
        await File.WriteAllTextAsync(path, "first", ct);
        var state = new HyperionStateStore(Path.Combine(directory, "hyperion.db"));
        await state.InitializeAsync(ct);
        var mapping = new SyncMapping("delayed", "client", source, true, DateTimeOffset.UtcNow) { SyncDelaySeconds = 3600 };
        await state.AddMappingAsync(mapping, ct);
        var remote = new ConcurrentDictionary<string, CorpusItem>(StringComparer.Ordinal);
        remote["source"] = new(true, [], null);
        using var backend = new CorpusMetadataHandler(new Handler("Assigned"), remote);
        using var http = new HttpClient(backend);
        var connection = new WindowsConnection(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
        await using var service = new WindowsSyncService(new("delay", directory, false), http);
        async Task<WindowsSyncResult> Run() => await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct);
        var before = Assert.Single((await Run()).Scheduled);
        await File.WriteAllTextAsync(path, "second", ct);
        await service.SetSyncDelayAsync(mapping.MappingId, "client", 86400, ct);
        var extended = Assert.Single((await Run()).Scheduled);
        Assert.True(extended.Due > before.Due.AddHours(22));
        await service.SetSyncDelayAsync(mapping.MappingId, "client", 60, ct);
        var shortened = Assert.Single((await Run()).Scheduled);
        Assert.InRange(shortened.Due, DateTimeOffset.UtcNow.AddSeconds(45), DateTimeOffset.UtcNow.AddSeconds(61));
        Assert.Equal(0, backend.Requests);
        Assert.Equal(0, service.LegacyContentReads.Files);
        await service.SetSyncDelayAsync(mapping.MappingId, "client", 0, ct);
        var immediate = await Run();
        Assert.Empty(immediate.Scheduled);
        Assert.Equal(0, immediate.DeferredFiles);
        Assert.Equal(1, backend.Puts);
        Assert.Equal("second"u8.ToArray(), remote["source/work.txt"].Bytes);
        await service.SetSyncDelayAsync(mapping.MappingId, "client", 3600, ct);
        await File.WriteAllTextAsync(path, "third", ct);
        Assert.Single((await Run()).Scheduled);
        Assert.Equal(1, backend.Puts);
        Assert.Equal("third", await File.ReadAllTextAsync(path, ct));
        Assert.Equal(3600, Assert.Single(await state.ListMappingsAsync(ct)).SyncDelaySeconds);
    }

    [Theory]
    [InlineData(0, 3600)]
    [InlineData(3600, 60)]
    [InlineData(3600, 0)]
    public async Task ChangingSyncDelayDuringActiveVerificationJoinsAdmittedWorkAndAppliesNewPolicy(int initial, int next)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var ct = timeout.Token;
        var directory = Path.Combine(Path.GetTempPath(), "hyperion-delay-inflight-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(directory, "source");
        Directory.CreateDirectory(source);
        var file = Path.Combine(source, "existing.md");
        await File.WriteAllTextAsync(file, "same", ct);
        var digest = Convert.ToHexStringLower(SHA256.HashData("same"u8));
        var remote = new ConcurrentDictionary<string, CorpusItem>(StringComparer.Ordinal);
        remote["source"] = new(true, [], null);
        remote["source/existing.md"] = new(false, "same"u8.ToArray(), digest);
        var state = new HyperionStateStore(Path.Combine(directory, "hyperion.db"));
        await state.InitializeAsync(ct);
        var mapping = new SyncMapping("source", "client", source, true, DateTimeOffset.UtcNow) { SyncDelaySeconds = initial };
        await state.AddMappingAsync(mapping, ct);
        await state.UpsertSyncFileAsync(new(mapping.MappingId, "existing.md", 4, new(File.GetLastWriteTimeUtc(file)), digest,
            $"\"sha256-{digest}\"", "synced", DateTimeOffset.UtcNow, null), ct);
        using var backend = new CorpusMetadataHandler(new Handler("Assigned"), remote);
        using var http = new HttpClient(backend);
        await using var service = new WindowsSyncService(new("switch", directory, false), http);
        var connection = new WindowsConnection(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
        backend.HoldNextFileBatch = true;
        var active = service.SyncIncrementalAsync("client", [mapping], connection, ct: ct, forceAudit: true);
        try
        {
            await backend.Held.Task.WaitAsync(ct);
            var change = service.SetSyncDelayAsync(mapping.MappingId, "client", next, ct);
            await Task.Delay(100, ct);
            Assert.False(change.IsCompleted);
            Assert.Equal(initial, Assert.Single(await state.ListMappingsAsync(ct)).SyncDelaySeconds);
            await File.WriteAllTextAsync(Path.Combine(source, "late.md"), "late", ct);
            backend.Release.TrySetResult();
            await change.WaitAsync(ct);
            await active.WaitAsync(ct);
            var result = await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct);
            Assert.Equal(next, Assert.Single(await state.ListMappingsAsync(ct)).SyncDelaySeconds);
            Assert.Equal(0, result.DeferredFiles);
            if (next == 0)
            {
                Assert.Empty(result.Scheduled);
                Assert.Equal("late"u8.ToArray(), remote["source/late.md"].Bytes);
            }
            else
            {
                Assert.Single(result.Scheduled);
                Assert.False(remote.ContainsKey("source/late.md"));
            }
            Assert.Equal("same", await File.ReadAllTextAsync(file, ct));
            Assert.Equal(0, backend.Deletes);
        }
        finally { backend.Release.TrySetResult(); }
    }

    private sealed class HeldPublication(HttpMessageHandler handler) : DelegatingHandler(handler)
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith("/first.txt", StringComparison.Ordinal))
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }
            return await base.SendAsync(request, ct);
        }
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(0, false)]
    [InlineData(3600, true)]
    [InlineData(3600, false)]
    public async Task ChangingExclusionsWhilePublishingRespectsTheNewPolicy(int delay, bool exclude)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var ct = timeout.Token;
        var directory = Path.Combine(Path.GetTempPath(), "hyperion-exclusions-inflight-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(directory, "source");
        var cache = Path.Combine(source, "cache");
        Directory.CreateDirectory(cache);
        var first = Path.Combine(source, "first.txt");
        var late = Path.Combine(cache, "late.txt");
        await File.WriteAllTextAsync(first, "first", ct);
        var state = new HyperionStateStore(Path.Combine(directory, "hyperion.db"));
        await state.InitializeAsync(ct);
        var mapping = new SyncMapping("source", "client", source, true, DateTimeOffset.UtcNow)
            { SyncDelaySeconds = delay, ExactMirrorEnabled = false };
        await state.AddMappingAsync(mapping, ct);
        var remote = new ConcurrentDictionary<string, CorpusItem>(StringComparer.Ordinal);
        remote["source"] = new(true, [], null);
        using var backend = new CorpusMetadataHandler(new Handler("Assigned"), remote);
        using var held = new HeldPublication(backend);
        using var http = new HttpClient(held);
        await using var service = new WindowsSyncService(new("switch", directory, false), http);
        var connection = new WindowsConnection(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
        string[] old = exclude ? [] : ["cache"];
        string[] desired = exclude ? ["cache"] : [];
        if (old.Length > 0) await service.SetExcludedFoldersAsync(mapping, old, [], ct);
        var active = service.SyncIncrementalAsync("client", [mapping], connection, ct: ct, forceAudit: true);
        try
        {
            await held.Started.Task.WaitAsync(ct);
            var change = service.SetExcludedFoldersAsync(mapping, desired, old, ct);
            await Task.Delay(100, ct);
            Assert.False(change.IsCompleted);
            await File.WriteAllTextAsync(late, "late", ct);
            held.Release.TrySetResult();
            Assert.True((await change.WaitAsync(ct)).Applied);
            await service.NotifyMappingsChangedAsync(ct);
            await active.WaitAsync(ct);
            Assert.Equal(desired, await service.ReadExcludedFoldersAsync(mapping, ct));
            Assert.Equal(delay, Assert.Single(await state.ListMappingsAsync(ct)).SyncDelaySeconds);
            var result = await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct);
            Assert.Equal(0, result.DeferredFiles);
            Assert.Equal(!exclude && delay==0, remote.ContainsKey("source/cache/late.txt"));
            if (delay > 0)
            {
                Assert.Single(result.Scheduled);
                result = await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct, forceAudit: true);
                Assert.Equal(0, result.DeferredFiles);
            }
            Assert.Equal(!exclude, remote.ContainsKey("source/cache/late.txt"));
            Assert.Equal("late", await File.ReadAllTextAsync(late, ct));
            Assert.Equal("first", await File.ReadAllTextAsync(first, ct));
            Assert.Equal(0, backend.Deletes);
        }
        finally { held.Release.TrySetResult(); }
    }

    [Fact]
    public async Task ExactMirrorExclusionDuringPublicationDefersRemoteTrashUntilNextVerification()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var ct = timeout.Token;
        var directory = Path.Combine(Path.GetTempPath(), "hyperion-exact-policy-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(directory, "source");
        Directory.CreateDirectory(source);
        var file = Path.Combine(source, "recreated.md");
        await File.WriteAllTextAsync(file, "original", ct);
        var state = new HyperionStateStore(Path.Combine(directory, "hyperion.db"));
        await state.InitializeAsync(ct);
        var mapping = new SyncMapping("source", "client", source, true, DateTimeOffset.UtcNow)
            { SyncDelaySeconds = 3600, ExactMirrorEnabled = true };
        await state.AddMappingAsync(mapping, ct);
        var remote = new ConcurrentDictionary<string, CorpusItem>(StringComparer.Ordinal);
        remote["source"] = new(true, [], null);
        remote["source/recreated.md"] = new(false, "original"u8.ToArray(), Convert.ToHexStringLower(SHA256.HashData("original"u8)));
        using var backend = new CorpusMetadataHandler(new Handler("Assigned"), remote);
        using var trash = new CleanupDeleteBarrier(backend, remote);
        using var held = new HeldPublication(trash);
        using var http = new HttpClient(held);
        await using var service = new WindowsSyncService(new("exact", directory, false), http);
        var connection = new WindowsConnection(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
        Task<WindowsSyncResult> Run(bool force) => service.SyncIncrementalAsync("client", [mapping], connection, ct: ct, forceAudit: force);
        await File.WriteAllTextAsync(Path.Combine(source, "first.txt"), "first", ct);
        var active = Run(true);
        try
        {
            await held.Started.Task.WaitAsync(ct);
            var change = service.SetExcludedFoldersAsync(mapping, ["recreated.md"], [], ct);
            Assert.False(change.IsCompleted);
            held.Release.TrySetResult();
            Assert.True((await change.WaitAsync(ct)).Applied);
            await service.NotifyMappingsChangedAsync(ct);
            await active.WaitAsync(ct);
            var scheduled = await Run(false);
            Assert.Single(scheduled.Scheduled);
            Assert.Equal(0, scheduled.DeferredFiles);
            Assert.Equal(0, trash.Deletes);
            Assert.True(remote.ContainsKey("source/recreated.md"));
            trash.Release.TrySetResult();
            Assert.Equal(0, (await Run(true)).DeferredFiles);
            Assert.Equal(1, trash.Deletes);
            Assert.False(remote.ContainsKey("source/recreated.md"));
            Assert.Equal("original", await File.ReadAllTextAsync(file, ct));
            Assert.True((await service.SetExcludedFoldersAsync(mapping, [], ["recreated.md"], ct)).Applied);
            await service.NotifyMappingsChangedAsync(ct);
            Assert.Single((await Run(false)).Scheduled);
            Assert.False(remote.ContainsKey("source/recreated.md"));
            Assert.Equal(0, (await Run(true)).DeferredFiles);
            Assert.Equal("original"u8.ToArray(), remote["source/recreated.md"].Bytes);
            Assert.Equal(1, trash.Deletes);
        }
        finally
        {
            held.Release.TrySetResult();
            trash.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task SyncDelaySkipsTemporaryFilesAndUsesCurrentContentAfterRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "hyperion-delay-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(directory, "source");
        Directory.CreateDirectory(source);
        var file = Path.Combine(source, "work.txt");
        var transient = Path.Combine(source, "cache.bin");
        var state = new HyperionStateStore(Path.Combine(directory, "hyperion.db"));
        await state.InitializeAsync(ct);
        var mapping = new SyncMapping("delayed", "client", source, true, DateTimeOffset.UtcNow) { SyncDelaySeconds = 3600 };
        await state.AddMappingAsync(mapping, ct);
        var remote = new ConcurrentDictionary<string, CorpusItem>(StringComparer.Ordinal);
        remote["source"] = new(true, [], null);
        using var backend = new CorpusMetadataHandler(new Handler("Assigned"), remote);
        using var http = new HttpClient(backend);
        var connection = new WindowsConnection(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
        var profile = new WindowsProfileContext("delay", directory, false);
        await File.WriteAllTextAsync(file, "first", ct);
        DateTimeOffset due;
        await using (var service = new WindowsSyncService(profile, http))
        {
            var scheduled = await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct);
            due = Assert.Single(scheduled.Scheduled).Due;
            Assert.Equal(0, scheduled.DeferredFiles);
            await File.WriteAllTextAsync(file, "intermediate", ct);
            await File.WriteAllBytesAsync(transient, new byte[4096], ct);
            File.Delete(transient);
            Assert.Equal(0, backend.Requests);
            Assert.Equal(0, service.LegacyContentReads.Files);
        }
        await File.WriteAllTextAsync(file, "final", ct);
        await using (var service = new WindowsSyncService(profile, http))
        {
            var scheduled = await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct);
            Assert.Equal(due, Assert.Single(scheduled.Scheduled).Due);
            Assert.Equal(0, backend.Requests);
            var result = await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct, forceAudit: true);
            Assert.Equal(0, result.DeferredFiles);
            Assert.Empty(result.Scheduled);
            Assert.Equal(1, backend.Puts);
            Assert.Equal("final"u8.ToArray(), remote["source/work.txt"].Bytes);
            Assert.False(remote.ContainsKey("source/cache.bin"));
            Assert.Equal(0, backend.Deletes);
        }
    }

    [Fact]
    public async Task SyncDelayAutomaticallyDispatchesOnlyAfterQuietPeriod()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "hyperion-delay-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(directory, "source");
        Directory.CreateDirectory(source);
        var state = new HyperionStateStore(Path.Combine(directory, "hyperion.db"));
        await state.InitializeAsync(ct);
        var mapping = new SyncMapping("delayed", "client", source, true, DateTimeOffset.UtcNow) { SyncDelaySeconds = 1 };
        await state.AddMappingAsync(mapping, ct);
        var remote = new ConcurrentDictionary<string, CorpusItem>(StringComparer.Ordinal);
        remote["source"] = new(true, [], null);
        using var backend = new CorpusMetadataHandler(new Handler("Assigned"), remote);
        using var http = new HttpClient(backend);
        var connection = new WindowsConnection(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
        await using var service = new WindowsSyncService(new("delay", directory, false), http);
        using var wake = new SemaphoreSlim(0);
        service.MappingWorkAvailable += _ => wake.Release();
        var file = Path.Combine(source, "work.txt");
        await File.WriteAllTextAsync(file, "first", ct);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var scheduled = await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct);
        // Slow initialization can consume the entire first second. In that
        // case establish the same boundary on a fresh change after startup.
        if (scheduled.Scheduled.Count == 0)
        {
            Assert.True(started.Elapsed >= TimeSpan.FromSeconds(1));
            Assert.Equal(0, scheduled.DeferredFiles);
            await File.WriteAllTextAsync(file, "pending", ct);
            scheduled = await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct);
        }
        Assert.Single(scheduled.Scheduled);
        var requests = backend.Requests;
        var puts = backend.Puts;
        await File.WriteAllTextAsync(file, "final", ct);
        Assert.Equal(requests, backend.Requests);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (backend.Puts == puts)
        {
            await wake.WaitAsync(timeout.Token);
            var result = await service.SyncIncrementalAsync("client", [mapping], connection, ct: timeout.Token);
            Assert.Equal(0, result.DeferredFiles);
        }
        Assert.Equal(puts + 1, backend.Puts);
        Assert.Equal("final"u8.ToArray(), remote["source/work.txt"].Bytes);
    }

    [Fact]
    public async Task PopulatedDirectoryMovedIntoSourcePublishesChildrenBeforeBlockedAuditEnds()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "neptune-moved-tree-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(directory, "source"); Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "existing.md"), "same", ct);
        var digest = Convert.ToHexStringLower(SHA256.HashData("same"u8));
        var remote = new ConcurrentDictionary<string, CorpusItem>(StringComparer.Ordinal);
        remote["source"] = new(true, [], null); remote["source/existing.md"] = new(false, "same"u8.ToArray(), digest);
        var state = new HyperionStateStore(Path.Combine(directory, "hyperion.db")); await state.InitializeAsync(ct);
        var mapping = new SyncMapping("source", "client", source, true, DateTimeOffset.UtcNow); await state.AddMappingAsync(mapping, ct);
        await state.UpsertSyncFileAsync(new(mapping.MappingId, "existing.md", 4, new(File.GetLastWriteTimeUtc(Path.Combine(source, "existing.md"))), digest,
            $"\"sha256-{digest}\"", "synced", DateTimeOffset.UtcNow, null), ct);
        using var backend = new CorpusMetadataHandler(new Handler("Assigned"), remote); using var http = new HttpClient(backend);
        await using var service = new WindowsSyncService(new("movefixture", directory, false), http);
        var connection = new WindowsConnection(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
        await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct);
        backend.HoldNextFileBatch = true;
        var forced = service.SyncIncrementalAsync("client", [mapping], connection, ct: ct, forceAudit: true);
        try
        {
            await backend.Held.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            var staging = Path.Combine(directory, "staging"); Directory.CreateDirectory(Path.Combine(staging, "nested"));
            await File.WriteAllTextAsync(Path.Combine(staging, "nested", "new.md"), "new data", ct);
            var publication = backend.Publication("source/incoming/nested/new.md");
            Directory.Move(staging, Path.Combine(source, "incoming"));
            await publication.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.False(forced.IsCompleted);
            Assert.Equal("new data"u8.ToArray(), remote["source/incoming/nested/new.md"].Bytes);
            await service.SetMappingEnabledAsync(mapping.MappingId, "client", false, ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
            var paused = await forced.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(0, paused.DeferredFiles);
            Assert.Empty(paused.Scheduled);
            Assert.True(backend.AuditCancelled); Assert.Equal(0, backend.Deletes);
            Assert.Equal("new data", await File.ReadAllTextAsync(Path.Combine(source, "incoming", "nested", "new.md"), ct));
        }
        finally { backend.Release.TrySetResult(); await forced; SqliteConnection.ClearAllPools(); }
    }
}
