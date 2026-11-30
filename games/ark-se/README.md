# ARK: Survival Evolved

The original ARK (not ARK: Survival Ascended, which has its own template). Its dedicated server is app 376030, which
SteamCMD installs anonymously: about 23 GB installed (a 10 GB download), with every official map, on Windows and Linux.

Checked on 2026-11-30 on Windows 11 Pro (build 26300), with ARK version 361.7 (build 21241282 of the public branch):

- The server is a windowed program that opens a console of its own and writes nothing to standard output. Its log,
  `ShooterGame/Saved/Logs/ShooterGame.log`, is written only when it exits unless it starts with `-forcelogflush`: with
  it, the log is the server's console (`logfile+rcon`), and commands go over RCON.
- RCON listens on a TCP port of its own (`RCONPort`, 27020 by default), not on the game port as in Ascended: the
  template gives it an internal port, never opened in the firewall. `ListPlayers`, `SaveWorld` (`World Saved`) and
  `DoExit` (`Exiting...`) answered at once; `SaveWorld`, a 5 s wait and `DoExit` stop it in a second or two, the world
  saved in `ShooterGame/Saved/SavedArks`.
- The game listens on the game port (UDP) and the query port (UDP); nothing on the game port + 1. The Steam query
  (A2S) answers with the name, the map and the version, and its rules list the mods loaded (`MOD0_s`).
- `Full Startup: 86 seconds` to `116 seconds` with The Island and a new world, after `Server: "<name>" has
  successfully started!`: Pulsar reports it ready on `Full Startup`.
- **Settings at the first start.** The server writes `GameUserSettings.ini` again at its first start and drops what
  is there (the admin password, RCON, the name) unless its `[/Script/ShooterGame.ShooterGameUserSettings]` section has
  `Version=5`; the template writes it, and the first start then kept every setting Pulsar wrote. From then on the game
  keeps the keys it does not know and Pulsar patches only its own.
- The admin password (`ServerAdminPassword`, for `enablecheats` in the game) is the server's RCON password, written in
  `GameUserSettings.ini`, never on the command line, which the game logs.

## Maps

The fourteen maps the server comes with, checked by their files: The Island (`TheIsland`), The Center (`TheCenter`),
Scorched Earth (`ScorchedEarth_P`), Ragnarok, Aberration (`Aberration_P`), Extinction, Valguero (`Valguero_P`),
Genesis: Part 1 (`Genesis`), Genesis: Part 2 (`Gen2`), Crystal Isles, Lost Island, Fjordur, Aquatica and the
procedurally generated map (`PGARK`). A map from a mod goes in **Map from a mod**, by its name, with the mod in
**Mods**.

## Mods

**Mods** takes Steam Workshop ids (the game's Workshop, app 346110), separated by commas, the first one with the
highest priority; the panel shows them by name. Pulsar writes them as `ActiveMods` and starts the server with
`-automanagedmods`: the server then downloads and updates them itself with the SteamCMD it comes with
(`Engine/Binaries/ThirdParty/SteamCMD/Win64`). Checked with Awesome Spyglass! (1404697612): downloaded into
`ShooterGame/Content/Mods`, loaded (`HASACTIVEMODS_i` and `MOD0_s` in the Steam query), started in under two
minutes.

**On Linux nodes mods are not installed.** The Linux server looks for a SteamCMD of its own
(`Engine/Binaries/ThirdParty/SteamCMD/Linux`), which the download does not have, and stops with a segmentation fault
when `-automanagedmods` asks it for mods (checked); the template leaves the option and the list out there.

## Not in this template

- Clusters (transfers between servers): each server's files are its own, only its account reads them, so servers do
  not share a cluster folder.
- Players are listed by the Steam query; kicking and banning in ARK take a Steam id, not a name, so the Players card
  has no actions for it. RCON (`KickPlayer`, `BanPlayer`) works from the console.
- Crossplay with the Epic Games Store (`-crossplay`) is offered but was not tried with Epic players.

## Options

The gameplay options are those of the ARK: Survival Ascended template (the same keys in `GameUserSettings.ini` and
`Game.ini`), with a few of Evolved's own: flyers carrying creatures in PvE, picking up structures at any time, no
structure decay in PvE, building in caves in PvE, the idle kick and admin commands in the chat.

## Linux

Its Linux server (`ShooterGame/Binaries/Linux/ShooterGameServer`) runs natively, without Wine. Checked on 2026-11-30
on a Linux node (Ubuntu 24.04 in WSL) through the panel, with The Center: installed by SteamCMD, its log written as it
goes with `-forcelogflush` (the console), ready after 204 s, `ListPlayers` answered over RCON, the settings in
`ShooterGame/Saved/Config/LinuxServer`. On the stop it saved the world and logged `Closing by request` within seconds,
but its process took about two more minutes to end: the template gives the stop 300 s before the agent ends it (the
world is saved by then anyway).

Checked the same day on Windows through the panel too: installed (one transient `Missing configuration` from SteamCMD,
retried), ready after 163 s with the mod from the Workshop loaded, the name and the taming multiplier from its
settings, a live backup (9 files, 4.6 MB) and a stop in 10 s.
