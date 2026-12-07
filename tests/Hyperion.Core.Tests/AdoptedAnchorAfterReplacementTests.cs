using System.Text.Json;
using Microsoft.Data.Sqlite;
using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class JournalGapReplacementTests
{
    [Theory]
    [InlineData(1, "uninstalled")]
    [InlineData(2, "uninstalled")]
    [InlineData(3, "uninstalled")]
    [InlineData(2, "principal")]
    [InlineData(2, "native-binding")]
    [InlineData(2, "cycle")]
    [InlineData(2, "root")]
    public async Task AdoptedAnchorRemainsAvailableAfterInstalledJournalReplacements(int replacements, string corruption)
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows native filesystem fixture"); return; }
        await using var f = await WindowsFreshCycleTests.Fixture.Create();
        File.WriteAllText(Path.Combine(f.Source, "retained.txt"), "retained adopted original");
        await Medium(async () =>
        {
            await using (var initial = await WindowsFreshSyncEngine.OpenAsync(Options, f.Store, f.Source,
                Path.Combine(f.Directory, "spool"), Config(f) with { RemoteAnchorId = f.Remote.Binding.RootId },
                f.Remote, new(MinimumFreeDiskBytes: 10L << 30), cancellationToken: Ct))
                Assert.Null((await initial.InitialSyncAsync(Ct)).Error);
            var binding = f.Remote.Binding with { BindingVersion = Guid.NewGuid().ToString("D") };
            var artifact = JsonSerializer.Serialize(new
            {
                schema = "saturn.sync-adoption.v1", planId = Guid.NewGuid().ToString("D"),
                planSha256 = new string('a', 64), treeSha256 = new string('b', 64),
                binding = LocalCycleWire.BindingObject(binding),
                @namespace = new { codec = "legacy", policyHash = new string('c', 64) },
                device_id = f.Remote.Device, backend_identity = "local-test",
                qualification_receipt_sha256 = new string('d', 64)
            });
            var plan = await f.Store.PreviewServerBindingAsync(artifact, Ct);
            Assert.Empty(plan.Blockers);
            Assert.NotNull(plan.Configuration.RemoteAnchorId);
            await f.Store.ApplyServerBindingAsync(plan, Ct);
            f.Remote.AdoptFixtureBinding(binding);
            await using (var adopted = await WindowsFreshSyncEngine.ResumeOrOpenAsync(Options, f.Store, f.Source,
                Path.Combine(f.Directory, "spool"), plan.Configuration, f.Remote,
                new(MinimumFreeDiskBytes: 10L << 30), cancellationToken: Ct))
            {
                Assert.Equal(plan.NextScope, adopted.ScopeId);
                await Session(adopted).MarkGapAsync("JournalGap", Ct);
            }
            var before = await Snapshot(f, plan.NextScope);
            var current = plan.NextScope;
            for (var i = 0; i < replacements; i++)
            {
                await using var replacement = await Replace(f, new(Guid.NewGuid().ToString("N"), current), plan.Configuration);
                await replacement.QualifyJournalReplacementAsync(Ct);
                Assert.Equal(LocalJournalReplacementStatus.Installed, replacement.JournalReplacement!.Status);
                current = replacement.ScopeId;
                if (i + 1 < replacements) await Session(replacement).MarkGapAsync("JournalGap", Ct);
            }
            var prepares = f.Remote.Prepares;
            Assert.Equal(plan.Configuration.RemoteAnchorId,
                await f.Store.ReadAdoptedAnchorAsync(binding, plan.Namespace, new string('d', 64), Ct));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                f.Store.ReadAdoptedAnchorAsync(binding, plan.Namespace, new string('0', 64), Ct));
            Assert.Equal(prepares, f.Remote.Prepares);
            Assert.Equal(before, await Snapshot(f, plan.NextScope));

            // Broken authority or a noninstalled edge must never release the anchor.
            await using var db = new SqliteConnection("Data Source=" + f.Database + ";Pooling=False");
            await db.OpenAsync(Ct);
            await using var q = db.CreateCommand();
            q.Parameters.AddWithValue("$scope", plan.NextScope);
            q.Parameters.AddWithValue("$current", current);
            if (corruption == "principal")
            {
                var raw = JsonSerializer.Serialize(plan.Configuration with { CredentialScope = "another-principal" },
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));
                q.Parameters.AddWithValue("$raw", raw);
                q.Parameters.AddWithValue("$hash", Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(raw))));
                q.CommandText = "UPDATE local_cycle_scopes SET configuration=$raw,fingerprint=$hash WHERE scope_id=$scope";
            }
            else q.CommandText = corruption switch
            {
                "uninstalled" => "UPDATE local_cycle_replacement_requests SET status=2 WHERE original_scope=$scope",
                "native-binding" => "UPDATE local_source_roots SET binding_json=json_set(binding_json,'$.rootIncarnation',123) WHERE root_key=(SELECT root_key FROM local_cycle_scopes WHERE scope_id=$scope)",
                "cycle" => "UPDATE local_cycle_replacement_requests SET original_scope=$current WHERE original_scope=$scope",
                "root" => "UPDATE local_cycle_replacement_requests SET original_root=(SELECT root_key FROM local_cycle_scopes WHERE scope_id=$current) WHERE original_scope=$scope",
                _ => throw new InvalidOperationException()
            };
            Assert.Equal(1, await q.ExecuteNonQueryAsync(Ct));
            var refusedSnapshot = await Snapshot(f, plan.NextScope);
            string? refused = null;
            var error = await Record.ExceptionAsync(async () =>
            {
                refused = await f.Store.ReadAdoptedAnchorAsync(binding, plan.Namespace, new string('d', 64), Ct);
            });
            if (error is not null) Assert.IsType<InvalidDataException>(error);
            Assert.Null(refused);
            Assert.Equal(refusedSnapshot, await Snapshot(f, plan.NextScope));
            return true;
        });
    }
}
