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
