# OpenTTD

Checked on 2026-12-13 with 15.3 and OpenGFX 8.0, on Ubuntu 24.04 (WSL) as the server's own unprivileged account,
through the agent's install steps and process manager:

- Not on Steam as a server: two `download` steps take `openttd-15.3-linux-generic-amd64.tar.xz` and
  `opengfx-8.0-all.zip` from `cdn.openttd.org`, each checked against the SHA-256 the game's release manifest
  (`manifest.yaml` beside the files) lists, pinned in the template. The `.tar.xz` goes through the node's xz; its
  versioned top folder is unpacked as the server's folder (`within`), and its fourteen library links (`lib/libpcre.so.1
  → libpcre.so.1.2.10` and the like) are written as copies of their files, never as links. OpenGFX goes into
  `baseset`, which the dedicated server needs (without a graphics set it does not start). A second install downloads
  neither (about 3 s the first time).
- Pulsar starts `openttd -D <address>:<port> -c openttd.cfg`. The game keeps its settings, saves and keys in the server's
  folder. The panel patches `private.cfg` (`server_name`), `secrets.cfg` (`server_password`) and `openttd.cfg`
  (`[network]`: visibility, players, companies, pause while joining; `[game_creation]`: landscape, map size, starting
  year); the game writes the rest of each file at its first start and rewrites them when it stops, keeping those
  values (checked).
- It listens on TCP and UDP (3979 by default). The admin port (3977) stays closed: it opens only with an admin
  password, which the template does not set.
- Ready on `Map generated, starting game`. Started with `-g` and no save, the game closes ("Loading requested map
  failed"), so it always starts a new map and Pulsar's ready command then sends `load pulsar.sav`: without a save the
  game says so and keeps the new map; with one it loads it (a game saved on 13 January 1950 went on from there).
- The game's `quit` does not save: the stop sends `save pulsar` (`Map successfully saved to 'pulsar.sav'`), waits 3 s
  and sends `quit` (code 0, about 1 s). Commands: `say "<message>"`, `kick "<name>"`, `ban "<name>"`.
- Windows: the game's `openttd.exe` is a windowed program that opens a console of its own with `-D`. Through pipes it
  closed them at once, and through a pseudo console it printed nothing and read nothing (both on a hidden desktop), so
  the agent cannot run it there. Its admin protocol (a TCP port) could make that possible later.
- Backups take `save` and the three settings files.
