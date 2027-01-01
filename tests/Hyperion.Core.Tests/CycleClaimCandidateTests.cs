using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class CycleClaimCandidateTests
{
    [Theory]
    [InlineData("local_cycle_remote","local_cycle_remote_name")]
    [InlineData("local_cycle_refresh_remote","local_cycle_refresh_name")]
    public async Task WindowHintUsesCurrentViewParentAndNameIndexOnly(string table,string index)
    {
        var ct=TestContext.Current.CancellationToken;
        await using var c=new SqliteConnection("Data Source=:memory:");
        await c.OpenAsync(ct);
        c.CreateFunction<string,string,bool>("neptune_path_within",MappingSyncPolicy.IsWithin,isDeterministic:true);
        await using var setup=c.CreateCommand();
        setup.CommandText=$"""
            CREATE TABLE local_cycle_files(scope_id TEXT,node_id TEXT,parent_id TEXT,path TEXT,name TEXT,phase INTEGER,kind INTEGER,remote_node TEXT,size INTEGER,PRIMARY KEY(scope_id,node_id)) WITHOUT ROWID;
            CREATE INDEX local_cycle_files_page ON local_cycle_files(scope_id,phase,node_id);
            CREATE TABLE local_cycle_work(scope_id TEXT,node_id TEXT,active INTEGER);
            CREATE TABLE client_event_inbox(root_key TEXT,path TEXT,due_at INTEGER);
            CREATE TABLE local_cycle_scopes(scope_id TEXT PRIMARY KEY,active_remote TEXT);
            CREATE TABLE local_cycle_refreshes(scope_id TEXT PRIMARY KEY,reconcile_pass INTEGER);
            CREATE TABLE local_cycle_refresh_conflicts(scope_id TEXT,node_id TEXT,pass INTEGER);
            CREATE TABLE {table}(scope_id TEXT,parent_id TEXT,name_key TEXT,deleted INTEGER,node_id TEXT);
            CREATE INDEX {index} ON {table}(scope_id,parent_id,name_key,deleted,node_id);
            INSERT INTO local_cycle_files VALUES
              ('s','p','root','p','p',1,1,'remote-p',0),
              ('s','a','root','A','A',0,0,NULL,1),('s','b','p','p/B','B',0,0,NULL,1),
              ('s','c','p','p/C','C',0,0,NULL,1),('s','d','root','D','D',0,0,NULL,1),
              ('s','e','root','E','E',0,0,NULL,1),('s','f','root','F','F',0,0,NULL,1);
            INSERT INTO {table} VALUES ('v','anchor','a',0,'1'),('v','remote-p','b',0,'2'),
              ('v','anchor','c',0,'3'),('stale','anchor','d',0,'4'),('v','anchor','e',1,'5');
            INSERT INTO client_event_inbox VALUES ('r','F',999);
            """;
        await setup.ExecuteNonQueryAsync(ct);
        await using var q=c.CreateCommand();
        q.CommandText=HyperionStateStore.CycleWindowQuery(true,table);
        foreach(var (k,v) in new Dictionary<string,object>{{"scope","s"},{"root","root"},{"view","v"},{"anchor","anchor"},
            {"eventRoot","r"},{"now",123},{"excludes","[]"},{"limit",32}})q.Parameters.AddWithValue("$"+k,v);
        var found=new List<(string,bool)>();
        await using(var r=await q.ExecuteReaderAsync(ct))
            while(await r.ReadAsync(ct))found.Add((r.GetString(0),r.GetBoolean(4)));
        Assert.Equal(new[]{("a",true),("b",true),("c",false),("d",false),("e",false)},found);
        q.CommandText="EXPLAIN QUERY PLAN "+q.CommandText;
        await using var plan=await q.ExecuteReaderAsync(ct);
        var lines=new List<string>();
        while(await plan.ReadAsync(ct))lines.Add(plan.GetString(3));
        Assert.Contains(lines,line=>line.Contains("SEARCH h")&&line.Contains(index)&&line.Contains("name_key=?"));
        Assert.Throws<InvalidDataException>(()=>HyperionStateStore.CycleWindowQuery(false,"unknown"));
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Progress(IntPtr state);
    [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)]
    private static extern void sqlite3_progress_handler(IntPtr db,int instructions,Progress? callback,IntPtr state);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeFrontierSeeksOnlyTheCurrentCandidate(bool busy)
    {
        await using var db = new SqliteConnection("Data Source=:memory:");
        await db.OpenAsync(TestContext.Current.CancellationToken);
        await using var q = db.CreateCommand();
        q.CommandText = """
            CREATE TABLE local_namespace_parents(candidate_id TEXT,node_id TEXT,entry_id INTEGER,created INTEGER,state INTEGER,refilled INTEGER,PRIMARY KEY(candidate_id,node_id)) WITHOUT ROWID;
            CREATE INDEX local_namespace_frontier ON local_namespace_parents(candidate_id,state,refilled,entry_id);
            INSERT INTO local_namespace_parents VALUES ('old','other',0,1,1,0),
                ('new','z',2,1,0,0),('new','a',3,1,0,0),('new','done',1,1,2,1);
            """;
        q.ExecuteNonQuery();
        var sql = busy ? HyperionStateStore.NamespaceBusySql : HyperionStateStore.NamespaceNextSql;
        q.Parameters.AddWithValue("$id","new");
        q.CommandText = "EXPLAIN QUERY PLAN " + sql;
        using (var r = q.ExecuteReader())
        {
            int seeks = 0;
            while (r.Read())
            {
                var line = r.GetString(3);
                Assert.DoesNotContain("TEMP B-TREE",line);
                Assert.DoesNotContain("SCAN local_namespace_parents",line);
                if (line.Contains("local_namespace_frontier",StringComparison.Ordinal))
                {
                    Assert.Contains("candidate_id=? AND state=?",line);
                    seeks++;
                }
            }
            Assert.Equal(busy ? 3 : 1,seeks);
        }
        q.CommandText = sql;
        if (busy) Assert.Null(q.ExecuteScalar()); else Assert.Equal("z",q.ExecuteScalar());
        foreach (var (state,refilled) in new[] { (1,0), (2,0), (0,1) })
        {
            q.CommandText = $"UPDATE local_namespace_parents SET state={state},refilled={refilled} WHERE node_id='z'";
            q.ExecuteNonQuery();
            q.CommandText = sql;
            if (busy) Assert.Equal(1L,q.ExecuteScalar()); else Assert.Equal("a",q.ExecuteScalar());
        }
    }

    [Fact]
    public async Task WindowRejectsWaitingChildrenBeforeManagedPathChecks()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var c = new SqliteConnection("Data Source=:memory:");
        await c.OpenAsync(ct);
        var checks = 0;
        c.CreateFunction<string,string,bool>("neptune_path_within", (path,prefix) =>
        {
            checks++;
            return MappingSyncPolicy.IsWithin(path,prefix);
        }, isDeterministic:true);
        await using var setup = c.CreateCommand();
        setup.CommandText = """
            CREATE TABLE local_cycle_files(scope_id TEXT,node_id TEXT,parent_id TEXT,path TEXT,phase INTEGER,kind INTEGER,remote_node TEXT,size INTEGER,PRIMARY KEY(scope_id,node_id)) WITHOUT ROWID;
            CREATE INDEX local_cycle_files_page ON local_cycle_files(scope_id,phase,node_id);
            CREATE TABLE local_cycle_work(scope_id TEXT,node_id TEXT,active INTEGER,UNIQUE(scope_id,node_id,active));
            CREATE TABLE client_event_inbox(root_key TEXT,path TEXT,due_at INTEGER,PRIMARY KEY(root_key,path)) WITHOUT ROWID;
            CREATE TABLE local_cycle_scopes(scope_id TEXT PRIMARY KEY,active_remote TEXT);
            CREATE TABLE local_cycle_refreshes(scope_id TEXT PRIMARY KEY,reconcile_pass INTEGER);
            CREATE TABLE local_cycle_refresh_conflicts(scope_id TEXT,node_id TEXT,pass INTEGER,PRIMARY KEY(scope_id,node_id)) WITHOUT ROWID;
            INSERT INTO local_cycle_files VALUES ('scope','dir','root','folder',1,1,NULL,0),
              ('scope','x','root','excluded/item',0,0,NULL,1), ('scope','z','root','ready',0,0,NULL,1);
            WITH RECURSIVE n(x) AS(SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<10000)
              INSERT INTO local_cycle_files SELECT 'scope',printf('a%05d',x),'dir',printf('folder/file-%05d',x),0,0,NULL,42 FROM n;
            """;
        await setup.ExecuteNonQueryAsync(ct);
        await using var q = c.CreateCommand();
        var query = typeof(HyperionStateStore).GetMethod("CycleCandidateQuery",BindingFlags.NonPublic|BindingFlags.Static)!;
        q.CommandText = (string)query.Invoke(null,["",true,true])!;
        q.Parameters.AddWithValue("$scope","scope");
        q.Parameters.AddWithValue("$root","root");
        q.Parameters.AddWithValue("$eventRoot","event");
        q.Parameters.AddWithValue("$now",10);
        q.Parameters.AddWithValue("$limit",CycleCandidateWindow.Limit);
        q.Parameters.AddWithValue("$excludes","[\"excluded\",\"second\",\"third\"]");
        var timer = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("z",await q.ExecuteScalarAsync(ct));
        TestContext.Current.SendDiagnosticMessage($"Waiting children: {checks} prefix checks in {timer.Elapsed.TotalMilliseconds:F2} ms");
        Assert.InRange(checks, 3, 6);
        setup.CommandText = "UPDATE local_cycle_files SET remote_node='published' WHERE node_id='dir'";
        await setup.ExecuteNonQueryAsync(ct);
        Assert.Equal("a00001",await q.ExecuteScalarAsync(ct));
    }

    [Theory]
    [InlineData("ready")][InlineData("delayed")][InlineData("excluded")]
    [InlineData("parent-conflict")][InlineData("active-original")][InlineData("remote-conflict")]
    [InlineData("remote-parent-conflict")][InlineData("other-scope")][InlineData("directory-only")]
    public async Task ClaimKeepsAdmissionGatesWithoutScanningConfirmedPrefix(string mode)
    {
        var ct=TestContext.Current.CancellationToken;
        await using var c=new SqliteConnection("Data Source=:memory:");await c.OpenAsync(ct);
        c.CreateFunction<string,string,bool>("neptune_path_within",MappingSyncPolicy.IsWithin,isDeterministic:true);
        async Task Execute(string sql){await using var q=c.CreateCommand();q.CommandText=sql;await q.ExecuteNonQueryAsync(ct);}
        await Execute("""
            CREATE TABLE local_cycle_files(scope_id TEXT,node_id TEXT,parent_id TEXT,path TEXT,phase INTEGER,kind INTEGER,remote_node TEXT,PRIMARY KEY(scope_id,node_id)) WITHOUT ROWID;
            CREATE INDEX local_cycle_files_page ON local_cycle_files(scope_id,phase,node_id);
            CREATE TABLE local_cycle_work(scope_id TEXT,node_id TEXT,active INTEGER,UNIQUE(scope_id,node_id,active));
            CREATE TABLE client_event_inbox(root_key TEXT,path TEXT,due_at INTEGER,PRIMARY KEY(root_key,path)) WITHOUT ROWID;
            CREATE TABLE local_cycle_scopes(scope_id TEXT PRIMARY KEY,active_remote TEXT);
            CREATE TABLE local_cycle_refreshes(scope_id TEXT PRIMARY KEY,reconcile_pass INTEGER);
            CREATE TABLE local_cycle_refresh_conflicts(scope_id TEXT,node_id TEXT,pass INTEGER,PRIMARY KEY(scope_id,node_id)) WITHOUT ROWID;
            INSERT INTO local_cycle_scopes VALUES('scope','remote');INSERT INTO local_cycle_refreshes VALUES('remote',1);
            INSERT INTO local_cycle_files VALUES('scope','z-parent','root','folder',4,1,'remote-parent'),('scope','z-target','z-parent','folder/file',0,0,NULL);
            WITH RECURSIVE n(x) AS(SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<10000)
            INSERT INTO local_cycle_files SELECT 'scope',printf('a-%05d',x),'root',printf('done-%05d',x),4,0,'published' FROM n;
            """);
        switch(mode)
        {
            case "delayed":await Execute("INSERT INTO client_event_inbox VALUES('event-root','folder/file',2000)");break;
            case "parent-conflict":await Execute("UPDATE local_cycle_files SET phase=2 WHERE node_id='z-parent'");break;
            case "active-original":await Execute("INSERT INTO local_cycle_work VALUES('scope','z-target',1)");break;
            case "remote-conflict":await Execute("INSERT INTO local_cycle_refresh_conflicts VALUES('remote','z-target',1)");break;
            case "remote-parent-conflict":await Execute("INSERT INTO local_cycle_refresh_conflicts VALUES('remote','z-parent',1)");break;
            case "other-scope":await Execute("UPDATE local_cycle_files SET scope_id='other' WHERE node_id='z-target'");break;
        }
        await Execute("ALTER TABLE local_cycle_files ADD COLUMN size INTEGER DEFAULT 1");
        var sql=(string)typeof(HyperionStateStore).GetMethod("CycleClaimCandidateSql",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[mode=="directory-only",true])!;
        long steps=0;Progress progress=_=>{steps++;return 0;};
        sqlite3_progress_handler(c.Handle!.DangerousGetHandle(),1,progress,IntPtr.Zero);
        try
        {
            for(var i=0;i<5;i++)
            {
                await using var q=c.CreateCommand();q.CommandText=sql;
                q.Parameters.AddWithValue("$scope","scope");q.Parameters.AddWithValue("$root","root");
                q.Parameters.AddWithValue("$eventRoot","event-root");q.Parameters.AddWithValue("$now",1000);
                q.Parameters.AddWithValue("$excludes",mode=="excluded"?"[\"folder\"]":"[]");
                Assert.Equal(mode=="ready"?"z-target":null,await q.ExecuteScalarAsync(ct));
            }
        }
        finally{sqlite3_progress_handler(c.Handle!.DangerousGetHandle(),0,null,IntPtr.Zero);GC.KeepAlive(progress);}
        Assert.InRange(steps,1,2000);

        // The second predicate is the mandatory recheck for an ID retained
        // while an earlier batch was in flight.
        var query=typeof(HyperionStateStore).GetMethod("CycleCandidateQuery",BindingFlags.NonPublic|BindingFlags.Static)!;
        foreach(var window in new[]{true,false})
        {
            await using var q=c.CreateCommand();
            q.CommandText=(string)query.Invoke(null,[window ? "" : " AND f.node_id=$hint",true,window])!;
            q.Parameters.AddWithValue("$scope","scope");q.Parameters.AddWithValue("$root","root");
            q.Parameters.AddWithValue("$eventRoot","event-root");q.Parameters.AddWithValue("$now",1000);
            q.Parameters.AddWithValue("$excludes",mode=="excluded"?"[\"folder\"]":"[]");
            if(window)q.Parameters.AddWithValue("$limit",CycleCandidateWindow.Limit);
            else q.Parameters.AddWithValue("$hint","z-target");
            Assert.Equal(mode is "ready" or "directory-only"?"z-target":null,await q.ExecuteScalarAsync(ct));
        }
    }
}
