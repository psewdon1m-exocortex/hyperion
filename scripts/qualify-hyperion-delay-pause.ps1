param([Parameter(Mandatory)][string]$Exe,[Parameter(Mandatory)][string]$Fixture,[Parameter(Mandatory)][string]$Digest)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    (Get-FileHash -LiteralPath $Exe).Hash -ine $Digest -or (Get-AuthenticodeSignature $Exe).Status -ne 'Valid') {
    throw 'A signed executable on the disposable fixture is required.'
}
$profile = 'qa-delay-0312'
$state = Join-Path $env:LOCALAPPDATA "Hyperion\profiles\$profile"
$source = Join-Path $env:LOCALAPPDATA 'HyperionDelaySource'
$log = Join-Path $state 'desktop-view.json'
$evidence = Join-Path $Fixture 'evidence'
if ((Test-Path $state) -or (Test-Path $source)) { throw 'The delay probe requires a fresh fixture.' }
$python = (Get-Command python.exe -CommandType Application | Select-Object -First 1).Source
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,WindowsBase,System.Security
function Start-Client {
    $p = Start-Process -FilePath $Exe -ArgumentList @('--profile',$profile) -PassThru
    for ($i=0; $i -lt 200; $i++) {
        $p.Refresh()
        if ($p.HasExited) { throw 'The signed test client exited.' }
        if ($p.MainWindowHandle -ne 0 -and $p.MainWindowTitle -eq "Hyperion $([char]0xb7) $profile" -and (Test-Path (Join-Path $state 'hyperion.db'))) { return $p }
        Start-Sleep -Milliseconds 100
    }
    throw "Missing test window. Title $($p.MainWindowTitle), database $(Test-Path (Join-Path $state 'hyperion.db'))."
}
function Close-Client($p) {
    if (!$p.CloseMainWindow() -or !$p.WaitForExit(25000)) { throw 'The test client did not stop cleanly.' }
}
function Find-Card($p,[string]$label) {
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$label)
    for ($i=0; $i -lt 120; $i++) {
        $window = [Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
        $element = $window.FindFirst([Windows.Automation.TreeScope]::Descendants,$condition)
        if ($element -and $element.Current.IsEnabled -and $element.Current.ProcessId -eq $p.Id) { return $element }
        Start-Sleep -Milliseconds 100
    }
    throw "Control unavailable: $label"
}
function Toggle-Folder($p,[string]$expected) {
    $control = Find-Card $p 'Sync this folder'
    if ($control.Current.HelpText -ne $source) { throw 'Wrong fixture root.' }
    $pattern = $control.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($pattern.Current.ToggleState.ToString() -ne $expected) { throw 'Unexpected folder state.' }
    $pattern.Toggle()
}
function Wait-Log([string]$action, [int]$count) {
    for ($i=0; $i -lt 250; $i++) {
        try { $events = (Get-Content -LiteralPath $log -Raw -Encoding utf8 | ConvertFrom-Json).Log } catch { $events=@() }
        if (@($events | Where-Object Action -eq $action).Count -ge $count) { return }
        Start-Sleep -Milliseconds 100
    }
    throw "Activity missing: $action"
}
New-Item -ItemType Directory -Path $state,$source | Out-Null
$view = @{Schema='neptune.desktop-view.v1';Theme="Dark";Alias='Saturn';StayInTray=$false;ConnectionPaused=$false;Log=@()}
[IO.File]::WriteAllText($log, ($view | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
$client = Start-Client
Close-Client $client
$testFile = Join-Path $source 'work.txt'
Set-Content -LiteralPath $testFile -Value 'fixture only' -Encoding UTF8
$before = (Get-FileHash -LiteralPath $testFile).Hash
function Protect-Fixture([string]$plain) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($plain)
    [Convert]::ToBase64String([Security.Cryptography.ProtectedData]::Protect($bytes,$null,[Security.Cryptography.DataProtectionScope]::CurrentUser))
}
@{KernelOrigin='https://kernel.test';KernelToken=Protect-Fixture ('a'*43);SaturnToken=Protect-Fixture ('b'*43);RemoteFolder='Fixture'} |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $state 'connection.json') -Encoding UTF8
@'
import sqlite3, pathlib, sys, datetime
state, root = map(pathlib.Path, sys.argv[1:])
client = (state / "client-instance-id").read_text().strip()
with sqlite3.connect(state / "hyperion.db") as db:
    db.execute("INSERT INTO sync_mappings(mapping_id,client_instance_id,local_path,enabled,created_at,exact_mirror,sync_delay_seconds) VALUES(?,?,?,1,?,1,3600)",
               ("delay-fixture",client,str(root),datetime.datetime.now(datetime.timezone.utc).isoformat()))
'@ | & $python -I -B -S - $state $source
if ($LASTEXITCODE) { throw 'Fixture setup failed.' }
$client = Start-Client
try {
    $folders = Find-Card $client 'Folders'
    $folders.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-Log 'Sync started' 1
    for ($i=0; $i -lt 200 -and !(Test-Path (Join-Path $state 'incremental-sync\queue.db')); $i++) { Start-Sleep -Milliseconds 20 }
    Toggle-Folder $client 'On'
    Wait-Log 'Folder paused' 1
    Toggle-Folder $client 'Off'
    Wait-Log 'Sync scheduled' 1
    Toggle-Folder $client 'On'
    Wait-Log 'Folder paused' 2
} finally { Close-Client $client }
$events = (Get-Content -LiteralPath $log -Raw -Encoding utf8 | ConvertFrom-Json).Log
if (@($events | Where-Object { $_.Action -eq 'Waiting to retry' -or $_.Level -in 'Warning','Error' }).Count -or
    (Get-FileHash -LiteralPath $testFile).Hash -ne $before) { throw 'Unexpected retry, warning or content change.' }
@'
import sqlite3, pathlib, sys
root = pathlib.Path(sys.argv[1])
with sqlite3.connect((root / "hyperion.db").as_uri()+"?mode=ro",uri=True) as db:
    assert db.execute("select enabled,sync_delay_seconds from sync_mappings").fetchall()==[(0,3600)]
    assert db.execute("select count(*) from sync_files").fetchone()==(0,)
with sqlite3.connect((root / "incremental-sync/queue.db").as_uri()+"?mode=ro",uri=True) as db:
    assert db.execute("select enabled from incremental_roots").fetchall()==[(0,)]
    assert db.execute("select count(*) from incremental_paths").fetchone()==(0,)
'@ | & $python -I -B -S - $state
if ($LASTEXITCODE) { throw 'Pause did not clear the active queue.' }
@{status='PASS';sha256=$Digest;pauseCount=2;retryWarnings=0;delay=3600;unchanged=$true} |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidence 'delay-pause-result.json') -Encoding UTF8
