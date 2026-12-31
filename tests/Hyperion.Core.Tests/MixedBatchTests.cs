using System.Diagnostics;
using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class JournalGapReplacementTests
{
    [Fact]
    public async Task MixedBatchesPublishFilesDuringEnumerationAndCoalesceDirectories()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows native filesystem fixture"); return; }
        await using var f = await WindowsFreshCycleTests.Fixture.Create(new Stage3Clock());
        const int folders = 96, files = 64;
        for (var i = 0; i < folders; i++) Directory.CreateDirectory(Path.Combine(f.Source, $"branch-{i}"));
        BatchFiles(f, files, 48 * 1024);
        var remote = new BatchRemote(f.Remote)
        {
            ExecutionJobs = true, ParallelJobs = 2, SingleRequest = true, FolderBatches = true
        };
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = Stopwatch.StartNew();
        int branches = 0, filesDuringScan = 0;
        await using var engine = await WindowsFreshSyncEngine.OpenAsync(Options, f.Store, f.Source,
            Path.Combine(f.Directory, "spool"), Config(f), remote, new(MinimumFreeDiskBytes: 0),
            observer: async (o, ct) =>
            {
                if (o.Stage == WindowsCycleStage.BranchEnumerated && ++branches == 3)
                    await published.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                if (o.Stage == WindowsCycleStage.FilePublished && Volatile.Read(ref branches) < folders)
                {
                    Interlocked.Increment(ref filesDuringScan);
                    published.TrySetResult();
                }
            }, cancellationToken: Ct);
        Assert.True(await engine.EnableSmallFileBatchQualificationAsync(Ct));
        var result = await engine.InitialSyncAsync(Ct);
        Assert.Null(result.Error);
        Assert.Equal(folders, result.PublishedDirectories);
        Assert.Equal(files, result.PublishedFiles);
        Assert.InRange(filesDuringScan, 1, files);
        Assert.Equal(0, remote.FolderCalls);
        Assert.Equal(folders, remote.FolderSizes.Sum());
        Assert.InRange(remote.FolderSizes.Max(), 2, 16);
        Assert.Equal(files, remote.BatchSizes.Sum());
        Assert.Equal(0, remote.IndividualPrepares);
        var seconds = clock.Elapsed.TotalSeconds;
        await f.Evidence("mixed-batches", new
        {
            folders, files, filesDuringScan, seconds, directoriesPerSecond = folders / seconds,
            filesPerSecond = files / seconds, MBPerSecond = files * 49152 / seconds / 1e6,
            folderSizes = remote.FolderSizes.ToArray(), batchSizes = remote.BatchSizes.ToArray()
        });
    }

    [Fact]
    public async Task LostDirectoryBatchReplyReusesOriginalIdsAfterReopen()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows native filesystem fixture"); return; }
        await using var f = await WindowsFreshCycleTests.Fixture.Create(new Stage3Clock());
        for (var i = 0; i < 16; i++) Directory.CreateDirectory(Path.Combine(f.Source, $"branch-{i}"));
        var remote = new BatchRemote(f.Remote)
        {
            ExecutionJobs = true, ParallelJobs = 2, SingleRequest = true, FolderBatches = true, LoseFolderReply = true
        };
        string scope;
        await using (var engine = await OpenBatchEngine(f, remote))
        {
            scope = engine.ScopeId;
            Assert.True(await engine.EnableSmallFileBatchQualificationAsync(Ct));
            var failed = await engine.InitialSyncAsync(Ct);
            Assert.NotNull(failed.Error);
            Assert.InRange(remote.FolderSizes.Max(), 2, 16);
        }
        var originals = await f.Scalar("SELECT json_group_array(operation_id) FROM (SELECT operation_id FROM local_cycle_work ORDER BY work_no)");
        remote.LoseFolderReply = false;
        await using var resumed = await OpenBatchEngine(f, remote, resume: true);
        Assert.Equal(scope, resumed.ScopeId);
        var recovered = await f.FreshWhenDueAsync(resumed, Ct);
        Assert.Null(recovered.Error);
        Assert.Equal(16L, await f.Scalar("SELECT count(*) FROM local_cycle_work WHERE phase=5 AND result_json IS NOT NULL"));
        Assert.Equal(originals, await f.Scalar("SELECT json_group_array(operation_id) FROM (SELECT operation_id FROM local_cycle_work ORDER BY work_no)"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledEnumerationKeepsItsPublishedDirectoriesAndRestartsWithFreshProof(bool ownerExitedBeforeCancellation)
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows native filesystem fixture"); return; }
        await using var f = await WindowsFreshCycleTests.Fixture.Create(new Stage3Clock());
        for (var i = 0; i < 32; i++) Directory.CreateDirectory(Path.Combine(f.Source, $"branch-{i}"));
        var remote = new BatchRemote(f.Remote)
        {
            ExecutionJobs = true, ParallelJobs = 2, SingleRequest = true, FolderBatches = true
        };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int branches = 0;
        await using (var engine = await WindowsFreshSyncEngine.OpenAsync(Options, f.Store, f.Source,
            Path.Combine(f.Directory, "spool"), Config(f), remote, new(MinimumFreeDiskBytes: 0),
            observer: async (o, ct) =>
            {
                if (o.Stage == WindowsCycleStage.DirectoryPublished) published.TrySetResult();
                if (o.Stage == WindowsCycleStage.BranchEnumerated && ++branches == 3)
                {
                    await published.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                    stop.Cancel();
                }
            }, cancellationToken: Ct))
        {
            Assert.True(await engine.EnableSmallFileBatchQualificationAsync(Ct));
            var interrupted = await engine.InitialSyncAsync(stop.Token);
            Assert.NotNull(interrupted.Error);
            Assert.True(interrupted.PublishedDirectories > 0);
        }
        if (ownerExitedBeforeCancellation)
        {
            // Reproduce the earlier client's persisted interrupted state on this
            // disposable fixture only, before the next owner opens the database.
            await f.Scalar("UPDATE local_coherence_roots SET status=0,error=NULL WHERE status=2; UPDATE local_namespace_candidates SET status=0,error=NULL WHERE status=2");
        }
        const string publishedIds = "SELECT json_group_array(operation_id) FROM (SELECT operation_id FROM local_cycle_work WHERE phase=5 AND result_json IS NOT NULL ORDER BY work_no)";
        var original = await f.Scalar(publishedIds);
        await using var resumed = await OpenBatchEngine(f, remote, resume: true);
        Assert.False(resumed.HasRetainedAnchor);
        var recovered = await f.Scalar(publishedIds);
        Assert.All(System.Text.Json.JsonSerializer.Deserialize<string[]>((string)original!)!, id =>
            Assert.Contains(id, (string)recovered!));
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM local_cycle_work WHERE phase=4"));
        var result = await resumed.InitialSyncAsync(Ct);
        Assert.Null(result.Error);
        Assert.Equal(0, result.Conflicts);
        Assert.Equal(32L, await f.Scalar("SELECT count(*) FROM local_cycle_files WHERE scope_id IN (SELECT scope_id FROM local_cycle_active) AND remote_node IS NOT NULL"));
    }
}
