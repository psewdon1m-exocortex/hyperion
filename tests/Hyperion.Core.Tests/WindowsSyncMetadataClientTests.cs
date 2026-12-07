using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class WindowsSyncMetadataClientTests
{
    private const string Root = "d3eeae64-79d8-492b-b4b7-3b535ebd2a48";
    private const string Node = "82b44ad9-6360-45cc-9a0c-a36cce13b559";
    private static readonly string Token = new('b', 43);
    private static readonly Uri Origin = new("https://saturn.test");

    [Fact]
    public async Task ReadsOneBoundedBatchWithAssignedCredentialAndDoesNotClaimAbsence()
    {
        var paths = new[] { "Проект/note.md", "missing", "Проект/note.md" };
        using var handler = new FixtureHandler(paths);
        using var http = new HttpClient(handler);
        var reader = new WindowsSyncMetadataClient(http);
        var capability = await reader.NegotiateAsync(Origin, Root, Token, TestContext.Current.CancellationToken);
        Assert.NotNull(capability);
        var observed = await reader.ResolveAsync(capability, Token, paths, TestContext.Current.CancellationToken);
        Assert.Equal(2, handler.Requests);
        Assert.Equal(2, observed.Count);
        Assert.Null(observed["missing"]);
        Assert.Equal(new string('a', 64), observed[paths[0]]!.Sha256);
        Assert.Equal("note.md", observed[paths[0]]!.Name);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("path")]
    [InlineData("name")]
    [InlineData("name-separator")]
    [InlineData("count")]
    [InlineData("digest")]
    [InlineData("weak-etag")]
    [InlineData("contradictory-missing")]
    [InlineData("duplicate-disagreement")]
    [InlineData("root-node-case")]
    [InlineData("self-parent")]
    public async Task RejectsContradictoryOrUnboundMetadataInsteadOfReturningAnEmptyObservation(string fault)
    {
        var paths = new[] { "folder/note.md", "missing", "folder/note.md" };
        using var handler = new FixtureHandler(paths, fault);
        using var http = new HttpClient(handler);
        var reader = new WindowsSyncMetadataClient(http);
        var capability = await reader.NegotiateAsync(Origin, Root, Token, TestContext.Current.CancellationToken);
        Assert.NotNull(capability);
        Assert.NotNull(await Record.ExceptionAsync(() => reader.ResolveAsync(capability, Token, paths, TestContext.Current.CancellationToken)));
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task OnlyMissingOptionalCapabilityCanFallBackAuthenticationErrorsStayErrors()
    {
        foreach (var status in new[] { HttpStatusCode.NotFound, HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden })
        {
            using var http = new HttpClient(new StatusHandler(status));
            var reader = new WindowsSyncMetadataClient(http);
            if (status == HttpStatusCode.NotFound) Assert.Null(await reader.NegotiateAsync(Origin, Root, Token, TestContext.Current.CancellationToken));
            else Assert.NotNull(await Record.ExceptionAsync(() => reader.NegotiateAsync(Origin, Root, Token, TestContext.Current.CancellationToken)));
        }
    }

    [Fact]
    public async Task CatalogSpellingMayDifferWhenTheCanonicalLeafIdentityMatches()
    {
        var paths = new[] { "folder/note.md", "missing", "folder/note.md" };
        using var http = new HttpClient(new FixtureHandler(paths, "canonical-name"));
        var reader = new WindowsSyncMetadataClient(http);
        var capability = await reader.NegotiateAsync(Origin, Root, Token, TestContext.Current.CancellationToken);
        var observed = await reader.ResolveAsync(capability!, Token, paths, TestContext.Current.CancellationToken);
        Assert.Equal("NOTE.md", observed[paths[0]]!.Name);
        Assert.Equal(Node, observed[paths[0]]!.NodeId);
        Assert.Null(observed["missing"]);
    }

    [Fact]
    public async Task SameRemoteIdentityCannotDescribeDifferentPaths()
    {
        using var http = new HttpClient(new FixtureHandler(["folder/note.md", "other/note.md"]));
        var reader = new WindowsSyncMetadataClient(http);
        var capability = await reader.NegotiateAsync(Origin, Root, Token, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ResolveAsync(capability!, Token,
            ["folder/note.md", "other/note.md"], TestContext.Current.CancellationToken));
    }

    private sealed class StatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(status) { RequestMessage = request, Content = new StringContent("{}") });
    }

    private sealed class FixtureHandler(string[] paths, string? fault = null) : HttpMessageHandler
    {
        internal int Requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(Token, request.Headers.Authorization?.Parameter);
            Assert.Equal("saturn.test", request.RequestUri!.Host);
            object body;
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal($"/api/v1/sync/roots/{Root}/capabilities", request.RequestUri.AbsolutePath);
                body = new { protocol = "saturn-sync-metadata/1", rootId = Root, nameCodec = "legacy", features = new { batchResolve = true },
                    limits = new { metadataItems = 500, metadataUncompressedBytes = "4194304", concurrentMetadataBatchesPerProcess = 4 } };
            }
            else
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal($"/api/v1/sync/roots/{Root}/metadata/resolve", request.RequestUri.AbsolutePath);
                using var sent = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
                Assert.Equal(paths, sent.RootElement.GetProperty("paths").EnumerateArray().Select(p => p.GetString()).ToArray());
                var results = new JsonArray(paths.Select(path => path == "missing"
                    ? JsonSerializer.SerializeToNode(new { path, status = "not_found" })
                    : JsonSerializer.SerializeToNode(new { path, status = "found", metadata = new { nodeId = Node, parentId = Root,
                        name = "note.md", type = "file", sizeBytes = "123", sha256 = new string('a', 64), legacyETag = $"\"sha256-{new string('a', 64)}\"" } })).ToArray());
                var json = new JsonObject { ["rootId"] = Root, ["results"] = results };
                switch (fault)
                {
                    case "root": json["rootId"] = Node; break;
                    case "path": results[0]!["path"] = "outside/note.md"; break;
                    case "name": results[0]!["metadata"]!["name"] = "different.md"; break;
                    case "name-separator": results[0]!["metadata"]!["name"] = "note.md/"; break;
                    case "canonical-name":
                        foreach (var result in results.Where(item => item!["status"]!.GetValue<string>() == "found"))
                            result!["metadata"]!["name"] = "NOTE.md";
                        break;
                    case "count": results.RemoveAt(2); break;
                    case "digest": results[0]!["metadata"]!["sha256"] = new string('b', 64); break;
                    case "weak-etag": results[0]!["metadata"]!["legacyETag"] = "W/\"weak\""; break;
                    case "contradictory-missing": results[1]!["metadata"] = results[0]!["metadata"]!.DeepClone(); break;
                    case "duplicate-disagreement": results[2]!["status"] = "not_found"; results[2]!.AsObject().Remove("metadata"); break;
                    case "root-node-case": results[0]!["metadata"]!["nodeId"] = Root.ToUpperInvariant(); break;
                    case "self-parent": results[0]!["metadata"]!["parentId"] = Node; break;
                }
                body = json;
            }
            return new(HttpStatusCode.OK) { RequestMessage = request, Content = JsonContent.Create(body) };
        }
    }
}
