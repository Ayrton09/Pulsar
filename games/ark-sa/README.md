# ARK: Survival Ascended

**Licence.** ARK: Survival Ascended dedicated servers are for personal, non-commercial use unless you have a licence
from the game's publisher (its server hosting partner program). Check its terms before renting servers to others.

Checked on 2026-10-05 on Windows 11 Pro (build 26200), with the Steam build of that day (app 2430930, ARK version
94.15), through a published panel and a development agent:

- SteamCMD installs it anonymously (about 12 GB).
- The server writes nothing useful to its console (only GameAnalytics messages): the console is
  `ShooterGame/Saved/Logs/ShooterGame.log` and commands go over RCON (`logfile+rcon`).
- It logs its whole command line (`Commandline: ...`), so nothing secret goes there: the RCON password
  (`ServerAdminPassword`) and the join password are written to `GameUserSettings.ini`, `[ServerSettings]`, where the
  game reads them too. RCON listens on the TCP side of the game port, which the firewall rule (UDP) does not open.
- `Full Startup` comes after about 45 s; players can join only once it logs `is now advertising for join`, about two
  and a half minutes after the start with a new world, which is when Pulsar reports it ready.
- RCON answers take 2 to 4 s even with nobody playing (the agent waits up to 15 s).
- `SaveWorld`, a 5 s wait and `DoExit` stop it in about 20–30 s; it exits with code -1.
- It does not answer A2S queries (it is listed through Epic Online Services), so the panel shows no players.
- An empty server uses about 10 GB of memory: a 4 GB memory limit stopped it after 100 s, reported as such.
- Mods are CurseForge project ids (`-mods=`); the server downloads them itself. Since 1.0.14 the panel edits the list by name: it searches the game's mods on CurseForge with the administrator's key and shows each by name and author. Checked on 2026-10-27: with Super Spyglass Plus (929420) in the list, the server downloaded it from CurseForge into `ShooterGame/Binaries/Win64/ShooterGame/Mods/83374` at its start and loaded it.
- On Windows Server, its own guides say the Amazon root certificate revocation list must be imported for it to be
  listed; Pulsar does not change the machine's certificates.

## Options added in 1.0.8

Version 1.2.0 adds 19 options: hardcore, player and wild creature damage and resistance, structure resistance, item stack size, resource respawn period, harvest health, player food and water drain, creature food drain, offline raid protection and its delay, max tamed creatures per tribe, max structures in range, hit markers (`GameUserSettings.ini`), players per tribe and no friendly fire in PvP (`Game.ini`).

They come from AMP's template for the game (and, where noted, other panels' templates or the game's documentation); they were not each tried on a real server. The test suite checks that they are written to the right file and key, and that an option left empty changes nothing.

## Linux

The template runs on Linux nodes with Wine: its dedicated server is only for Windows, so a Linux node installs its
Windows files and runs `ShooterGame/Binaries/Win64/ArkAscendedServer.exe` with Wine, in a prefix of the server's own
(`.pulsar/wine`), without a display. The node needs Wine (`install-pulsar-agent.sh --wine`, or `sudo apt-get install
wine64` and a restart of the agent). Checked for real on a Linux node (Ubuntu 24.04, Wine 9.0): installed, started
(ready once it was advertising for join, after about two minutes), answered over RCON, stopped with `SaveWorld` and
`DoExit` (the world saved) and deleted.

## Its Steam query port (template 1.6.0)

Checked on 2026-12-11 with the Windows server: started as before, the server listened on UDP 27015 besides its game
port, though nothing answered A2S there for the panel; with `?QueryPort=27098` in its URL it listened on 27098
instead. Two servers on one node would have shared 27015, so template 1.6.0 gives each its own query port (internal:
players find the server through Epic's list, so the firewall keeps it closed) and passes it as `?QueryPort=`. The server
also listens on TCP 127.0.0.1:8888, on loopback only.
