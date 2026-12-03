<div align="center">

<img src="docs/banner.webp" alt="PEAK Webcam — scouts climbing the PEAK logo with their webcams above their heads" width="880">

A game mod for **[PEAK](https://store.steampowered.com/app/3527290/PEAK/)** — every player's webcam floats above their scout's head.

**`EN`** · [`RU`](README.ru.md) · [`UKR`](README.uk.md)

[![release](https://img.shields.io/github/v/release/OXOPOHA-1/peak-game-webcam-mod?style=flat-square&label=release&labelColor=16181b&color=4adb8b)](../../releases/latest)
[![PEAK](https://img.shields.io/badge/PEAK-3.1.0-f5bb45?style=flat-square&labelColor=16181b)](https://store.steampowered.com/app/3527290/PEAK/)
[![BepInEx](https://img.shields.io/badge/BepInEx-5.4-c3cbd2?style=flat-square&labelColor=16181b)](https://thunderstore.io/c/peak/p/BepInEx/BepInExPack_PEAK/)
[![license](https://img.shields.io/badge/license-GPL--3.0-c3cbd2?style=flat-square&labelColor=16181b)](LICENSE)

<img src="docs/ingame.png" alt="A webcam above a scout's head in PEAK" width="820">

</div>

## ▲ What it does

- **A webcam above every head.** Round or square, any size. You see your own in mirrors and the photo booth.
- **Only for people with the mod.** Players without it see the normal game and receive nothing.
- **Your camera is yours.** It is off after installation, one key turns it on or off, and "off" really releases the device for Discord or OBS.
- **Stays out of the way.** Nothing is drawn on screen unless something needs your attention.
- **English, Russian and Ukrainian.** The menu follows the language you picked in PEAK.

<div align="center">
<img src="docs/menu.png" alt="The settings menu" width="560">
</div>

## ▲ Install

> [!IMPORTANT]
> Everyone in the lobby who wants webcams needs the mod — and the **same build** of it.

### Windows

1. Close PEAK.
2. Download **`PEAK-Webcam-Setup-0.6.0.exe`** from the [latest release](../../releases/latest) and run it.
3. Press **Install**. The installer finds the game by itself, adds BepInEx if it is missing and keeps your settings when you update.

> [!NOTE]
> Windows may show a SmartScreen warning because the installer is not code-signed: *More info → Run anyway*.
> Prefer to do it by hand? Take the `.zip` from the same release, unpack it and run `Install.cmd`.

### Linux (Steam + Proton)

Take `PEAK-Webcam-Linux-0.6.0.tar.gz` from the release and follow the `README-LINUX.md` inside.
It needs `ffmpeg` and `python3-tk` from your distribution. This path is a preview: it passes its tests,
but it has seen far less real play than the Windows one.

## ▲ Use

| Key | What it does |
|:---:|---|
| <kbd>F4</kbd> | Open or close the menu |
| <kbd>F3</kbd> | Turn your camera on or off |
| <kbd>F5</kbd> | Look at yourself from the side for 10 seconds |

All three can be rebound in the menu. The window can be dragged by its title.

The camera block at the top of the menu always tells you where you stand: **LIVE** with the names of the people
who see you, **READY** when the camera works but nobody is around, **OFF**, or an error with a button that fixes it.

The *Players* tab explains, for each person, why you do or do not see their camera.

> [!TIP]
> **Check that everyone has the same build.** The menu title shows a build code such as `0.6.0 · 1a2b3c4d`. It must be the same for everybody on Windows;
> the Linux build has its own code, and both are listed in the release notes. Someone on an older version is marked
> **OLD VERSION** in the *Players* tab, and no video passes between you until they update.

## ▲ Settings worth knowing

| Where | Setting | Notes |
|---|---|---|
| Main | **Quality** | *Auto* picks by the number of viewers. *Slow internet* is the lightest. |
| Main | **Camera size** | Four presets; streamers usually want *Large*. |
| View | **Display distance** | Cameras farther than this (250 m by default) are not loaded. |
| View | **Cameras at once** | 16 by default. Lower it on a weak PC. |
| Players | **Hide / size per player** | Remembered between sessions, applies only on your side. |
| Connection | **Check** | Plain-language health check and a report you can paste into chat. |

Settings live in `BepInEx/config/black.peak.webcam.cfg`.

## ▲ If something is wrong

| You see | Try |
|---|---|
| Camera is "busy" | Another program holds it. Close the camera in Discord, a browser or OBS, then press *Retry*. |
| Black picture from OBS | Press *Start Virtual Camera* in OBS. |
| A friend has no camera | Open *Players*: it says whether they lack the mod, have an old version, turned the camera off or are too far. |
| Cameras freeze often | Switch *Quality* to *Slow internet*, or lower *Cameras at once*. |
| Menu does not open | Check that BepInEx loaded: `BepInEx/LogOutput.log` should mention PEAK Webcam. |

Logs are kept in `BepInEx/plugins/PeakWebcam/logs/`. Attach the latest one when you report a problem.

## ▲ How it works

The plugin never touches video itself: it starts small `ffmpeg` processes that belong to the game and die with it.

```text
┌────────┐     ┌──────────────────┐     ┌───────────────┐
│ camera │ ──▸ │ ffmpeg · capture │ ──▸ │ ffmpeg · x264 │
└────────┘     └──────────────────┘     └───────────────┘
      ┌────────────────────────────────────────┘
      ▾
┌─────────────┐     ┌─────────────────┐     ┌────────────────┐
│ Photon room │ ──▸ │ ffmpeg · decode │ ──▸ │ above the head │
└─────────────┘     └─────────────────┘     └────────────────┘
```

- **Video** is H.264, square, 160–480 px, 5–20 fps, 120–600 kbit/s. The usual group preset is 240 px, 10 fps, 150 kbit/s.
- **Transport** is the game's own Photon room: unreliable events on a separate channel, so video never queues behind
  gameplay messages. Frames carry parity packets, so a single lost packet is repaired; a bigger loss freezes the last
  picture instead of blanking it.
- **Only subscribers get data.** You receive a stream only while that player is within range, and you send only to
  players who asked for yours.
- **Nothing leaves the lobby.** There is no server of ours, no account and no telemetry.

## ▲ Build from source

Requirements: Windows, .NET SDK 8 or newer, PEAK with BepInEx 5 installed.

```powershell
# tell the build where the game is (once)
'<Project><PropertyGroup><PeakGameDir>C:\path\to\PEAK</PeakGameDir></PropertyGroup></Project>' | Set-Content Local.props

dotnet build plugin\PeakWebcam.csproj -c Release     # the plugin  -> build\plugin\PeakWebcam.dll
dotnet build tests\MediaTests.csproj -c Release      # tests       -> build\tests\MediaTests.exe
build\tests\MediaTests.exe                           # run them (uses the game's bundled ffmpeg)
tools\Build.ps1 -Install                             # copy the plugin into the game
tools\Release.ps1                                    # installer, zip and Linux archive into dist\
```

`ffmpeg.exe` and the BepInEx pack are not in this repository; `tools\release-inputs.json` lists the exact files the
release script expects and their hashes.

| Folder | Contents |
|---|---|
| `plugin/` | The BepInEx plugin: capture and codecs (`Media`), network (`Transport`, `Core`), menu (`Ui`), billboards (`Render`) |
| `tests/` | Tests that run without the game: codecs with a real ffmpeg, protocol, packet loss, settings migration, menu texts |
| `installer/` | The Windows setup program |
| `linux/` | Proton bridge and Linux installer |
| `package/` | What goes into the release zip |
| `tools/` | Build, test and release scripts |

## ▲ Status

Tested on PEAK 3.1.0 with BepInEx 5.4.23. Small sessions work well; lobbies of eight or more have not been
measured yet, so treat large groups as an experiment and tell us how it went.

## ▲ License

[GNU GPL v3](LICENSE). Use the mod however you like. You may change the code and reuse it elsewhere — in a mod
for another game, for example — as long as your version stays open under the same licence and credits
the original author, **OXOPOHA** (see [NOTICE](NOTICE)).

Release packages also contain FFmpeg (GPLv3) and BepInEx (LGPL-2.1) as separate, unmodified programs — see [THIRD-PARTY.md](package/THIRD-PARTY.md).

PEAK is a game by Aggro Crab and Landfall. This is an unofficial fan mod and is not affiliated with them.
