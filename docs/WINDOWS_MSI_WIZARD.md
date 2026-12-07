# Windows MSI wizard

Hyperion 0.3.0 retains the installation wizard introduced in Neptune0.1.21. It
offers a directory browser, an optional desktop shortcut and default-profile
autostart, followed by confirmation, progress and an optional launch on Finish.
The Start menu shortcut remains mandatory. Maintenance supports Change, Repair
and Remove. No profile, connection credential or SQLite file belongs to MSI.

## Native qualification

The initial unsigned review package was built on 30 November 2026 from the
0.1.21 working tree based on `db5913099cc47da7910c23a9f84e7b72e15ce202`.
Its MSI SHA-256 was
`5710d38b25ea88e3844fc782596ba6cba995c6bea878caf7be265116e4ca0eea`.
That package passed nine authoring/packaging tests, WiX ICE validation and
read-only inspection of its exact registry, action and UI scope.

Native tests ran as a separate standard Windows user and passed eleven recorded
checks, including the nine actual MSI operations below:

1. Install into a path containing spaces and Cyrillic characters, with startup
   disabled and a desktop shortcut enabled. Both shortcuts and all five installed
   payload files were verified; Unicode shortcut targets were read through
   `IShellLinkW`.
2. Uninstall the new installation without removing external profile sentinels.
3. Install the published, unchanged 0.1.20 MSI into the custom directory.
4. Upgrade to 0.1.21 while retaining that directory and enabled startup. The
   previous MSI registration was removed inside the upgrade transaction.
5. Delete the startup value as Hyperion does when disabling it, then repair.
   Startup stayed disabled.
6. Enable startup and the desktop shortcut through maintenance properties.
7. Disable both with explicit zero-valued properties.
8. Repair without options; both settings stayed disabled.
9. Enable startup as the application can do after installation, then uninstall.
   The owned startup value, application and shortcuts were removed. The unrelated
   profile's startup entry and external profile sentinels remained unchanged.

No unattended operation launched Hyperion or created its default profile.
The owner subsequently completed the full GUI installation and reported that it
worked. The Finish action actually started the installed default profile. The
owner then requested removal; that installation was uninstalled while preserving
all profiles and development files. The remaining tray process was shut down
gracefully through Restart Manager without its force flag.

The initial observer failures are retained as failed attempts: incorrectly
quoted MSI switches, an ANSI shortcut reader, and an extra COM method return in
the test harness. Their corrected repeats do not erase those records.

These checks qualify the wizard behavior of the named review package. They do
not transfer native acceptance to a rebuilt or signed package. Final release
assets require successful source CI, the existing publisher identity, the
owner-approved self-signed Windows identity, inspection and affected native
checks on those exact bytes, and anonymous verification after publication.
Public CA trust and SmartScreen reputation are not claimed.

## Upgrade rollback correction

Qualification of the first signed 0.1.21 candidate reproduced a failure under
a standard Windows user: after a deliberate deferred installation failure,
the old 0.1.20 executable and profile were restored but its Windows Installer
registration was left advertised instead of installed. This result remains a
failure, and that candidate was not admitted to publication.

The upgrade now schedules `RemoveExistingProducts` after `InstallExecute`,
inside the transaction. A schedule-only trial confirmed that the old product
stays fully installed when the new installation script fails. Stable component
GUIDs and key paths are regression checked because late removal shares those
components temporarily. The corrected source, final signed packages and full
native install/update/rollback lifecycle still require their own final
qualification; the trial does not qualify rebuilt release bytes.

A separate path-selection probe found that the old direct `INSTALLDIR`
registry search silently replaced an explicit upgrade destination with the old
folder. Setup now uses a separate previous-directory property, locks the folder
page during an upgrade and refuses a requested relocation before the MSI
transaction. Fresh installation still supports an arbitrary writable folder.
To move an installed copy, uninstall and reinstall; external profiles are kept.

See [packaging and unattended options](../packaging/windows/README.md) for the
property contract, profile isolation, startup ownership and WiX license.
