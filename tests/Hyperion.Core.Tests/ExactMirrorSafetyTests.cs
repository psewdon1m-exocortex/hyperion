using System.Net;
using System.Text;
using System.Xml.Linq;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class ExactMirrorSafetyTests
{
    private static readonly Uri Root = new("https://saturn.test/dav/sync/Fixture/");

    [Theory]
    [InlineData(1)]
    [InlineData(25)]
    public async Task EmptyExactSnapshotRequiresItsAuthoritativeRevalidationBeforeTrash(int count)
    {
        var validated = false;
        var deleted = new List<string>();
        using var http = new HttpClient(new Handler(request =>
        {
            if (request.Method.Method == "PROPFIND")
                return Listing(Enumerable.Range(0, count).Select(i => ($"old-{i}.txt", false, (string?)null)));
            Assert.Equal(HttpMethod.Delete, request.Method);
            Assert.True(validated);
            deleted.Add(request.RequestUri!.AbsolutePath);
            return new(HttpStatusCode.NoContent);
        }));
        var removed = await new WebDavSyncClient(http).MirrorAsync(Root, "fixture", new HashSet<string>(), new HashSet<string>(),
            cancellationToken: TestContext.Current.CancellationToken,
            verifyExactSource: _ => { validated = true; return Task.CompletedTask; });
        Assert.Equal(count, removed);
        Assert.Equal(count, deleted.Distinct().Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusedOrCancelledSourceRevalidationNeverTrashesAnything(bool cancel)
    {
        var deletes = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            if (request.Method == HttpMethod.Delete) deletes++;
            return Listing([("remote.txt", false, null)]);
        }));
        var error = await Record.ExceptionAsync(() => new WebDavSyncClient(http).MirrorAsync(Root, "fixture", new HashSet<string>(), new HashSet<string>(),
            cancellationToken: TestContext.Current.CancellationToken,
            verifyExactSource: _ => Task.FromException(cancel ? new OperationCanceledException() : new MirrorVerificationChangedException())));
        Assert.NotNull(error);
        Assert.IsType(cancel ? typeof(OperationCanceledException) : typeof(MirrorVerificationChangedException), error);
        Assert.Equal(0, deletes);
    }

    [Theory]
    [InlineData("\"old\"", 1)]
    [InlineData("\"new\"", 0)]
    [InlineData(null, 0)]
    public async Task OptOutOnlySelectsKnownMatchingFilesAndPreservesForeignCollections(string? observedEtag, int expectedDeletes)
    {
        var deleted = new List<Uri>();
        using var http = new HttpClient(new Handler(request =>
        {
            if (request.Method.Method == "PROPFIND")
                return request.RequestUri!.AbsolutePath == Root.AbsolutePath
                    ? Listing([("keep.txt", false, null), ("known.txt", false, observedEtag), ("server-only.txt", false, null), ("foreign", true, null)])
                    : Listing([]);
            Assert.Equal(HttpMethod.Delete, request.Method);
            deleted.Add(request.RequestUri!);
            return new(HttpStatusCode.NoContent);
        }));
        var removed = await new WebDavSyncClient(http).MirrorAsync(Root, "fixture", new HashSet<string> { "keep.txt" }, new HashSet<string>(),
            cancellationToken: TestContext.Current.CancellationToken,
            managedRemovals: new Dictionary<string, string> { ["known.txt"] = "\"old\"" });
        Assert.Equal(expectedDeletes, removed);
        Assert.Equal(expectedDeletes, deleted.Count);
        Assert.All(deleted, path => Assert.Equal(new Uri(Root, "known.txt"), path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncompleteRemoteEnumerationCannotAuthorizePartialCleanup(bool malformed)
    {
        var deletes = 0;
        var validations = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            if (request.Method == HttpMethod.Delete) { deletes++; return new(HttpStatusCode.NoContent); }
            return request.RequestUri!.AbsolutePath == Root.AbsolutePath
                ? Listing([("old.txt", false, null), ("unreadable", true, null)])
                : malformed
                    ? new(HttpStatusCode.MultiStatus) { Content = new StringContent("<invalid>") }
                    : new(HttpStatusCode.ServiceUnavailable);
        }));
        var error = await Record.ExceptionAsync(() => new WebDavSyncClient(http).MirrorAsync(Root, "fixture", new HashSet<string>(), new HashSet<string>(),
            cancellationToken: TestContext.Current.CancellationToken,
            verifyExactSource: _ => { validations++; return Task.CompletedTask; }));
        Assert.NotNull(error);
        Assert.Equal(0, validations);
        Assert.Equal(0, deletes);
    }

    [Fact]
    public async Task NewForegroundWorkStopsAnAlreadyStartedCleanupBeforeItsNextDelete()
    {
        var deletes = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            if (request.Method.Method == "PROPFIND") return Listing([("one.txt", false, null), ("two.txt", false, null)]);
            Assert.Equal(HttpMethod.Delete, request.Method);
            deletes++;
            return new(HttpStatusCode.NoContent);
        }));
        await Assert.ThrowsAsync<MirrorVerificationChangedException>(() => new WebDavSyncClient(http).MirrorAsync(Root, "fixture", new HashSet<string>(), new HashSet<string>(),
            cancellationToken: TestContext.Current.CancellationToken, yieldToChanges: () => deletes != 0,
            verifyExactSource: _ => Task.CompletedTask));
        Assert.Equal(1, deletes);
    }

    private static HttpResponseMessage Listing(IEnumerable<(string Name, bool Directory, string? Etag)> entries)
    {
        XNamespace dav = "DAV:";
        var xml = new XElement(dav + "multistatus", entries.Select(entry => new XElement(dav + "response",
            new XElement(dav + "href", Root.AbsolutePath + Uri.EscapeDataString(entry.Name) + (entry.Directory ? "/" : "")),
            new XElement(dav + "propstat", new XElement(dav + "prop",
                new XElement(dav + "displayname", entry.Name),
                new XElement(dav + "resourcetype", entry.Directory ? new XElement(dav + "collection") : null),
                entry.Etag is null ? null : new XElement(dav + "getetag", entry.Etag)),
                new XElement(dav + "status", "HTTP/1.1 200 OK")))));
        return new((HttpStatusCode)207) { Content = new StringContent(xml.ToString(), Encoding.UTF8, "application/xml") };
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { ct.ThrowIfCancellationRequested(); return Task.FromResult(respond(request)); }
    }
}
