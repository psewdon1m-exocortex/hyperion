# Windows packaging

This document specializes [Part 05 — CI, releases and local updates](https://github.com/psewdon1m-exocortex/general/blob/main/PART_05_CI_RELEASES_AND_LOCAL_UPDATES.md); that central contract remains authoritative.

Existing public releases contain a self-contained Windows x64 portable ZIP.
The PERF-01 packaging increment builds a per-user MSI and a portable ZIP from
one `Hyperion.Windows` publish. Both variants contain identical application,
Core, runtime and release-trust files; there is no separate portable project.
MSI publication remains blocked until native install, installed update,
profile migration and production signing acceptance are recorded. The
checked-in MSIX manifest is retained but is not used by this MSI pipeline.
The executable, Task Manager, taskbar, tray and window use the same
multi-resolution, full-bleed square Hyperion portrait icon family without a
decorative outline.

The checked-in icon family is derived from `assets/windows/hyperion-master.png`:

```powershell
python .src/generate-windows-icons.py
python scripts/test-windows-icons.py
```

Run independent local clients with separate protected state and identities:

```powershell
Hyperion.Windows.exe --profile work
Hyperion.Windows.exe --profile personal
```

Only one process may use a given profile at a time.

The **Start with Windows** toggle is stored separately for every profile in the
current user's Windows Run key. It records the current portable executable path,
so enable the toggle again after moving the extracted application directory.
Autostart launches the selected profile minimized and requires no administrator
rights.

Hyperion keeps a notification-area icon for its whole lifetime. Closing or
minimizing the window hides it to the tray; use the tray **Exit** command to stop
the client. Portable updates are discovered from Kernel Register and GitHub
Releases, verified against `hyperion-windows-release.json` and its SHA-256, then
applied in place by the downloaded Hyperion executable after the running process
has exited.

## Common payload and installer

### Self-signed publisher trust

Windows Authenticode trust and the RSA-signed release manifest are separate
checks. A self-signed Hyperion publisher must be approved for the Windows user
who applies MSI updates; a certificate trusted by a test account does not make
it trusted by another account. An untrusted publisher blocks installation
before the update transaction and now reports `CERT_E_UNTRUSTEDROOT` together
with the exact Windows trust code. A valid timestamp does not add publisher
trust.

The interactive installation wizard offers **Trust the Hyperion publisher for
updates (this user only)**. This option is unchecked by default and runs only
after Finish with full UI. It starts the installed, signed Hyperion executable
with a fixed publisher-setup action before any optional application launch.
The action validates its own Authenticode signature and the exact pinned
code-signing certificate, adds only that certificate to CurrentUser/Root, and
proves default Windows trust in a fresh verification process. Windows can ask
the user for its standard security confirmation. No command-line setup is
needed on this path. Cancelling trust leaves the application installed while
automatic MSI updates remain blocked; reopen Change and select the option to
retry. Silent install, repair without the choice and uninstall never enroll
a publisher. Uninstall retains an explicitly approved signing identity which
may be shared by other Hyperion installations. Windows trust applies to code
signed by this publisher, not just to one Hyperion version.

Always verify the release manifest and package digest before running setup.
The enrollment helper checks its own signature, the exact certificate SHA-256,
current validity and code-signing usage. It never changes the machine root
store, accepts an arbitrary downloaded certificate or disables WinVerifyTrust.
Only approve the certificate whose SHA-256 is
`B664B9E406083372765D9703D1C1E21D0A3B1EB4F6ABBBC2CD99D1F4F16982E5`.
Its historic Subject `Exocortex Neptune self-signed publisher` is retained to
keep the signing identity stable. Public CA trust and SmartScreen reputation
are not claimed. After approval, retry the normal update. Revoked, altered,
expired or unsigned packages remain failures.

### Profile paths and native history

Hyperion binds guarded state to both the physical directory name returned by
Windows and its native volume/file/creation identity. Initial legitimate
AppData redirection is supported without moving or copying a profile. Later
rename, replacement and reparse ancestors still fail closed.

The first successful desktop startup records the existing physical Hyperion
root and its native identity in `%USERPROFILE%/.hyperion/profile-location.json`.
This small locator is outside both AppData and the virtualized HKCU view, so an
ordinary Explorer/autostart launch uses the same profiles as a packaged
launcher. Read-only update health and profile commands do not create it. An
ordinary first launch without a locator discovers one existing canonical root
in the user's package caches before considering retained legacy sources. It
refuses multiple canonical roots. Legacy data and migration control directories
are bound separately because Windows may redirect each AppData leaf differently.
The locator records their existing native identities rather than assuming they
are physical siblings.

An
unavailable/replaced bound root or two distinct visible roots blocks startup
instead of creating an empty profile or merging trees. The original migration
journal remains byte-identical; only a committed journal with an exact,
identity-verified directory alias can be read through that alias. Stored spool
paths are translated only within the same qualified profile; originals,
pending operations and UNKNOWN records are not rewritten.

Back up both the locator and the physical data root it identifies, together
with the separately bound retained legacy and migration recovery directories. A locator is not a data
backup. Existing packaged-launch data is deliberately retained in its original
physical directory; moving it out of a launcher's package cache is a separate
coherent migration, and removing that package must not remove the retained
Hyperion data. This release does not silently relocate profiles.

The optional legacy change reader limits live namespace/coherence candidates
per subscription generation. Archived gap generations keep their exact
cursors and raw/UNKNOWN evidence and continue to count against global byte
quotas. Bounded maintenance retires only superseded, unpinned metadata of the
current reader; it does not retire writer graphs or unresolved anchors.
Exhausted physical/logical quotas or the retained-generation safety limit
still require explicit attention and a complete byte audit remains required
after a journal gap.

The per-user installer defaults to `%LOCALAPPDATA%\Programs\Exocortex\Hyperion`
and offers a directory browser, a Start menu shortcut, an optional desktop
shortcut, and **Start Hyperion when I sign in to Windows**. Setup can also launch
Hyperion from an unchecked option on its final page. Unattended installation
never launches the application. Reopening the MSI offers Change, Repair and
Remove. Change edits shortcuts and autostart; moving an existing installation
requires uninstall/reinstall; existing profiles are retained. During an MSI
upgrade, the wizard displays the registered folder and locks its selection.
An explicit different `INSTALLDIR` is refused before the installation transaction
starts, rather than silently substituting another folder.

Setup owns application files, installer registration, its shortcuts and only
the default profile's HKCU Run value `Hyperion`. It never owns profiles, SQLite
databases or connection credentials. It leaves other profiles' startup values
and update recovery entries alone. A disabled installer startup preference is
an empty Run string, which does not execute a command; disabling startup inside
the application deletes that string. Repair and upgrade read the live preference
and preserve either disabled state. Uninstall removes the owned startup value,
including one enabled later inside the application. Existing profiles remain
under the same Hyperion state location used by portable clients. Clean install,
uninstall/reinstall, profile selection, tray and actual update behavior still
require the W02–W10 native acceptance tests; package inspection is not that
acceptance.

Released clients and the development candidate have different update paths.
`WindowsPackagingPolicy` rejects portable replacement of an MSI-registered
directory, including direct invocation of the update helper. The development
candidate implements journaled portable replacement and an installer-owned path
that requires trusted current and previous MSI packages. Implementation alone
does not qualify automatic MSI updates for release: the signed native MSI
install/update/rollback gate remains open.

Before replacement, the candidate checks running Hyperion executable paths using
Windows limited process-query access. A running copy of the target installation
still blocks the update; an unrelated user's installation does not require
module/VM inspection. Unknown process-inspection failures remain fatal.

The candidate retains the previous payload and checks profile compatibility in
a separate native process before admitting profile writers. New update journals
use profile fingerprint version 2. Only a zero-byte WAL beside a recognized
`hyperion.db` or `guarded-sync/<namespace>/<mapping>/cycle.db` with a SQLite header
is equivalent to an absent WAL. Nonempty WAL contents, database bytes and other
profile files remain in the rollback fingerprint. Journals without a version use
the original version-1 fingerprint; unknown versions are refused. The existing
coordination-file exclusions do not change.

Successful rollback persists its terminal receipt before removing its own
login recovery entry. A later terminal recovery retries that cleanup if needed.
An altered profile or previous payload still blocks automatic rollback.

Local acceptance on 22 October 2026 exercised a standard Windows user, the real
published 0.1.18 portable payload, native health processes, preserved DPAPI
credentials and actual directory rollback. The candidate was an unsigned
development build. This evidence does not qualify release discovery, a signed
candidate, MSI, an interrupted-update/logon matrix or live API synchronization.
Evidence and exact candidate manifests are retained under
`.audit/release-acceptance-2026-10-22/solo01` in the workspace; the raw failing
attempts remain alongside their targeted passing repeats.

The WiX Toolset 4.0.6 builder and matching UI extension are pinned by URL, SHA-256, source revision
and MS-RL license in [packaging-tools.lock.json](packaging-tools.lock.json).
The restore script checks the archive before executing any tool, then extracts
that verified archive into a local build directory. It uses the tool's official
Major runtime roll-forward with the pinned .NET SDK; WiX is not installed
globally. The selected version's [official license](https://raw.githubusercontent.com/wixtoolset/wix/v4.0.6/LICENSE.TXT)
and [release](https://github.com/wixtoolset/wix/releases/tag/v4.0.6) were checked.
Changing this pin requires renewed security/runtime/license qualification;
licenses of newer WiX versions must not be assumed identical. The installer embeds
only the UI library's x64 path validator and native dialogs, with no Burn engine
or elevated/deferred custom action. The adapted dialog source is
[HyperionSetup.wxs](HyperionSetup.wxs); its [MS-RL license](WIX-LICENSE.TXT) is also
included in the common application payload under `third-party/WiX-LICENSE.txt`.
The remaining custom actions set installer properties or launch the installed
file only from the optional Finish-page control. The read-only MSI inspector
checks these exact actions and rejects broader registry or execution scope.

Unattended examples (run as the intended Windows user, without elevation):

```powershell
msiexec /i hyperion-windows-0.1.21-win-x64.msi /qn INSTALLDIR="C:\My Apps\Hyperion" HYPERION_DESKTOP_SHORTCUT=1 HYPERION_AUTOSTART=1
msiexec /i hyperion-windows-0.1.21-win-x64.msi /qn REINSTALL=ALL HYPERION_AUTOSTART=0 HYPERION_DESKTOP_SHORTCUT=0
```

Omitting these options preserves existing choices; a new installation defaults
to no desktop shortcut and disabled autostart. The Start menu shortcut is always
installed. Launching Hyperion, manually or through the final-page option, can
create its default profile; MSI installation itself does not open it.

Major upgrades apply the new installation script before removing the previous
product, while keeping removal inside the MSI transaction. This preserves the
old product's registration when a file-copy or deferred-action failure aborts
the new script. Component GUIDs and registry key paths remain stable across
payload/version changes, as required for late removal. Native qualification
must verify both the old executable and its installed registration after a
controlled failure; restoring files alone is insufficient.

For local review, publish once, add a disposable public trust key, and package
that same directory. Keep the disposable private key outside the payload:

```powershell
dotnet publish src/Hyperion.Windows/Hyperion.Windows.csproj -c Release -r win-x64 `
  --self-contained true -p:PublishSingleFile=true -o artifacts/windows-payload
node scripts/create-release-key.mjs hyperion artifacts/package-test-key
New-Item -ItemType Directory artifacts/windows-payload/release-trust -Force
Copy-Item artifacts/package-test-key/hyperion.pem artifacts/windows-payload/release-trust/hyperion.pem
./scripts/build-windows-packages.ps1 -PayloadDirectory artifacts/windows-payload `
  -OutputDirectory artifacts/windows-packages -Version 0.1.18 -SourceRevision (git rev-parse HEAD)
python scripts/test-windows-packaging.py
```

Output must be empty so builds cannot silently mix different payloads. MSI
versions currently require three stable numeric fields; prerelease/four-part
versions are rejected rather than aliased to a final MSI version.

Packaging verification extracts the MSI cabinet with WiX and compares every
file's SHA-256/length to the ZIP and common payload inventory. It never invokes
`msiexec`, registers a product, launches the client or opens its profile.
Installer registrations and upgrade authoring are validated by WiX ICE checks.

Release assets include both packages/checksums, `hyperion-windows-payload.json`,
`hyperion-windows-package-evidence.json` and the signed
`hyperion-windows-bundle.json`. The bundle binds source revision, protocol and
payload identity to both artifact hashes and extraction evidence. The existing
signed `hyperion-windows-release.json` remains a portable-v1 manifest understood
by released clients. Exact-asset verifiers require the new complete set and
reject absent variants or mismatched payload/source/artifact identities.

CI builds review packages using a disposable key. Release packaging passes
`-ForRelease` and fails closed while
[hyperion-release-readiness.json](hyperion-release-readiness.json)
has incomplete gates. That file must only be changed after recording the
corresponding acceptance evidence; a manifest signature alone does not establish
Authenticode trust or native installation/update correctness.
