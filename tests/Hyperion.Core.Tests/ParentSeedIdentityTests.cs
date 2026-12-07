using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class ParentSeedIdentityTests
{
    private static CancellationToken Ct=>TestContext.Current.CancellationToken;
    private const string Root="aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",DirectoryId="11111111111111111111111111111111";
    private static string Wire(ushort major)=>major==2?DirectoryId[..16]:DirectoryId;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Progress(IntPtr state);
    [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)]
    private static extern void sqlite3_progress_handler(IntPtr db,int count,Progress? callback,IntPtr state);

    private static async Task<SqliteConnection> Create()
    {
        var c=new SqliteConnection("Data Source=:memory:");await c.OpenAsync(Ct);
        var schema=(Dictionary<string,string>)typeof(HyperionStateStore).GetField("ParentReconcileSchema",BindingFlags.NonPublic|BindingFlags.Static)!.GetValue(null)!;
        foreach(var sql in schema.Values)await Execute(c,sql);
        await Execute(c,"CREATE TABLE local_cycle_scopes(scope_id TEXT PRIMARY KEY,coherence_id TEXT NOT NULL);CREATE TABLE local_cycle_files(scope_id TEXT,node_id TEXT,kind INTEGER,phase INTEGER,path TEXT,created INTEGER);CREATE TABLE local_coherence_nodes(coherence_id TEXT,node_id TEXT,created INTEGER,kind INTEGER,wire64 TEXT,PRIMARY KEY(coherence_id,node_id));CREATE UNIQUE INDEX test_coherence_wire ON local_coherence_nodes(coherence_id,wire64);INSERT INTO local_cycle_scopes VALUES('scope','cohere')");
        await Execute(c,$"INSERT INTO local_coherence_nodes VALUES('cohere','{Root}',17,1,'{Root[..16]}');INSERT INTO local_coherence_nodes VALUES('cohere','{DirectoryId}',1,1,'{Wire(2)}');INSERT INTO local_cycle_files VALUES('scope','{DirectoryId}',1,0,'actual/parent',73)");
        return c;
    }
    private static async Task Execute(SqliteConnection c,string sql,SqliteTransaction? transaction=null)
    {await using var q=c.CreateCommand();q.Transaction=transaction;q.CommandText=sql;await q.ExecuteNonQueryAsync(Ct);}
    private static object Page(SqliteConnection c,SqliteTransaction transaction)
    {
        var nodesType=typeof(HyperionStateStore).GetNestedType("CoherencePageNodes",BindingFlags.NonPublic)!;
        var nodes=Activator.CreateInstance(nodesType,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic,null,[c,transaction,"cohere",true,null],null)!;
        var pageType=typeof(HyperionStateStore).GetNestedType("ParentSeedIdentities",BindingFlags.NonPublic)!;
        return Activator.CreateInstance(pageType,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic,null,[c,transaction,"scope",Root,nodes],null)!;
    }
    private static async Task<object?> Call(object page,string method,ushort major,string wire,CancellationToken token)
    {
        var pending=page.GetType().GetMethod(method)!.Invoke(page,[major,wire,token])!;
        var task=(Task)pending.GetType().GetMethod("AsTask")!.Invoke(pending,null)!;await task;
        return task.GetType().GetProperty("Result")!.GetValue(task);
    }
    private static async Task<(string Id,string Path,long Created)?> Read(object page,ushort major,string wire,CancellationToken token)
        =>((string Id,string Path,long Created)?)await Call(page,"ReadAsync",major,wire,token);

    [Theory]
    [InlineData((ushort)2)]
    [InlineData((ushort)3)]
    public async Task ExactParentUsesCyclePathAndIncarnationWhileRootAndMissStayDistinct(ushort major)
    {
        await using var c=await Create();using var t=c.BeginTransaction();var page=Page(c,t);
        Assert.Equal((DirectoryId,"actual/parent",73L),await Read(page,major,Wire(major),Ct));
        Assert.Equal((Root,"",17L),await Read(page,major,major==2?Root[..16]:Root,Ct));
        Assert.Null(await Read(page,major,new string('f',major==2?16:32),Ct));
        await Execute(c,$"INSERT INTO local_coherence_nodes VALUES('cohere','{new string('b',32)}',2,0,'{new string('b',16)}')",t);
        Assert.Null(await Read(page,major,new string('b',major==2?16:32),Ct));
    }

    private static async Task Plan(SqliteConnection c,string plan,string parent,int status,long created)
    {
        await Execute(c,$"INSERT INTO local_parent_reconcile_plans(plan_id,root_key,scope_id,coherence_id,owner_epoch,revision,gap,journal,start_usn,cut_usn,status) VALUES('{plan}','root','scope','cohere',1,0,0,'journal',100,200,{status});INSERT INTO local_parent_reconcile_parents(plan_id,node_id,path,created,claim) VALUES('{plan}','{parent}','parent',1,'claim');INSERT INTO local_parent_reconcile_entries(plan_id,parent_id,node_id,name,canonical,created,kind,size,wire64,path) VALUES('{plan}','{parent}','{DirectoryId}','parent','parent',{created},1,0,'{Wire(2)}','parent')");
    }

    [Fact]
    public async Task NewTransactionObservesPendingVersionActivationAndChangedCyclePath()
    {
        await using var c=await Create();await Plan(c,"old","parent",3,5);await Plan(c,"pending","parent",0,9);
        await Execute(c,"INSERT INTO local_parent_reconcile_versions VALUES('cohere','parent','old','pending')");
        using(var t=c.BeginTransaction())
        {
            var page=Page(c,t);var node=await Call(page,"NodeAsync",2,Wire(2),Ct);
            Assert.Equal(5L,node!.GetType().GetProperty("Created")!.GetValue(node));
            Assert.Equal((DirectoryId,"actual/parent",73L),await Read(page,2,Wire(2),Ct));await t.CommitAsync(Ct);
        }
        await Execute(c,"UPDATE local_parent_reconcile_plans SET status=3 WHERE plan_id='pending';UPDATE local_cycle_files SET path='new/parent',created=91");
        using(var t=c.BeginTransaction())
        {
            var page=Page(c,t);var node=await Call(page,"NodeAsync",2,Wire(2),Ct);
            Assert.Equal(9L,node!.GetType().GetProperty("Created")!.GetValue(node));
            Assert.Equal((DirectoryId,"new/parent",91L),await Read(page,2,Wire(2),Ct));
        }
    }

    [Fact]
    public async Task AmbiguousCurrentParentAliasesStillRefuseBeforeAnyCachedAnswer()
    {
        await using var c=await Create();await Plan(c,"first","one",3,5);await Plan(c,"second","two",3,9);
        await Execute(c,"INSERT INTO local_parent_reconcile_versions VALUES('cohere','one','first',NULL),('cohere','two','second',NULL)");
        using var t=c.BeginTransaction();var page=Page(c,t);
        var failure=await Assert.ThrowsAsync<LocalSourceGapException>(()=>Read(page,2,Wire(2),Ct));
        Assert.Equal("ParentAliasAmbiguity",failure.Code);
    }

    [Fact]
    public async Task RepeatedHitsAndMissesNeedNoMoreSqlButCancellationStillWins()
    {
        await using var c=await Create();using var t=c.BeginTransaction();var page=Page(c,t);var missing=new string('f',32);
        var expected=await Read(page,3,DirectoryId,Ct);Assert.NotNull(expected);Assert.Null(await Read(page,3,missing,Ct));
        long steps=0;Progress callback=_=>{steps++;return 0;};sqlite3_progress_handler(c.Handle!.DangerousGetHandle(),1,callback,IntPtr.Zero);
        try
        {
            for(var i=0;i<512;i++){Assert.Equal(expected,await Read(page,3,DirectoryId,Ct));Assert.Null(await Read(page,3,missing,Ct));}
            Assert.Equal(0,steps);
            using var canceled=new CancellationTokenSource();canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>Read(page,3,DirectoryId,canceled.Token));
        }
        finally{sqlite3_progress_handler(c.Handle!.DangerousGetHandle(),0,null,IntPtr.Zero);GC.KeepAlive(callback);}
    }

    [Fact]
    public async Task PageCapacityRefusesAnotherIdentityWithoutDroppingAnyRetainedAnswer()
    {
        await using var c=await Create();using var t=c.BeginTransaction();var page=Page(c,t);
        for(var i=0;i<128;i++)Assert.Null(await Read(page,3,(i+4096).ToString("x32"),Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>Read(page,3,DirectoryId,Ct));
        Assert.Null(await Read(page,3,4096.ToString("x32"),Ct));
    }
}
