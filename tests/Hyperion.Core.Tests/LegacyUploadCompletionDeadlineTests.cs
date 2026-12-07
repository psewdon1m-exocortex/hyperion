using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class LegacyUploadCompletionDeadlineTests
{
    [Fact]
    public async Task CompletionCanVerifyBeyondControlDeadlineWithoutReplayingPayload()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "neptune-slow-complete-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var file = Path.Combine(root, "video.bin"); var bytes = new byte[1024 * 1024 + 7]; Random.Shared.NextBytes(bytes);
        await File.WriteAllBytesAsync(file, bytes, ct);
        var id = Guid.NewGuid().ToString("D"); var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var offset = 0; var appends = 0; var completions = 0; var active = false;
        HttpResponseMessage Status() => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
        { id, status = active ? "active" : "uploading", expectedSize = bytes.Length, receivedSize = offset, etag = active ? $"\"sha256-{hash}\"" : null }), Encoding.UTF8, "application/json") };
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Head) return new(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Patch)
            {
                var chunk = await request.Content!.ReadAsByteArrayAsync(token);
                Assert.Equal(bytes.AsSpan(offset, chunk.Length).ToArray(), chunk); offset += chunk.Length; appends++;
                return Status();
            }
            if (request.RequestUri!.AbsolutePath.EndsWith("/complete", StringComparison.Ordinal))
            {
                completions++; Assert.Equal(bytes.Length, offset);
                await Task.Delay(SyncHttpPolicy.ControlTimeout + TimeSpan.FromMilliseconds(500), token);
                active = true; return Status();
            }
            Assert.Equal(HttpMethod.Post, request.Method); return Status();
        })) { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            var state = new HyperionStateStore(Path.Combine(root, "state.db")); await state.InitializeAsync(ct);
            var client = new WebDavSyncClient(http, state) { RetainedOriginalsDirectory = Path.Combine(root, "originals") };
            Assert.Equal($"\"sha256-{hash}\"", await client.UploadAsync(new Uri("https://saturn.test/dav/sync/fixture/"), "fixture", "video.bin", file, hash, ct));
            Assert.Equal(2, appends); Assert.Equal(1, completions);
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "originals"), "*.bin"));
            var scope = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("https://saturn.test\nfixture")));
            Assert.Empty(await state.ListSyncUploadCheckpointsAsync(scope, ct));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct); }
}
