using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class HyperionReleaseUriTests
{
    private const string Original = "https://github.com/owner/neptune/releases/download/neptune-v0.2.5/client.msi";
    [Theory]
    [InlineData("https://github.com/owner/hyperion/releases/download/neptune-v0.2.5/client.msi", true)]
    [InlineData("https://github.com/OWNER/Hyperion/releases/download/neptune-v0.2.5/client.msi", true)]
    [InlineData("https://github.com/attacker/hyperion/releases/download/neptune-v0.2.5/client.msi", false)]
    [InlineData("https://github.com/owner/unrelated/releases/download/neptune-v0.2.5/client.msi", false)]
    [InlineData("https://github.com/owner/hyperion/releases/download/neptune-v9.0.0/client.msi", false)]
    [InlineData("https://github.com/owner/hyperion/releases/download/neptune-v0.2.5/other.msi", false)]
    [InlineData("http://github.com/owner/hyperion/releases/download/neptune-v0.2.5/client.msi", false)]
    [InlineData("https://github.com:444/owner/hyperion/releases/download/neptune-v0.2.5/client.msi", false)]
    [InlineData("https://github.example/owner/hyperion/releases/download/neptune-v0.2.5/client.msi", false)]
    [InlineData("https://user:pass@github.com/owner/hyperion/releases/download/neptune-v0.2.5/client.msi", false)]
    [InlineData("https://github.com/owner/hyperion/releases/download/neptune-v0.2.5/client.msi?token=other", false)]
    [InlineData("https://github.com/owner/hyperion/releases/download/neptune-v0.2.5/client.msi#other", false)]
    [InlineData("https://github.com/owner/hyperion/extra/releases/download/neptune-v0.2.5/client.msi", false)]
    public void RenameAliasCannotChangeArtifactAuthority(string actual, bool accepted)
        => Assert.Equal(accepted, WindowsUpdateIdentity.MatchesArtifactUri(new Uri(actual), Original, "neptune-v0.2.5", "client.msi"));
}
