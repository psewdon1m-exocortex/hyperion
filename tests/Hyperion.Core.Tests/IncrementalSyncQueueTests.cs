using Xunit;

namespace Hyperion.Core.Tests;

public sealed class IncrementalSyncQueueTests
{
    private sealed class DelayClock : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = DateTimeOffset.UnixEpoch.AddDays(1);
        public override DateTimeOffset GetUtcNow() => Current;
    }

    [Fact]
    public async Task SyncDelayCoalescesByPathAcrossRestartWithoutPostponingNeighbors()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "queue.db");
        var clock = new DelayClock();
        var roots = new Dictionary<string, (string, bool)> { ["delayed"] = ("source", true), ["normal"] = ("other", true) };
        var delays = new Dictionary<string, int> { ["delayed"] = 3600 };
        var initialDue = clock.Current.AddHours(1).ToUnixTimeMilliseconds();
        await using (var queue = await IncrementalSyncQueue.OpenAsync(file, clock, ct))
        {
            await queue.ConfigureAsync(roots, ct, delays);
            await queue.EnqueueAsync("delayed", 1, ["busy", "stable"], ct: ct);
            await queue.EnqueueAsync("normal", 1, ["now"], ct: ct);
            var immediate = Assert.Single(await queue.PeekAsync(ct: ct));
            Assert.Equal("now", immediate.Path);
            await queue.AcknowledgeAsync(immediate, ct);
            clock.Current = clock.Current.AddMinutes(45);
            await queue.EnqueueAsync("delayed", 1, ["busy", "busy"], ct: ct);
            await queue.EnqueueAsync("delayed", 1, ["busy", "stable"], audit: true, ct: ct);
            Assert.Empty(await queue.PeekAsync(ct: ct));
            Assert.Equal(2, (await queue.RootsAsync(ct)).Single(r => r.MappingId == "delayed").Pending);
        }
        await using (var queue = await IncrementalSyncQueue.OpenAsync(file, clock, ct))
        {
            await queue.ConfigureAsync(roots, ct, delays);
            await queue.RequireAuditAsync("delayed", ct);
            Assert.Equal(initialDue, await queue.NextPathDueAsync("delayed", ct));
            Assert.Equal(initialDue, (await queue.RootsAsync(ct)).Single(r => r.MappingId == "delayed").AuditDueMilliseconds);
            clock.Current = clock.Current.AddMinutes(15);
            var stable = Assert.Single(await queue.PeekAsync(ct: ct));
            Assert.Equal("stable", stable.Path);
            await queue.AcknowledgeAsync(stable, ct);
            clock.Current = clock.Current.AddMinutes(44).AddSeconds(59);
            Assert.Empty(await queue.PeekAsync(ct: ct));
            clock.Current = clock.Current.AddSeconds(1);
            var busy = Assert.Single(await queue.PeekAsync(ct: ct));
            Assert.Equal("busy", busy.Path);
            await queue.EnqueueAsync("delayed", 1, ["busy"], ct: ct);
            Assert.False(await queue.AcknowledgeAsync(busy, ct));
            Assert.Empty(await queue.PeekAsync(ct: ct));
            await queue.RunNowAsync("delayed", ct);
            Assert.Equal("busy", Assert.Single(await queue.PeekAsync(ct: ct)).Path);
            await queue.ConfigureAsync(roots, ct, new Dictionary<string, int> { ["delayed"] = 1 });
            Assert.False(await queue.EnqueueAsync("delayed", 1, ["stale"], ct: ct));
            Assert.Empty(await queue.PeekAsync(ct: ct));
        }
    }

    [Fact]
    public async Task SyncDelayManualInventoryAdmitsLateReplayOnlyForAnExplicitCheck()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "queue.db");
        var clock = new DelayClock();
        await using var queue = await IncrementalSyncQueue.OpenAsync(file, clock, ct);
        await queue.ConfigureAsync(new Dictionary<string, (string, bool)> { ["one"] = ("source", true) }, ct,
            new Dictionary<string, int> { ["one"] = 3600 });
        await queue.RunNowAsync("one", ct);
        var epoch = await queue.BeginAuditAsync("one", 1, ct);
        await queue.EnqueueAsync("one", 1, ["replayed"], ct: ct);
        await queue.EnqueueAsync("one", 1, ["replayed"], audit: true, ct: ct, forceAudit: true);
        await queue.FinishAuditBuildAsync("one", 1, epoch, ct);
        var admitted = Assert.Single(await queue.PeekAsync(ct: ct));
        Assert.Equal("replayed", admitted.Path);
        await queue.EnqueueAsync("one", 1, ["replayed"], ct: ct);
        Assert.False(await queue.AcknowledgeAsync(admitted, ct));
        Assert.Empty(await queue.PeekAsync(ct: ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedSyncDelaySchedulesInitialVerificationBeforeLaterChanges(bool interrupted)
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "queue.db");
        var clock = new DelayClock();
        var roots = new Dictionary<string, (string, bool)> { ["one"] = ("source", true) };
        await using var queue = await IncrementalSyncQueue.OpenAsync(file, clock, ct);
        await queue.ConfigureAsync(roots, ct);
        var epoch = await queue.BeginAuditAsync("one", 1, ct);
        await queue.FinishAuditBuildAsync("one", 1, epoch, ct);
        if (!interrupted) await queue.CompleteAuditAsync("one", 1, epoch, null, ct);
        await queue.ConfigureAsync(roots, ct, new Dictionary<string, int> { ["one"] = 3600 });
        var due = clock.Current.AddHours(1).ToUnixTimeMilliseconds();
        clock.Current = clock.Current.AddMinutes(15);
        await queue.EnqueueAsync("one", 2, ["busy"], ct: ct);
        Assert.Equal(due, await queue.NextDueAsync(ct));
        clock.Current = clock.Current.AddMinutes(45);
        Assert.Empty(await queue.PeekAsync(ct: ct));
        Assert.Equal(due, Assert.Single(await queue.RootsAsync(ct)).AuditDueMilliseconds);
        await queue.RequireAuditAsync("one", ct, settled: true);
        var next = await queue.BeginAuditAsync("one", 2, ct);
        await queue.EnqueueAsync("one", 2, ["busy", "stable"], audit: true, ct: ct);
        await queue.FinishAuditBuildAsync("one", 2, next, ct);
        var stable = Assert.Single(await queue.PeekAsync(ct: ct));
        Assert.Equal("stable", stable.Path);
        await queue.AcknowledgeAsync(stable, ct);
        Assert.Empty(await queue.PeekAsync(ct: ct));
        clock.Current = clock.Current.AddMinutes(15);
        Assert.Equal("busy", Assert.Single(await queue.PeekAsync(ct: ct)).Path);
    }

    [Fact]
    public async Task CapacityAccountingSurvivesDuplicatePathsRollbackAndRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), "hyperion-capacity-" + Guid.NewGuid().ToString("N"), "queue.db");
        var roots = new Dictionary<string, (string, bool)> { ["one"] = ("source", true), ["two"] = ("other", true) };
        await using (var queue = await IncrementalSyncQueue.OpenAsync(path, ct: ct))
        {
            await queue.ConfigureAsync(roots, ct);
            await queue.EnqueueAsync("one", 1, ["folder/файл", "folder/файл"], audit: true, ct: ct);
            await queue.EnqueueAsync("two", 1, ["other"], ct: ct);
            var epoch = await queue.BeginAuditAsync("one", 1, ct);
            await queue.SaveAuditMembersAsync("one", 1, epoch, [("folder/файл", false)], ct);
            await Assert.ThrowsAsync<ArgumentException>(() => queue.SaveAuditMembersAsync("one", 1, epoch,
                [("rolled-back", false), ("../invalid", false)], ct));
            Assert.Single(await queue.ReadAuditMembersAsync("one", epoch, ct: ct));
            Assert.All(await queue.RootsAsync(ct), root => Assert.Equal(1, root.Pending));
        }
        await using (var queue = await IncrementalSyncQueue.OpenAsync(path, ct: ct))
        {
            await queue.ConfigureAsync(roots, ct);
            Assert.All(await queue.RootsAsync(ct), root => Assert.Equal(1, root.Pending));
            var next = Assert.Single(await queue.PeekAsync(ct: ct));
            Assert.Equal("two", next.MappingId);
            Assert.True(await queue.AcknowledgeAsync(next, ct));
            Assert.True(await queue.DisableAsync("one", ct));
            Assert.All(await queue.RootsAsync(ct), root => Assert.Equal(0, root.Pending));
            Assert.Empty(await queue.ReadAuditMembersAsync("one", 1, ct: ct));
        }
    }

    [Fact]
    public async Task OptionalPeriodicAuditCannotSuppressMandatoryAuditOrDeferredPathDeadline()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), "neptune-inc-policy-" + Guid.NewGuid().ToString("N"), "queue.db");
        await using var queue = await IncrementalSyncQueue.OpenAsync(path, ct: ct);
        await queue.ConfigureAsync(new Dictionary<string, (string, bool)> { ["one"] = ("source", true) }, ct);
        Assert.False(await queue.SetPeriodicAuditDueAsync("one", 1, long.MaxValue, ct));
        var epoch = await queue.BeginAuditAsync("one", 1, ct);
        await queue.FinishAuditBuildAsync("one", 1, epoch, ct);
        Assert.True(await queue.CompleteAuditAsync("one", 1, epoch, null, ct));
        Assert.Equal(long.MaxValue, await queue.NextDueAsync(ct));
        var due = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds();
        Assert.True(await queue.SetPeriodicAuditDueAsync("one", 1, due, ct));
        Assert.Equal(due, await queue.NextDueAsync(ct));
        await queue.RequireAuditAsync("one", ct);
        Assert.False(await queue.SetPeriodicAuditDueAsync("one", 1, long.MaxValue, ct));
        await queue.EnqueueAsync("one", 1, ["retry"], ct: ct);
        var item = Assert.Single(await queue.PeekAsync(ct: ct));
        await queue.DeferAsync(item, TimeSpan.FromSeconds(30), ct);
        Assert.InRange((await queue.NextDueAsync(ct))!.Value, DateTimeOffset.UtcNow.AddSeconds(25).ToUnixTimeMilliseconds(), DateTimeOffset.UtcNow.AddSeconds(31).ToUnixTimeMilliseconds());
        Assert.True(Assert.Single(await queue.RootsAsync(ct)).AuditRequired);
    }

    [Fact]
    public async Task RecoveryRequiredRootStaysDurableAndVisibleWhileNeighborCanRun()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), "neptune-inc-review-" + Guid.NewGuid().ToString("N"), "queue.db");
        var roots = new Dictionary<string, (string, bool)> { ["blocked"] = ("source", true), ["neighbor"] = ("other", true) };
        await using (var queue = await IncrementalSyncQueue.OpenAsync(path, ct: ct))
        {
            await queue.ConfigureAsync(roots, ct);
            await queue.EnqueueAsync("blocked", 1, ["precious"], ct: ct); await queue.EnqueueAsync("neighbor", 1, ["ready"], ct: ct);
            await queue.RequireOriginalRecoveryAsync("blocked", 1, ct);
            Assert.Equal("neighbor", Assert.Single(await queue.PeekAsync(ct: ct)).MappingId);
        }
        await using (var queue = await IncrementalSyncQueue.OpenAsync(path, ct: ct))
        {
            await queue.ConfigureAsync(roots, ct); await queue.RequireAuditAsync("blocked", ct);
            var blocked = (await queue.RootsAsync(ct)).Single(root => root.MappingId == "blocked");
            Assert.True(blocked.Enabled); Assert.Equal(1, blocked.Pending); Assert.Equal("RecoveryRequired", blocked.BlockReason);
            Assert.Equal("neighbor", Assert.Single(await queue.PeekAsync(ct: ct)).MappingId);
        }
    }

    [Fact]
    public async Task NewerEventSurvivesOldAcknowledgementAndRestartAndLifecycleGeneration()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "neptune-inc-queue-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "queue.db");
        IncrementalPathWork old;
        await using (var queue = await IncrementalSyncQueue.OpenAsync(path, ct: ct))
        {
            await queue.ConfigureAsync(new Dictionary<string, (string, bool)> { ["one"] = ("source", true), ["two"] = ("other", true) }, ct);
            var generation = (await queue.RootsAsync(ct)).Single(root => root.MappingId == "one").Generation;
            await queue.EnqueueAsync("one", generation, ["file"], ct: ct);
            old = Assert.Single(await queue.PeekAsync(ct: ct));
            await queue.EnqueueAsync("one", generation, ["file"], ct: ct);
            Assert.False(await queue.AcknowledgeAsync(old, ct));
            Assert.Throws<IOException>(() => IncrementalSyncQueue.OpenAsync(path, ct: ct).GetAwaiter().GetResult());
        }
        await using (var queue = await IncrementalSyncQueue.OpenAsync(path, ct: ct))
        {
            var restored = Assert.Single(await queue.PeekAsync(ct: ct));
            Assert.True(restored.Revision > old.Revision);
            await queue.ConfigureAsync(new Dictionary<string, (string, bool)> { ["one"] = ("source", false), ["two"] = ("other", true) }, ct);
            Assert.False(await queue.AcknowledgeAsync(restored, ct));
            Assert.False(await queue.EnqueueAsync("one", restored.Generation, ["stale"], ct: ct));
            await queue.ConfigureAsync(new Dictionary<string, (string, bool)> { ["one"] = ("source", true), ["two"] = ("other", true) }, ct);
            var generation = (await queue.RootsAsync(ct)).Single(root => root.MappingId == "one").Generation;
            Assert.True(generation > restored.Generation);
            Assert.Empty(await queue.PeekAsync(ct: ct));
            await queue.EnqueueAsync("one", generation, ["file"], ct: ct);
            var current = Assert.Single(await queue.PeekAsync(ct: ct));
            Assert.True(current.Revision > restored.Revision);
            Assert.True(await queue.AcknowledgeAsync(current, ct));
        }
    }

    [Fact]
    public async Task ForegroundOvertakes100kAuditAndAuditTurnAndOtherRootRemainAvailable()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), "neptune-inc-100k-" + Guid.NewGuid().ToString("N"), "queue.db");
        await using var queue = await IncrementalSyncQueue.OpenAsync(path, ct: ct);
        await queue.ConfigureAsync(new Dictionary<string, (string, bool)> { ["one"] = ("source", true), ["two"] = ("other", true) }, ct);
        for (var offset = 0; offset < 100_000; offset += 500)
            Assert.True(await queue.EnqueueAsync("one", 1, Enumerable.Range(offset, 500).Select(index => $"d{index / 1000}/f{index:D6}").ToArray(), audit: true, ct: ct));
        await queue.EnqueueAsync("one", 1, ["urgent"], ct: ct);
        await queue.EnqueueAsync("two", 1, ["neighbor"], ct: ct);
        var first = Assert.Single(await queue.PeekAsync(ct: ct));
        Assert.False(first.Audit);
        var second = Assert.Single(await queue.PeekAsync(ct: ct));
        Assert.False(second.Audit);
        Assert.NotEqual(first.MappingId, second.MappingId);
        var audit = Assert.Single(await queue.PeekAsync(auditTurn: true, limit: 1, ct: ct));
        Assert.True(audit.Audit);
        Assert.Equal(100_002, (await queue.RootsAsync(ct)).Sum(root => root.Pending));
    }

    [Fact]
    public async Task AuditDeadlineStartsAfterCompletionAndChangedOrIncompleteAuditCannotComplete()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), "neptune-inc-audit-" + Guid.NewGuid().ToString("N"), "queue.db");
        await using var queue = await IncrementalSyncQueue.OpenAsync(path, ct: ct);
        await queue.ConfigureAsync(new Dictionary<string, (string, bool)> { ["one"] = ("source", true) }, ct);
        var epoch = await queue.BeginAuditAsync("one", 1, ct);
        Assert.False(await queue.CompleteAuditAsync("one", 1, epoch, TimeSpan.FromMinutes(30), ct));
        await queue.SaveAuditMembersAsync("one", 1, epoch, [("file", false)], ct);
        await queue.EnqueueAsync("one", 1, ["file"], audit: true, ct: ct);
        await queue.FinishAuditBuildAsync("one", 1, epoch, ct);
        Assert.False(await queue.CompleteAuditAsync("one", 1, epoch, TimeSpan.FromMinutes(30), ct));
        await queue.AcknowledgeAsync(Assert.Single(await queue.PeekAsync(ct: ct)), ct);
        await queue.RequireAuditAsync("one", ct);
        Assert.False(await queue.CompleteAuditAsync("one", 1, epoch, TimeSpan.FromMinutes(30), ct));
        epoch = await queue.BeginAuditAsync("one", 1, ct);
        await queue.FinishAuditBuildAsync("one", 1, epoch, ct);
        var before = DateTimeOffset.UtcNow;
        Assert.True(await queue.CompleteAuditAsync("one", 1, epoch, TimeSpan.FromMinutes(30), ct));
        var root = Assert.Single(await queue.RootsAsync(ct));
        Assert.InRange(root.AuditDueMilliseconds, before.AddMinutes(30).ToUnixTimeMilliseconds(), DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeMilliseconds());
        await queue.RequireAuditAsync("one", ct);
        Assert.Equal(0, Assert.Single(await queue.RootsAsync(ct)).AuditDueMilliseconds);
        var nextEpoch = await queue.BeginAuditAsync("one", 1, ct);
        Assert.True(nextEpoch > epoch);
        Assert.False(await queue.CompleteAuditAsync("one", 1, epoch, TimeSpan.FromMinutes(30), ct));
    }

    [Fact]
    public async Task BatchedHistoricalAcknowledgementCannotEraseNewerOrDisabledWork()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), "neptune-inc-ack-batch-" + Guid.NewGuid().ToString("N"), "queue.db");
        await using var queue = await IncrementalSyncQueue.OpenAsync(path, ct: ct);
        await queue.ConfigureAsync(new Dictionary<string, (string, bool)> { ["one"] = ("source", true) }, ct);
        await queue.EnqueueAsync("one", 1, ["same", "changed", "done"], audit: true, ct: ct);
        var captured = await queue.PeekAsync(ct: ct);
        await queue.EnqueueAsync("one", 1, ["changed"], ct: ct);
        var acknowledgements = await queue.AcknowledgeBatchAsync(captured, ct);
        Assert.Equal(new[] { true, false, true }, acknowledgements);
        var newer = Assert.Single(await queue.PeekAsync(ct: ct)); Assert.Equal("changed", newer.Path);
        await queue.DisableAsync("one", ct);
        Assert.Equal(new[] { false }, await queue.AcknowledgeBatchAsync([newer], ct));
    }
}
