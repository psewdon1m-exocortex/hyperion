using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class WindowsMetadataSocketTests
{
    private sealed record Spec(string Origin, string RootId, string PeerRootId, string Token, string CertificateFile,
        string CertificateSha256, string Source, string Directory);

    [Fact, Trait("Lane", "Live")]
    public async Task ActualSaturnHttpsResolvesPhysical100kAndRejectsBadTrustCredentialAndPeerRoot()
    {
        var ct = TestContext.Current.CancellationToken;
        var specFile = Environment.GetEnvironmentVariable("INCREMENTAL_SOCKET_SPEC");
        if (specFile is null) { Assert.Skip("Explicit owned TLS/Saturn socket fixture required"); return; }
        Assert.InRange(new FileInfo(specFile).Length, 1, 65536);
        var spec = JsonSerializer.Deserialize<Spec>(await File.ReadAllTextAsync(specFile, ct), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var origin = new Uri(spec.Origin); Assert.True(origin.IsLoopback); Assert.Equal("https", origin.Scheme); Assert.True(origin.Port > 1024);
        using var certificate = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(spec.CertificateFile, ct));
        Assert.Equal(spec.CertificateSha256, certificate.GetCertHashString(HashAlgorithmName.SHA256), ignoreCase: true);
        HttpClient Client(bool trusted)
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None };
            handler.ServerCertificateCustomValidationCallback = (request, presented, _, errors) =>
            {
                if (!trusted || request.RequestUri!.GetLeftPart(UriPartial.Authority) != origin.GetLeftPart(UriPartial.Authority)
                    || presented is null || (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0
                    || presented.GetCertHashString(HashAlgorithmName.SHA256) != spec.CertificateSha256.ToUpperInvariant()) return false;
                using var chain = new X509Chain(); chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(certificate); chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.ApplicationPolicy.Add(new("1.3.6.1.5.5.7.3.1"));
                return chain.Build(presented);
            };
            return new(handler) { Timeout = TimeSpan.FromSeconds(45) };
        }
        using (var badTrust = Client(false))
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => new WindowsSyncMetadataClient(badTrust).NegotiateAsync(origin, spec.RootId, spec.Token, ct));
        using var http = Client(true);
        var metadata = new WindowsSyncMetadataClient(http);
        var capability = await metadata.NegotiateAsync(origin, spec.RootId, spec.Token, ct); Assert.NotNull(capability);
        var wrong = spec.Token == new string('x', 43) ? new string('y', 43) : new string('x', 43);
        var unauthorized = await Assert.ThrowsAsync<GuardedCycleRemoteException>(() => metadata.ResolveAsync(capability, wrong, ["source"], ct));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.Status);
        var peer = await Assert.ThrowsAsync<HttpRequestException>(() => metadata.ResolveAsync(capability with { RootId = spec.PeerRootId }, spec.Token, ["source"], ct));
        Assert.Equal(HttpStatusCode.NotFound, peer.StatusCode);
        var files = Directory.EnumerateFiles(spec.Source, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray(); Assert.Equal(100000, files.Length);
        long bytes = 0; var batches = 0; var timer = Stopwatch.StartNew(); using var aggregate = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var batch in files.Chunk(500))
        {
            var paths = batch.Select(file => "source/" + Path.GetRelativePath(spec.Source, file).Replace('\\', '/')).ToArray();
            var observations = await metadata.ResolveAsync(capability, spec.Token, paths, ct); batches++;
            for (var index = 0; index < batch.Length; index++)
            {
                var content = await File.ReadAllBytesAsync(batch[index], ct); var digest = Convert.ToHexStringLower(SHA256.HashData(content));
                var observed = observations[paths[index]]; Assert.NotNull(observed); Assert.False(observed.Directory);
                Assert.Equal(content.LongLength, observed.Size); Assert.Equal(digest, observed.Sha256); Assert.Equal($"\"sha256-{digest}\"", observed.Etag);
                aggregate.AppendData(System.Text.Encoding.UTF8.GetBytes(paths[index] + "\n" + digest + "\n")); bytes += content.Length;
            }
        }
        Assert.Equal(200, batches); Assert.Equal(400000, bytes);
        await File.WriteAllTextAsync(Path.Combine(spec.Directory, "client-result.json"), JsonSerializer.Serialize(new
        {
            files = files.Length, bytes, batches, elapsedMilliseconds = timer.ElapsedMilliseconds,
            pathDigest = Convert.ToHexStringLower(aggregate.GetHashAndReset()),
            tls = "Actual HTTPS; exact isolated certificate plus custom-root chain and hostname/EKU validation; bad trust rejected; no global trust changes",
            invalidCredentialRejected = true, peerRootRejected = true,
            scope = "Production Windows metadata reader over real TLS/Nest/PostgreSQL against physical NTFS100k; scheduling and DAV writes qualified separately",
            observedAt = DateTimeOffset.UtcNow
        }), ct);
    }
}
