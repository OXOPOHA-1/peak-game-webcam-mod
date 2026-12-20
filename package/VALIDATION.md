# What was tested

Automated, on every release build:

- video path with a real ffmpeg: capture, H.264 encode, the network protocol with packet loss and
  reordering, decode;
- camera failures: busy device, a stalled camera reconnecting, switching cameras;
- the menu logic and its texts in English, Russian and Ukrainian; settings migration from older versions;
- the installer: clean install, upgrade over older builds, cancel and rollback, removal.

In the game (PEAK 3.1.0, and again on 3.2.0): the built-in self-check with a test picture — capture, encoding, publishing,
changing settings without interrupting the stream, the menu and its keys.

Played: small sessions. Lobbies of eight or more players have not been measured yet.
