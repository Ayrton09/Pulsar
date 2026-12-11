# Space Engineers

Checked on 2026-10-26 on Windows 11 Pro (build 26200), with the server of version 1.210.014 (app 298740, about 8.4 GB),
through a development panel and agent:

- SteamCMD installs it anonymously. Pulsar runs `DedicatedServer64/SpaceEngineersDedicated.exe -console -path
  {{server.dir}}/instance`: its settings (`SpaceEngineers-Dedicated.cfg`), saves (`Saves/<world>`), mods and logs are in
  the server's `instance` folder, not in the account's AppData.
- Run by the agent, it writes nothing to standard output after its first line: what its console window shows goes to
  its log, which it names by the time it started (`instance/SpaceEngineersDedicated_<date>_<time>.log`). That log is the
  server's console: Pulsar follows the newest one that appeared with the start (`logFile` with a `*`, agents of 1.0.12).
  It reads no commands.
- `SpaceEngineers-Dedicated.cfg` is patched element by element (the `xml` format, agents of 1.0.12): the address and
  ports, the name, the world's name, its scenario, the description and message of the day, pause when empty, and the
  session settings (slots, game mode, inventory size, the assembler, refinery, welder and grinder speeds, meteorites,
  autosave). Its remote API stays off. The session settings and the scenario are taken when a new world is made; the
  world keeps its own afterwards (`Saves/<world>/Sandbox_config.sbc`).
- The first start made the world from the Earth Planet scenario in about 30 s; later starts load it again in about
  17 s. Ready on `Game ready...`. The Steam query answers on the game port with the name, the world, the slots and the
  players.
- Ctrl+C, sent by the server's host to the console the game opened (agents of 1.0.12), saves the world and ends it with
  code 0 in 4 to 7 s.
- Backups take `instance/Saves` (without the game's own `Backup` folders) and the settings file.

## Workshop mods (1.1.0)

**Workshop mods** (app 244850) go into the world's own list, `<Mods>` of `instance/Saves/<world>/Sandbox_config.sbc`, as `<ModItem><PublishedFileId>id</PublishedFileId></ModItem>`: the dedicated server's `SpaceEngineers-Dedicated.cfg` has no list of mods (a `<Mods>` written there is dropped when the server saves it). A new world is made at its first start without them, and gets them from the next one; mods added there by hand stay, and one taken out in the panel goes.

Checked on 2026-11-30 on Windows with the server's current build: the first start made the world from the Star System scenario; with the panel's list written into its `Sandbox_config.sbc`, the next start logged `Downloading: Id = 3842780236`, `Mod download successful` and `List of used mods (1)`, the mod in `instance/content/244850`, ready in 24 s.

## Administrators (template 1.2.0)

The Administrators setting writes SteamID64s into `<Administrators>` of `instance/SpaceEngineers-Dedicated.cfg`, one
`<unsignedLong>` each, merged with the ones added there by hand (agents announcing `manifest.list_variables`). Checked
on 2026-12-11 with the Windows server: two `<unsignedLong>` items written before its first start were kept through
that start and the next one, which rewrote the file; `<string>` items (the type the game's public source declares) were
dropped at its start.
