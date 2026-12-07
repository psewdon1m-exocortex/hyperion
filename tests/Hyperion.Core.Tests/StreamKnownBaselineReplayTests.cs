using System.Reflection;
using System.Text.Json;
using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class WindowsFreshCycleTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task KnownStreamBaselineLateWatcherHintDoesNotPublishAgain(bool parallel, bool allowUnknownAdoption)
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows native filesystem fixture"); return; }
        var clock = new Stage3Clock();
        await using var f = await Fixture.Create(clock);
        f.Remote.StreamEnabled = true;
        f.Remote.ParallelStreamEnabled = parallel;
        const string name = "late-stream.bin";
        var path = Path.Combine(f.Source, name);
        var bytes = new string('L', 65537);
        File.WriteAllText(path, bytes);
        var configuration = AnchoredConfiguration(f) with { AllowVerifiedEqualAdoption = allowUnknownAdoption };
        await using var engine = await WindowsFreshSyncEngine.ResumeOrOpenAsync(f.Store, f.Source,
            Path.Combine(f.Directory, "spool"), configuration, f.Remote,
            new(LargeFileThreshold: 4096, SpoolBytes: 32 * 1024 * 1024, MinimumFreeDiskBytes: 0), cancellationToken: Ct);
        var initial = await f.InitialWhenDueAsync(engine, Ct);
        Assert.Null(initial.Error);
        Assert.Equal(1, initial.PublishedFiles);
        var descriptor = f.Remote.CurrentFixtureNode(name);
        var prepares = f.Remote.Prepares;
        var completes = f.Remote.Completes;
        var parts = f.Remote.StreamSent.ToArray();
        var original = await f.Scalar("SELECT input_json FROM client_stream_operations");
        var session = (LocalSourceJournalSession)typeof(WindowsFreshSyncEngine)
            .GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engine)!;
        // A delayed watcher hint is not a new byte version. Keep the native
        // file untouched and use the same durable hint ingress as the watcher.
        await session.SaveEventHintsAsync(new[] { name }, false, Ct);
        clock.Advance(TimeSpan.FromSeconds(1));
        var repeat = await f.FreshWhenDueAsync(engine, Ct);
        await f.Evidence("known-stream-delayed-hint-" + parallel + "-" + allowUnknownAdoption,
            new { initial, repeat, original, prepares, completes, parts });
        Assert.Null(repeat.Error);
        Assert.Equal(0, repeat.PendingEntries);
        Assert.Equal(0, repeat.PublishedFiles);
        Assert.Equal(descriptor, f.Remote.CurrentFixtureNode(name));
        Assert.Equal(prepares, f.Remote.Prepares);
        Assert.Equal(completes, f.Remote.Completes);
        Assert.Equal(parts, f.Remote.StreamSent);
        Assert.Equal(original, await f.Scalar("SELECT input_json FROM client_stream_operations"));
        Assert.Equal(1L, await f.Scalar("SELECT COUNT(*) FROM client_stream_operations"));
        Assert.Equal(bytes, File.ReadAllText(path));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task KnownStreamBaselineDifferentBytesOrSizeCannotGrantEquality(bool parallel, bool differentSize)
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows native filesystem fixture"); return; }
        await using var f = await Fixture.Create(new Stage3Clock());
        f.Remote.StreamEnabled = true;
        f.Remote.ParallelStreamEnabled = parallel;
        const string name = "known-stream.bin";
        var path = Path.Combine(f.Source, name);
        File.WriteAllText(path, new string('L', 65537));
        await using var engine = await WindowsFreshSyncEngine.ResumeOrOpenAsync(f.Store, f.Source,
            Path.Combine(f.Directory, "spool"), AnchoredConfiguration(f), f.Remote,
            new(LargeFileThreshold: 4096, SpoolBytes: 32 * 1024 * 1024, MinimumFreeDiskBytes: 0), cancellationToken: Ct);
        Assert.Equal(1, (await f.InitialWhenDueAsync(engine, Ct)).PublishedFiles);
        var target = f.Remote.CurrentFixtureNode(name);
        var entry = JsonSerializer.Deserialize<LocalCycleEntry>((string)(await f.Scalar(
            "SELECT entry_json FROM local_cycle_work WHERE phase=5 LIMIT 1"))!, LocalCycleWire.Json)!;
        entry = entry with { BaselineJson = (string)(await f.Scalar("SELECT baseline FROM local_cycle_files WHERE kind=0"))!,
            Generation = entry.Generation with { Watcher = entry.Generation.Watcher + 1 } };
        var work = new LocalCycleWork(Guid.NewGuid().ToString("D"), engine.ScopeId, entry,
            LocalCycleWorkPhase.Queued, null, null, null, null, null, null, null, 0, null, null);
        var original = await f.Scalar("SELECT input_json FROM client_stream_operations");
        var prepares = f.Remote.Prepares;
        File.WriteAllText(path, new string('R', differentSize ? 65538 : 65537));
        var method = typeof(WindowsFreshSyncEngine).GetMethod("TryAdoptVerifiedEqualStreamAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var adopted = await (Task<bool>)method.Invoke(engine,
            new object[] { work, target, Path.Combine(f.Directory, "uncreated-equality-spool"), Ct })!;
        Assert.False(adopted);
        Assert.False(File.Exists(Path.Combine(f.Directory, "uncreated-equality-spool")));
        Assert.Equal(target, f.Remote.CurrentFixtureNode(name));
        Assert.Equal(prepares, f.Remote.Prepares);
        Assert.Equal(original, await f.Scalar("SELECT input_json FROM client_stream_operations"));
        Assert.Equal(1L, await f.Scalar("SELECT COUNT(*) FROM local_cycle_work"));
        Assert.Equal(new string('R', differentSize ? 65538 : 65537), File.ReadAllText(path));
    }
}
