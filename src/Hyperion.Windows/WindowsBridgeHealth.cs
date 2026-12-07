using System.Diagnostics;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Hyperion.Windows;

internal static class WindowsBridgeHealth
{
    internal static void RequireReadyInstallationForMigrationAt(string installation)
    {
        installation=Path.TrimEndingDirectorySeparator(Path.GetFullPath(installation));
        WindowsGuardedCapabilities.RequirePlainAncestors(installation);
        if(File.Exists(Path.Combine(installation,"update-recovery-target.json")))
            throw new InvalidOperationException("A retained update helper cannot migrate profiles. Complete recovery before starting the installed application.");
        var path=installation+".neptune-update.json";
        if(!File.Exists(path))return;
        WindowsGuardedCapabilities.RequirePlainAncestors(path);
        using var input=File.OpenRead(path);
        if(input.Length>64*1024)throw new InvalidDataException("Legacy update journal exceeds limit.");
        using var document=JsonDocument.Parse(input);var root=document.RootElement;
        if(root.GetProperty("Schema").GetString()!="neptune.windows-update.v1" ||
            !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.GetProperty("Target").GetString()!)),installation,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Legacy update journal identity differs from this installation.");
        if(root.GetProperty("Phase").GetString() is not("healthy" or "rolled-back"))
            throw new InvalidOperationException("The Neptune update is unfinished. Preserve its previous payload and recovery journal; complete reviewed recovery before migrating profiles.");
    }

    internal static void RequireLegacyWritersClosed()
    {
        if(!OperatingSystem.IsWindows()) return;
        var deadline=Stopwatch.StartNew();
        while(true)
        {
            var pids=OwnedLegacyProcesses();if(pids.Count==0)return;
            if(deadline.Elapsed>TimeSpan.FromSeconds(15))
                throw new IOException("Close installed, portable and development Neptune profiles for this Windows account before migrating to Hyperion. No process was terminated.");
            foreach(var pid in pids)
            {
                try{using var process=Process.GetProcessById(pid);process.WaitForExit(100);}
                catch(ArgumentException){/* An already exited PID is not a writer. */}
            }
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static List<int> OwnedLegacyProcesses()
    {
        using var identity=WindowsIdentity.GetCurrent();var owner=identity.User??throw new IOException("Current profile owner is unknown.");
        if(!WTSEnumerateProcesses(IntPtr.Zero,0,1,out var memory,out var count))throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(),"Cannot inspect legacy profile owners.");
        try
        {
            var result=new List<int>();var size=Marshal.SizeOf<WtsProcess>();
            for(var i=0;i<count;i++)
            {
                var process=Marshal.PtrToStructure<WtsProcess>(IntPtr.Add(memory,i*size));
                if(!string.Equals(Marshal.PtrToStringUni(process.Name),"Neptune.Windows.exe",StringComparison.OrdinalIgnoreCase))continue;
                if(process.UserSid==IntPtr.Zero)throw new IOException("A legacy process has unknown ownership; migration was not started.");
                if(new SecurityIdentifier(process.UserSid).Equals(owner)&&process.ProcessId!=Environment.ProcessId)result.Add(process.ProcessId);
            }
            return result;
        }
        finally{WTSFreeMemory(memory);}
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct WtsProcess { internal int SessionId,ProcessId;internal IntPtr Name,UserSid; }
    [DllImport("wtsapi32.dll",EntryPoint="WTSEnumerateProcessesW",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSEnumerateProcesses(IntPtr server,int reserved,int version,out IntPtr memory,out int count);
    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    internal static async Task ValidateCanonicalCloneAsync(string root)
    {
        var profiles=Path.Combine(root,"profiles");var count=0;
        if(!Directory.Exists(profiles))return;
        foreach(var directory in Directory.EnumerateDirectories(profiles))
        {
            if(Path.GetFileName(directory)==".update-backups")continue;
            if(++count>64)throw new InvalidDataException("Migration profile inventory exceeds bound.");
            WindowsGuardedCapabilities.RequirePlainAncestors(directory);
            var profile=WindowsProfileContext.FromArguments(["--profile",Path.GetFileName(directory)]);
            if(profile.ProfileId!=Path.GetFileName(directory))throw new InvalidDataException("Noncanonical profile identity during migration.");
            await WindowsProfileCommands.ValidateCompatibilityAsync(profile with{StateDirectory=directory});
        }
    }

    internal static async Task AcknowledgeAsync(string[] args)
    {
        var target=Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        var origin=Path.TrimEndingDirectorySeparator(Path.GetFullPath(WindowsProfileCommands.Required(args,"--update-origin")));
        if(!string.Equals(target,origin,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Legacy helper health target mismatch.");
        var path=target+".neptune-update.json";WindowsGuardedCapabilities.RequirePlainAncestors(path);
        if(new FileInfo(path).Length>64*1024)throw new InvalidDataException("Legacy update journal exceeds bound.");
        var journal=JsonSerializer.Deserialize<WindowsUpdateJournal>(await File.ReadAllTextAsync(path))??throw new InvalidDataException("Missing legacy update journal.");
        var token=WindowsProfileCommands.Required(args,"--update-health");
        var profile=WindowsProfileContext.FromLegacyArguments(args);
        if(journal.Schema!="neptune.windows-update.v1" || journal.Phase!="installed" || journal.HealthToken!=token || journal.Profile!=profile.ProfileId ||
            !Guid.TryParseExact(token,"N",out _) || !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(journal.Target)),target,StringComparison.OrdinalIgnoreCase) ||
            journal.Installer?.Product!="hyperion-windows" || journal.Installer.Executable!="Hyperion.Windows.exe" || journal.Packaging!=journal.Installer.Packaging ||
            journal.Packaging is not("per-user-msi" or "portable-zip") || System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3)!=journal.Installer.Version)
            throw new InvalidDataException("Unexpected signed bridge handoff identity.");
        var profiles=Path.GetDirectoryName(profile.StateDirectory)!;var count=0;
        if(Directory.Exists(profiles))foreach(var directory in Directory.EnumerateDirectories(profiles))
        {
            WindowsGuardedCapabilities.RequirePlainAncestors(directory);
            if(Path.GetFileName(directory)==".update-backups")continue;
            if(++count>64)throw new InvalidDataException("Legacy profile health inventory exceeds bound.");
            var legacy=WindowsProfileContext.FromLegacyArguments(["--profile",Path.GetFileName(directory)]);
            if(!string.Equals(legacy.StateDirectory,directory,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Unexpected legacy profile location.");
            await WindowsProfileCommands.ValidateCompatibilityAsync(legacy);
        }
        WindowsProfileMigration.RequireLegacyCopyCapacityAt(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        // No migration or profile write is allowed before this receipt. The
        // original helper independently rechecks every legacy profile digest.
        await File.WriteAllTextAsync(path+".health-"+token,token);
    }
}
