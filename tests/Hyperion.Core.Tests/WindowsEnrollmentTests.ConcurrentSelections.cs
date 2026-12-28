using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class WindowsEnrollmentTests
{
    [Fact]
    public async Task ForegroundSelectionFinishesWhileAuditHttpIsBlockedAndFolderRemovalJoinsAudit()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "neptune-parallel-selection-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(directory, "source"); Directory.CreateDirectory(source);
        var state = new HyperionStateStore(Path.Combine(directory, "hyperion.db")); await state.InitializeAsync(ct);
        var mapping = new SyncMapping("mapping", "client", source, true, DateTimeOffset.UtcNow);
        await state.AddMappingAsync(mapping, ct);
        var digest = Convert.ToHexStringLower(SHA256.HashData("same"u8));
        foreach (var path in new[] { "blocked.md", "urgent.md" })
        {
            await File.WriteAllTextAsync(Path.Combine(source, path), "same", ct);
            await state.UpsertSyncFileAsync(new(mapping.MappingId, path, 4, new(File.GetLastWriteTimeUtc(Path.Combine(source, path))), digest,
                $"\"sha256-{digest}\"", "synced", DateTimeOffset.UtcNow, null), ct);
        }
        using var handler = new SelectionBarrier(new MetadataBatchHandler(new Handler("Assigned"), digest));
        using var http = new HttpClient(handler);
        await using var service = new WindowsSyncService(new("parallelfixture", directory, false), http);
        var connection = new WindowsConnection(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
        WindowsSyncSelection Select(string path) => new(mapping.MappingId, new MappingSyncPolicy("legacy", []).Hash,
            new([new(Path.Combine(source, path), path, false)], []), false);
        var audit = service.SyncSelectedAsync("client", [mapping], connection, Select("blocked.md"), null, ct);
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var foreground = await service.SyncSelectedAsync("client", [mapping], connection, Select("urgent.md"), null, ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(0, foreground.UploadedFiles);
        Assert.False(audit.IsCompleted);
        await service.RemoveMappingAsync(mapping.MappingId, "client", ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.True(handler.Cancelled);
        await audit.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Empty(await state.ListMappingsAsync(ct));
        Assert.All(Directory.EnumerateFiles(source), file => Assert.Equal("same", File.ReadAllText(file)));
    }

    [Theory]
    [InlineData("exclude")]
    [InlineData("delay")]
    [InlineData("mirror")]
    public async Task PolicyChangesInvalidateSelectedWorkBeforeNetworkAdmission(string change)
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "hyperion-policy-admission-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(directory, "source");
        Directory.CreateDirectory(source);
        var file = Path.Combine(source, "late.txt");
        await File.WriteAllTextAsync(file, "original", ct);
        var state = new HyperionStateStore(Path.Combine(directory, "hyperion.db"));
        await state.InitializeAsync(ct);
        var mapping = new SyncMapping("mapping", "client", source, true, DateTimeOffset.UtcNow);
        await state.AddMappingAsync(mapping, ct);
        var remote = new System.Collections.Concurrent.ConcurrentDictionary<string, CorpusItem>(StringComparer.Ordinal);
        using var backend = new CorpusMetadataHandler(new Handler("Assigned"), remote);
        using var http = new HttpClient(backend);
        await using var service = new WindowsSyncService(new("admission", directory, false), http);
        var connection = new WindowsConnection(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
        var policy = new MappingSyncPolicy("legacy", []);
        var snapshot = new WindowsLocalSnapshot([new(file, "late.txt", false)], []);
        if (change == "exclude") await service.SetExcludedFoldersAsync(mapping, ["late.txt"], [], ct);
        if (change == "delay") await service.SetSyncDelayAsync(mapping.MappingId, "client", 3600, ct);
        if (change == "mirror") await service.SetExactMirrorEnabledAsync(mapping.MappingId, "client", false, ct);
        foreach (var complete in new[] { false, true })
        {
            var selection = new WindowsSyncSelection(mapping.MappingId, policy.Hash, snapshot, complete);
            var result = await service.SyncSelectedAsync("client", [mapping], connection, selection, null, ct);
            Assert.True(result.PolicyChanged);
            Assert.Equal(0, result.UploadedFiles);
        }
        Assert.Equal(0, backend.Requests);
        Assert.Equal("original", await File.ReadAllTextAsync(file, ct));
    }

    private sealed class SelectionBarrier(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Cancelled;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/metadata/resolve", StringComparison.Ordinal))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
                if (body.RootElement.GetProperty("paths").EnumerateArray().Any(value => value.GetString() == "source/blocked.md"))
                {
                    Entered.TrySetResult();
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { Cancelled = true; throw; }
                }
            }
            return await base.SendAsync(request, ct);
        }
    }
}
