# V Rising

Checked on 2026-10-24 on Windows 11 Pro (build 26200), with server v1.1.15.0 (app 1829350, build 25169871, about
2 GB), through a development panel and agent:

- SteamCMD installs it anonymously; `SteamAppId=1604030` lets it start without the Steam client.
- `-persistentDataPath save-data` keeps its settings (`save-data/Settings`) and worlds (`save-data/Saves/v4/<world>`)
  in the server folder; the install copies the game's own `ServerHostSettings.json` and `ServerGameSettings.json`
  there, which its updates leave alone.
- The join password and RCON are set in `ServerHostSettings.json`, so no password is on the command line. RCON
  listens on 127.0.0.1 only: Pulsar's console commands and readiness use it.
- Ready (RCON answering) in 26 to 46 s. A2S on the query port answers with the name, the slots and whether a password
  is needed.
- Ctrl+C saves the world (`SaveOnExit() - Saving the world on exit!`) and exits with code 0 in 6 to 8 s.
- The options left empty leave `ServerGameSettings.json` as it is; set ones are written with their JSON type
  (`"ClanSize": 4`, `"BloodBoundEquipment": false`, `"MaterialYieldModifier_Global": 2.5`), and the game took them.

## Options added in 1.0.8

Version 1.1.0 adds a ruleset (`GameSettingsPreset`), admin slots, autosaves kept and server frame rate (`ServerHostSettings.json`), and 17 custom game rules in `ServerGameSettings.json`: new player PvP protection, player damage, castle heart, siege golem health, who can loot a body, drops, stack size, blood essence yield, day length, blood moon range, player, enemy and boss health and damage. A ruleset or a difficulty overrides the custom game options (AMP's notes), so the descriptions of the older options now say so. The ruleset starts on Custom (an empty `GameSettingsPreset`, the game's own default), which uses the custom options; it is always written, so going back to Custom from a ruleset works.

They come from AMP's template for the game (and, where noted, other panels' templates or the game's documentation); they were not each tried on a real server. The test suite checks that they are written to the right file and key, and that an option left empty changes nothing.

## Linux

The template runs on Linux nodes with Wine: its dedicated server is only for Windows, so a Linux node installs its
Windows files and runs `VRisingServer.exe` with Wine, in a prefix of the server's own (`.pulsar/wine`), without a
display. The node needs Wine (`install-pulsar-agent.sh --wine`, or `sudo apt-get install wine64` and a restart of the
agent). Checked for real on a Linux node (Ubuntu 24.04, Wine 9.0): installed, started (ready once it answered over
RCON), answered `announce` over RCON, stopped with Ctrl+C (the world saved on exit) and deleted.

## BepInEx and mods (1.4.0)

On Windows nodes the **Mods** tab offers BepInEx, from Thunderstore's `BepInEx-BepInExPack_V_Rising` (its `BepInExPack_V_Rising` folder unpacked into the server's: `winhttp.dll`, `doorstop_config.ini`, the .NET runtime it brings, `BepInEx/`), and then Thunderstore's V Rising mods of the `server` category, into `BepInEx/plugins`. Linux nodes run the server with Wine, which takes no addons, so they offer neither. At its first start BepInEx downloads Unity's base libraries for the game's Unity version from unity.bepinex.dev and generates its interop assemblies, which takes a minute or two more.

Checked on 2026-11-30 on Windows with the agent's installer: BepInEx 1.733.2 installed (233 files), the server reached `Startup Completed` in 90 s, and `BepInEx/LogOutput.log` showed BepInEx 6 on Unity 2022.3.58f1 with Cpp2IL done in 29 s and the interop assemblies generated.
