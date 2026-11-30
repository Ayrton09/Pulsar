# Counter-Strike: Source (css)

## Options added in 1.0.8

Server tags, region, Steam group, LAN only, cheats, voice chat, spectators, dead-player camera, frag limit, footsteps, fast download URL, allow downloads, pausable, pure server, max rate, max update rate and SourceTV auto-record, all in `cstrike/cfg/server.cfg`.

They come from AMP's template; none was tried on a real server.

## Players (1.0.11)

The Players card kicks a player by name (`kick "…"`). Source's bans take a user id or a Steam ID, which the server's query does not list, so the template has none. From the game's and hosting providers' documentation; not run on a server yet.

## Linux

The template runs on Linux nodes too: the agent's SteamCMD downloads the game's Linux files and starts `srcds_linux` itself
(Valve's start script is not used), a 32-bit program, with `bin` (as `srcds_run` does) as its library path. Checked for real on a Linux node
(Ubuntu 24.04): installed, started with the configured map, `status` over RCON, the player count from the query, stopped
with `quit` and deleted. Like every 32-bit Steam server it needs the 32-bit C++ library, which the agent's installer adds.

## Metamod:Source and SourceMod (1.1.0)

The **Mods** tab offers Metamod:Source and SourceMod, each as its latest stable release or its latest development build (Metamod:Source 2.0, SourceMod 1.13), from AlliedModders' GitHub releases, unpacked into `cstrike`. A build and its other one exclude each other: remove one to install the other. SourceMod, stable or development, needs Metamod:Source's stable release. Its admins (`addons/sourcemod/configs/admins_simple.ini`) and core settings are kept as edited when it is updated, removed or switched to its other build. Checked on 2026-11-30 with Counter-Strike: Source's Windows server and the agent's installer: Metamod:Source 1.12 with SourceMod 1.12 or 1.13 loaded (`meta version`, `sm version`, 17 plugins); on Metamod:Source 2.0 SourceMod did not load (`Function CreateInterface not found`); an admin added by hand stayed through an update, a removal and an install again.
