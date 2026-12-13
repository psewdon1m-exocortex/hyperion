using System.ComponentModel;
using Hyperion.Core;

namespace Hyperion.Windows;

// Classification never repairs or reinterprets retained evidence. Only an
// explicitly recoverable failure can retry, after a new completed byte audit.
internal sealed record NativeTrackingFailure(string Code,string Phase,string Detail,bool RetryAfterAudit)
{
    internal static NativeTrackingFailure Describe(Exception error,string phase)
    {
        var retry=error switch
        {
            LocalSourceGapException gap=>gap.Code is "JournalGap" or "CoherenceBoundaryGap" or "ReadOnlyNamespaceUncertain",
            IOException=>true,
            Win32Exception native=>native.NativeErrorCode is 21 or 32 or 33 or 995 or 1117 or 1167 or 1237,
            _=>false
        };
        var code=error switch
        {
            LocalSourceGapException gap=>gap.Code,
            Win32Exception native=>"Win32 "+native.NativeErrorCode,
            InvalidDataException=>error.Data["Hyperion.NativeOperation"] is string?"NativeResponseInvalid":"NativeStateInvalid",
            IOException io=>WindowsOutsideHardlinkProof.FailureCode(io),
            _=>error.GetType().Name
        };
        var operation=error.Data["Hyperion.NativeOperation"] as string??phase;
        var message=error.Message.Replace('\r',' ').Replace('\n',' ');
        if(message.Length>512)message=message[..512];
        return new(code,operation,$"Reason: {code}; phase: {operation}; {error.GetType().Name}; HResult: 0x{error.HResult:x8}; {message}",retry);
    }
    internal NativeTrackingNotice Notice(string id,string name)
    {
        var action=RetryAfterAudit?"native tracking recovery pending; full verification is required before retry":"native tracking unavailable; verification continues; diagnostic review required";
        return new(id,name,name+": "+action+". Reason: "+Code+". Folder events remain enabled.",
            name+": "+action+". "+Detail+". Folder events and periodic verification remain enabled.",true,RetryAfterAudit);
    }
}
