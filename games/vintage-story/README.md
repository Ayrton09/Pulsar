# Vintage Story

Checked on 2026-12-11 with 1.22.7, on Windows 11 through the agent's own process manager and on Ubuntu 24.04 (WSL) as
an unprivileged user:

- Not on Steam: the `vintageStoryServer` step reads the game's version list (`api.vintagestory.at/stable.json`, newest
  first, each version with its server archives and their MD5) and downloads `vs_server_win-x64_<version>.zip` or
  `vs_server_linux-x64_<version>.tar.gz` from `cdn.vintagestory.at` only. The real install of 1.22.7 on Windows took
  20 s; a second run downloaded nothing, and the update check compared the versions. The archive holds the server
  (`VintagestoryServer.dll` and its program, `Lib`, `assets`, `Mods`), about 11,000 files and 310 MB.
- It runs on .NET 10 (`VintagestoryServer.runtimeconfig.json`), which the `dotnetRuntime` step installs in the server's
  `dotnet` folder (10.0.16); Pulsar starts `dotnet/dotnet VintagestoryServer.dll` with `--dataPath data`, the address,
  the port and the slots.
- `data/serverconfig.json` must be whole: with only some keys the server stops at its start ("You have configured a
  default group code suplayer but no such group exists!"). The install writes the file the game itself writes at a
  first start (its roles included), without `ServerIdentifier` and its paths (`ModPaths`,
  `WorldConfig.SaveFileLocation`), which the game fills in for its own folder. The panel's settings are then patched
  into it: name, description, join password, welcome message, whitelist (`WhitelistMode` 2 on, 1 off; the game's
  `0` means on for a dedicated server), public list, PvP, fire spread and time passing while empty.
- Ready on `Dedicated Server now running on Port`, 17 to 22 s after the start. It listens on TCP and UDP (42420).
- Commands: on Windows only through a pseudo terminal (with redirected input the server ignored them); on Linux its
  standard input takes them. `/autosavenow` ends with `World saved!` (the backup waits for it), `/announce` reaches
  every player, `/kick`, `/hardban`, `/unban` and `/op` exist. `/stop` saves the world (`World saved! Saved 19 chunks`)
  and stops in about 1 s with code 0.
- Backups take `data/Saves`, `data/Playerdata`, `data/Mods` and the settings; the game's own `Backups`, `BackupSaves`,
  logs and cache stay out.
