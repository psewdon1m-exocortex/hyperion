param([string]$Case,[string]$ExpectedSid,[string]$ExpectedProfile)
$ErrorActionPreference='Stop'
$id=[Security.Principal.WindowsIdentity]::GetCurrent()
if($id.User.Value -cne $ExpectedSid -or ([Security.Principal.WindowsPrincipal]::new($id)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'Owned standard fixture SID required'}
$local=[Environment]::GetFolderPath('LocalApplicationData')
if($local -cne (Join-Path $ExpectedProfile 'AppData\Local')){throw 'Unexpected user profile'}
$out=Join-Path $Case 'evidence'
$legacy=Join-Path $local 'Neptune';$canon=Join-Path $local 'Hyperion'
if((Test-Path -LiteralPath $legacy) -or (Test-Path -LiteralPath $canon)){throw 'Fixture profile root is already populated'}
$oldMsi=Join-Path $Case 'neptune-windows-0.2.5-win-x64.msi';$newMsi=Join-Path $Case 'hyperion-windows-0.3.28-win-x64.msi'
$oldSha='0a476ff66bccc2d0dcdc422d4893be1931eaeb4cf35ef899a71f5bd3977a69b2'
$newSha='2c6b1ce3b96981674000658ac5f84597f7d72ef22d7dd7a6f04bb30506312d9b'
function Hash([string]$file){(Get-FileHash -LiteralPath $file).Hash.ToLowerInvariant()}
function Run([string]$exe,[string]$options){
 $s=New-Object Diagnostics.ProcessStartInfo($exe)
 $s.Arguments=$options;$s.WorkingDirectory=Split-Path -Parent $exe;$s.UseShellExecute=$false;$s.CreateNoWindow=$true
 $p=[Diagnostics.Process]::Start($s);try{if(!$p.WaitForExit(100000)){throw ('Native process timed out: '+[IO.Path]::GetFileName($exe))};$p.ExitCode}finally{$p.Dispose()}
}
function Msi([string]$label,[string]$arg){Run 'C:\Windows\System32\msiexec.exe' ($arg+' /qn /norestart /l*v "'+(Join-Path $out "$label.log")+'"')}
function Check([int]$code,[string]$step){if($code -ne 0){throw "$step exited $code"}}
function Profile([string]$exe,[string]$name,[string]$command,[string]$result){Run $exe ('--profile '+$name+' --profile-command '+$command+' --output "'+$result+'"')}
if((Hash $oldMsi) -cne '6496789374f09080840e79eba75ff4cbc33c4608184b9f919eddd02793a1b5c9' -or (Hash $newMsi) -cne 'dd063a9418276e2865e87ae52d5f23b3d4abeba2c9c4b7662afe3e29e707e5c0'){throw 'Exact MSI inputs changed'}
Add-Type -AssemblyName System.Security
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class FixtureSqlite {
  [DllImport("winsqlite3.dll", CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_open([MarshalAs(UnmanagedType.LPStr)] string p,out IntPtr h);
  [DllImport("winsqlite3.dll", CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_exec(IntPtr h,[MarshalAs(UnmanagedType.LPStr)] string sql,IntPtr f,IntPtr u,IntPtr e);
  [DllImport("winsqlite3.dll", CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_close(IntPtr h);
  public static void Seed(string path) {
    IntPtr handle;
    int result=sqlite3_open(path,out handle);
    try {
      if(result!=0 || sqlite3_exec(handle,"CREATE TABLE sync_mappings(mapping_id TEXT PRIMARY KEY,client_instance_id TEXT NOT NULL,local_path TEXT NOT NULL,enabled INTEGER NOT NULL,created_at TEXT NOT NULL,UNIQUE(client_instance_id,local_path)); INSERT INTO sync_mappings VALUES('mapping-a','client-fixture','C:/isolated-paused-source',0,'2026-12-08'); CREATE TABLE acceptance_sentinel(id INTEGER PRIMARY KEY, value TEXT NOT NULL); INSERT INTO acceptance_sentinel VALUES(1,'migration fixture');",IntPtr.Zero,IntPtr.Zero,IntPtr.Zero)!=0) throw new InvalidOperationException("SQLite fixture failed.");
    } finally { if(handle!=IntPtr.Zero) sqlite3_close(handle); }
  }
}
"@
Check (Msi 'install-authentic-025' ('/i "'+$oldMsi+'" NEPTUNE_UI_CHOICES=1 NEPTUNE_AUTOSTART=0 NEPTUNE_DESKTOP_SHORTCUT=0')) 'Install published Neptune 0.2.5'
$oldInstall=[IO.Path]::GetFullPath((Get-ItemProperty -LiteralPath HKCU:\Software\Exocortex\Neptune\Installer).InstallDirectory)
if(!$oldInstall.StartsWith($local+'\',[StringComparison]::OrdinalIgnoreCase)){throw 'Unexpected old installation root'}
$oldExe=Join-Path $oldInstall 'Neptune.Windows.exe'
if((Hash $oldExe) -cne $oldSha){throw 'Installed legacy executable differs from released inventory'}
$backupInstall=Join-Path $local 'Exocortex-Hyperion-Legacy-Probe'
Copy-Item -LiteralPath $oldInstall.TrimEnd('\') -Destination $backupInstall -Recurse
$fenceExe=Join-Path $backupInstall 'Neptune.Windows.exe'
if((Hash $fenceExe) -cne $oldSha){throw 'Legacy fence executable mismatch'}
$seeds=@()
foreach($name in (1..12 | ForEach-Object {'qa-{0:D2}' -f $_})){
 Check (Profile $oldExe $name 'pause' (Join-Path $out "$name-old.json")) 'Genuine legacy profile initialization'
 $source=Join-Path $legacy "profiles\$name"
 if(!(Test-Path -LiteralPath $source -PathType Container)){throw 'Legacy profile was not created'}
 [IO.File]::WriteAllText((Join-Path $source 'client-instance-id'),'client-'+[guid]::NewGuid().ToString('N')+[Environment]::NewLine)
 [IO.File]::WriteAllText((Join-Path $source 'unknown-sentinel.txt'),"unknown content $name")
 [FixtureSqlite]::Seed((Join-Path $source 'neptune.db'))
 $blob=[Security.Cryptography.ProtectedData]::Protect([Text.Encoding]::UTF8.GetBytes("test-only dpapi $name"),$null,[Security.Cryptography.DataProtectionScope]::CurrentUser)
 [IO.File]::WriteAllBytes((Join-Path $source 'test-dpapi.bin'),$blob)
 $inventory=@(Get-ChildItem -LiteralPath $source -File|Sort-Object Name|ForEach-Object{[pscustomobject]@{name=$_.Name;sha=(Hash $_.FullName)}})
 $seeds+=@{id=$name;source=$source;inventory=$inventory}
}
Check (Msi 'upgrade-signed-0328' ('/i "'+$newMsi+'" HYPERION_UI_CHOICES=1 HYPERION_AUTOSTART=0 HYPERION_DESKTOP_SHORTCUT=0')) 'Install signed Hyperion over 0.2.5'
$newInstall=[IO.Path]::GetFullPath((Get-ItemProperty -LiteralPath HKCU:\Software\Exocortex\Hyperion\Installer).InstallDirectory)
if($newInstall.TrimEnd('\') -cne $oldInstall.TrimEnd('\')){throw 'Installation directory changed'}
$newExe=Join-Path $newInstall 'Hyperion.Windows.exe'
if((Hash $newExe) -cne $newSha){throw 'Installed candidate EXE bytes differ'}
foreach($seed in $seeds){
 $name=$seed.id;$report=Join-Path $out "$name-current.json"
 Check (Profile $newExe $name 'inspect' $report) 'Genuine Hyperion activation and read-back'
 $check=Get-Content -LiteralPath $report -Raw|ConvertFrom-Json
 if($check.profile -cne $name -or @($check.databases|Where-Object Database -eq 'hyperion.db').Count -ne 1){throw 'The signed client did not report the migrated SQLite path'}
 $destination=Join-Path $canon "profiles\$name"
 foreach($item in $seed.inventory){
  $newName=if($item.name -ceq 'neptune.db'){'hyperion.db'}else{$item.name}
  if((Hash (Join-Path $seed.source $item.name)) -cne $item.sha -or (Hash (Join-Path $destination $newName)) -cne $item.sha){throw "Legacy or copied profile bytes differ: $name / $newName"}
 }
 $blob=[IO.File]::ReadAllBytes((Join-Path $destination 'test-dpapi.bin'))
 $clear=[Security.Cryptography.ProtectedData]::Unprotect($blob,$null,[Security.Cryptography.DataProtectionScope]::CurrentUser)
 if([Text.Encoding]::UTF8.GetString($clear) -cne "test-only dpapi $name"){throw 'Copied test DPAPI item failed under the same SID'}
}
if(!(Test-Path -LiteralPath (Join-Path $legacy 'profiles\.hyperion-migration.json') -PathType Leaf)){throw 'Legacy migration fence missing'}
$refusal=Profile $fenceExe 'qa-01' 'inspect' (Join-Path $out 'legacy-fence.json')
if($refusal -eq 0){throw 'Published legacy executable could reopen the migrated profile'}
foreach($seed in $seeds){foreach($item in $seed.inventory){if((Hash (Join-Path $seed.source $item.name)) -cne $item.sha){throw 'Legacy refusal changed original bytes'}}}
Check (Msi 'remove-exact-owned-0328' ('/x "'+$newMsi+'"')) 'Uninstall owned per-user test client'
foreach($seed in $seeds){if(!(Test-Path -LiteralPath (Join-Path $canon ("profiles\"+$seed.id)) -PathType Container)){throw 'The per-user uninstall removed a migrated profile'}}
[ordered]@{status='PASS';candidate='15aeb6cc56f8c94dacac18aa5c6dc72a516803a7';sourceMsiSha256=(Hash $oldMsi);candidateMsiSha256=(Hash $newMsi);legacyExeSha256=$oldSha;installedExeSha256=$newSha;syntheticProfiles=$seeds.Count;sqliteRenamedAndBytePreserved=$true;dpapiReadable=$true;originalLegacyTreePreserved=$true;legacyFenceExit=$refusal;perUserInstallUpgradeUninstall=$true;scope='Native authentic Neptune 0.2.5 to Hyperion 0.3.28 MSI and actual signed CLI migration using portable-agnostic synthetic profiles'}|ConvertTo-Json -Depth 7|Set-Content -LiteralPath (Join-Path $out 'migration-result.json') -Encoding UTF8
