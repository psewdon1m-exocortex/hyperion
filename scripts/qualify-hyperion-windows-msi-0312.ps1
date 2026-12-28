[CmdletBinding(DefaultParameterSetName = 'Runner')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Runner')][string]$Assets,
    [Parameter(Mandatory, ParameterSetName = 'Runner')][string]$Evidence,
    [Parameter(Mandatory, ParameterSetName = 'Fixture')][string]$Fixture,
    [Parameter(Mandatory, ParameterSetName = 'Fixture')][string]$ExpectedSid,
    [ValidateSet('Install', 'Legacy', 'Portable')][string]$Scenario = 'Install'
)

$ErrorActionPreference = 'Stop'
$source = '0f0c8254eb902f2fe3d51b5208a387ee64d62483'
$signer = 'ADB2CD23F8CC8F90A8E221BC9E5EE0F6340BB92B'
$baseline = @{
    Name = 'hyperion-windows-0.3.11-win-x64.msi'
    MSI = 'd7c0723a62f84b3b9e6b52dd4366f14024d04a2776a7f6273f25972d879c45dd'
    Exe = 'd2b85a6cd52a36b6b354dc4b72eab137ae48f3063e4999d06bafb25dfae8fcc6'
    Version = '0.3.11'
}
$candidate = @{
    Name = 'hyperion-windows-0.3.12-win-x64.msi'
    MSI = '4691668e200763839085746afa7eabe069ddca1bec0570d0c9a1f004e335179c'
    Exe = '0dd7aeb2d5ca6d4bb5c1af7f1e8de27c6873babb6a77f4e9751772b08eaaaf11'
    Version = '0.3.12'
}

$legacy = @{
    Name = 'neptune-windows-0.2.5-win-x64.msi'
    MSI = '6496789374f09080840e79eba75ff4cbc33c4608184b9f919eddd02793a1b5c9'
    Exe = '0a476ff66bccc2d0dcdc422d4893be1931eaeb4cf35ef899a71f5bd3977a69b2'
    Version = '0.2.5'
}
$packages = @($baseline, $candidate)
if ($Scenario -eq 'Legacy') { $packages += $legacy }

$portable = [ordered]@{
    'hyperion-windows-0.3.11-win-x64.zip' = 'b04a9ce6fefe65228c1c9e9037d752ffbff3918d7f4adf6a40aeb9d141f348d5'
    'hyperion-windows-0.3.12-win-x64.zip' = 'cf4567e30dc6e5329472985311dec948aecba0cb35d61fff9bf69a9931c9e638'
}

function Assert-Hash([string]$File, [string]$Sha256) {
    if ((Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash -ine $Sha256) {
        throw "Pinned digest mismatch for $([IO.Path]::GetFileName($File))"
    }
}

function Assert-Signer([string]$File) {
    $signature = Get-AuthenticodeSignature -LiteralPath $File
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $signer -or !$signature.TimeStamperCertificate) {
        throw "Windows did not trust the pinned, timestamped signer for $([IO.Path]::GetFileName($File)). Status $($signature.Status)."
    }
}

if ($PSCmdlet.ParameterSetName -eq 'Fixture') {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if ($identity.User.Value -ne $ExpectedSid -or $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'A dedicated nonadministrator test SID is required.'
    }

    $log = Join-Path $Fixture 'evidence'
    # LoadUserProfile gives the child the right SID but may inherit the launcher's environment block.
    $profileKey = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\' + $ExpectedSid
    $userRoot = [Environment]::ExpandEnvironmentVariables((Get-ItemPropertyValue -LiteralPath $profileKey -Name ProfileImagePath))
    if ((Split-Path $userRoot -Leaf) -ne ($identity.Name -split '\\')[-1] -or !(Test-Path -LiteralPath $userRoot -PathType Container)) {
        throw 'Windows did not load the dedicated SID profile.'
    }
    $env:USERPROFILE = $userRoot
    $env:APPDATA = Join-Path $userRoot 'AppData\Roaming'
    $local = Join-Path $userRoot 'AppData\Local'
    $env:LOCALAPPDATA = $local
    $env:TEMP = Join-Path $local 'Temp'
    $env:TMP = $env:TEMP
    New-Item -ItemType Directory -Path $env:TEMP -Force | Out-Null
    if ($Scenario -eq 'Portable') {
        try {
            & (Join-Path $Fixture 'native-portable.ps1') -Fixture $Fixture -LocalProfile $local
            exit 0
        } catch {
            $_.Exception.Message | Set-Content -LiteralPath (Join-Path $log 'failure.txt') -Encoding utf8NoBOM
            throw
        }
    }

    if ($Scenario -eq 'Legacy') {
        try {
            & (Join-Path $Fixture 'native-legacy.ps1') -Case $Fixture -ExpectedSid $ExpectedSid -ExpectedProfile $userRoot
            exit 0
        } catch {
            $_.Exception.Message | Set-Content -LiteralPath (Join-Path $log 'failure.txt') -Encoding utf8NoBOM
            throw
        }
    }

    $registration = 'HKCU:\Software\Exocortex\Hyperion\Installer'
    $install = Join-Path $local 'Programs\Exocortex\Hyperion'
    $exe = Join-Path $install 'Hyperion.Windows.exe'
    $profiles = Join-Path $local 'Hyperion\profiles'
    if ((Test-Path -LiteralPath $install) -or (Test-Path -LiteralPath $profiles)) {
        throw 'Fresh fixture required before first install.'
    }
    $steps = [ordered]@{}
    function Invoke-Installer([string]$Case, [string]$Action, [hashtable]$Package, [int]$ExpectedExit) {
        $artifact = Join-Path $Fixture $Package.Name
        Assert-Hash $artifact $Package.MSI
        Assert-Signer $artifact
        $arguments = @($Action, ('"{0}"' -f $artifact), '/qn', '/norestart', '/l*v',
            ('"{0}"' -f (Join-Path $log "$Case.log")))
        if ($Action -eq '/i') { $arguments += @('HYPERION_DESKTOP_SHORTCUT=0', 'HYPERION_AUTOSTART=0') }
        $process = Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\msiexec.exe') -ArgumentList $arguments -WindowStyle Hidden -PassThru
        if (!$process.WaitForExit(105000)) { throw "Windows Installer did not exit during $Case." }
        $steps[$Case] = $process.ExitCode
        if ($process.ExitCode -ne $ExpectedExit) {
            throw "Windows Installer returned $($process.ExitCode) during $Case. Expected $ExpectedExit."
        }
    }

    function Assert-Installed([hashtable]$Package) {
        Assert-Hash $exe $Package.Exe
        Assert-Signer $exe
        $registered = Get-ItemPropertyValue -LiteralPath $registration -Name InstallDirectory
        if ($registered.TrimEnd('\') -ine $install) { throw 'The MSI registered an installation outside the fixture path.' }
        $version = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion
        if ($version -notmatch ('^' + [regex]::Escape($Package.Version) + '(?:$|[.+-])')) {
            throw "Unexpected installed version $version."
        }
    }

    function Assert-Profiles([hashtable]$Expected) {
        $actual = @(Get-ChildItem -LiteralPath $profiles -File -Recurse)
        if ($actual.Count -ne $Expected.Count) { throw 'The installer changed the profile file set.' }
        foreach ($item in $Expected.GetEnumerator()) { Assert-Hash $item.Key $item.Value }
    }

    try {
        Invoke-Installer 'fresh-candidate' '/i' $candidate 0
        Assert-Installed $candidate
        Invoke-Installer 'remove-fresh-candidate' '/x' $candidate 0
        if (Test-Path -LiteralPath $exe) { throw 'Fresh MSI uninstall left the executable.' }
        Invoke-Installer 'baseline-install' '/i' $baseline 0
        Assert-Installed $baseline

        $files = @{}
        foreach ($n in 1..12) {
            $state = Join-Path $profiles "fixture-$n"
            New-Item -ItemType Directory -Path $state -Force | Out-Null
            foreach ($name in @('preferences.json', 'mappings.json')) {
                $file = Join-Path $state $name
                [ordered]@{schema = 'hyperion.qa.marker.v1'; profile = $n; name = $name } |
                    ConvertTo-Json -Compress | Set-Content -LiteralPath $file -Encoding utf8NoBOM
                $files[$file] = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
            }
        }
        Invoke-Installer 'candidate-upgrade' '/i' $candidate 0
        Assert-Installed $candidate
        Assert-Profiles $files
        Invoke-Installer 'predecessor-refused' '/i' $baseline 1603
        Assert-Installed $candidate
        Assert-Profiles $files
        Invoke-Installer 'candidate-uninstall' '/x' $candidate 0
        if (Test-Path -LiteralPath $exe) { throw 'Candidate MSI uninstall left the executable.' }
        Assert-Profiles $files

        [ordered]@{
            status = 'PASS_NATIVE_MSI_SCOPE'
            source = $source
            candidateMsiSha256 = $candidate.MSI
            candidateExeSha256 = $candidate.Exe
            predecessorMsiSha256 = $baseline.MSI
            authenticode = $signer
            standardUser = $true
            preservedProfileFiles = $files.Count
            installUpgradeDowngradeAndUninstall = $steps
            applicationSelfUpdate = 'NOT_RUN'
            legacyProfileMigration = 'NOT_RUN'
            deployment = $false
        } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $log 'native-msi-result.json') -Encoding utf8NoBOM

        Invoke-Installer 'baseline-install-for-product-update' '/i' $baseline 0
        Assert-Installed $baseline
        $stage = Join-Path $local 'Exocortex-Hyperion-Qualified-Update'
        New-Item -ItemType Directory -Path $stage | Out-Null
        $helper = Join-Path $stage 'Hyperion.Windows.exe'
        Copy-Item -LiteralPath $exe -Destination $helper
        Assert-Hash $helper $baseline.Exe
        Assert-Signer $helper
        $metadata = [ordered]@{
            Packaging = 'per-user-msi'
            Package = Join-Path $Fixture $candidate.Name
            Sha256 = $candidate.MSI
            Version = $candidate.Version
            PreviousPackage = Join-Path $Fixture $baseline.Name
            PreviousSha256 = $baseline.MSI
            Product = 'hyperion-windows'
            Executable = 'Hyperion.Windows.exe'
        }
        $metadata | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $stage 'update-package.json') -Encoding utf8NoBOM
        $parent = Start-Process -FilePath $env:ComSpec -ArgumentList '/d /c exit 0' -WindowStyle Hidden -PassThru
        $applyArgs = @('--apply-update', '--source', ('"{0}"' -f $stage), '--target', ('"{0}"' -f $install),
            '--profile', 'native-auto', '--wait-pid', $parent.Id)
        $apply = Start-Process -FilePath $helper -ArgumentList $applyArgs -WorkingDirectory $stage -WindowStyle Hidden -PassThru
        if (!$apply.WaitForExit(150000)) { throw 'The native installed update helper did not exit.' }
        $journalPath = "$install.hyperion-update.json"
        $journal = if (Test-Path -LiteralPath $journalPath) { Get-Content -Raw -LiteralPath $journalPath | ConvertFrom-Json }
        [ordered]@{helperExit = $apply.ExitCode; phase = $journal.Phase; packaging = $journal.Packaging;
            installedExecutableSha256 = if (Test-Path -LiteralPath $exe) { (Get-FileHash -LiteralPath $exe).Hash.ToLowerInvariant() }
        } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $log 'product-apply-diagnostic.json') -Encoding utf8NoBOM
        if ($apply.ExitCode -ne 0 -or $journal.Phase -ne 'healthy' -or $journal.Packaging -ne 'per-user-msi' -or
            $journal.Installer.Sha256 -ne $candidate.MSI -or $journal.Installer.PreviousSha256 -ne $baseline.MSI) {
            throw 'The installed updater did not prove a healthy exact-candidate transaction.'
        }
        $healthPath = "$journalPath.health-$($journal.HealthToken)"
        if ((Get-Content -Raw -LiteralPath $healthPath) -ne $journal.HealthToken) { throw 'The native health acknowledgement is absent.' }
        Assert-Installed $candidate
        foreach ($file in $files.GetEnumerator()) { Assert-Hash $file.Key $file.Value }

        $relaunch = $null
        for ($wait = 0; $wait -lt 160; $wait++) {
            $relaunch = Get-Process -Name 'Hyperion.Windows' -ErrorAction SilentlyContinue |
                Where-Object { $_.Path -eq $exe -and $_.MainWindowHandle -ne 0 } | Select-Object -First 1
            if ($relaunch) { break }
            Start-Sleep -Milliseconds 250
        }
        if (!$relaunch) { throw 'The updated Windows client did not reopen its window.' }
        if ($relaunch.Path -ne $exe) { throw 'The process is outside the dedicated fixture.' }
        $observedTitle = $relaunch.MainWindowTitle
        & (Join-Path $PSScriptRoot 'stop-qualified-process.ps1') -ProcessId $relaunch.Id -Executable $exe -Digest $candidate.Exe -EvidencePath (Join-Path $log 'cooperative-application-stop.json')
        if (!$relaunch.WaitForExit(10000)) { throw 'The dedicated test client did not close.' }
        & powershell.exe -NoProfile -NonInteractive -Sta -File (Join-Path $PSScriptRoot 'delay-pause.ps1') -Exe $exe -Fixture $Fixture -Digest $candidate.Exe
        if ($LASTEXITCODE) { throw 'Signed MSI delay pause test failed' }
        Invoke-Installer 'remove-product-updated-candidate' '/x' $candidate 0
        if (Test-Path -LiteralPath $exe) { throw 'Removal after the product update left the candidate installed.' }
        foreach ($file in $files.GetEnumerator()) { Assert-Hash $file.Key $file.Value }
        [ordered]@{
            status = 'PASS_NATIVE_INSTALLED_APPLY_SCOPE'
            source = $source
            baselineHelperSha256 = $baseline.Exe
            candidateMsiSha256 = $candidate.MSI
            installedCandidateSha256 = $candidate.Exe
            packaging = 'per-user-msi'
            journalPhase = $journal.Phase
            independentHealthAcknowledgement = $true
            reopenedTitle = $observedTitle
            originalProfileFiles = $files.Count
            signedDiscovery = 'NOT_RUN'
        } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $log 'product-apply-result.json') -Encoding utf8NoBOM
        exit 0
    } catch {
        $_.Exception.Message | Set-Content -LiteralPath (Join-Path $log 'failure.txt') -Encoding utf8NoBOM
        throw
    }
}

if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:GITHUB_REPOSITORY -ne 'psewdon1m-exocortex/hyperion' -or
    $env:GITHUB_REF -ne 'refs/heads/codex/hyperion0312-native-0f0c825') {
    throw 'Trust setup is permitted only on the disposable Windows qualification workflow.'
}
New-Item -ItemType Directory -Path $Evidence | Out-Null
$run = [guid]::NewGuid().ToString('N')
$fixturePath = Join-Path $env:ProgramData "Exocortex-Hyperion-MSI-$run"
$fixtureEvidence = Join-Path $fixturePath 'evidence'
New-Item -ItemType Directory -Path $fixturePath, $fixtureEvidence | Out-Null
$user = 'ExoHqa' + $run.Substring(0, 12)
$password = ConvertTo-SecureString ([guid]::NewGuid().ToString('N') + 'Aa!4') -AsPlainText -Force
$account = $null
$certStores = @()
$policy = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Installer'
$policyKey = Get-Item -LiteralPath $policy -ErrorAction SilentlyContinue
$oldDisableMsi = if ($policyKey) { $policyKey.GetValue('DisableMSI') }
$alwaysElevated = if ($policyKey) { $policyKey.GetValue('AlwaysInstallElevated', 0) } else { 0 }
if ($alwaysElevated -ne 0) { throw 'The runner must preserve ordinary application privilege.' }
$policyChanged = $false
try {
    foreach ($item in $packages) {
        Assert-Hash (Join-Path $Assets $item.Name) $item.MSI
        Copy-Item -LiteralPath (Join-Path $Assets $item.Name) -Destination $fixturePath
    }
    if ($Scenario -eq 'Portable') {
        foreach ($name in $portable.Keys) {
            Assert-Hash (Join-Path $Assets $name) $portable[$name]
            Copy-Item -LiteralPath (Join-Path $Assets $name) -Destination $fixturePath
        }
    }
    $prior = Get-AuthenticodeSignature -LiteralPath (Join-Path $fixturePath $baseline.Name)
    if ($prior.SignerCertificate.Thumbprint -ne $signer -or !$prior.TimeStamperCertificate) {
        throw 'The checksum-pinned stable MSI does not have the accepted signing certificate.'
    }
    $publicCert = Join-Path $fixturePath 'publisher.cer'
    [IO.File]::WriteAllBytes($publicCert, $prior.SignerCertificate.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
    foreach ($store in @('Cert:\LocalMachine\Root', 'Cert:\LocalMachine\TrustedPublisher')) {
        $item = Join-Path $store $signer
        if (!(Test-Path -LiteralPath $item)) {
            Import-Certificate -FilePath $publicCert -CertStoreLocation $store | Out-Null
            $certStores += $item
        }
    }
    foreach ($item in $packages) { Assert-Signer (Join-Path $fixturePath $item.Name) }
    if($null -ne $oldDisableMsi -and $oldDisableMsi -ne 0){throw 'Runner MSI policy restricts installation; no policy bypass permitted.'}
    # An unset policy on this Server image resolves to managed-only (1), as
    # captured by the initial 1625 receipts. Configure the disposable lab for
    # per-user MSI tests; never override an explicit restrictive policy or
    # change the operator's PC. Finally restores the original absent value.
    if($null -eq $oldDisableMsi){
        if(!(Test-Path -LiteralPath $policy)){New-Item -Path $policy -Force | Out-Null}
        New-ItemProperty -LiteralPath $policy -Name DisableMSI -PropertyType DWord -Value 0 -Force | Out-Null
        $policyChanged=$true
    }
    $activeDisableMsi=Get-ItemPropertyValue -LiteralPath $policy -Name DisableMSI
    [ordered]@{scope = 'throwaway GitHub-hosted VM with explicit per-user MSI lab policy'; priorDisableMsi = $oldDisableMsi; activeDisableMsi = $activeDisableMsi;
        configuredAbsentPolicy=$policyChanged;explicitRestrictivePolicyOverridden=$false;alwaysInstallElevated = $alwaysElevated} |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Evidence 'runner-msi-policy.json') -Encoding utf8NoBOM
    $account = New-LocalUser -Name $user -Password $password -Description 'Disposable Hyperion exact MSI qualification'
    $users = [Security.Principal.SecurityIdentifier]'S-1-5-32-545'
    if (!(Get-LocalGroupMember -SID $users | Where-Object SID -eq $account.SID)) {
        Add-LocalGroupMember -SID $users -Member $account
    }
    $login = "$env:COMPUTERNAME\$user"
    & icacls.exe $fixtureEvidence /grant:r "$($login):(OI)(CI)M" *> (Join-Path $Evidence 'fixture-acl.log')
    if ($LASTEXITCODE -ne 0) { throw 'Failed to authorize the dedicated test user to write its own receipts.' }
    $script = Join-Path $fixturePath 'native-msi.ps1'
    Copy-Item -LiteralPath $PSCommandPath -Destination $script
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'stop-qualified-process.ps1') -Destination (Join-Path $fixturePath 'stop-qualified-process.ps1')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'qualify-hyperion-delay-pause.ps1') -Destination (Join-Path $fixturePath 'delay-pause.ps1')
    if ($Scenario -eq 'Portable') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'qualify-hyperion-portable-0312.ps1') -Destination (Join-Path $fixturePath 'native-portable.ps1')
    }
    if ($Scenario -eq 'Legacy') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'qualify-hyperion-legacy-profiles-0312.ps1') -Destination (Join-Path $fixturePath 'native-legacy.ps1')
    }
    $arguments = '-NoProfile -NonInteractive -File "{0}" -Fixture "{1}" -ExpectedSid {2} -Scenario {3}' -f $script, $fixturePath, $account.SID.Value, $Scenario
    $childStart=[Diagnostics.ProcessStartInfo]::new((Get-Command pwsh.exe).Source)
    $childStart.Arguments=$arguments;$childStart.WorkingDirectory=$fixturePath;$childStart.UseShellExecute=$false;$childStart.CreateNoWindow=$true
    $childStart.UserName=$user;$childStart.Domain=$env:COMPUTERNAME;$childStart.Password=$password;$childStart.LoadUserProfile=$true
    $fixtureHome=Join-Path $env:SystemDrive ("Users\"+$user)
    foreach($entry in @{USERPROFILE=$fixtureHome;LOCALAPPDATA=(Join-Path $fixtureHome 'AppData\Local');APPDATA=(Join-Path $fixtureHome 'AppData\Roaming');TEMP=(Join-Path $fixtureHome 'AppData\Local\Temp');TMP=(Join-Path $fixtureHome 'AppData\Local\Temp')}.GetEnumerator()){$childStart.Environment[$entry.Key]=$entry.Value}
    $childStart.RedirectStandardOutput=$true;$childStart.RedirectStandardError=$true
    $child=[Diagnostics.Process]::Start($childStart)
    $stdout=$child.StandardOutput.ReadToEndAsync();$stderr=$child.StandardError.ReadToEndAsync()
    if (!$child.WaitForExit(840000)) { throw 'The dedicated Windows qualification process did not exit.' }
    [IO.File]::WriteAllText((Join-Path $Evidence 'child.stdout.log'),$stdout.GetAwaiter().GetResult())
    [IO.File]::WriteAllText((Join-Path $Evidence 'child.stderr.log'),$stderr.GetAwaiter().GetResult())
    if ($child.ExitCode -ne 0) { throw "The dedicated Windows qualification process exited $($child.ExitCode)." }
    if ($Scenario -eq 'Portable') {
        $portableResult = Get-Content -Raw -LiteralPath (Join-Path $fixtureEvidence 'portable-apply-result.json') | ConvertFrom-Json
        if ($portableResult.status -ne 'PASS_NATIVE_PORTABLE_APPLY_SCOPE' -or $portableResult.source -ne $source -or
            $portableResult.candidateZipSha256 -ne $portable['hyperion-windows-0.3.12-win-x64.zip'] -or
            $portableResult.installedCandidateSha256 -ne $candidate.Exe -or !$portableResult.healthAcknowledged -or
            $portableResult.originalProfileFiles -ne 24) {
            throw 'The native portable update result does not match the pinned payload or profile scope.'
        }
        return
    }
    if ($Scenario -eq 'Legacy') {
        $legacyResult = Get-Content -Raw -LiteralPath (Join-Path $fixtureEvidence 'migration-result.json') | ConvertFrom-Json
        if ($legacyResult.status -ne 'PASS' -or $legacyResult.candidate -ne $source -or
            $legacyResult.candidateMsiSha256 -ne $candidate.MSI -or $legacyResult.sourceMsiSha256 -ne $legacy.MSI -or
            $legacyResult.syntheticProfiles -ne 12 -or !$legacyResult.sqliteRenamedAndBytePreserved -or
            !$legacyResult.dpapiReadable -or !$legacyResult.originalLegacyTreePreserved -or $legacyResult.legacyFenceExit -eq 0) {
            throw 'The legacy result does not establish migration of all fixture profiles on the pinned candidate.'
        }
        return
    }
    $result = Get-Content -Raw -LiteralPath (Join-Path $fixtureEvidence 'native-msi-result.json') | ConvertFrom-Json
    if ($result.status -ne 'PASS_NATIVE_MSI_SCOPE' -or $result.source -ne $source -or
        $result.candidateMsiSha256 -ne $candidate.MSI -or !$result.standardUser) {
        throw 'The native result does not match the pinned candidate and test SID.'
    }
} finally {
    Get-ChildItem -LiteralPath $fixtureEvidence -File | Copy-Item -Destination $Evidence
    if ($policyChanged) {
        if ($null -eq $oldDisableMsi) { Remove-ItemProperty -LiteralPath $policy -Name DisableMSI }
        else { Set-ItemProperty -LiteralPath $policy -Name DisableMSI -Value $oldDisableMsi }
    }
    foreach ($item in $certStores) { Remove-Item -LiteralPath $item }
    if ($account) { Remove-LocalUser -SID $account.SID }
}
