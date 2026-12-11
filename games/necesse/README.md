# Necesse

Checked on 2026-12-11 with the server of game version 1.4.0 (app 1169370, about 290 MB), on Windows 11 and on Ubuntu
24.04 (WSL) as an unprivileged user:

- SteamCMD installs it anonymously. The server is `Server.jar`, run with the Java runtime the game ships in `jre`
  (`jre/bin/java.exe`, `jre/bin/java` on Linux) and the G1 options of its own start scripts. `-localdir` keeps its
  `cfg`, `saves` and `logs` in the server's folder.
- Its settings are given as arguments (`-ip`, `-port`, `-world`, `-slots`, `-password`, `-motd`, `-pausewhenempty`),
  which win over `cfg/server.cfg`; that file is in a format of the game's own, which Pulsar leaves alone. `-world` is
  always given: without it the server asks for a world on its console. A new name makes a new world
  (`Creating new world at saves/worlds/probe.zip`).
- Ready on `Type help for list of commands.`, 7 s after the start on Linux. It listens on UDP only (14159 by default).
- Commands go to its standard input (pipes): `save` answers `Completed world save` (the backup waits for it), `say`
  reaches the chat, `players`, `kick <player>`, `ban`, `unban` and `permissions set <name> owner` exist.
- `stop` saves the world first (`Completed world save before stopping server`) and exits in about 6 s; the world's
  file was rewritten by it.
- The game writes the join password in clear in its log (`Started server ... with password "..."`, in `logs/`), which
  backups leave out. Pulsar hides it on the console.
- No owner by name: the game's `-owner` gives owner rights to whoever joins with that player name, which anyone can
  type, so the template leaves it out and permissions are given from the console.
