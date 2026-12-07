using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class WindowsSyncProgressCadenceTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(double seconds) => _ticks += TimeSpan.FromSeconds(seconds).Ticks;
    }

    private static WindowsSyncProgress Work(long done) => new("open-node", 1, 2,
        new(SyncProgressStage.Syncing, done, 4834, done, Revision: 1)) { Activity = "audit" };

    [Fact]
    public void BatchedAuditProgressLearnsEtaDespiteFrequentUnchangedUiRefreshes()
    {
        var clock = new Clock();
        var display = new WindowsSyncProgressDisplay(clock);
        display.Begin();
        display.Update(Work(0));
        for (var batch = 1; batch <= 20; batch++)
        {
            // Hashing/metadata completes in batches; UI refreshes do not imply
            // that each file is separately acknowledged during the request.
            for (var tick = 0; tick < 80; tick++)
            {
                clock.Advance(.175);
                display.Update(Work((batch - 1) * 128));
                display.Update(Work((batch - 1) * 128)); // footer/title/tray reads
            }
            var result = display.Update(Work(batch * 128));
            if (batch >= 3)
            {
                Assert.Contains("ETA ≈", result.Eta);
                Assert.Contains("this mirror", result.Eta);
                Assert.Equal(batch * 128d / 4834 * 100, result.Percent!.Value, 6);
            }
            if (batch == 3) Assert.Equal("ETA ≈ 8 min 7 s · this mirror", result.Eta);
        }
    }

    [Fact]
    public void LearnedBatchCadenceStillHidesEtaOnLongSilenceAndWarmsUpAfterRecovery()
    {
        var clock = new Clock();
        var estimator = new SyncProgressEstimator(clock);
        var work = Work(0).Work;
        estimator.Update(work);
        for (var batch = 1; batch <= 3; batch++)
        {
            clock.Advance(14);
            work = Work(batch * 128).Work;
            Assert.Equal(batch == 3, estimator.Update(work).Remaining is not null);
        }
        clock.Advance(41);
        var beforeStall = estimator.Update(work);
        Assert.NotNull(beforeStall.Remaining);
        clock.Advance(2);
        Assert.Null(estimator.Update(work).Remaining);
        // A stall cannot turn the following128 confirmations into an
        // instantaneous transfer or reuse the old ETA without fresh samples.
        for (var batch = 4; batch <= 6; batch++)
        {
            clock.Advance(14);
            work = Work(batch * 128).Work;
            Assert.Equal(batch == 6, estimator.Update(work).Remaining is not null);
        }
    }

    [Fact]
    public void AdaptiveFreshnessNeverExceedsOneMinute()
    {
        var clock = new Clock();
        var estimator = new SyncProgressEstimator(clock);
        estimator.Update(Work(0).Work);
        for (var batch = 1; batch <= 3; batch++)
        {
            clock.Advance(30);
            estimator.Update(Work(batch * 128).Work);
        }
        Assert.NotNull(estimator.Update(Work(384).Work).Remaining);
        clock.Advance(61);
        Assert.Null(estimator.Update(Work(384).Work).Remaining);
    }

    [Fact]
    public void WaitingAndUnknownRemoteTraversalDiscardBatchEstimateImmediately()
    {
        var clock = new Clock();
        var display = new WindowsSyncProgressDisplay(clock);
        display.Begin();
        display.Update(Work(0));
        for (var batch = 1; batch <= 3; batch++)
        {
            clock.Advance(14);
            display.Update(Work(batch * 128));
        }
        Assert.Contains("ETA ≈", display.Update(Work(384)).Eta);
        Assert.Equal("ETA ∞", display.Update(Work(384) with { Work = new(SyncProgressStage.Waiting) }).Eta);
        Assert.Equal("ETA estimating…", display.Update(Work(384)).Eta);
        var remote = display.Update(Work(4834) with { Work = new(SyncProgressStage.CheckingRemoteFolders) });
        Assert.Contains("unavailable", remote.Eta);
        Assert.Null(remote.Percent);
        Assert.True(remote.Indeterminate);
    }
}
