# Windows installer

One x64 WinForms executable, `PEAK-Webcam-Setup-<version>.exe`. It carries the complete release
zip inside, so the target computer needs nothing else: no .NET SDK, no scripts, no downloads.

Build it with `tools\Build-Installer.ps1` (normally through `tools\Release.ps1`). The version is
read from `<Version>` in `plugin\PeakWebcam.csproj`; the build code is the first 8 hex characters
of the SHA-256 of the shipped `PeakWebcam.dll` — the same code the mod shows in its menu title.
It is compiled with the .NET Framework compiler that ships with Windows, hence the C# 5 syntax.

## What the window does

- Finds the game in the Steam libraries; the path can also be typed, browsed to, or searched for.
- Shows what is installed now and what will be installed, with build codes, before anything changes.
- Speaks English, Russian or Ukrainian, following the Windows display language
  (`--lang=en|ru|uk` overrides it).
- Offers **Remove mod**, which removes only the files it installed. Settings, logs, BepInEx and
  other mods stay; removed files go to `BepInEx\webcam-backups\uninstall-*`.
- Asks for administrator rights only if a write is actually refused.

## How it installs

The work runs on a background thread, in this order:

1. refuse while PEAK or the mod's ffmpeg is running;
2. check the embedded package against its hash and its manifest;
3. back up every file it is about to replace to `BepInEx\webcam-backups\setup-*`;
4. replace files atomically and verify their hashes;
5. keep existing settings, or write the default ones (camera off) on a first install.

Cancelling, an I/O error or a locked file rolls every completed step back. Only one installer can
work on a game folder at a time. It never stops or removes other mods or unrelated processes.

Command line: `--game "<folder>"` preselects a folder; `--verify-package <report>` only checks the
embedded package and writes `PASS <version> <build>`.

## Tests

`tools\Test-InstallerExe.ps1 -Exe dist\PEAK-Webcam-Setup-<version>.exe` compiles
`installer\tests\Tests.cs` against the real executable and covers: running alone in an empty
folder, Steam library parsing (including Cyrillic paths), two installers at once, invalid targets,
fresh install, upgrade that keeps settings and other mods, a damaged package, cancellation and
rollback under a real file lock, removal, zip path traversal, the real window flow, layout at
100–200 % display scaling, and the English and Ukrainian texts.

The fixtures are inert folders: nothing from the game is executed and no input is injected.
Screenshots of the window land in `build\installer-tests\run-*`.
