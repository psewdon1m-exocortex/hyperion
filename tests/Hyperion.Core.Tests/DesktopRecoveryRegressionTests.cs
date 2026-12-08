using Hyperion.Windows;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class ReadOnlyChangeRecoveryTests
{
    [Theory]
    [InlineData(0x800B0109u,"CERT_E_UNTRUSTEDROOT")]
    [InlineData(0x80096010u,"TRUST_E_BAD_DIGEST")]
    [InlineData(0x800B0101u,"CERT_E_EXPIRED")]
    [InlineData(0x800B0100u,"TRUST_E_NOSIGNATURE")]
    [InlineData(0x800B010Cu,"CERT_E_REVOKED")]
    public void InstallerTrustFailureHasExactWindowsCodeAndAction(uint code,string reason)
    {
        var text=WindowsInstallerTrust.FailureMessage(unchecked((int)code));
        Assert.Contains(reason,text);Assert.Contains($"0x{code:X8}",text);Assert.Contains("Installation has not started",text);
    }

    private static LocalNamespaceRootProof NamespaceProof(Fixture f) => new(f.Directory,f.Binding.VolumeGuid,"NTFS",
        new(f.Binding.RootFileId,"1111111111111111","1234567812345678",0x12345678,f.Binding.RootIncarnation,0x10,false));

    [Fact]
    public async Task ArchivedReaderGenerationsDoNotExhaustCurrentNamespaceWindow()
    {
        await using var f=await Fixture.Create();await using var session=await f.Open();
        for(var i=0;i<20;i++)
        {
            var candidate=await session.BeginNamespaceCandidateAsync(NamespaceProof(f),new(MinimumFreeDiskBytes:0),Ct);
            Assert.Equal(LocalNamespaceStatus.Enumerating,candidate.Status);
            await session.BeginCoherenceAsync(candidate.CandidateId,new(MinimumFreeDiskBytes:0),Ct);
            await session.MarkGapAsync("JournalGap",Ct);
            await session.RecoverReadOnlyChangeSubscriptionAsync(f.Binding,Bounds,Ct);
        }
        var original=await f.Original();Assert.Equal(0L,original[1]);Assert.Equal("JournalGap",original[3]);
        Assert.Equal(21,(await session.ReadStateAsync(Ct)).Binding.SubscriptionGeneration);
    }

    [Fact]
    public async Task SupersededUnpinnedReaderMetadataRetiresInBoundedResumableBatches()
    {
        await using var f=await Fixture.Create();await using var session=await f.Open();
        for(var i=0;i<24;i++)
        {
            var candidate=await session.BeginNamespaceCandidateAsync(NamespaceProof(f),new(MinimumFreeDiskBytes:0),Ct);
            await session.BeginCoherenceAsync(candidate.CandidateId,new(MinimumFreeDiskBytes:0),Ct);
            for(var batch=0;batch<40;batch++)
            {
                var retired=await session.RetireReadOnlyChangeHistoryBatchAsync(Ct);
                Assert.InRange(retired.ChangedRows,0,260);
                if(retired.ChangedRows==0)break;
            }
            // The active anchor must survive every pass, including reopen of
            // the store's independent connection/transaction each batch.
            Assert.Equal(LocalNamespaceStatus.Enumerating,(await session.ReadNamespaceCandidateAsync(candidate.CandidateId,Ct)).Status);
        }
        Assert.True((await session.ReadStateAsync(Ct)).Cursor.Valid);
    }

    [Fact]
    public void FirstOrdinaryLaunchFindsOneCachedHyperionOrLegacyRootWithoutCreatingAnEmptyRoot()
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Windows native identity required");return;}
        var root=Path.Combine(Path.GetTempPath(),"hyperion-discovery-"+Guid.NewGuid().ToString("N"));
        var logical=Path.Combine(root,"ordinary");var cache=Path.Combine(root,"package","LocalCache","Local");
        void Profile(string parent,string product)
        {var profile=Path.Combine(parent,product,"profiles","work");Directory.CreateDirectory(profile);File.WriteAllText(Path.Combine(profile,"preferences.json"),"{\"SynchronizationEnabled\":false}");}
        try
        {
            Profile(cache,"Neptune");
            var legacy=WindowsProfileLocation.DiscoverAt(logical,[cache]);Assert.NotNull(legacy);Assert.Equal(cache,legacy.Local);
            Assert.False(Directory.Exists(logical));
            Profile(cache,"Hyperion");
            var current=WindowsProfileLocation.DiscoverAt(logical,[cache]);Assert.NotNull(current);Assert.EndsWith("Hyperion",current.Root);
            var other=Path.Combine(root,"other");Profile(other,"Hyperion");
            Assert.Throws<InvalidDataException>(()=>WindowsProfileLocation.DiscoverAt(logical,[cache,other]));
            Directory.CreateDirectory(Path.Combine(logical,"Hyperion"));
            Assert.Throws<InvalidDataException>(()=>WindowsProfileLocation.DiscoverAt(logical,[cache]));
            Profile(logical,"Hyperion");
            Assert.Throws<InvalidDataException>(()=>WindowsProfileLocation.DiscoverAt(logical,[cache]));
        }
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }

    [Fact]
    public void ProfileLocationKeepsSeparatelyResolvedLegacyAndControlRootsWithoutRewritingJournal()
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Windows native directory identity required");return;}
        var root=Path.Combine(Path.GetTempPath(),"hyperion-location-graph-"+Guid.NewGuid().ToString("N"));
        var logical=Path.Combine(root,"ordinary");
        var legacy=Path.Combine(logical,"Neptune");
        var canonical=Path.Combine(root,"cache","Hyperion");
        var control=Path.Combine(root,"control-view","Hyperion.migration");
        Directory.CreateDirectory(legacy);Directory.CreateDirectory(canonical);Directory.CreateDirectory(control);
        try
        {
            using var legacyLease=WindowsGuardedStateLease.Open(legacy);
            using var controlLease=WindowsGuardedStateLease.Open(control);
            var binding=WindowsProfileLocation.CaptureAt(canonical) with
            {OriginalLocal=logical,LegacyRoot=legacyLease.PhysicalPath,LegacyIdentity=legacyLease.PhysicalIdentity,
             ControlRoot=controlLease.PhysicalPath,ControlIdentity=controlLease.PhysicalIdentity};
            var journal=Path.Combine(control,"journal.json");
            const string original="{\"Phase\":\"committed\",\"HistoricalPaths\":true}";
            File.WriteAllText(journal,original);
            Assert.Equal(logical,WindowsProfileLocation.ResolveAt(logical,binding));
            Assert.Throws<InvalidDataException>(()=>WindowsProfileLocation.ResolveAt(logical,binding with{OriginalLocal="relative"}));
            Assert.Throws<InvalidDataException>(()=>WindowsProfileLocation.ResolveAt(logical,binding with{LegacyRoot=Path.Combine(root,"other")}));
            Assert.Throws<InvalidDataException>(()=>WindowsProfileLocation.ResolveAt(logical,binding with{ControlRoot=null}));
            Assert.True(WindowsProfileLocation.QualifiedCommittedAliasAt(binding,logical,Path.Combine(logical,"Neptune"),Path.Combine(logical,"Hyperion"),"committed"));
            Assert.Equal(original,File.ReadAllText(journal));
            Assert.Throws<InvalidDataException>(()=>WindowsProfileLocation.ResolveAt(logical,binding with{LegacyIdentity="changed"}));
            Assert.Throws<InvalidDataException>(()=>WindowsProfileLocation.ResolveAt(logical,binding with{ControlIdentity="changed"}));
            Assert.False(Directory.Exists(Path.Combine(logical,"Hyperion")));
        }
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }

    [Fact]
    public void ProfileLocationBindsOnePhysicalRootAcrossViewsAndRefusesReplacementOrAmbiguity()
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Windows native directory identity required");return;}
        var root=Path.Combine(Path.GetTempPath(),"hyperion-location-"+Guid.NewGuid().ToString("N"));
        var first=Path.Combine(root,"launcher","Hyperion");var other=Path.Combine(root,"ordinary");
        Directory.CreateDirectory(first);
        try
        {
            var binding=WindowsProfileLocation.CaptureAt(first);
            Assert.Equal(Path.GetDirectoryName(binding.Root),WindowsProfileLocation.ResolveAt(other,binding));
            var alias=binding with{OriginalLocal=other};
            Assert.True(WindowsProfileLocation.QualifiedCommittedAliasAt(alias,Path.GetDirectoryName(binding.Root)!,Path.Combine(other,"Neptune"),Path.Combine(other,"Hyperion"),"committed"));
            Assert.False(WindowsProfileLocation.QualifiedCommittedAliasAt(alias,Path.GetDirectoryName(binding.Root)!,Path.Combine(other,"Neptune"),Path.Combine(other,"Hyperion"),"prepared"));
            Assert.False(WindowsProfileLocation.QualifiedCommittedAliasAt(alias,Path.GetDirectoryName(binding.Root)!,Path.Combine(other,"unrelated"),Path.Combine(other,"Hyperion"),"committed"));
            using(var paths=ProfileSpoolPaths.RegisterVerifiedDirectoryAlias(Path.Combine(other,"Hyperion"),binding.Root))
            {
                var database=Path.Combine(binding.Root,"profiles","work","hyperion.db");
                Assert.Equal(Path.Combine(binding.Root,"profiles","work","spool","one"),ProfileSpoolPaths.Resolve(database,Path.Combine(other,"Hyperion","profiles","work","spool","one")));
                Assert.Throws<InvalidDataException>(()=>ProfileSpoolPaths.Resolve(database,Path.Combine(other,"Hyperion","profiles","other","spool","one")));
            }
            Directory.CreateDirectory(Path.Combine(other,"Hyperion"));
            Assert.Throws<InvalidDataException>(()=>WindowsProfileLocation.ResolveAt(other,binding));
            Directory.Delete(Path.Combine(other,"Hyperion"));
            Directory.Move(first,first+"-original");Directory.CreateDirectory(first);
            Assert.Throws<InvalidDataException>(()=>WindowsProfileLocation.ResolveAt(other,binding));
            Assert.True(Directory.Exists(first+"-original"));
        }
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task ReaderRetirementKeepsSupersededUnknownBytesEvenWithStaleSummaryCounter(bool counted)
    {
        await using var f=await Fixture.Create();await using var session=await f.Open();
        var ns=await session.BeginNamespaceCandidateAsync(NamespaceProof(f),new(MinimumFreeDiskBytes:0),Ct);
        var old=await session.BeginCoherenceAsync(ns.CandidateId,new(MinimumFreeDiskBytes:0),Ct);
        await using(var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=f.Database,Pooling=false}.ToString()))
        {
            await c.OpenAsync(Ct);using var q=c.CreateCommand();
            q.CommandText="INSERT INTO local_coherence_unresolved VALUES($id,100,X'010203',$hash,'UNKNOWN_RETAINED_FIXTURE',3);UPDATE local_coherence_roots SET unresolved_count=$count,bytes=bytes+3 WHERE coherence_id=$id;UPDATE local_coherence_format SET bytes=bytes+3 WHERE singleton=1";
            q.Parameters.AddWithValue("$id",old.CoherenceId);q.Parameters.AddWithValue("$count",counted?1:0);
            q.Parameters.AddWithValue("$hash",Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(new byte[]{1,2,3})));await q.ExecuteNonQueryAsync(Ct);
        }
        var next=await session.BeginNamespaceCandidateAsync(NamespaceProof(f),new(MinimumFreeDiskBytes:0),Ct);
        await session.BeginCoherenceAsync(next.CandidateId,new(MinimumFreeDiskBytes:0),Ct);
        for(var i=0;i<10;i++)Assert.Equal(0,(await session.RetireReadOnlyChangeHistoryBatchAsync(Ct)).ChangedRows);
        await using var check=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=f.Database,Pooling=false}.ToString());await check.OpenAsync(Ct);
        using var query=check.CreateCommand();query.CommandText="SELECT hex(payload) FROM local_coherence_unresolved WHERE coherence_id=$id";query.Parameters.AddWithValue("$id",old.CoherenceId);
        Assert.Equal("010203",await query.ExecuteScalarAsync(Ct));
    }

    [Fact]
    public void GuardedLeaseAcceptsActualLocalAppDataIdentityAndRevalidates()
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Windows directory handles required");return;}
        var root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"HyperionLeaseTests",Guid.NewGuid().ToString("N"));
        try{using var lease=WindowsGuardedStateLease.Open(root,true);lease.RequireCurrent();Assert.True(Directory.Exists(root));}
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }
}
