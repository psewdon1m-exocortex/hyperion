# Current Hyperion 0.3.2 readiness — 2026-12-08

**Released as stable/latest; local installed update accepted in the scopes below.**
[Release](https://github.com/psewdon1m-exocortex/hyperion/releases/tag/hyperion-v0.3.2)
uses immutable runtime `fb4f35ba026e3de0c23f113a21f701b17e4decae`.
PR14 merged as `b92474ac1ad618145d7aa95de4beeb870409262a` with the identical
runtime tree. Documentation-only follow-ups do not change the signed payloads.

- [Exact-source CI](https://github.com/psewdon1m-exocortex/hyperion/actions/runs/48116875607):
  all three jobs passed; 1,913 Core and 39 Windows tests passed. Nine existing
  fixture-dependent cases retain their explicit NOT_RUN dispositions, never PASS.
- [Native installation and legacy migration](https://github.com/psewdon1m-exocortex/hyperion/actions/runs/48120046631)
  and [portable update](https://github.com/psewdon1m-exocortex/hyperion/actions/runs/48119294066)
  passed for the exact signed candidate. Coverage includes authentic0.3.0 helper
  health acknowledgement, installation lifecycle and genuine Neptune0.2.5
  migration with12 synthetic profiles, retained SQLite bytes and DPAPI.
- [Protected publication](https://github.com/psewdon1m-exocortex/hyperion/actions/runs/48121449692)
  passed Part12 and signing with the incumbent publisher key. All12 public
  assets, both RSA-PSS signatures, the stable/latest identity, immutable source
  tag and byte-exact same-run final report were independently verified. The
  anonymous latest API also passed. The final report records109 PASS and8 N/A
  dispositions within its declared catalog scope.

Exact executable SHA-256:
`ce7f1193f121576fd34356b898e93df197b8a209b20d32b7cd55c5f34e19b6ea`.

Exact MSI SHA-256:
`cba870c67605f96937bb1abf2f8fd1b76acdbb71955464e6970c102bc741be7d`.

Exact portable ZIP SHA-256:
`d59c827de69f5e359878b7502ff0de5cc40e5bd5ff16c0c031512a0e0291b4b1`.

## Fixes and native acceptance boundaries

- Physical profile, legacy and control roots are bound independently by native
  identity. AppData redirection and the committed migration journal are resolved
  without copying data or rewriting historical receipts. Duplicate, replaced,
  renamed, reparse or malformed roots fail closed. A shared user-home locator
  lets packaged and ordinary launch contexts find the same preserved profiles.
- Native read-only reader limits apply per subscription generation. Bounded
  retirement removes only obsolete, unpinned metadata with no unresolved work.
  Global byte/generation limits, UNKNOWN, writer cycles, archives and recovery
  evidence remain protected. Actual owned-volume qualification passed20 gap
  replacements and subsequently delivered a real edit. The host C journal was
  not reset or used as the qualification volume.
- The MSI has an unchecked explicit current-user trust option for the exact
  incumbent Authenticode certificate. Default Windows chain and signature
  checks remain active; Windows may require confirmation the first time.
  Actual MSI UI showed the option unchecked and was cancelled before Install.
  Native current-user manual trust/readback and the already-trusted helper
  path passed. The new helper's first Store.Add branch remains
  **NOT_RUN_PREEXISTING_APPROVED_ROOT**, not PASS. No public CA or SmartScreen
  reputation is claimed.
- A controlled failed-health rollback using the new signed0.3.2 helper restored
  authentic0.3.0, all150 original fixture files and both installer choices.
  The earlier genuine0.3.0 helper test exposed lost autostart/desktop choices;
  that failure remains recorded and cannot be fixed inside immutable old bytes.
  Use the MSI for the first installed upgrade. Portable and installed healthy
  update admission are separate from this new-helper rollback result.

The first hosted native attempt failed due to a control-file ZIP digest typo
and an unset Server MSI policy whose effective default was managed-only.
Those failures remain failures. Corrected controls changed no candidate bytes;
only an absent MSI policy was explicitly configured for disposable hosted VMs,
then restored. An explicit restrictive policy was never overridden. The local
PC's installer policy was not changed.

A later documentation-main replay
[failed one existing real-clock test](https://github.com/psewdon1m-exocortex/hyperion/actions/runs/48127616753):
`ProgressingTransferOutlivesControlBudget` exceeded its artificial 200 ms idle
budget under the parallel suite; the unchanged isolated local suite passed.
These four timing tests now use a nonparallel collection. All request budgets,
progress/stall/cancellation assertions and test coverage remain unchanged.
This test-harness follow-up changes no shipped runtime, tag, signatures or assets;
the failed run remains retained as FAIL, not retroactively counted as PASS.

## Local installed preservation and operation

The exact public MSI updated the existing per-user0.3.0 installation to0.3.2.
A coherent independent backup retained586 files across all15 canonical profiles,
legacy originals, migration/control recovery data and previous application.
Before the first new start, all576 original state/recovery files were byte-exact,
all profile IDs and settings were retained, four DPAPI credentials in two
connection files decrypted under the original user, and startup/shortcuts and
Root certificates were unchanged. The process was stopped cooperatively with
RestartManager flags0; no forced termination was used.

The default profile was resumed in its prior minimized state. Its locator binds
the original physical profile graph, inactive profiles and recovery originals
remain byte-exact, and Activity records current service phases. Active queue
and native-reader databases can change through normal processing; empty held
coordination locks are explicitly not reread while owned. No recurrence of the
original path/capacity blocker was seen in the observed current Activity.
Network-deferred pending work was observed and retained. **A completed production
end-to-end synchronization is not claimed by this update acceptance.**

The dedicated native qualification VHDX was detached after all actors joined;
its evidence and recovery inputs remain retained. Linux host backup remains
Servitor's responsibility. Forge and shared Docker resources were not changed.

---

The following 0.3.0 acceptance baseline is retained verbatim. Its date, source,
artifacts, earlier probe failures and limitations describe that older release;
the current release status and evidence are above.

# Hyperion deployment and recovery readiness

Status: **Hyperion 0.3.0 accepted — stable/latest, 2026-12-07**.
The [published release](https://github.com/psewdon1m-exocortex/hyperion/releases/tag/hyperion-v0.3.0)
and tag use source `8b4800e34600963664fc91859d45450d6aacadae`.
The recorded old [Neptune readiness report](DEPLOYMENT_READINESS.md) is retained
unchanged. Later documentation commits do not change the accepted runtime or
replace its signed artifacts.

## Source and published artifacts

- The original repository ID, history, Neptune releases and old URL redirect are
  retained in the renamed `psewdon1m-exocortex/hyperion` repository.
- [Exact-source CI](https://github.com/psewdon1m-exocortex/hyperion/actions/runs/47841742024)
  passed all three jobs, including 1,893 Windows Core tests and 35 Windows UI
  tests. Nine archival tests remain NotExecuted/NOT_RUN under their existing
  dispositions; they are not PASS.
- [Protected publication and final verification](https://github.com/psewdon1m-exocortex/hyperion/actions/runs/47866491820)
  passed both jobs from qualification metadata
  `79b46a871ba0ebd08c6b8fdf75c81a76c69b0ce0`. Both publisher signatures use the
  existing DBD1 key. The 11 payload/key/signature assets and the same-run final
  report were downloaded anonymously and independently verified.
- The local anonymous metadata API exhausted its shared-IP rate limit and
  returned HTTP 403; that probe is not PASS. Authenticated release metadata,
  the anonymous latest-page redirect and the publisher runner's anonymous gate
  independently establish the accepted release identity and latest status.

Accepted Windows executable SHA-256:
`e0ca61eae27a3346298af11a3b4bbf67117cd175ed5eb297dcdaf734941aba05`.

Accepted Windows MSI SHA-256:
`2a5e0e482aac9e915f81b24f68e2194068623061c73294bc6e757ec885213062`.

## Migration, installation and preservation

The supported prior runtime is the genuine signed **Neptune 0.2.5 bridge**.
Native acceptance used the actual signed Hyperion artifacts and existing
isolated standard-user accounts, with no new Root imports. It covered:

- read-only legacy-helper health before any normal Hyperion profile migration;
- all-profile migration with independent original/backup readback, SQLite row
  equivalence, CurrentUser DPAPI, stable client/mapping/source/device/root IDs,
  pending receipts, spool bytes and UNKNOWN state;
- 17 MSI lifecycle checks, including custom installation paths, upgrade,
  optional startup/shortcuts, repair, uninstall and profile retention;
- seven rollback checks using a controlled failure after real MSI FileCopy,
  restoring the genuine old runtime, product, startup and profile data;
- native portable-update coverage with the actual signed new executable.
  The portable test included in publication uses a prior-slot sentinel, not an
  authentic old executable. A separate post-publication qualification then
  executed the genuine published 0.2.5 helper and the published 0.3.0 ZIP in a
  Unicode path containing spaces, migrated three valid original profiles on
  normal new startup, and independently verified their identities, SQLite,
  DPAPI, pending/spool/UNKNOWN state and the actual old-writer refusal.

The genuine 0.2.5 automatic **MSI helper** fails with code 1639 for an
installation path containing spaces. Use the verified MSI directly for that
upgrade; this manual MSI route passed native acceptance. This limitation is
separate from the successful old portable-helper route. The current Hyperion
MSI helper quotes property values correctly.

The local installed production client was updated from 0.2.5 using the exact
public MSI. Before restarting it, independent checks verified all 15 existing
profiles, 143 original files, every SQLite table/row and four DPAPI-protected
credentials across two connection files. The original running profile and
hidden startup state were restored. These are migration/preservation results;
they do not claim a production end-to-end synchronization test.

The installed upgrade retains the registered installation directory, which can
still be named `Neptune`. The executable, current registrations, shortcuts and
active profile root use Hyperion. All original profiles, the independent backup
and `%LOCALAPPDATA%/Hyperion.migration` recovery records remain retained. Never
clear a genuine old-writer marker or move individual profiles around it.

## GUI acceptance and remaining boundaries

The signed current candidate's Overview, Folders and Exclusions were observed
through Computer Use. The owner explicitly accepted the remaining current GUI
scope. Dark theme, DPI, tray interactions, Activity and Settings interactions
were not independently repeated in that live session. The owner's window close
hid the test application in the tray; subsequent cooperative process shutdown
is not a successful test of the product's Quit button. These scopes remain
distinct from the 35 automated Windows UI tests.

Self-signed Authenticode and publisher signatures are separate controls. Native
default Windows trust passed in an already approved isolated account; no new
production Root trust, public CA trust or SmartScreen approval is claimed.
No new Hyperion Linux host release is implied; host backup belongs to Servitor.

The client is private/concealed, has no public HTTP listener and never receives
Saturn SFTP credentials. Kernel Outdoor scopes, revocation, HTTPS origin checks,
bounded JSON/archives, strict package identity and locked profile/update ownership
remain mandatory. New failed or unknown required gates block a future release;
the nine historical archive dispositions remain explicit exceptions, never PASS.
