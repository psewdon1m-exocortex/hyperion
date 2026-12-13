using System.ComponentModel;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class NativeTrackingFailureTests
{
    [Theory]
    [InlineData("io",true,"NativeWitnessUnstable")]
    [InlineData("sharing",true,"Win32 32")]
    [InlineData("gap",true,"JournalGap")]
    [InlineData("corrupt",false,"NativeStateInvalid")]
    [InlineData("native-format",false,"NativeResponseInvalid")]
    [InlineData("access",false,"Win32 5")]
    [InlineData("unsupported",false,"Win32 50")]
    [InlineData("binding",false,"InvalidOperationException")]
    public void OnlyRecoverableFailuresAuthorizeAnAuditGatedRetry(string kind,bool retry,string code)
    {
        Exception error=kind switch
        {
            "io"=>new IOException("Held native observation changed"),
            "sharing"=>new Win32Exception(32,"Native observation is shared"),
            "gap"=>new LocalSourceGapException("JournalGap","Retained cursor no longer readable"),
            "access"=>new Win32Exception(5,"Native access unavailable"),
            "unsupported"=>new Win32Exception(50,"Native operation unsupported"),
            "binding"=>new InvalidOperationException("Evidence belongs to another consumer"),
            _=>new InvalidDataException("Original hardlink observation hash changed.")
        };
        if(kind=="native-format")error.Data["Hyperion.NativeOperation"]="QueryHardlinkNames";
        var failure=NativeTrackingFailure.Describe(error,"ReadRetainedClaims");
        Assert.Equal(code,failure.Code);Assert.Equal(retry,failure.RetryAfterAudit);
        Assert.Equal(kind=="native-format"?"QueryHardlinkNames":"ReadRetainedClaims",failure.Phase);
        Assert.Contains(error.Message,failure.Detail);Assert.Contains(error.GetType().Name,failure.Detail);Assert.Contains("HResult:",failure.Detail);
        var notice=failure.Notice("mapping","Folder");Assert.Equal(retry,notice.RecoveryPending);Assert.True(notice.Warning);
        Assert.Contains(retry?"full verification is required before retry":"diagnostic review required",notice.Footer);
    }

    [Fact]
    public void RawDiagnosticMessageIsBoundedAndCannotInjectExtraLogLines()
    {
        var failure=NativeTrackingFailure.Describe(new InvalidDataException(new string('x',2000)+"\r\nforged log"),"ReadRetainedClaims");
        Assert.DoesNotContain('\n',failure.Detail);Assert.DoesNotContain('\r',failure.Detail);Assert.True(failure.Detail.Length<800);
    }
}
