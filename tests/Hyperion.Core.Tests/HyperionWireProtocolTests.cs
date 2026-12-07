using System.Net;
using System.Text.Json;
using Hyperion.Core.Sync.Protocol;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class HyperionWireProtocolTests
{
    [Theory]
    [InlineData("/api/v1/sync/roots/root/capabilities",true)]
    [InlineData("/api/v1/outdoor/resolve",false)]
    [InlineData("/releases/download/hyperion-v0.3.0/package.zip",false)]
    public async Task OptInIsScopedToSaturnSyncRequests(string path,bool expected)
    {
        using var http=SyncHttpPolicy.EnableHyperionWire(new HttpClient(new Handler(request=>
        {
            Assert.Equal(expected,request.Headers.Contains("X-Exocortex-Sync-Protocol"));
            if(expected)Assert.Equal("hyperion-sync/1",request.Headers.GetValues("X-Exocortex-Sync-Protocol").Single());
        })));
        using var request=new HttpRequestMessage(HttpMethod.Get,"https://saturn.invalid"+path);
        using var response=await SyncHttpPolicy.SendAsync(http,request,HttpCompletionOption.ResponseHeadersRead,TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK,response.StatusCode);
    }
    [Fact]
    public void PublicNameNormalizesToTheExistingBindingAndUnknownProtocolsRemainRefused()
    {
        var fields=new Dictionary<string,string>{["protocol"]="neptune-sync/1",["descriptor_schema"]="saturn.current-namespace.v1",["server_identity"]="server",["root_id"]="root",["server_epoch"]="epoch",["policy_version"]="policy",["binding_version"]="11111111-1111-4111-8111-111111111111"};
        SyncRootBinding Read(){using var json=JsonDocument.Parse(JsonSerializer.Serialize(fields));return SyncProtocolReader.Binding(json.RootElement);}
        var old=Read();fields["protocol"]="hyperion-sync/1";Assert.Equal(old,Read());
        fields["server_epoch"]="different";Assert.NotEqual(old,Read());
        fields["protocol"]="unrecognized-sync/1";Assert.ThrowsAny<Exception>(()=>Read());
    }
    private sealed class Handler(Action<HttpRequestMessage> inspect):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {inspect(request);return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent([])});}
    }
}
