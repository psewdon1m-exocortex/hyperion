using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class WindowsReadOnlyJournalRecoveryTests
{
    [Fact, Trait("Lane", "Live")]
    public async Task ActualRetainedNativeBacklogCatchesUpWithoutChangingOriginalsOrSubscription()
    {
        var input = Environment.GetEnvironmentVariable("HYPERION_RETAINED_EXTERNAL_CATCHUP");
        if (!OperatingSystem.IsWindows() || input is null) { Assert.Skip("Explicit private read-only native snapshot required"); return; }
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(input, Ct));
        var folder = Path.GetDirectoryName(input)!;
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var receipts = new List<object>();
        var suffix=Environment.ProcessId.ToString();
        string Hash(string path) { using var s = File.OpenRead(path); return Convert.ToHexStringLower(SHA256.HashData(s)); }
        foreach (var row in manifest.RootElement.GetProperty("rows").EnumerateArray())
        {
            var snapshot = Path.GetFullPath(row.GetProperty("snapshot").GetString()!);
            Assert.StartsWith(Path.GetFullPath(Path.Combine(folder, "private", "retained-native-snapshots01")) + Path.DirectorySeparatorChar, snapshot, StringComparison.OrdinalIgnoreCase);
            var hash = row.GetProperty("snapshotSHA256").GetString()!; Assert.Equal(hash, Hash(snapshot));
            var copy = Path.Combine(folder, "private", "replay-" + Guid.NewGuid().ToString("N") + "-" + Path.GetFileName(snapshot));
            Assert.False(File.Exists(copy)); File.Copy(snapshot, copy);
            var store = new HyperionStateStore(copy); var mapping = Assert.Single(await store.ListMappingsAsync(Ct));
            LocalSourceBinding binding;
            await using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                await c.OpenAsync(Ct); using var q = c.CreateCommand();
                q.CommandText = "SELECT r.binding_json FROM local_source_roots r JOIN local_source_active a ON a.root_key=r.root_key";
                binding = JsonSerializer.Deserialize<LocalSourceBinding>((string)(await q.ExecuteScalarAsync(Ct))!, options)!;
            }
            var timer = Stopwatch.StartNew(); var paths = new HashSet<string>(StringComparer.Ordinal); var ready = false; var advancing = 0; var verifying = 0;
            await using (var reader = await WindowsIncrementalChangeJournal.OpenAsync(copy, binding.ProfileId, mapping, Ct))
            {
                Assert.True(reader.Resumed);
                for (var poll = 0; poll < 512 && timer.Elapsed < TimeSpan.FromSeconds(600); poll++)
                {
                    var status = await reader.TransferStatusAsync((p, _) => { foreach (var path in p) paths.Add(path); return Task.FromResult(true); }, Ct);
                    await File.WriteAllTextAsync(Path.Combine(folder,"tests","retained-catchup-progress-"+suffix+".json"),JsonSerializer.Serialize(new{mapping=Path.GetFileName(mapping.LocalPath),poll,seconds=timer.Elapsed.TotalSeconds,reader.Diagnostic},options),Ct);
                    Assert.NotEqual(ReadOnlyNativeStatus.RequiresAudit, status);
                    if (status == ReadOnlyNativeStatus.Ready) { ready = true; break; }
                    if (status == ReadOnlyNativeStatus.Advancing) advancing++; else verifying++;
                    await Task.Delay(status == ReadOnlyNativeStatus.Advancing ? 25 : 2000, Ct);
                }
                Assert.True(ready, "The actual retained optional-reader history must qualify within the declared replay budget.");
                var state = await Session(reader).ReadStateAsync(Ct);
                Assert.True(state.Cursor.Valid); Assert.Equal(binding.SubscriptionGeneration, state.Binding.SubscriptionGeneration);
                Assert.Equal("Unknown", state.SourceCycle); Assert.Equal("Unknown", state.LocalCompleteness);
            }
            Assert.Equal(hash, Hash(snapshot));
            receipts.Add(new { snapshot, originalSnapshotSHA256 = hash, originalSnapshotUnchanged = true,
                generation = binding.SubscriptionGeneration, elapsedSeconds = timer.Elapsed.TotalSeconds, advancing, verifying,
                dirtyPathsHandedToDisposableSink = paths.Count, sourceContentWrites = false, productionHttpRequests = false,
                productionRecovered = false, result = "PASS_RETAINED_COPY_NATIVE_CATCHUP_ONLY" });
        }
        await File.WriteAllTextAsync(Path.Combine(folder, "tests", "retained-catchup-result-"+suffix+".json"), JsonSerializer.Serialize(receipts, new JsonSerializerOptions { WriteIndented = true }), Ct);
    }
}
