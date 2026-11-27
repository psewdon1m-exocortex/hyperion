using System.Reflection;
using Microsoft.Data.Sqlite;
using Neptune.Core;
using Xunit;

namespace Neptune.Core.Tests;

public sealed class CoherenceNodePrefetchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Node = "11111111111111111111111111111111";
    private const string Wire = "1111111111111111";
    private static async Task Sql(SqliteConnection c, string sql)
    {
        await using var q = c.CreateCommand(); q.CommandText = sql; await q.ExecuteNonQueryAsync(Ct);
    }
    private static async Task<SqliteConnection> Database(bool parents)
    {
        var c = new SqliteConnection("Data Source=:memory:"); await c.OpenAsync(Ct);
        await Sql(c, "CREATE TABLE local_coherence_nodes(coherence_id TEXT,node_id TEXT,created INTEGER,kind INTEGER,wire64 TEXT,PRIMARY KEY(coherence_id,node_id));CREATE UNIQUE INDEX test_coherence_wire ON local_coherence_nodes(coherence_id,wire64)");
        if (parents)
        {
            var schema = (Dictionary<string,string>)typeof(NeptuneStateStore).GetField("ParentReconcileSchema", BindingFlags.NonPublic|BindingFlags.Static)!.GetValue(null)!;
            foreach (var sql in schema.Values) await Sql(c, sql);
            await Sql(c, "CREATE TABLE local_cycle_scopes(scope_id TEXT PRIMARY KEY,coherence_id TEXT NOT NULL);INSERT INTO local_cycle_scopes VALUES('scope','cohere')");
        }
        return c;
    }
    private static object Page(SqliteConnection c, SqliteTransaction t, bool parents)
    {
        var type = typeof(NeptuneStateStore).GetNestedType("CoherencePageNodes",BindingFlags.NonPublic)!;
        return Activator.CreateInstance(type,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic,null,[c,t,"cohere",parents,null],null)!;
    }
    private static Task Prime(object page, (ushort Major,string Wire)[] keys, CancellationToken ct) =>
        (Task)page.GetType().GetMethod("PrimeAsync")!.Invoke(page,[keys,ct])!;
    private static async Task<object?> Read(object page, ushort major, string wire, CancellationToken ct)
    {
        var boxed = page.GetType().GetMethod("ReadAsync")!.Invoke(page,[major,wire,ct])!;
        var task = (Task)boxed.GetType().GetMethod("AsTask")!.Invoke(boxed,null)!;
        await task; return task.GetType().GetProperty("Result")!.GetValue(task);
    }
    private static object? Field(object value,string name)=>value.GetType().GetProperty(name)!.GetValue(value);

    [Theory]
    [InlineData((ushort)2)]
    [InlineData((ushort)3)]
    public async Task ExactInt64HitsMissesAndCancellationStayBoundedToOnePage(ushort major)
    {
        await using var c=await Database(false);
        await Sql(c,$"INSERT INTO local_coherence_nodes VALUES('cohere','{Node}',9223372036854775806,1,'{Wire}')");
        var key=major==2?Wire:Node;
        using(var t=c.BeginTransaction())
        {
            var p=Page(c,t,false);
            var keys=new[]{(major,key)}.Concat(Enumerable.Range(0,511).Select(n=>(major,n.ToString(major==2?"x16":"x32")))).ToArray();
            await Prime(p,keys,Ct);
            var hit=(await Read(p,major,key,Ct))!;
            Assert.Equal(9223372036854775806L,Field(hit,"Created"));Assert.Equal(1,Field(hit,"Kind"));Assert.Equal(Node,Field(hit,"Id"));
            Assert.Null(await Read(p,major,keys[1].Item2,Ct));
            using var cancelled=new CancellationTokenSource();cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>Read(p,major,key,cancelled.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>Read(p,major,keys[1].Item2,cancelled.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>Read(p,major,new string('f',major==2?16:32),Ct));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>Prime(p,keys.Concat(new[]{(major,new string('e',major==2?16:32))}).ToArray(),Ct));
        }
        await Sql(c,$"UPDATE local_coherence_nodes SET created=44,kind=0 WHERE node_id='{Node}'");
        using(var t=c.BeginTransaction())
        {
            var p=Page(c,t,false);await Prime(p,[(major,key)],Ct);
            var fresh=(await Read(p,major,key,Ct))!;Assert.Equal(44L,Field(fresh,"Created"));Assert.Equal(0,Field(fresh,"Kind"));
        }
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("installed")]
    [InlineData("ambiguous")]
    [InlineData("fragmented")]
    [InlineData("v3")]
    public async Task FullParentPointerSelectionAndDeferredAmbiguitySurvivePrefetch(string mode)
    {
        await using var c=await Database(true);
        await Sql(c,"INSERT INTO local_coherence_nodes VALUES('cohere','22222222222222222222222222222222',999,0,'2222222222222222')");
        foreach(var plan in new[]{"current","pending","other"})
        {
            var parent=plan=="other"?"other-parent":"parent";
            var installed=plan!="pending"||mode is "installed" or "v3";
            await Sql(c,$"INSERT INTO local_parent_reconcile_plans(plan_id,root_key,scope_id,coherence_id,owner_epoch,revision,gap,journal,start_usn,cut_usn,status) VALUES('{plan}','root','scope','cohere',1,0,0,'journal',100,200,{(installed?3:0)});INSERT INTO local_parent_reconcile_parents(plan_id,node_id,path,created,claim) VALUES('{plan}','{parent}','parent',1,'claim');INSERT INTO local_parent_reconcile_entries(plan_id,parent_id,node_id,name,canonical,created,kind,size,wire64,path) VALUES('{plan}','{parent}','{Node}','file','file',{(plan=="pending"?2:1)},0,1,'{Wire}','parent/file')");
        }
        await Sql(c,"INSERT INTO local_parent_reconcile_versions VALUES('cohere','parent','current','pending')");
        if(mode=="ambiguous")await Sql(c,"INSERT INTO local_parent_reconcile_versions VALUES('cohere','other-parent','other',NULL)");
        if(mode=="fragmented")for(var n=0;n<65;n++)await Sql(c,$"INSERT INTO local_parent_reconcile_plans(plan_id,root_key,scope_id,coherence_id,owner_epoch,revision,gap,journal,start_usn,status) VALUES('extra-{n}','root','scope','cohere',1,0,0,'journal',100,3)");
        var major=(ushort)(mode=="v3"?3:2);var key=major==2?Wire:Node;
        using var t=c.BeginTransaction();var page=Page(c,t,true);
        await Prime(page,[(major,key),((ushort)3,"22222222222222222222222222222222"),((ushort)2,"ffffffffffffffff")],Ct);
        // A prefetched ambiguity must not throw before the caller reaches it.
        var baseHit=(await Read(page,3,"22222222222222222222222222222222",Ct))!;
        Assert.Equal(999L,Field(baseHit,"Created"));Assert.Null(await Read(page,2,"ffffffffffffffff",Ct));
        if(mode=="ambiguous")
        {
            var ex=await Assert.ThrowsAsync<LocalSourceGapException>(()=>Read(page,major,key,Ct));Assert.Equal("ParentAliasAmbiguity",ex.Code);
        }
        else
        {
            var hit=(await Read(page,major,key,Ct))!;
            Assert.Equal(mode is "installed" or "v3"?2L:1L,Field(hit,"Created"));Assert.Equal(Node,Field(hit,"Id"));
        }
    }

    [Fact]
    public async Task V2AndV3WireIdentitiesRemainDistinctInTheSamePrefetchedPage()
    {
        await using var c=await Database(false);
        const string second="11111111111111112222222222222222";
        await Sql(c,$"INSERT INTO local_coherence_nodes VALUES('cohere','{Node}',7,0,'{Wire}');INSERT INTO local_coherence_nodes VALUES('cohere','{second}',8,1,'2222222222222222')");
        using var t=c.BeginTransaction();var page=Page(c,t,false);await Prime(page,[((ushort)2,Wire),((ushort)3,second)],Ct);
        var v2=(await Read(page,2,Wire,Ct))!;var v3=(await Read(page,3,second,Ct))!;
        Assert.Equal(Node,Field(v2,"Id"));Assert.Equal(second,Field(v3,"Id"));Assert.Equal(7L,Field(v2,"Created"));Assert.Equal(8L,Field(v3,"Created"));
    }
}
