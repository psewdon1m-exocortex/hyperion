using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class WindowsEnrollmentTests
{
    [Fact]
    public async Task CaseOnlyRenameRevalidatesTheNamespaceWithoutDeletingTheCanonicalRemoteFile()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows case-insensitive rename semantics"); return; }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(90)); var ct = stop.Token;
        var root = Path.Combine(Path.GetTempPath(), "neptune-case-rename-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "source"); Directory.CreateDirectory(source);
        var original = Path.Combine(source, "ReadMe.md"); var renamed = Path.Combine(source, "README.md");
        await File.WriteAllTextAsync(original, "same", ct);
        var digest = Convert.ToHexStringLower(SHA256.HashData("same"u8));
        var remote = new ConcurrentDictionary<string, CorpusItem>(StringComparer.OrdinalIgnoreCase);
        remote["source"] = new(true, [], null); remote["source/ReadMe.md"] = new(false, "same"u8.ToArray(), digest);
        var state = new HyperionStateStore(Path.Combine(root, "hyperion.db")); await state.InitializeAsync(ct);
        var mapping = new SyncMapping("source", "client", source, true, DateTimeOffset.UtcNow); await state.AddMappingAsync(mapping, ct);
        using var backend = new CorpusMetadataHandler(new Handler("Assigned"), remote); using var http = new HttpClient(backend);
        await using var service = new WindowsSyncService(new("casefixture", root, false), http);
        var connection = new WindowsConnection(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
        Assert.Equal(0, (await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct)).DeferredFiles);
        var temporary = Path.Combine(source, "temporary.md"); File.Move(original, temporary); File.Move(temporary, renamed);
        // A real watcher may persist either or both rename spellings. Explicit
        // verification also exercises replacement of the historical name map.
        await Task.Delay(200, ct);
        var result = await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct, forceAudit: true);
        // Legacy disappearance grace is intentional and must remain in force.
        // Retrying after the real deadline must converge without a DELETE of
        // the remote file that still has this canonical name.
        if (result.DeferredFiles != 0)
        {
            await Task.Delay(WindowsSyncService.LegacyMissingFileGrace + TimeSpan.FromSeconds(1), ct);
            result = await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct);
        }
        Assert.Equal(0, result.DeferredFiles);
        Assert.Equal(1, Assert.Single(result.Mirrors).MirroredFiles);
        Assert.Equal("README.md", Assert.Single(Directory.EnumerateFiles(source)).Split(Path.DirectorySeparatorChar)[^1]);
        Assert.Equal("same", await File.ReadAllTextAsync(renamed, ct));
        Assert.Equal("same"u8.ToArray(), remote["source/README.md"].Bytes);
        Assert.Equal(0, backend.Puts); Assert.Equal(0, backend.Deletes);
        Assert.DoesNotContain(await state.ListSyncFilesAsync(mapping.MappingId, ct), item => item.RelativePath == "ReadMe.md" && item.State != "removed");
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task DistinctLocalNamesWithOneSaturnCanonicalIdentityCannotPublishOrDelete()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "neptune-canonical-collision-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "source"); Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "straße.md"), "first", ct);
        await File.WriteAllTextAsync(Path.Combine(source, "STRASSE.md"), "second", ct);
        var state = new HyperionStateStore(Path.Combine(root, "hyperion.db")); await state.InitializeAsync(ct);
        var mapping = new SyncMapping("source", "client", source, true, DateTimeOffset.UtcNow); await state.AddMappingAsync(mapping, ct);
        using var backend = new CorpusMetadataHandler(new Handler("Assigned"), new(StringComparer.Ordinal)); using var http = new HttpClient(backend);
        await using var service = new WindowsSyncService(new("collisionfixture", root, false), http);
        var connection = new WindowsConnection(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
        var result = await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct);
        Assert.True(result.DeferredFiles > 0);
        Assert.Equal(0, backend.Puts); Assert.Equal(0, backend.Deletes);
        Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(source, "straße.md"), ct));
        Assert.Equal("second", await File.ReadAllTextAsync(Path.Combine(source, "STRASSE.md"), ct));
        SqliteConnection.ClearAllPools();
    }
}
