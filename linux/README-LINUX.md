# PEAK Webcam @VERSION@ — Linux / Proton

PEAK is a Windows game; on Linux it runs through Proton. This kit adds BepInEx 5 and the Linux
build of the mod to the game, and a small **native media service** to your computer: it opens the
camera through V4L2 and runs the system `ffmpeg`. The mod talks to it over localhost only, with a
local key.

| Build | Code |
|---|---|
| Windows | `@WINDOWS_BUILD@` |
| Linux / Proton | `@BUILD@` |

Everyone needs version @VERSION@. The Linux build has its own code: it is the same version built
for Proton. The code is shown in the title of the in-game menu (F4).

> **Preview.** This path passes its automated tests, but it has not been tested with a real camera
> on Ubuntu or in a mixed lobby with Windows players. Try it before you rely on it.

Full guide (English, Русский, Українська): https://github.com/OXOPOHA-1/peak-game-webcam-mod

## Requirements

- Ubuntu 22.04/24.04 or a similar distribution, x86-64.
- PEAK that starts through Steam/Proton.
- `python3`, `python3-tk`, `ffmpeg` with `libx264` and V4L2. The installer's "Ubuntu components"
  button installs them; without the window: `sudo apt install python3-tk ffmpeg`.
- Your user must be able to read the `/dev/video*` device.
- For OBS: a working `v4l2loopback` and the virtual camera started in OBS.

## Install

1. Start PEAK through Proton once and close it.
2. Unpack the archive and run `PEAK-Webcam-Setup-Linux-@VERSION@.run` (allow execution in the file's
   properties, or from a terminal: `bash PEAK-Webcam-Setup-Linux-@VERSION@.run`).
3. Pick the game folder (the one with `PEAK.exe` and `PEAK_Data`) or press **Find game**. The line
   "Installed now: … → Will install: …" shows what will be replaced.
4. Press **Install mod**. If packages are missing, press **Ubuntu components** first (it asks for the administrator password).
5. In Steam → PEAK → Properties → General → **Launch options**, add this line (the installer has a
   Copy button). If other mods already put options there, combine them.

   ```text
   WINEDLLOVERRIDES="winhttp=n,b" %command%
   ```
6. Start PEAK through Steam. **F4** opens the menu, **F3** turns your camera on or off.

The camera stays off until you turn it on. The media service starts when you log in and right after
installation, but it opens the camera only when the game asks. You can also start it by hand with the
**PEAK Webcam Media** shortcut.

To check the archive without installing: `bash PEAK-Webcam-Setup-Linux-@VERSION@.run --check`.

The installer window follows your system language (English, Russian or Ukrainian); set
`PEAK_WEBCAM_LANG=en|ru|uk` to choose another.

## Remove

Run the installer and press **Remove mod**. It removes the mod file and the service key; settings,
logs, BepInEx and other mods stay, and what was removed is kept in
`BepInEx/webcam-backups/linux-uninstall-*`. Once the mod is removed from every game, the media
service and its autostart entry go too (a running service stops when you log out).

## Steam Flatpak

The installer finds a Flatpak Steam library, but the `.run` file must be started **on Linux itself**,
not inside Proton or the Steam container. The media service needs access to `/dev/video*`, and Steam
needs access to localhost and to the game folder. This setup has not been tested.

## What gets installed

- BepInEx 5 and `winhttp.dll` in the game folder, if they are not there yet.
- `BepInEx/plugins/PeakWebcam/PeakWebcam.dll` — the Linux/Proton build of the mod.
- `~/.local/share/peak-webcam-linux/` — the media service (Python).
- `~/.config/peak-webcam-linux/games.json` — the list of game installations.
- `~/.config/autostart/peak-webcam-media.desktop` — starts the service at login.
- Backups of replaced files: `BepInEx/webcam-backups/linux-*`.

The service key is in `BepInEx/plugins/PeakWebcam/linux-bridge.session.json` with mode 0600.
Do not send that file to anyone.

## If the camera does not appear

- "Linux media service is not running": start PEAK Webcam Media and look at
  `~/.local/state/peak-webcam-linux/bridge.log` and `startup.log`.
- No F4 menu: check the `winhttp=n,b` launch option and `BepInEx/LogOutput.log`.
- No cameras in the list: check that `/dev/video*` exists and that your user can read it.
- OBS is listed but there is no picture: start the virtual camera in OBS. Having `v4l2loopback`
  loaded does not mean OBS is sending anything.
- `Permission denied`: check the permissions of the device and of the service key file.

When you report a problem, attach `BepInEx/plugins/PeakWebcam/logs/session-*.log` and the service
logs. The service key and your video are not needed.
