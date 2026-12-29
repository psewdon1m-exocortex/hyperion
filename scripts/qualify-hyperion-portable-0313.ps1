param([Parameter(Mandatory)][string]$Fixture, [Parameter(Mandatory)][string]$LocalProfile)

$ErrorActionPreference = 'Stop'
$source = 'c73e312d9f0c4600e0e7a144684de121be565ae8'
$signer = 'ADB2CD23F8CC8F90A8E221BC9E5EE0F6340BB92B'
$baselineSha = 'cf4567e30dc6e5329472985311dec948aecba0cb35d61fff9bf69a9931c9e638'
$candidateSha = '3727328f24dcb2d12d78f0b9a8bd92dde4750363f7fa64841c7618d122213e07'
$baselineExe = '0dd7aeb2d5ca6d4bb5c1af7f1e8de27c6873babb6a77f4e9751772b08eaaaf11'
$candidateExe = '3568362504d02750e773979ce31c27847da72c39242795afed2eecd4e2bfd29b'
$baseline = Join-Path $Fixture 'hyperion-windows-0.3.12-win-x64.zip'
$candidate = Join-Path $Fixture 'hyperion-windows-0.3.13-win-x64.zip'
$evidence = Join-Path $Fixture 'evidence'
$portableRoot = Join-Path $LocalProfile 'Hyperion-Portable-QA'
$profiles = Join-Path $LocalProfile 'Hyperion\profiles'
if ((Test-Path -LiteralPath $portableRoot) -or (Test-Path -LiteralPath $profiles) -or
    (Test-Path -LiteralPath 'HKCU:\Software\Exocortex\Hyperion\Installer')) {
    throw 'Fresh unmapped portable fixture required.'
}
function Assert-Artifact([string]$Path, [string]$Digest) {
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ine $Digest) {
        throw "Digest mismatch for $([IO.Path]::GetFileName($Path))."
    }
}
function Assert-Executable([string]$Path, [string]$Digest) {
    Assert-Artifact $Path $Digest
    $authenticode = Get-AuthenticodeSignature -LiteralPath $Path
    if ($authenticode.Status -ne 'Valid' -or $authenticode.SignerCertificate.Thumbprint -ne $signer -or
        !$authenticode.TimeStamperCertificate) { throw 'Pinned Windows Authenticode signer did not validate.' }
}

Assert-Artifact $baseline $baselineSha
Assert-Artifact $candidate $candidateSha
$target = Join-Path $portableRoot 'installed'
$staging = Join-Path $portableRoot 'downloaded'
$helper = Join-Path $portableRoot 'old-helper'
Expand-Archive -LiteralPath $baseline -DestinationPath $target
Expand-Archive -LiteralPath $candidate -DestinationPath $staging
$targetExe = Join-Path $target 'Hyperion.Windows.exe'
$stagedExe = Join-Path $staging 'Hyperion.Windows.exe'
Assert-Executable $targetExe $baselineExe
Assert-Executable $stagedExe $candidateExe
Copy-Item -LiteralPath $target -Destination $helper -Recurse
$helperExe = Join-Path $helper 'Hyperion.Windows.exe'
Assert-Executable $helperExe $baselineExe

$originals = @{}
foreach ($n in 1..12) {
    $profile = Join-Path $profiles "fixture-$n"
    New-Item -ItemType Directory -Path $profile -Force | Out-Null
    foreach ($name in @('preferences.json', 'mappings.json')) {
        $file = Join-Path $profile $name
        [ordered]@{schema = 'hyperion.qa.marker.v1'; profile = $n} |
            ConvertTo-Json -Compress | Set-Content -LiteralPath $file -Encoding utf8NoBOM
        $originals[$file] = (Get-FileHash -LiteralPath $file).Hash
    }
}
[ordered]@{
    Packaging = 'portable-zip'
    Package = $candidate
    Sha256 = $candidateSha
    Version = '0.3.13'
    Product = 'hyperion-windows'
    Executable = 'Hyperion.Windows.exe'
    PayloadDirectory = $staging
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $helper 'update-package.json') -Encoding utf8NoBOM
$parent = Start-Process -FilePath $env:ComSpec -ArgumentList '/d /c exit 0' -WindowStyle Hidden -PassThru
$argsList = @('--apply-update', '--source', ('"{0}"' -f $helper), '--target', ('"{0}"' -f $target),
   '--profile', 'portable-native', '--wait-pid', $parent.Id)
$process = Start-Process -FilePath $helperExe -ArgumentList $argsList -WorkingDirectory $helper -WindowStyle Hidden -PassThru
if (!$process.WaitForExit(150000)) { throw 'Portable update helper did not exit.' }
$journalPath = "$target.hyperion-update.json"
$journal = Get-Content -Raw -LiteralPath $journalPath | ConvertFrom-Json
[ordered]@{helperExit=$process.ExitCode; phase=$journal.Phase; packaging=$journal.Packaging} |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidence 'portable-diagnostic.json') -Encoding utf8NoBOM
if ($process.ExitCode -ne 0 -or $journal.Phase -ne 'healthy' -or $journal.Packaging -ne 'portable-zip' -or
    !$journal.PreviousPayloadSha256) { throw 'Portable updater did not confirm a healthy transaction.' }
$health = "$journalPath.health-$($journal.HealthToken)"
if ((Get-Content -Raw -LiteralPath $health) -ne $journal.HealthToken) { throw 'Portable update health acknowledgement absent.' }
Assert-Executable $targetExe $candidateExe
Assert-Executable (Join-Path $journal.Previous 'Hyperion.Windows.exe') $baselineExe
foreach ($file in $originals.GetEnumerator()) { Assert-Artifact $file.Key $file.Value }
$window = $null
for ($n = 0; $n -lt 160; $n++) {
    $window = Get-Process -Name 'Hyperion.Windows' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -eq $targetExe -and $_.MainWindowHandle -ne 0 } | Select-Object -First 1
    if ($window) { break }
    Start-Sleep -Milliseconds 250
}
if (!$window -or $window.Path -ne $targetExe) { throw 'Portable client did not reopen its fixture window.' }
$title = $window.MainWindowTitle
& (Join-Path $PSScriptRoot 'stop-qualified-process.ps1') -ProcessId $window.Id -Executable $targetExe -Digest $candidateExe -EvidencePath (Join-Path $evidence 'cooperative-portable-stop.json')
if (!$window.WaitForExit(10000)) { throw 'Portable fixture client did not exit.' }
& powershell.exe -NoProfile -NonInteractive -Sta -File (Join-Path $PSScriptRoot 'delay-pause.ps1') -Exe $targetExe -Fixture $Fixture -Digest $candidateExe
if ($LASTEXITCODE) { throw 'Signed ZIP delay pause test failed' }
if (Test-Path -LiteralPath 'HKCU:\Software\Exocortex\Hyperion\Installer') { throw 'Portable update created an MSI registration.' }
[ordered]@{
    status='PASS_NATIVE_PORTABLE_APPLY_SCOPE'; source=$source; candidateZipSha256=$candidateSha
    installedCandidateSha256=$candidateExe; previousZipSha256=$baselineSha; previousPayloadRetained=$true
    signedDiscovery='NOT_RUN'; healthAcknowledged=$true; originalProfileFiles=$originals.Count; reopenedTitle=$title
}|ConvertTo-Json -Depth 4|Set-Content -LiteralPath (Join-Path $evidence 'portable-apply-result.json') -Encoding utf8NoBOM
