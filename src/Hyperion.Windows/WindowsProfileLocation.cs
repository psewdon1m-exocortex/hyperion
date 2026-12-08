using System.Text.Json;
using System.Security.Principal;

namespace Hyperion.Windows;

// A packaged launcher and ordinary Explorer can see different AppData views.
// Keep one explicit user-scoped binding to the already existing profile root;
// this does not copy/move data or enroll a new synchronization identity.
internal static class WindowsProfileLocation
{
    // UserProfile is shared by ordinary and packaged launch contexts. AppData
    // and HKCU can both be virtualized, so neither can hold this locator.
    internal static string LocatorPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".hyperion","profile-location.json");
    internal sealed record Binding(int Schema,string Root,string Identity,string? OriginalLocal=null);
    private static Binding? ReadBinding()
    {
        if(!OperatingSystem.IsWindows())return null;
        WindowsGuardedCapabilities.RequirePlainAncestors(LocatorPath);
        try{_=File.GetAttributes(LocatorPath);}catch(FileNotFoundException){return null;}catch(DirectoryNotFoundException){return null;}
        if(new FileInfo(LocatorPath).Length>8192)throw new InvalidDataException("Invalid saved Hyperion profile location; no new profile will be created.");
        var json=File.ReadAllText(LocatorPath);
        return JsonSerializer.Deserialize<Binding>(json)??throw new InvalidDataException("Missing Hyperion profile location.");
    }
    internal static string LocalDataRoot()
    {
        var logical=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var binding=ReadBinding();return binding is null?logical:ResolveAt(logical,binding);
    }
    private static bool SameRoot(Binding a,Binding b)=>a.Schema==b.Schema&&a.Identity==b.Identity&&string.Equals(a.Root,b.Root,StringComparison.OrdinalIgnoreCase);
    internal static Binding CaptureAt(string root)
    {
        if(!string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(root)),"Hyperion",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Profile location must identify the Hyperion data root.");
        using var lease=WindowsGuardedStateLease.Open(root);
        return new(1,lease.PhysicalPath,lease.PhysicalIdentity,Path.GetDirectoryName(Path.GetFullPath(root)));
    }
    internal static string ResolveAt(string logical,Binding saved)
    {
        if(saved.Schema!=1||string.IsNullOrWhiteSpace(saved.Root)||!Path.IsPathFullyQualified(saved.Root)||string.IsNullOrEmpty(saved.Identity)||saved.Identity.Length>128)
            throw new InvalidDataException("Unsupported saved Hyperion profile location; existing state retained.");
        var actual=CaptureAt(saved.Root);
        if(!SameRoot(actual,saved))throw new InvalidDataException("Saved Hyperion profile root changed identity or location; existing state retained.");
        var logicalRoot=Path.Combine(logical,"Hyperion");
        if(Directory.Exists(logicalRoot))
        {
            if(!SameRoot(CaptureAt(logicalRoot),saved))throw new InvalidDataException("Two different Hyperion profile roots are visible; automatic merging or selection is refused.");
        }
        return Path.GetDirectoryName(saved.Root)!;
    }
    internal static bool QualifiedCommittedAliasAt(Binding saved,string local,string source,string target,string phase)
    {
        if(phase!="committed"||saved.OriginalLocal is null||!Path.IsPathFullyQualified(saved.OriginalLocal))return false;
        _=ResolveAt(local,saved);
        return string.Equals(Path.GetDirectoryName(saved.Root),Path.TrimEndingDirectorySeparator(Path.GetFullPath(local)),StringComparison.OrdinalIgnoreCase)
            &&string.Equals(source,Path.Combine(saved.OriginalLocal,"Neptune"),StringComparison.OrdinalIgnoreCase)
            &&string.Equals(target,Path.Combine(saved.OriginalLocal,"Hyperion"),StringComparison.OrdinalIgnoreCase);
    }
    internal static bool QualifiedCommittedAlias(string local,string source,string target,string phase)
    {var saved=ReadBinding();return saved is not null&&QualifiedCommittedAliasAt(saved,local,source,target,phase);}
    internal static IDisposable RegisterSpoolPaths(string local)
    {
        var leases=new List<IDisposable>();
        try
        {
            var canonical=Path.Combine(local,"Hyperion");
            leases.Add(Hyperion.Core.ProfileSpoolPaths.RegisterVerifiedMigration(Path.Combine(local,"Neptune"),canonical));
            var saved=ReadBinding();
            if(saved?.OriginalLocal is { } original&&QualifiedCommittedAliasAt(saved,local,Path.Combine(original,"Neptune"),Path.Combine(original,"Hyperion"),"committed"))
            {
                leases.Add(Hyperion.Core.ProfileSpoolPaths.RegisterVerifiedDirectoryAlias(Path.Combine(original,"Neptune"),canonical));
                leases.Add(Hyperion.Core.ProfileSpoolPaths.RegisterVerifiedDirectoryAlias(Path.Combine(original,"Hyperion"),canonical));
            }
            return new Lease(leases);
        }
        catch{foreach(var lease in leases)lease.Dispose();throw;}
    }
    private sealed class Lease(List<IDisposable> leases):IDisposable
    {public void Dispose(){foreach(var lease in leases)lease.Dispose();}}
    internal static void Remember(string stateDirectory)
    {
        if(!OperatingSystem.IsWindows())return;
        var root=Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(stateDirectory)))!;
        var captured=CaptureAt(root);
        using var mutex=new Mutex(false,"Local\\Hyperion.ProfileLocation."+WindowsIdentity.GetCurrent().User!.Value);var owned=false;
        try
        {
            try{owned=mutex.WaitOne(TimeSpan.FromSeconds(10));}catch(AbandonedMutexException){owned=true;}
            if(!owned)throw new IOException("Hyperion profile location is being bound by another startup.");
            _=LocalDataRoot();
            if(File.Exists(LocatorPath) && !SameRoot(JsonSerializer.Deserialize<Binding>(File.ReadAllText(LocatorPath))!,captured))
                throw new InvalidDataException("An existing Hyperion profile location cannot be replaced automatically.");
            if(File.Exists(LocatorPath))return;
            Directory.CreateDirectory(Path.GetDirectoryName(LocatorPath)!);
            WindowsGuardedCapabilities.RequirePlainAncestors(LocatorPath);
            using var locationLease=WindowsGuardedStateLease.Open(Path.GetDirectoryName(LocatorPath)!);
            var temporary=LocatorPath+".partial-"+Guid.NewGuid().ToString("N");
            using(var file=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough))
            {file.Write(JsonSerializer.SerializeToUtf8Bytes(captured));file.Flush(true);}
            locationLease.RequireCurrent();
            File.Move(temporary,LocatorPath,false);
        }
        finally{if(owned)mutex.ReleaseMutex();}
    }
}
