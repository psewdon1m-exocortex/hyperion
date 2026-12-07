using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using Hyperion.Core;
using Hyperion.Core.Sync.Protocol;

namespace Hyperion.Windows;

internal sealed record WindowsSyncMetadataCapability(Uri Origin, string RootId, int MaximumItems, int MaximumBytes);
internal sealed record WindowsSyncPathMetadata(string NodeId, string ParentId, string Name, bool Directory, long Size, string? Sha256, string Etag);

// Read-only legacy observations. These do not grant guarded-writer authority,
// establish ABSENT, or replace the upload's conditional precondition/receipt.
internal sealed class WindowsSyncMetadataClient(HttpClient http)
{
    private const int MaximumResponseBytes = 4 * 1024 * 1024;

    internal async Task<WindowsSyncMetadataCapability?> NegotiateAsync(Uri origin, string rootId, string token, CancellationToken ct)
    {
        if (origin.Scheme != Uri.UriSchemeHttps || !Guid.TryParseExact(rootId, "D", out _))
            throw new InvalidDataException("Metadata requires the assigned HTTPS origin/root.");
        var uri = new Uri(origin, "/api/v1/sync/roots/" + rootId + "/capabilities");
        using var request = Request(HttpMethod.Get, uri, token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(SyncHttpPolicy.ControlTimeout);
        using var response = await SyncHttpPolicy.SendAsync(http, request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        RequireOriginalResponse(response, uri);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await NetworkFailure.EnsureLegacySuccessAsync(response, deadline.Token);
        using var document = SyncProtocolReader.Parse(await ReadBoundedAsync(response.Content, 16 * 1024, deadline.Token));
        var body = document.RootElement;
        if (Text(body, "protocol") != "saturn-sync-metadata/1" || Text(body, "rootId") != rootId
            || Text(body, "nameCodec") != "legacy") throw new InvalidDataException("Metadata capability changed the assigned scope/protocol.");
        var features = body.GetProperty("features");
        if (!features.TryGetProperty("batchResolve", out var resolve) || resolve.ValueKind != JsonValueKind.True) return null;
        var limits = body.GetProperty("limits");
        var items = limits.GetProperty("metadataItems").GetInt32();
        var concurrent = limits.GetProperty("concurrentMetadataBatchesPerProcess").GetInt32();
        var bytes = Decimal(Text(limits, "metadataUncompressedBytes"));
        if (items is < 1 or > 500 || bytes is < 1 or > MaximumResponseBytes || concurrent is < 1 or > 4)
            throw new InvalidDataException("Metadata capability exceeds bounded client resources.");
        return new(origin, rootId, items, checked((int)bytes));
    }

    internal async Task<IReadOnlyDictionary<string, WindowsSyncPathMetadata?>> ResolveAsync(
        WindowsSyncMetadataCapability capability, string token, IReadOnlyList<string> paths, CancellationToken ct)
    {
        if (capability.Origin.Scheme != Uri.UriSchemeHttps || !Guid.TryParseExact(capability.RootId, "D", out _)
            || capability.MaximumItems is < 1 or > 500 || capability.MaximumBytes is < 1 or > MaximumResponseBytes
            || paths.Count < 1 || paths.Count > capability.MaximumItems || paths.Any(path => !ValidPath(path)))
            throw new InvalidDataException("Metadata path batch is invalid.");
        var uri = new Uri(capability.Origin, "/api/v1/sync/roots/" + capability.RootId + "/metadata/resolve");
        using var request = Request(HttpMethod.Post, uri, token);
        var content = JsonSerializer.SerializeToUtf8Bytes(new { paths });
        if (content.Length > MaximumResponseBytes) throw new InvalidDataException("Metadata request exceeds its byte limit.");
        request.Content = new ByteArrayContent(content);
        request.Content.Headers.ContentType = new("application/json");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(SyncHttpPolicy.ControlTimeout);
        using var response = await SyncHttpPolicy.SendAsync(http, request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        RequireOriginalResponse(response, uri);
        await NetworkFailure.EnsureLegacySuccessAsync(response, deadline.Token);
        using var document = SyncProtocolReader.Parse(await ReadBoundedAsync(response.Content, capability.MaximumBytes, deadline.Token));
        var body = document.RootElement;
        var rows = body.GetProperty("results");
        if (Text(body, "rootId") != capability.RootId || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() != paths.Count)
            throw new InvalidDataException("Metadata response changed its root/count.");
        var result = new Dictionary<string, WindowsSyncPathMetadata?>(StringComparer.Ordinal);
        var identities = new Dictionary<Guid, string>();
        var ordinal = 0;
        foreach (var row in rows.EnumerateArray())
        {
            var path = Text(row, "path");
            if (path != paths[ordinal++]) throw new InvalidDataException("Metadata response changed request ordering/path.");
            WindowsSyncPathMetadata? metadata = null;
            switch (Text(row, "status"))
            {
                case "not_found":
                    if (row.TryGetProperty("metadata", out _)) throw new InvalidDataException("Unavailable metadata has a contradictory body.");
                    break;
                case "found":
                    metadata = ParseMetadata(row.GetProperty("metadata"), path, capability.RootId);
                    var identity = Guid.Parse(metadata.NodeId);
                    if (!identities.TryAdd(identity, path) && identities[identity] != path)
                        throw new InvalidDataException("One metadata identity was returned for different paths.");
                    break;
                default: throw new InvalidDataException("Unknown metadata observation.");
            }
            if (!result.TryAdd(path, metadata) && result[path] != metadata)
                throw new InvalidDataException("Duplicate path observations disagree in one batch.");
        }
        return result;
    }

    private static WindowsSyncPathMetadata ParseMetadata(JsonElement value, string path, string rootId)
    {
        var node = Text(value, "nodeId"); var parent = Text(value, "parentId"); var name = Text(value, "name");
        var type = Text(value, "type"); var size = Decimal(Text(value, "sizeBytes")); var etag = Text(value, "legacyETag");
        if (!Guid.TryParseExact(node, "D", out var nodeIdentity) || !Guid.TryParseExact(parent, "D", out var parentIdentity)
            || nodeIdentity == Guid.Parse(rootId) || nodeIdentity == parentIdentity
            || !ValidPath(name) || name.Contains('/')
            || WebDavSyncClient.CanonicalPathKey(name) != WebDavSyncClient.CanonicalPathKey(path.Split('/')[^1]) || type is not ("file" or "folder")
            || !EntityTagHeaderValue.TryParse(etag, out var parsedEtag) || parsedEtag.IsWeak)
            throw new InvalidDataException("Metadata identity/name/type/ETag is invalid.");
        var rawHash = value.GetProperty("sha256");
        var hash = rawHash.ValueKind == JsonValueKind.Null ? null : rawHash.GetString();
        if (type == "folder" && hash is not null || hash is not null && (hash.Length != 64 || hash.Any(c => !char.IsAsciiHexDigitLower(c))
            || etag != $"\"sha256-{hash}\"")) throw new InvalidDataException("Metadata digest and observation disagree.");
        return new(node, parent, name, type == "folder", size, hash, etag);
    }

    private static HttpRequestMessage Request(HttpMethod method, Uri uri, string token)
    {
        if (token.Length != 43 || token.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new InvalidDataException("Invalid assigned device credential.");
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static void RequireOriginalResponse(HttpResponseMessage response, Uri uri)
    {
        if (response.RequestMessage?.RequestUri != uri || (int)response.StatusCode is >= 300 and < 400)
            throw new InvalidDataException("Metadata redirects outside the original request are refused.");
    }

    private static string Text(JsonElement value, string name)
        => value.GetProperty(name).GetString() ?? throw new InvalidDataException("Missing metadata text.");
    private static long Decimal(string value)
        => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 0
            ? number : throw new InvalidDataException("Invalid metadata decimal.");
    internal static bool CanResolve(string path) => ValidPath(path);
    private static bool ValidPath(string path)
    {
        if (path.Length is < 1 or > 32768 || path.Contains('\\') || path.Any(c => c < 32 || c == 127)) return false;
        if (new[] { "%2e", "%2f", "%5c" }.Any(value => path.Contains(value, StringComparison.OrdinalIgnoreCase))) return false;
        var parts = path.Split('/');
        return parts.Length <= 128 && parts.All(part => part.Length is >= 1 and <= 255 && part is not ("." or ".."));
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } length && length > limit) throw new InvalidDataException("Metadata body exceeds its byte limit.");
        await using var input = await content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, limit + 1 - checked((int)output.Length))), ct);
            if (read == 0) return output.ToArray();
            output.Write(buffer, 0, read);
            if (output.Length > limit) throw new InvalidDataException("Metadata body exceeds its byte limit.");
        }
    }
}
