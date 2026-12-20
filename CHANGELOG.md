# Changelog

## 0.6.0

- Works with PEAK 3.1.0 and 3.2.0 (checked again on 3.2.0 on 20 December 2026; the build did not need to change).
- The menu speaks English, Russian and Ukrainian and follows the language chosen in the game.
  The Windows and Linux installers are translated too.
- New look for the menu: neutral dark panel, green only where something is on. The window can be
  dragged by its title and remembers where you left it.
- The menu opens in the centre of the screen by default.
- Works with 0.5.0 in the same lobby (same network protocol).

## 0.5.0

A rewrite after the first group session, where cameras kept blinking and disappearing.

- A lost network packet no longer blanks a camera: the last picture stays until the stream recovers,
  and single losses are repaired from parity data.
- A camera that reconnects, or a player who changes quality, no longer disappears for everyone else.
- Video travels on its own Photon channel and no longer delays gameplay messages.
- No per-frame memory allocation, which removed the stutter the mod used to cause.
- Display distance is 250 m with a grace period; dead players are handled correctly.
- Sending adapts to the game's frame rate, so a slow PC still sends a smooth picture.
- New menu with a camera status block, a per-player tab that explains missing cameras,
  a connection check, key rebinding, an on-screen status icon and notifications.
- Network protocol 3. Not compatible with 0.4.x.
