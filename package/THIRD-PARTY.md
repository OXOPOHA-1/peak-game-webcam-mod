# Third-party components

PEAK Webcam itself is licensed under the GNU GPL version 3. Release packages also carry two unmodified third-party
programs. They run as separate programs and keep their own licences.

## FFmpeg

- **What:** FFmpeg 8.1.1 "essentials" build for Windows by gyan.dev — one standalone `ffmpeg.exe`,
  not modified. The mod starts it as a child process for camera capture and H.264 encoding/decoding.
- **Licence:** GNU GPL version 3 (the build includes libx264). The full text ships next to the
  program as `ffmpeg.LICENSE`.
- **Binary:** https://www.gyan.dev/ffmpeg/builds/
- **Source code:** https://ffmpeg.org/releases/ffmpeg-8.1.1.tar.xz and, for the exact build
  configuration and the libraries it links, https://github.com/GyanD/codexffmpeg/releases/tag/8.1.1
- On Linux the mod uses the `ffmpeg` installed from your distribution instead.

## BepInEx

- **What:** BepInExPack_PEAK (BepInEx 5.4.23.3), the mod loader, unmodified. The installer adds it
  only when the game has no BepInEx yet.
- **Licence:** GNU LGPL version 2.1; the archive keeps its own notices.
- **Source:** https://github.com/BepInEx/BepInEx — pack: https://thunderstore.io/c/peak/p/BepInEx/BepInExPack_PEAK/

## Not included

The plugin is built against assemblies from your own PEAK installation. No game code or assets
are part of this repository or of the release packages.
