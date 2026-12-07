using System.Security.AccessControl;
using System.Security.Principal;
using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;
public sealed partial class ParentReconciliationTests
{
    [Theory]
    [InlineData(false, false)][InlineData(true, false)]
    [InlineData(false, true)][InlineData(true, true)]
    public async Task InaccessibleHardlinkRequiresActualFullRootProof(bool reopen, bool insideAlias)
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires actual NTFS and owned ACL fixture"); return; }
        await using var fixture = await WindowsFreshCycleTests.Fixture.Create(new Stage3Clock());
        File.WriteAllText(Path.Combine(fixture.Source, "original"), "baseline");
        var outside = Path.Combine(fixture.Directory, "owned-outside");
        File.WriteAllText(outside, "owned private bytes");
        var file = new FileInfo(outside);var originalACL = file.GetAccessControl();
        var denied = new FileSecurity();denied.SetSecurityDescriptorBinaryForm(originalACL.GetSecurityDescriptorBinaryForm(),AccessControlSections.Access);
        denied.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadAttributes, AccessControlType.Deny));
        try
        {
            await Medium(async () =>
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                WindowsFreshSyncEngine? engine = await Open(fixture);
                try
                {
                    Assert.Null((await Initial(engine)).Error);
                    var scope = engine.ScopeId;var effects = fixture.Remote.Prepares;
                    var baseline = await fixture.Scalar("SELECT baseline FROM local_cycle_files WHERE name='original'");
                    var originalInput = await fixture.Scalar("SELECT group_concat(input_json||intent_hash) FROM local_cycle_work WHERE input_json IS NOT NULL");
                    Assert.True(CreateHardLinkW(Path.Combine(insideAlias ? fixture.Source : fixture.Directory, "owned-private-alias"), outside, nint.Zero));
                    file.SetAccessControl(denied);
                    if (reopen) { await engine.DisposeAsync();engine = await Open(fixture, true);Assert.Equal(scope, engine.ScopeId); }
                    WindowsCycleResult result = null!;
                    for (var attempt = 0; attempt < (insideAlias ? 1 : 3); attempt++)
                    {
                        await fixture.WaitDueAsync();result = await engine.FreshSyncAsync(Ct);
                        if (result.Error is null && result.Decision == "NoWorkAtAppliedEventBoundary") break;
                    }
                    await fixture.Evidence("outside-access-denied-"+reopen+"-"+insideAlias,new{result,scope,remoteBefore=effects,remoteAfter=fixture.Remote.Prepares,plans=await fixture.Scalar("SELECT json_group_array(json_object('status',status,'full',full_membership,'verified',hardlink_verified)) FROM local_parent_reconcile_plans"),unknown=await fixture.Scalar("SELECT count(*) FROM local_coherence_unresolved")});
                    Assert.Equal(effects, fixture.Remote.Prepares);
                    Assert.Equal(baseline, await fixture.Scalar("SELECT baseline FROM local_cycle_files WHERE name='original'"));
                    Assert.Equal(originalInput, await fixture.Scalar("SELECT group_concat(input_json||intent_hash) FROM local_cycle_work WHERE input_json IS NOT NULL"));
                    if (insideAlias)
                    {
                        Assert.NotEqual("NoWorkAtAppliedEventBoundary", result.Decision);
                        Assert.Equal(0L, await fixture.Scalar("SELECT count(*) FROM local_parent_reconcile_plans WHERE status=3"));
                    }
                    else
                    {
                        Assert.Null(result.Error);Assert.Equal("NoWorkAtAppliedEventBoundary", result.Decision);
                        Assert.Equal(0, result.PublishedFiles);Assert.Equal(0, result.CapturedFiles);
                        Assert.True(Convert.ToInt64(await fixture.Scalar("SELECT count(*) FROM local_parent_reconcile_plans WHERE status=3 AND full_membership=1 AND hardlink_verified=1"))>0);
                        Assert.True(Convert.ToInt64(await fixture.Scalar("SELECT count(*) FROM local_coherence_unresolved"))>0);
                        File.WriteAllText(Path.Combine(fixture.Source, "new-file"), "new source bytes");
                        var next = await Converge(engine, fixture);Assert.Null(next.Error);Assert.Equal(1, next.PublishedFiles);
                    }
                    return true;
                }
                finally { if (engine is not null) await engine.DisposeAsync(); }
            });
        }
        finally
        {
            var restored = new FileSecurity();restored.SetSecurityDescriptorBinaryForm(originalACL.GetSecurityDescriptorBinaryForm(),AccessControlSections.Access);file.SetAccessControl(restored);
        }
    }
}
