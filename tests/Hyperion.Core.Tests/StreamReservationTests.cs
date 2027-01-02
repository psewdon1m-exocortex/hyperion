using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class Stage3ChatBTests
{
    [Fact]
    public async Task StreamReservationFreedOnlyForAbsentPayloads()
    {
        RequireWindows();
        await using var f = await WindowsFreshCycleTests.Fixture.Create();
        using var resources = new LocalCycleResources(Path.Combine(f.Directory, "bounded-stream"),
            new(SpoolBytes: 2048, MinimumFreeDiskBytes: 0)) { DeferCaptureOnSpoolPressure = true };
        var retained = Guid.NewGuid().ToString("D");
        var bytes = new byte[1024];
        new Random(42).NextBytes(bytes);
        await resources.ReserveAsync(retained, bytes.Length, Ct);
        try
        {
            await File.WriteAllBytesAsync(resources.PathFor(retained), bytes, Ct);
            resources.ReleaseStream(retained);
            // Cross the shared 64-item cap without accumulating phantom files.
            for (var i = 0; i < 80; i++)
            {
                var id = Guid.NewGuid().ToString("D");
                await resources.ReserveAsync(id, 1024, Ct);
                resources.ReleaseStream(id);
            }
            Assert.False(resources.TryReserveAggregate(Guid.NewGuid().ToString("D"), 1025));
            await resources.ReserveAsync(retained, bytes.Length, Ct);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(resources.PathFor(retained), Ct));
        }
        finally { resources.Release(retained, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusedStreamBeforePrepareDoesNotBlockNextFile(bool parallel)
    {
        RequireWindows();
        await using var f = await WindowsFreshCycleTests.Fixture.Create(new Stage3Clock());
        f.Remote.StreamEnabled = true;
        f.Remote.ParallelStreamEnabled = parallel;
        var spool = Path.Combine(f.Directory, "spool");
        for (var i = 0; i < 3; i++)
            await File.WriteAllBytesAsync(Path.Combine(f.Source, $"oversized-{i}"), new byte[2048], Ct);
        // Exactly one stream reservation fits. Every refusal precedes the
        // first byte and must leave room for the next independent source.
        var budget = new WindowsCycleBudget(DataJobs: 1, LargeJobs: 1, LargeFileThreshold: 1024,
            SpoolBytes: (parallel ? 16 : 4) << 20, MaximumNewFileBytes: 1024, MinimumFreeDiskBytes: 0);
        await using var engine = await WindowsFreshSyncEngine.ResumeOrOpenAsync(
            f.Store, f.Source, spool, Configuration(f), f.Remote, budget, cancellationToken: Ct);
        await engine.InitialSyncAsync(Ct);
        Assert.Empty(Directory.GetFiles(spool, "*.spool"));
        Assert.Empty(f.Remote.StreamSent);
        Assert.Equal(3L, await f.Scalar("SELECT count(*) FROM local_cycle_work WHERE error LIKE '%Stream source exceeds negotiated size limit.%'"));
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM local_cycle_work WHERE error LIKE 'CycleSpoolAdmissionException:%'"));
    }
}
