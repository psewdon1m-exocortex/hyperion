using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class CoherencePageNodeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Progress(IntPtr state);
    [DllImport("e_sqlite3", CallingConvention = CallingConvention.Cdecl)]
    private static extern void sqlite3_progress_handler(IntPtr database, int instructions, Progress? callback, IntPtr state);

    private static object Page(SqliteConnection connection, SqliteTransaction transaction, bool parents = false)
    {
        var type = typeof(HyperionStateStore).GetNestedType("CoherencePageNodes", BindingFlags.NonPublic)!;
        return Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [connection, transaction, "cohere", parents, null], null)!;
    }

    private static async Task<object?> Read(object page, ushort major, string wire, CancellationToken ct)
    {
        var boxed = page.GetType().GetMethod("ReadAsync")!.Invoke(page, [major, wire, ct])!;
        var task = (Task)boxed.GetType().GetMethod("AsTask")!.Invoke(boxed, null)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task);
    }

    private static async Task Execute(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static Task Nodes(SqliteConnection connection) => Execute(connection,
        "CREATE TABLE local_coherence_nodes(coherence_id TEXT,node_id TEXT,created INTEGER,kind INTEGER,wire64 TEXT,PRIMARY KEY(coherence_id,node_id));" +
        "CREATE UNIQUE INDEX test_coherence_wire ON local_coherence_nodes(coherence_id,wire64)");

    [Theory]
    [InlineData((ushort)2)]
    [InlineData((ushort)3)]
    public async Task RepeatedHitsAndMissesAvoidDatabaseWorkAndStillHonorCancellation(ushort major)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Ct);
        await Nodes(connection);
        await Execute(connection, "INSERT INTO local_coherence_nodes VALUES('cohere','11111111111111111111111111111111',7,0,'1111111111111111')");
        using var transaction = connection.BeginTransaction();
        var page = Page(connection, transaction);
        long instructions = 0;
        Progress progress = _ => { instructions++; return 0; };
        sqlite3_progress_handler(connection.Handle!.DangerousGetHandle(), 1, progress, IntPtr.Zero);
        try
        {
            var wire = major == 2 ? "1111111111111111" : "11111111111111111111111111111111";
            var first = await Read(page, major, wire, Ct);
            Assert.NotNull(first);
            var afterFirst = instructions;
            Assert.True(afterFirst > 0);
            for (var n = 0; n < 100; n++) Assert.Same(first, await Read(page, major, wire, Ct));
            Assert.Equal(afterFirst, instructions);
            var absent = major == 2 ? "ffffffffffffffff" : "ffffffffffffffffffffffffffffffff";
            Assert.Null(await Read(page, major, absent, Ct));
            var afterMiss = instructions;
            Assert.True(afterMiss > afterFirst);
            for (var n = 0; n < 100; n++) Assert.Null(await Read(page, major, absent, Ct));
            Assert.Equal(afterMiss, instructions);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(page, major, wire, cancelled.Token));
            Assert.Equal(afterMiss, instructions);
        }
        finally
        {
            sqlite3_progress_handler(connection.Handle!.DangerousGetHandle(), 0, null, IntPtr.Zero);
            GC.KeepAlive(progress);
        }
    }

    [Fact]
    public async Task NewPageRechecksPriorAbsenceAndKeepsV2AndV3AliasesDistinct()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Ct);
        await Nodes(connection);
        const string wire = "1111111111111111";
        const string first = "11111111111111111111111111111111";
        const string second = "11111111111111112222222222222222";
        using (var transaction = connection.BeginTransaction())
            Assert.Null(await Read(Page(connection, transaction), 2, wire, Ct));
        await Execute(connection, $"INSERT INTO local_coherence_nodes VALUES('cohere','{first}',1,0,'{wire}');" +
            $"INSERT INTO local_coherence_nodes VALUES('cohere','{second}',2,1,'2222222222222222')");
        using (var transaction = connection.BeginTransaction())
        {
            var page = Page(connection, transaction);
            var v2 = (await Read(page, 2, wire, Ct))!;
            var v3 = (await Read(page, 3, second, Ct))!;
            Assert.Equal(first, v2.GetType().GetProperty("Id")!.GetValue(v2));
            Assert.Equal(second, v3.GetType().GetProperty("Id")!.GetValue(v3));
            Assert.NotSame(v2, v3);
        }
    }

    [Fact]
    public async Task NewPageSeesParentPromotionAndRetainsAliasAmbiguityRefusal()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Ct);
        var schema = (Dictionary<string, string>)typeof(HyperionStateStore)
            .GetField("ParentReconcileSchema", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        foreach (var sql in schema.Values) await Execute(connection, sql);
        await Nodes(connection);
        await Execute(connection, "CREATE TABLE local_cycle_scopes(scope_id TEXT PRIMARY KEY,coherence_id TEXT NOT NULL);INSERT INTO local_cycle_scopes VALUES('scope','cohere')");
        foreach (var plan in new[] { "current", "pending", "other" })
        {
            var parent = plan == "other" ? "other-parent" : "parent";
            await Execute(connection, $"INSERT INTO local_parent_reconcile_plans(plan_id,root_key,scope_id,coherence_id,owner_epoch,revision,gap,journal,start_usn,cut_usn,status) VALUES('{plan}','root','scope','cohere',1,0,0,'journal',100,200,{(plan == "pending" ? 0 : 3)});" +
                $"INSERT INTO local_parent_reconcile_parents(plan_id,node_id,path,created,claim) VALUES('{plan}','{parent}','parent',1,'claim');" +
                $"INSERT INTO local_parent_reconcile_entries(plan_id,parent_id,node_id,name,canonical,created,kind,size,wire64,path) VALUES('{plan}','{parent}','11111111111111111111111111111111','file','file',{(plan == "pending" ? 2 : 1)},0,1,'1111111111111111','parent/file')");
        }
        await Execute(connection, "INSERT INTO local_parent_reconcile_versions VALUES('cohere','parent','current','pending')");
        using (var transaction = connection.BeginTransaction())
        {
            var found = (await Read(Page(connection, transaction, true), 2, "1111111111111111", Ct))!;
            Assert.Equal(1L, found.GetType().GetProperty("Created")!.GetValue(found));
        }
        await Execute(connection, "UPDATE local_parent_reconcile_plans SET status=3 WHERE plan_id='pending'");
        using (var transaction = connection.BeginTransaction())
        {
            var found = (await Read(Page(connection, transaction, true), 2, "1111111111111111", Ct))!;
            Assert.Equal(2L, found.GetType().GetProperty("Created")!.GetValue(found));
        }
        await Execute(connection, "INSERT INTO local_parent_reconcile_versions VALUES('cohere','other-parent','other',NULL)");
        using (var transaction = connection.BeginTransaction())
        {
            var page = Page(connection, transaction, true);
            for (var n = 0; n < 2; n++)
            {
                var failure = await Assert.ThrowsAsync<LocalSourceGapException>(() => Read(page, 2, "1111111111111111", Ct));
                Assert.Equal("ParentAliasAmbiguity", failure.Code);
            }
        }
    }

    [Fact]
    public async Task IdentityStorageCannotGrowBeyondTheTwoAddressesOfOneReplayPage()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Ct);
        await Nodes(connection);
        using var transaction = connection.BeginTransaction();
        var page = Page(connection, transaction);
        for (var n = 0; n < 512; n++) Assert.Null(await Read(page, 3, n.ToString("x32"), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(page, 3, (512).ToString("x32"), Ct));
    }
}
