# Windows icons

The master is the owner's exact `Frame 1_м2.png` (1024×1024 RGBA), SHA-256
`29f7fdab154f695fda68dd3d92393f85047a9c1994c569fb9f086cc9a53927f1`.
Its composition and transparency are preserved. No additional padding is added.

Run `python scripts/generate-windows-icons.py` with Pillow to regenerate the ICO
and Windows package PNG family. Each ICO frame is generated directly from the
master at its native size (16 through 256 pixels). WPF loads the master PNG for
window/taskbar rendering; NotifyIcon chooses the native small-icon size. The
installer and shortcuts use the same multi-resolution ICO.
