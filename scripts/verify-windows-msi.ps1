[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InstallerPath,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$EvidencePath
)
$ErrorActionPreference = 'Stop'
# Read-only MSI database inspection. Never run an install/admin-install sequence.
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase([IO.Path]::GetFullPath($InstallerPath), 0)
$properties = @{}
$view = $database.OpenView('SELECT * FROM Property')
$view.Execute()
while ($row = $view.Fetch()) { $properties[$row.StringData(1)] = $row.StringData(2) }
$view.Close()
if ($properties.ProductVersion -ne $Version -or
    $properties.UpgradeCode -ne '{D75C847C-C5AA-5E77-BC1F-24495C372245}' -or $properties.ContainsKey('ALLUSERS')) {
    throw 'MSI product version, upgrade identity or per-user scope is invalid.'
}
$summary = $database.SummaryInformation(0)
if (([int]$summary.Property(15) -band 8) -eq 0 -or $summary.Property(7) -notlike 'x64;*') {
    throw 'MSI must be x64 and marked as not requiring elevated privileges.'
}
$sequences = @{}
$view = $database.OpenView('SELECT * FROM InstallExecuteSequence')
$view.Execute()
while ($row = $view.Fetch()) { $sequences[$row.StringData(1)] = [int]$row.StringData(3) }
$view.Close()
if ($sequences.RemoveExistingProducts -le $sequences.InstallInitialize -or
    $sequences.RemoveExistingProducts -ge $sequences.InstallFinalize) {
    throw 'Removal of the previous MSI must be inside the rollback transaction.'
}
$registration = $false
$runValues = 0
$view = $database.OpenView('SELECT * FROM Registry')
$view.Execute()
while ($row = $view.Fetch()) {
    $key = $row.StringData(3)
    $isRunValue = $key -eq 'Software\Microsoft\Windows\CurrentVersion\Run' -and
        $row.StringData(4) -eq 'Hyperion' -and $row.StringData(5) -eq '[HyperionAutostartCommand]' -and
        $row.StringData(6) -eq 'InstallerRegistration'
    if ($isRunValue) { $runValues++ }
    if ($row.StringData(2) -ne '1' -or
        (($key -ne 'Software\Exocortex\Hyperion\Installer' -and $key -ne 'Software\Exocortex\Hyperion\Installer\Files') -and !$isRunValue)) {
        throw 'MSI registry ownership exceeds installer registration and the default profile startup value.'
    }
    if ($row.StringData(4) -eq 'InstallDirectory' -and $row.StringData(5) -eq '[INSTALLDIR]') { $registration = $true }
}
$view.Close()
if (!$registration -or $runValues -ne 1) { throw 'MSI update guard or default-profile startup ownership is invalid.' }
$allowedActions = @{
    InitializeAUTOSTART = @(51, 'HYPERION_AUTOSTART', '1')
    InitializeDESKTOP_SHORTCUT = @(51, 'HYPERION_DESKTOP_SHORTCUT', '1')
    InitializeINSTALLDIR = @(51, 'INSTALLDIR', '[HYPERION_PREVIOUS_INSTALLDIR]')
    InitializeLegacyAUTOSTART = @(51, 'HYPERION_AUTOSTART', '1')
    InitializeLegacyDESKTOP_SHORTCUT = @(51, 'HYPERION_DESKTOP_SHORTCUT', '1')
    InitializeLegacyINSTALLDIR = @(51, 'INSTALLDIR', '[LEGACY_NEPTUNE_PREVIOUS_INSTALLDIR]')
    RejectUpgradeRelocation = @(19, '', 'Hyperion upgrades keep the existing installation folder. To move Hyperion, uninstall and reinstall; profiles and connections are preserved.')
    SetAutostartCommand = @(51, 'HyperionAutostartCommand', '')
    LaunchHyperion = @(210, '', '--profile default')
    TrustHyperionPublisher = @(18, '', '--trust-update-publisher')
    WixUIValidatePath_X64 = @(65, 'WixUiCa_X64', 'ValidatePath')
}
# Derive the stable file identifier using the same public path contract as authoring.
$hash = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes('Hyperion.Windows.exe'))
$fileId = 'F' + [Convert]::ToHexString($hash).ToLowerInvariant().Substring(0,30)
$allowedActions.SetAutostartCommand[2] = '"[#' + $fileId + ']" --profile "default" --minimized'
$allowedActions.LaunchHyperion[1] = $fileId
$allowedActions.TrustHyperionPublisher[1] = $fileId
$actionCount = 0
$view = $database.OpenView('SELECT * FROM CustomAction')
$view.Execute()
while ($row = $view.Fetch()) {
    $name = $row.StringData(1)
    $expected = $allowedActions[$name]
    if (!$expected -or [int]$row.StringData(2) -ne $expected[0] -or
        $row.StringData(3) -ne $expected[1] -or $row.StringData(4) -ne $expected[2]) {
        throw "Unexpected MSI custom action: $name"
    }
    if ($name -in @('LaunchHyperion', 'TrustHyperionPublisher', 'WixUIValidatePath_X64') -and $sequences.ContainsKey($name)) {
        throw 'UI-only launch and path validation must not execute during silent installation.'
    }
    $actionCount++
}
$view.Close()
if ($actionCount -ne $allowedActions.Count) { throw 'Expected setup actions are absent.' }
$launchBound = $false
$trustBound = $false
$view = $database.OpenView('SELECT * FROM ControlEvent')
$view.Execute()
while ($row = $view.Fetch()) {
    if ($row.StringData(3) -eq 'DoAction' -and $row.StringData(4) -eq 'TrustHyperionPublisher') {
        if ($row.StringData(1) -ne 'ExitDialog' -or $row.StringData(2) -ne 'Finish' -or
            $row.StringData(5) -ne 'HYPERION_TRUST_PUBLISHER = "1" AND UILevel = 5 AND NOT REMOVE') {
            throw 'Publisher trust must require the explicit interactive Finish-page choice.'
        }
        $trustBound = $true
    }
    if ($row.StringData(3) -eq 'DoAction' -and $row.StringData(4) -eq 'LaunchHyperion') {
        if ($row.StringData(1) -ne 'ExitDialog' -or $row.StringData(2) -ne 'Finish' -or
            $row.StringData(5) -ne 'WIXUI_EXITDIALOGOPTIONALCHECKBOX = "1" AND NOT Installed AND NOT REMOVE') {
            throw 'Launch must be an explicit Finish-page choice after installation.'
        }
        $launchBound = $true
    }
}
$view.Close()
if (!$launchBound -or !$trustBound -or $properties.ContainsKey('HYPERION_TRUST_PUBLISHER') -or $properties.ContainsKey('WIXUI_EXITDIALOGOPTIONALCHECKBOX') -or $properties.ContainsKey('ARPNOMODIFY')) {
    throw 'Setup must offer maintenance and leave launch unchecked by default.'
}
$directories = @{}
$view = $database.OpenView('SELECT * FROM Directory')
$view.Execute()
while ($row = $view.Fetch()) {
    $directories[$row.StringData(1)] = @{ parent = $row.StringData(2); name = $row.StringData(3).Split('|')[-1] }
}
$view.Close()
if ($directories.INSTALLDIR.parent -ne 'ExocortexPrograms' -or $directories.INSTALLDIR.name -ne 'Hyperion' -or
    $directories.ExocortexPrograms.parent -ne 'UserPrograms' -or $directories.UserPrograms.parent -ne 'LocalAppDataFolder') {
    throw 'MSI application directory does not use the approved per-user application location.'
}
$evidence = @{
    schema = 'exocortex.hyperion.windows-msi-inspection.v1'
    status = 'PASS'
    version = $Version
    product_code = $properties.ProductCode
    upgrade_code = $properties.UpgradeCode
    installer_sha256 = (Get-FileHash -LiteralPath $InstallerPath -Algorithm SHA256).Hash.ToLowerInvariant()
    per_user = $true
    limited_privileges = $true
    rollback_sequence = $sequences.RemoveExistingProducts
    registry_scope = 'HKCU installer registration and only Run/Hyperion; no profiles, credentials or other startup values'
    custom_actions = $actionCount
    silent_launch = $false
    wizard = 'directory, desktop shortcut, default-profile autostart, optional Finish launch, maintenance'
    inspection_mode = 'read-only database; no installation or application launch'
}
$evidence | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $EvidencePath -Encoding utf8
Write-Output 'PASS read-only MSI scope, upgrade transaction, profile isolation and update guard registration'
