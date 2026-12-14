# Mindustry

Checked on 2026-12-13 with build 160.8, on Windows 11 and on Ubuntu 24.04 (WSL) as the server's own unprivileged
account, through the agent's install steps and process manager:

- Not on Steam as a server: the `githubRelease` step takes `server-release.jar` from the game's own releases
  (`Anuken/Mindustry`), checked against the SHA-256 GitHub lists, and writes it as that one file (`saveAs`). The new
  `javaRuntime` step installs the Eclipse Temurin 21 runtime in `java/` from Adoptium, checked against the SHA-256
  Adoptium lists (about 3 s). A second install downloads neither; the update check compares the release and the
  runtime with the latest ones.
- Pulsar starts `java/bin/java -jar server-release.jar` with the game's own startup commands, all in one argument
  (the game joins its arguments with spaces and splits them at commas, without trimming the space after a comma):
  name, description, message of the day, port, whitelist, vote kick, pause when empty, autosave and its spacing, the
  player limit, `load pulsar` and `host <map> <mode>`. Values cannot hold commas, which would add commands. Extra
  arguments are off: they would be run as commands too.
- Ready on `Opened a server on port`, about 1 s after the start. It listens on TCP and UDP (6567 by default), and on
  UDP 20151 for the LAN discovery, which two servers on one node share without trouble (checked).
- The game's `exit` does not save: the stop sends `save pulsar`, waits 3 s and sends `exit` (code 0, 3 to 4 s). At the
  next start, `host` opens a new map and `load pulsar` then replaces it with the saved world: a world with waves run
  came back on the same wave on both systems. The map and mode apply to a new world only; deleting
  `config/saves/pulsar.msav` starts one.
- Commands: `say`, `kick <name>`, `ban name <name>`, `admin add|remove <name>`. Its console also has `js <script>`,
  which runs JavaScript in the server's process, as the server's account, like any console access.
- Backups take `config/saves`, `config/maps`, `config/mods` and `config/settings.bin`; the backup's save waits for
  `Saved to config/saves/pulsar.msav`.
