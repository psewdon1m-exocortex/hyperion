param([Parameter(Mandatory)][int]$ProcessId,[Parameter(Mandatory)][string]$Executable,[Parameter(Mandatory)][string]$Digest,[Parameter(Mandatory)][string]$EvidencePath)
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_REPOSITORY -ne 'psewdon1m-exocortex/hyperion'){throw 'Only an actual disposable Hyperion Actions runner is allowed'}
$identity=[Security.Principal.WindowsIdentity]::GetCurrent()
if(([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'Exact standard test user required'}
$row=Get-CimInstance Win32_Process -Filter "ProcessId = $ProcessId"
if(!$row -or (Invoke-CimMethod -InputObject $row -MethodName GetOwnerSid).Sid -ne $identity.User.Value){throw 'Process belongs to another user'}
$actor=Get-Process -Id $ProcessId
if([IO.Path]::GetFullPath($actor.Path) -ine [IO.Path]::GetFullPath($Executable) -or (Get-FileHash -LiteralPath $Executable).Hash -ine $Digest){throw 'Exact process path/digest differs'}
Add-Type -TypeDefinition @'
using System;using System.Text;using System.Runtime.InteropServices;
public static class QualifiedHyperionLifecycle {
 [StructLayout(LayoutKind.Sequential)] public struct UniqueProcess { public uint pid; public System.Runtime.InteropServices.ComTypes.FILETIME start; }
 [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] public struct ProcessInfo {
  public UniqueProcess process;[MarshalAs(UnmanagedType.ByValTStr,SizeConst=256)]public string appName;[MarshalAs(UnmanagedType.ByValTStr,SizeConst=64)]public string serviceName;public uint appType,status,session;[MarshalAs(UnmanagedType.Bool)]public bool restartable;
 }
 [DllImport("rstrtmgr.dll",CharSet=CharSet.Unicode)]public static extern int RmStartSession(out uint handle,int flags,StringBuilder key);
 [DllImport("rstrtmgr.dll",CharSet=CharSet.Unicode)]public static extern int RmRegisterResources(uint handle,uint files,string[] filenames,uint apps,UniqueProcess[] processes,uint services,string[] serviceNames);
 [DllImport("rstrtmgr.dll")]public static extern int RmGetList(uint handle,out uint needed,ref uint count,[In,Out]ProcessInfo[] info,ref uint reasons);
 [DllImport("rstrtmgr.dll")]public static extern int RmShutdown(uint handle,uint flags,IntPtr callback);
 [DllImport("rstrtmgr.dll")]public static extern int RmEndSession(uint handle);
}
'@
$session=[uint32]0
if([QualifiedHyperionLifecycle]::RmStartSession([ref]$session,0,[Text.StringBuilder]::new(33))){throw 'Lifecycle session failed'}
try{
 $unique=[QualifiedHyperionLifecycle+UniqueProcess]::new();$unique.pid=$actor.Id
 $ticks=[BitConverter]::GetBytes($actor.StartTime.ToUniversalTime().ToFileTimeUtc());$unique.start.dwLowDateTime=[BitConverter]::ToInt32($ticks,0);$unique.start.dwHighDateTime=[BitConverter]::ToInt32($ticks,4)
 if([QualifiedHyperionLifecycle]::RmRegisterResources($session,0,$null,1,@($unique),0,$null)){throw 'Exact lifecycle registration failed'}
 $needed=[uint32]0;$count=[uint32]0;$reasons=[uint32]0
 $code=[QualifiedHyperionLifecycle]::RmGetList($session,[ref]$needed,[ref]$count,$null,[ref]$reasons)
 if($code -notin @(0,234) -or $needed -ne 1){throw 'Lifecycle scope must remain singular'}
 $count=$needed;$info=[QualifiedHyperionLifecycle+ProcessInfo[]]::new($count)
 $code=[QualifiedHyperionLifecycle]::RmGetList($session,[ref]$needed,[ref]$count,$info,[ref]$reasons)
 if($code -ne 0 -or $count -ne 1 -or $info[0].process.pid -ne $actor.Id){throw 'Lifecycle tuple changed'}
 $code=[QualifiedHyperionLifecycle]::RmShutdown($session,0,[IntPtr]::Zero);$joined=$actor.WaitForExit(15000)
 @{source='fb4f35ba026e3de0c23f113a21f701b17e4decae';processId=$actor.Id;startedUtc=$actor.StartTime.ToUniversalTime().ToString('o');digest=$Digest;rmCode=$code;joined=$joined;flags=0;force=$false;registeredApps=$count;productQuitButtonPassClaimed=$false}|ConvertTo-Json|Set-Content -LiteralPath $EvidencePath -Encoding utf8NoBOM
 if($code -ne 0 -or !$joined){throw 'Actor remains pending; no forced teardown'}
}finally{[void][QualifiedHyperionLifecycle]::RmEndSession($session)}
