# Project Zomboid

Checked on 2026-10-05 on Windows 11 Pro (build 26200), with the Steam build of that day (app 380870), through a
published panel and a development agent:

- SteamCMD installs it anonymously (about 7 GB). The manifest runs the Java runtime the game ships
  (`jre64/bin/java.exe`) with the arguments of `StartServer64.bat`, with the heap the server's settings ask for.
- Output and commands go through standard output and input (`pipes`, UTF-8); `quit` saves and stops it in about
  35 s with code 0.
- `-cachedir` keeps the world and settings in the server folder (`zomboid/`); the settings are
  `zomboid/Server/pulsar.ini`, `key=value`, where the game adds its other options itself.
- `-adminpassword` sets the password of the in-game `admin` account at every start; the game does not write it to its
  log.
- Ready on `*** SERVER STARTED`: about 2–3 minutes for a new world.
- It answers A2S on the game port, listed or not.
- Workshop mods: `WorkshopItems` (the items' ids) and `Mods` (their mod ids); the server downloads the items itself.

## Options added in 1.0.8

Version 1.2.0 adds 21 options to the server `.ini`: maps, announce deaths, no fire, safehouse rules (claiming, looting, entering, fire, respawn, days to claim), loot respawn, PvP status, PvP melee and firearm damage, sleep, accounts per Steam user, backups (count, at start, period), factions and the Lua checksum. The sandbox variables (zombies, loot, XP, day length) live in `SandboxVars.lua`: see below.

They come from AMP's template for the game (and, where noted, other panels' templates or the game's documentation); they were not each tried on a real server. The test suite checks that they are written to the right file and key, and that an option left empty changes nothing.

## Sandbox options (1.6.0)

Template 1.6.0 sets 13 of the game's sandbox options in `zomboid/Server/pulsar_SandboxVars.lua` with the `lua` format: zombie population, distribution, respawn, speed and infection, day length, starting month, the days until water and power are cut, food and weapon loot, the experience multiplier (`MultiplierConfig.Global`) and the helicopter event. Each is left as the file has it until set. The names, choices and ranges are those of the file Build 42 writes (`VERSION = 6`); the population is set by its preset (`Zombies`), not by `ZombieConfig.PopulationMultiplier`, which the preset sets.

Checked on 2026-11-30 on Windows with the server of app 380870 (Build 42): the game writes the file at its first start (about 1,000 lines, its comments in the system's language); a file patched by Pulsar's writer through the template (seven options changed, its comments and Windows line endings kept) was loaded and written back with the same values; a new file holding only Pulsar's fields, nested tables included, was completed by the game with every other option at its default, Pulsar's kept.

## Players (1.0.11)

The Players card kicks (`kickuser`), bans and unbans (`banuser`, `unbanuser`) and makes or unmakes admins (`setaccesslevel "…" admin|none`) by user name. From the game's and hosting providers' documentation; not run on a server yet.

## Linux

The template runs on Linux nodes too: the agent starts the game's own `jre64/bin/java` with the class path and native
folder of its Linux files (`java/:java/projectzomboid.jar`, `linux64/`) and `linux64`, its folder and `jre64/lib` as
its library path. Checked for real on a Linux node (Ubuntu 24.04): installed, started ("SERVER STARTED"), `players` from the console answered, stopped with `quit` and deleted.
