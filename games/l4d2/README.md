# Left 4 Dead 2

Checked on 2026-10-24 on Windows 11 Pro (build 26200), with the server of build 23990100 (app 222860, about 10 GB),
through a development panel and agent:

- SteamCMD installs it anonymously. As in CS:S, the console is `left4dead2/console.log` and commands go over RCON;
  ready when RCON answers, in 4 to 6 s.
- The game mode cannot be set by the server: `mp_gamemode` is an unknown command to it (on its command line and at
  run time), and `map <map> versus` still runs a campaign. Players choose the mode in their lobby; started from the
  panel it runs the campaign of its map. `sv_alltalk` does not exist either.
- `sv_allow_lobby_connect_only 0` lets players join by address too.
- A2S answers on the machine's network addresses (not on loopback) with the name, the map and the slots, but not
  while the server has a join password: then the panel shows no players.
- `quit` over RCON stops it in about 2 s, sometimes with exit code 0xC0000409 as TF2.

## Options added in 1.0.8

Only `sv_*` cvars that AMP's template lists without a plugin requirement: tags, region, lobby search key, LAN only, cheats, voice, slots shown in the browser, pure, consistency, fast download URL and pausable, in `left4dead2/cfg/server.cfg`. No `mp_*` cvars (they need SourceMod) and no slots variable.

None was tried on a real server: as with `sv_alltalk`, a cvar this server does not know is ignored by the game, so check the console (`find <name>`) if one seems to do nothing.

## Players (1.0.11)

The Players card kicks a player by name (`kick "…"`). Source's bans take a user id or a Steam ID, which the server's query does not list, so the template has none. From the game's and hosting providers' documentation; not run on a server yet.

## Linux

The template runs on Linux nodes too, with the game's 32-bit `srcds_linux` and the server's folder and `bin` as its
library path. Steam lists the dedicated server for Windows only until it is installed (a Linux install answers
"Invalid platform"), so a Linux node's first install downloads its Windows files and then its Linux ones over them
(`windowsFirstOnLinux`); later updates are plain Linux ones. Checked for real on a
Linux node (Ubuntu 24.04): installed, started on c1m1_hotel ("Linux Dedicated", secure, VAC on), `status` over RCON,
stopped with `quit` and deleted.

## Metamod:Source and SourceMod (1.1.0)

The **Mods** tab offers Metamod:Source and SourceMod, each as its latest stable release or its latest development build (Metamod:Source 2.0, SourceMod 1.13), from AlliedModders' GitHub releases, unpacked into `left4dead2`. A build and its other one exclude each other: remove one to install the other. SourceMod, stable or development, needs Metamod:Source's stable release. Its admins (`addons/sourcemod/configs/admins_simple.ini`) and core settings are kept as edited when it is updated, removed or switched to its other build. Checked on 2026-11-30 with Counter-Strike: Source's Windows server and the agent's installer: Metamod:Source 1.12 with SourceMod 1.12 or 1.13 loaded (`meta version`, `sm version`, 17 plugins); on Metamod:Source 2.0 SourceMod did not load (`Function CreateInterface not found`); an admin added by hand stayed through an update, a removal and an install again.
