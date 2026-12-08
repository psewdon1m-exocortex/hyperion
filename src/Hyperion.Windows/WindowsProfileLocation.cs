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
    internal sealed record Binding(int Schema,string Root,string Identity,string? OriginalLocal=null,
        string? LegacyRoot=null,string? LegacyIdentity=null,string? ControlRoot=null,string? ControlIdentity=null);
    internal sealed record Selection(string Local,string Logical,string Root,string Identity);
    private static Selection? _selected;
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
        var binding=ReadBinding();if(binding is not null)return ResolveAt(logical,binding);
        if(!OperatingSystem.IsWindows())return logical;
        _selected??=DiscoverAt(logical,PackageParents(logical));
        if(_selected is null)return logical;
        RequireSelection(_selected);return _selected.Logical;
    }
    private static IEnumerable<string> PackageParents(string logical)
    {
        var packages=Path.Combine(logical,"Packages");if(!Directory.Exists(packages))yield break;
        var count=0;
        foreach(var package in Directory.EnumerateDirectories(packages))
        {
            if(++count>512)throw new InvalidDataException("Profile discovery exceeds its package bound; no empty profile will be created.");
            yield return Path.Combine(package,"LocalCache","Local");
        }
    }
    private static bool HasProfileState(string root,string database)
    {
        var profiles=Path.Combine(root,"profiles");if(!Directory.Exists(profiles))return false;
        var count=0;
        Span<byte> header=stackalloc byte[16];
        foreach(var profile in Directory.EnumerateDirectories(profiles))
        {
            if(Path.GetFileName(profile).StartsWith('.'))continue;
            if(++count>64)throw new InvalidDataException("Profile discovery exceeds its profile bound.");
            WindowsGuardedCapabilities.RequirePlainAncestors(profile);
            var file=Path.Combine(profile,database);
            if(!File.Exists(file))
            {
                if(new[]{"client-instance-id","preferences.json","desktop-view.json","connection.json"}.Any(name=>File.Exists(Path.Combine(profile,name))))return true;
                continue;
            }
            WindowsGuardedCapabilities.RequirePlainAncestors(file);
            using var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            if(stream.Read(header)==16&&header.SequenceEqual("SQLite format 3\0"u8))return true;
            throw new InvalidDataException("Existing profile database is not recognized; empty replacement is refused.");
        }
        return false;
    }
    internal static Selection? DiscoverAt(string logical,IEnumerable<string> cacheParents)
    {
        var found=new Dictionary<string,Selection>(StringComparer.OrdinalIgnoreCase);
        var parents=new[]{logical}.Concat(cacheParents).ToArray();
        foreach(var product in new[]{"Hyperion","Neptune"})
        {
        foreach(var local in parents)
        {
            var root=Path.Combine(local,product);
            if(!HasProfileState(root,product=="Hyperion"?"hyperion.db":"neptune.db"))continue;
            using var lease=WindowsGuardedStateLease.Open(root);
            var parent=Path.GetDirectoryName(lease.PhysicalPath)!;
            found.TryAdd(parent,new(parent,logical,lease.PhysicalPath,lease.PhysicalIdentity));
            if(found.Count>1)throw new InvalidDataException("Multiple Hyperion/legacy data roots were found; automatic merging or empty replacement is refused.");
            // Deduplicate directory aliases, but never silently pick between
            // two distinct canonical roots, even when one is already visible.
        }
        if(found.Count!=0)break;
        }
        var selected=found.Values.SingleOrDefault();
        if(selected is not null)
        {
            var visible=Path.Combine(logical,"Hyperion");if(!Directory.Exists(visible))return selected;
            using var lease=WindowsGuardedStateLease.Open(visible);
            if(!string.Equals(lease.PhysicalPath,Path.Combine(selected.Local,"Hyperion"),StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A different data root is already visible; profile selection requires explicit review.");
        }
        return selected;
    }
    private static void RequireSelection(Selection selected)
    {
        using var lease=WindowsGuardedStateLease.Open(selected.Root);
        if(!string.Equals(lease.PhysicalPath,selected.Root,StringComparison.OrdinalIgnoreCase)||lease.PhysicalIdentity!=selected.Identity)
            throw new InvalidDataException("Discovered profile root changed before admission; no replacement will be created.");
    }
    private static Binding? CurrentBinding()
    {
        var saved=ReadBinding();if(saved is not null)return saved;
        if(_selected is null)return null;
        RequireSelection(_selected);
        var root=Path.Combine(_selected.Local,"Hyperion");
        if(!Directory.Exists(root))return null;
        var legacy=SelectedRoot(_selected,"Neptune");var control=SelectedControl(_selected);
        return CaptureAt(root) with{OriginalLocal=_selected.Logical,LegacyRoot=legacy,LegacyIdentity=IdentityIfPresent(legacy),ControlRoot=control,ControlIdentity=IdentityIfPresent(control)};
    }
    private static string PhysicalIfPresent(string path)
    {if(!Directory.Exists(path))return path;using var lease=WindowsGuardedStateLease.Open(path);return lease.PhysicalPath;}
    private static string? IdentityIfPresent(string path)
    {if(!Directory.Exists(path))return null;using var lease=WindowsGuardedStateLease.Open(path);return lease.PhysicalIdentity;}
    private static string SelectedRoot(Selection selected,string product)
    {
        if(string.Equals(Path.GetFileName(selected.Root),product,StringComparison.OrdinalIgnoreCase))return selected.Root;
        if(product=="Neptune")
        {var visible=Path.Combine(selected.Logical,product);if(Directory.Exists(visible))return PhysicalIfPresent(visible);}
        return PhysicalIfPresent(Path.Combine(selected.Local,product));
    }
    private static string SelectedControl(Selection selected)
    {
        var physical=Path.Combine(selected.Local,"Hyperion.migration");
        if(Directory.Exists(physical))return PhysicalIfPresent(physical);
        var logical=Path.Combine(selected.Logical,"Hyperion.migration");return Directory.Exists(logical)?PhysicalIfPresent(logical):physical;
    }
    private static bool Applies(string local,Binding binding)=>string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(local)),binding.OriginalLocal,StringComparison.OrdinalIgnoreCase);
    internal static string RootAt(string local,string product)
    {
        if(product is not("Hyperion" or "Neptune"))throw new ArgumentException("Unknown profile product.");
        var saved=ReadBinding();
        if(saved is not null&&Applies(local,saved))return product=="Hyperion"?saved.Root:saved.LegacyRoot??Path.Combine(local,"Neptune");
        if(_selected is not null&&string.Equals(local,_selected.Logical,StringComparison.OrdinalIgnoreCase))return SelectedRoot(_selected,product);
        return Path.Combine(local,product);
    }
    internal static string ControlAt(string local)
    {
        var saved=ReadBinding();if(saved is not null&&Applies(local,saved))return saved.ControlRoot??Path.Combine(local,"Hyperion.migration");
        if(_selected is not null&&string.Equals(local,_selected.Logical,StringComparison.OrdinalIgnoreCase))return SelectedControl(_selected);
        return Path.Combine(local,"Hyperion.migration");
    }
    internal static string AccessAt(string local)=>Path.Combine(Path.GetDirectoryName(ControlAt(local))!,".hyperion-profile-access.lock");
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
        if(saved.OriginalLocal is not null&&(!Path.IsPathFullyQualified(saved.OriginalLocal)||Path.TrimEndingDirectorySeparator(Path.GetFullPath(saved.OriginalLocal))!=saved.OriginalLocal))
            throw new InvalidDataException("Invalid original profile location; existing state retained.");
        foreach(var (path,identity,leaf) in new[]{(saved.LegacyRoot,saved.LegacyIdentity,"Neptune"),(saved.ControlRoot,saved.ControlIdentity,"Hyperion.migration")})
            if(path is not null&&(!Path.IsPathFullyQualified(path)||!string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(path)),leaf,StringComparison.OrdinalIgnoreCase))||path is null&&identity is not null)
                throw new InvalidDataException("Invalid retained profile graph location; existing state retained.");
        var actual=CaptureAt(saved.Root);
        if(!SameRoot(actual,saved))throw new InvalidDataException("Saved Hyperion profile root changed identity or location; existing state retained.");
        foreach(var (path,identity) in new[]{(saved.LegacyRoot,saved.LegacyIdentity),(saved.ControlRoot,saved.ControlIdentity)})
        {if(path is not null&&identity is not null&&IdentityIfPresent(path)!=identity)throw new InvalidDataException("Retained Hyperion migration graph changed identity; existing state retained.");}
        var logicalRoot=Path.Combine(logical,"Hyperion");
        if(Directory.Exists(logicalRoot))
        {
            if(!SameRoot(CaptureAt(logicalRoot),saved))throw new InvalidDataException("Two different Hyperion profile roots are visible; automatic merging or selection is refused.");
        }
        return saved.OriginalLocal??Path.GetDirectoryName(saved.Root)!;
    }
    internal static bool QualifiedCommittedAliasAt(Binding saved,string local,string source,string target,string phase)
    {
        if(phase!="committed"||saved.OriginalLocal is null||!Path.IsPathFullyQualified(saved.OriginalLocal))return false;
        _=ResolveAt(local,saved);
        return (Applies(local,saved)||string.Equals(Path.GetDirectoryName(saved.Root),Path.TrimEndingDirectorySeparator(Path.GetFullPath(local)),StringComparison.OrdinalIgnoreCase))
            &&(string.Equals(source,Path.Combine(saved.OriginalLocal,"Neptune"),StringComparison.OrdinalIgnoreCase)||string.Equals(source,saved.LegacyRoot,StringComparison.OrdinalIgnoreCase))
            &&(string.Equals(target,Path.Combine(saved.OriginalLocal,"Hyperion"),StringComparison.OrdinalIgnoreCase)||string.Equals(target,saved.Root,StringComparison.OrdinalIgnoreCase));
    }
    internal static bool QualifiedCommittedAlias(string local,string source,string target,string phase)
    {var saved=CurrentBinding();return saved is not null&&QualifiedCommittedAliasAt(saved,local,source,target,phase);}
    internal static IDisposable RegisterSpoolPaths(string local)
    {
        var leases=new List<IDisposable>();
        try
        {
            var canonical=RootAt(local,"Hyperion");
            leases.Add(Hyperion.Core.ProfileSpoolPaths.RegisterVerifiedDirectoryAlias(RootAt(local,"Neptune"),canonical));
            var saved=CurrentBinding();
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
        if(_selected is not null)
        {
            RequireSelection(_selected);var legacy=SelectedRoot(_selected,"Neptune");var control=SelectedControl(_selected);
            captured=captured with{OriginalLocal=_selected.Logical,LegacyRoot=legacy,LegacyIdentity=IdentityIfPresent(legacy),ControlRoot=control,ControlIdentity=IdentityIfPresent(control)};
        }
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
