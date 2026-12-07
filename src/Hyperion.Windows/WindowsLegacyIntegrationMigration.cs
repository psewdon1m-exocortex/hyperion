using Microsoft.Win32;
using System.Text.Json;

namespace Hyperion.Windows;

internal static class WindowsLegacyIntegrationMigration
{
    internal sealed record Change(string OldName,string OldValue,string NewName,string NewValue);
    internal sealed record Plan(string Schema,string Migration,string Installation,string Phase,Change[] Changes);
    private const string Schema="exocortex.hyperion.legacy-startup-migration.v1";
    private const string RunPath=@"Software\Microsoft\Windows\CurrentVersion\Run";

    internal static bool RequiresResume(Plan plan,string migration,string installation)
    {
        if(plan.Schema!=Schema||plan.Migration!=migration||plan.Phase is not("prepared" or "committed"))
            throw new InvalidDataException("Startup migration ownership mismatch.");
        // A completed rename is historical evidence, not a permanent lock to
        // one binary directory. It must not replay old Run commands or block a
        // legitimate later MSI reinstall/portable launch at another location.
        if(plan.Phase=="committed")return false;
        if(plan.Installation!=Path.GetFullPath(installation))
            throw new InvalidDataException("Pending startup migration belongs to another installation.");
        return true;
    }

    internal static Change[] Prepare(string installation,IReadOnlyDictionary<string,string> entries,IEnumerable<string> profiles)
    {
        installation=Path.TrimEndingDirectorySeparator(Path.GetFullPath(installation));
        var changes=new List<Change>();
        foreach(var profile in profiles)
        {
            var validated=WindowsProfileContext.FromArguments(["--profile",profile]);
            if(validated.ProfileId!=profile)throw new InvalidDataException("Noncanonical startup profile.");
            var oldName=profile=="default"?"Neptune":"Neptune-"+profile;
            if(!entries.TryGetValue(oldName,out var oldValue)||string.IsNullOrEmpty(oldValue))continue;
            var expected=$"\"{Path.Combine(installation,"Neptune.Windows.exe")}\" --profile \"{profile}\" --minimized";
            // A development/foreign installation is not ours to rewrite.
            if(!string.Equals(oldValue,expected,StringComparison.OrdinalIgnoreCase))continue;
            var newName=profile=="default"?"Hyperion":"Hyperion-"+profile;
            var newValue=$"\"{Path.Combine(installation,"Hyperion.Windows.exe")}\" --profile \"{profile}\" --minimized";
            if(entries.TryGetValue(newName,out var existing)&&existing!=newValue)
                throw new IOException("A conflicting Hyperion startup entry already exists; no startup setting was changed.");
            changes.Add(new(oldName,oldValue,newName,newValue));
        }
        return changes.ToArray();
    }

    internal static void Apply(string local,string installation)
    {
        if(!OperatingSystem.IsWindows())return;
        var migration=WindowsProfileMigration.CommittedMigrationIdAt(local);
        if(migration is null)return;
        var path=Path.Combine(Path.GetFullPath(local),"Hyperion.migration","startup.json");
        WindowsGuardedCapabilities.RequirePlainAncestors(path);
        var lease=path+".lock";WindowsGuardedCapabilities.RequirePlainAncestors(lease);
        using var gate=new FileStream(lease,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        using var run=Registry.CurrentUser.CreateSubKey(RunPath,true);
        Plan plan;
        if(File.Exists(path))
        {
            if(new FileInfo(path).Length>1024*1024)throw new InvalidDataException("Startup migration journal exceeds bound.");
            plan=JsonSerializer.Deserialize<Plan>(File.ReadAllText(path))??throw new InvalidDataException("Invalid startup migration journal.");
            if(!RequiresResume(plan,migration,installation))return;
        }
        else
        {
            var profiles=Directory.GetDirectories(Path.Combine(WindowsProfileMigration.CanonicalRoot(local),"profiles"))
                .Select(Path.GetFileName).Where(p=>p is not null&&p!=".update-backups").Select(p=>p!).ToArray();
            var entries=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var name in run.GetValueNames())entries.Add(name,run.GetValue(name) as string??"");
            plan=new(Schema,migration,Path.GetFullPath(installation),"prepared",Prepare(installation,entries,profiles));
            WindowsProfileCommands.WriteJsonAsync(path,plan).GetAwaiter().GetResult();
        }
        foreach(var item in plan.Changes)
        {
            var old=run.GetValue(item.OldName) as string;var current=run.GetValue(item.NewName) as string;
            if((old is not null&&old!=item.OldValue)||(current is not null&&current!=item.NewValue))
                throw new IOException("Startup settings changed during migration; retained plan will not overwrite them.");
            if(old is null&&current!=item.NewValue)throw new IOException("An original startup entry disappeared before a verified replacement.");
            run.SetValue(item.NewName,item.NewValue,RegistryValueKind.String);run.Flush();
            run.DeleteValue(item.OldName,false);run.Flush();
        }
        WindowsProfileCommands.WriteJsonAsync(path,plan with{Phase="committed"}).GetAwaiter().GetResult();
    }
}
