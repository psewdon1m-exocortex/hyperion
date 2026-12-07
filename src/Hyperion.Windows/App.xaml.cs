using System.Windows;

namespace Hyperion.Windows;

public partial class App : System.Windows.Application
{
    private Mutex? _instanceMutex;
    private bool _ownsInstanceMutex;
    private FileStream? _installationLease;
    private FileStream? _profileMigrationLease;
    private IDisposable? _spoolPaths;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if(e.Args.Contains("--recover-update",StringComparer.Ordinal))
        {
            try{WindowsUpdateTransaction.ResumeInterrupted(e.Args);Shutdown(0);}
            catch(Exception error){MessageBox.Show(error.Message,"Hyperion update recovery",MessageBoxButton.OK,MessageBoxImage.Error);Shutdown(1);}
            return;
        }
        if (UpdateApplyMode.IsRequested(e.Args))
        {
            try { UpdateApplyMode.Apply(e.Args); }
            catch (Exception error) { MessageBox.Show(error.Message, "Hyperion update failed", MessageBoxButton.OK, MessageBoxImage.Error); }
            Shutdown();
            return;
        }
        // The genuine Neptune025 helper must receive read-only legacy health
        // before any relocation, marker, schema writer or canonical profile.
        if(e.Args.Contains("--update-health",StringComparer.Ordinal) && e.Args.Contains("--update-origin",StringComparer.Ordinal))
        {
            try
            {
                using var legacyLease=WindowsHyperionMigrationFence.EnterLegacyAccess();
                await WindowsBridgeHealth.AcknowledgeAsync(e.Args);
                Shutdown(0);
            }
            catch { Shutdown(1); }
            return;
        }
        var profile = WindowsProfileContext.FromArguments(e.Args);
        _instanceMutex = new Mutex(initiallyOwned: true, $"Local\\Hyperion.Windows.{profile.ProfileId}", out _ownsInstanceMutex);
        if (!_ownsInstanceMutex)
        {
            MessageBox.Show($"Hyperion profile '{profile.ProfileId}' is already running.", "Hyperion", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        try
        {
            if(!e.Args.Contains("--update-health",StringComparer.Ordinal))
            {
                WindowsBridgeHealth.RequireReadyInstallationForMigrationAt(AppContext.BaseDirectory);
                WindowsBridgeHealth.RequireLegacyWritersClosed();
                await WindowsProfileMigration.EnsureAtAsync(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),WindowsBridgeHealth.ValidateCanonicalCloneAsync);
                WindowsLegacyIntegrationMigration.Apply(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),AppContext.BaseDirectory);
                var local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if(WindowsProfileMigration.CommittedMigrationIdAt(local) is not null)
                    _spoolPaths=Hyperion.Core.ProfileSpoolPaths.RegisterVerifiedMigration(Path.Combine(local,"Neptune"),Path.Combine(local,"Hyperion"));
            }
            _profileMigrationLease=WindowsHyperionMigrationFence.EnterCurrentAccess();
        }
        catch(Exception error)
        {
            if(WindowsProfileCommands.IsRequested(e.Args))
            {
                try{await WindowsProfileCommands.WriteJsonAsync(WindowsProfileCommands.Required(e.Args,"--output"),new{status="blocked",code="legacy_profile_access_blocked",message=error.Message});}
                catch(Exception reportError){System.Diagnostics.Debug.WriteLine(reportError.GetType().Name);}
            }
            else if(!e.Args.Contains("--update-health",StringComparer.Ordinal))
                MessageBox.Show(error.Message,"Hyperion profile protection",MessageBoxButton.OK,MessageBoxImage.Error);
            Shutdown(1);return;
        }
        if(e.Args.Contains("--update-health",StringComparer.Ordinal))
        {
            try{await WindowsUpdateTransaction.AcknowledgeHealthAsync(profile,WindowsProfileCommands.Required(e.Args,"--update-health"));Shutdown(0);}
            catch{Shutdown(1);}
            return;
        }
        try
        {
            _installationLease=WindowsUpdateTransaction.EnterStartup(profile.ProfileId);
            // The requested profile command has not run; callers must retry
            // after recovery instead of treating a zero exit as completion.
            if(_installationLease is null){Shutdown(75);return;}
        }
        catch(Exception error){MessageBox.Show(error.Message,"Hyperion update recovery",MessageBoxButton.OK,MessageBoxImage.Error);Shutdown(1);return;}
        if(WindowsProfileCommands.IsRequested(e.Args))
        {
            try{await WindowsProfileCommands.ExecuteAsync(profile,e.Args);Shutdown(0);}
            catch(Exception error){try{await WindowsProfileCommands.WriteJsonAsync(WindowsProfileCommands.Required(e.Args,"--output"),new{status="failed",code=error.GetType().Name,message=error.Message});}catch(Exception reportError){System.Diagnostics.Debug.WriteLine(reportError.GetType().Name);}finally{Shutdown(1);}}
            return;
        }
        try
        {
            var controller = await Desktop.DesktopSyncController.OpenAsync(profile);
            var window = new Desktop.DesktopWindow(controller);
            MainWindow = window; window.Show();
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "Hyperion profile needs attention", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _spoolPaths?.Dispose();
        _installationLease?.Dispose();
        _profileMigrationLease?.Dispose();
        if (_ownsInstanceMutex) _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
