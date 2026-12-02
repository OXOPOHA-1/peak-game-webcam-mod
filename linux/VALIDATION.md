# What was tested (Linux / Proton)

Automated, on every release build:

- the plugin's Linux variant builds and passes the same identity checks as the Windows one;
- the Proton bridge: authentication, framing, the fixed ffmpeg command plans, camera listing;
- the installer: fresh install, upgrade, rollback, removal, damaged-archive rejection.

Not tested: a real camera on a Linux desktop, a mixed lobby with Windows players, Flatpak Steam.
