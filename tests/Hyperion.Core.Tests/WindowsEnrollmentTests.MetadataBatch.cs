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
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unchanged1200PhysicalFilesUseBatchesWithoutPerFileDavRequests(bool incremental)
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "neptune-metadata-service-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "source"); Directory.CreateDirectory(folder);
        var digest = Convert.ToHexStringLower(SHA256.HashData("same"u8));
        var state = new HyperionStateStore(Path.Combine(root, "hyperion.db")); await state.InitializeAsync(ct);
        var mapping = new SyncMapping("source-mapping", "client", folder, true, DateTimeOffset.UtcNow);
        await state.AddMappingAsync(mapping, ct);
        for (var index = 0; index < 1200; index++)
        {
            var name = $"file{index:D4}.md";
            await File.WriteAllTextAsync(Path.Combine(folder, name), "same", ct);
            await state.UpsertSyncFileAsync(new(mapping.MappingId, name, 4, new(File.GetLastWriteTimeUtc(Path.Combine(folder, name))), digest,
                $"\"sha256-{digest}\"", "synced", DateTimeOffset.UtcNow, null), ct);
        }
        using var fallback = new Handler("Assigned");
        using var batch = new MetadataBatchHandler(fallback, digest);
        using var http = new HttpClient(batch);
        await using var service = new WindowsSyncService(new("metadatafixture", root, false), http);
        var connection = new WindowsConnection(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
        var result = incremental
            ? await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct)
            : await service.SyncAsync("client", [mapping], connection, cancellationToken: ct);
        Assert.Equal(0, result.UploadedFiles);
        Assert.Equal(0, result.DeferredFiles);
        var totals = Assert.Single(result.Mirrors); Assert.Equal(1200, totals.MirroredFiles); Assert.Equal(4800, totals.MirroredBytes);
        Assert.Equal(1200, batch.Files.Count);
        Assert.InRange(batch.Batches, 4, incremental ? 100 : 20);
        Assert.DoesNotContain(batch.DavMethods, method => method is "HEAD" or "PUT" or "MKCOL");
        Assert.All(Directory.EnumerateFiles(folder), file => Assert.Equal("same", File.ReadAllText(file)));
        if (incremental)
        {
            var reads = service.LegacyContentReads.Files;
            var forced = await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct, forceAudit: true);
            Assert.Equal(0, forced.DeferredFiles);
            Assert.True(service.LegacyContentReads.Files >= reads + 1200, "Explicit verification must override the completed audit's future deadline.");
        }
        // Retain fixture files until explicit owned cleanup. Reports are the
        // test runner's TRX; no source or production profile is involved.
    }

    private sealed class MetadataBatchHandler(HttpMessageHandler fallback, string digest) : DelegatingHandler(fallback)
    {
        internal const string Root = "d3eeae64-79d8-492b-b4b7-3b535ebd2a48";
        internal readonly HashSet<string> Files = new(StringComparer.Ordinal);
        internal readonly List<string> DavMethods = [];
        internal int Batches;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/webdav/", StringComparison.Ordinal)) DavMethods.Add(request.Method.Method);
            if (path == $"/api/v1/sync/roots/{Root}/capabilities")
                return Json(request, new { protocol = "saturn-sync-metadata/1", rootId = Root, nameCodec = "legacy", features = new { batchResolve = true },
                    limits = new { metadataItems = 500, metadataUncompressedBytes = "4194304", concurrentMetadataBatchesPerProcess = 4 } });
            if (path == $"/api/v1/sync/roots/{Root}/metadata/resolve")
            {
                Assert.Equal(new string('b', 43), request.Headers.Authorization?.Parameter);
                Batches++;
                using var document = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
                var paths = document.RootElement.GetProperty("paths").EnumerateArray().Select(value => value.GetString()!).ToArray();
                Assert.InRange(paths.Length, 1, 500);
                return Json(request, new { rootId = Root, results = paths.Select(relative =>
                {
                    Assert.True(relative == "source" || relative.StartsWith("source/", StringComparison.Ordinal));
                    var directory = relative == "source";
                    if (!directory) Files.Add(relative);
                    return new { path = relative, status = "found", metadata = new { nodeId = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(relative)).AsSpan(0, 16)).ToString("D"),
                        parentId = Root, name = relative.Split('/')[^1], type = directory ? "folder" : "file", sizeBytes = directory ? "0" : "4",
                        sha256 = directory ? null : digest, legacyETag = directory ? "\"folder\"" : $"\"sha256-{digest}\"" } };
                }).ToArray() });
            }
            return await base.SendAsync(request, ct);
        }
        private static HttpResponseMessage Json(HttpRequestMessage request, object body)
            => new(HttpStatusCode.OK) { RequestMessage = request, Content = JsonContent.Create(body) };
    }
}
