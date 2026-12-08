namespace Hyperion.Core;

/// <summary>Read-time compatibility for local spool fields only. Registration
/// follows verified profile migration; stored receipts/intents/history stay exact.</summary>
public static class ProfileSpoolPaths
{
    private sealed class Mapping(string legacy,string canonical)
    {internal string Legacy{get;}=legacy;internal string Canonical{get;}=canonical;internal int Readers=1;}
    private static readonly object Gate=new();
    private static readonly List<Mapping> Mappings=[];
    private static StringComparison Comparison=>OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
    private static string Full(string path)
    {
        if(path.StartsWith(@"\\?\UNC\",StringComparison.Ordinal))path=@"\\"+path[8..];
        else if(path.StartsWith(@"\\?\",StringComparison.Ordinal))path=path[4..];
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
    public static IDisposable RegisterVerifiedMigration(string legacyRoot,string canonicalRoot)
    {
        var legacy=Full(legacyRoot);var canonical=Full(canonicalRoot);
        if(Path.GetFileName(legacy)!="Neptune"||Path.GetFileName(canonical)!="Hyperion"||
            !string.Equals(Path.GetDirectoryName(legacy),Path.GetDirectoryName(canonical),Comparison))
            throw new InvalidDataException("Spool compatibility requires the exact sibling legacy/canonical profile roots.");
        return Register(legacy,canonical);
    }
    // Caller has verified the persisted root binding and committed migration.
    // This translates spool fields only, never namespace or writer authority.
    public static IDisposable RegisterVerifiedDirectoryAlias(string sourceRoot,string canonicalRoot)
    {
        var source=Full(sourceRoot);var canonical=Full(canonicalRoot);
        if(Path.GetFileName(source) is not("Neptune" or "Hyperion")||Path.GetFileName(canonical)!="Hyperion")
            throw new InvalidDataException("Unexpected qualified profile directory alias.");
        return Register(source,canonical);
    }
    private static IDisposable Register(string legacy,string canonical)
    {
        lock(Gate)
        {
            var existing=Mappings.SingleOrDefault(x=>string.Equals(x.Canonical,canonical,Comparison)&&string.Equals(x.Legacy,legacy,Comparison));
            if(existing is not null){existing.Readers++;return new Lease(existing);}
            var mapping=new Mapping(legacy,canonical);Mappings.Add(mapping);return new Lease(mapping);
        }
    }
    private sealed class Lease(Mapping mapping):IDisposable
    {
        private bool disposed;
        public void Dispose(){lock(Gate){if(disposed)return;disposed=true;if(--mapping.Readers==0)Mappings.Remove(mapping);}}
    }
    public static string? Resolve(string databasePath,string? stored)
    {
        if(stored is null)return null;
        lock(Gate)
        {
            if(Mappings.Count==0||!Path.IsPathFullyQualified(databasePath)||!Path.IsPathFullyQualified(stored))return stored;
            var database=Full(databasePath);var original=Full(stored);
            foreach(var map in Mappings)
            {
                if(!database.StartsWith(map.Canonical+Path.DirectorySeparatorChar,Comparison)||!original.StartsWith(map.Legacy+Path.DirectorySeparatorChar,Comparison))continue;
                var db=Path.GetRelativePath(map.Canonical,database).Split(Path.DirectorySeparatorChar);
                var active=db.Length==3&&db[0]=="profiles"&&db[2]=="hyperion.db"
                    ||db.Length==6&&db[0]=="profiles"&&db[2]=="guarded-sync"&&db[5]=="cycle.db"
                    ||db.Length==5&&db[0]=="profiles"&&db[2]=="incremental-sync"&&db[4]=="native.db";
                if(!active)continue; // An archive/backup database keeps its original interpretation.
                var relative=Path.GetRelativePath(map.Legacy,original);var parts=relative.Split(Path.DirectorySeparatorChar);
                if(parts.Length<3||parts[0]!="profiles"||!string.Equals(parts[1],db[1],Comparison))
                    throw new InvalidDataException("Stored spool path crosses a migrated profile boundary.");
                if(stored.Replace('\\','/').Split('/').Any(p=>p is "." or ".."))
                    throw new InvalidDataException("Stored spool path contains traversal components.");
                return Path.Combine(map.Canonical,relative);
            }
        }
        return stored;
    }
}
