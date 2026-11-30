# Half-Life 2: Deathmatch (hl2dm)

Checked on 2026-10-27 on Windows 11 Pro (build 26200), with the server of build 24600426 (app 232370, about 1 GB),
through a development panel and agent:

- SteamCMD installs it anonymously. The server is the 32-bit `srcds.exe` (the app ships no 64-bit one) with
  `-game hl2mp`; the app also brings the parts of Half-Life 2 the game needs (`hl2`, `hl2_complete`).
- As in CS:S, the console is `hl2mp/console.log` and commands go over RCON, on TCP at the game port's number; ready
  when RCON answers, in about 7 s. `status` answered with the name, the map and the slots.
- A2S answers on the machine's network addresses, not on loopback, with the name, the map, the game ("Half-Life 2
  Deathmatch"), the slots and whether a password is needed.
- The install has no `hl2mp/cfg/server.cfg`: Pulsar writes one with the options set in the panel. All the options were
  set on that server (mode, frag and time limits, friendly fire, weapons stay, force respawn, fall damage, flashlight,
  footsteps, all talk, tags, region, LAN only, cheats, downloads, pure server) and the game reported each value back.
  The mode (`mp_teamplay`) and `sv_pure` take effect at the next map.
- Broadcasts arrive as `say` ("Console: …"). `quit` over RCON stops it in about 1 s, with exit code 0xC0000409 as
  CS:S and TF2 do; Pulsar records it as the requested stop.
- The maps: dm_lockdown, dm_overwatch, dm_powerhouse, dm_resistance, dm_runoff, dm_steamlab, dm_underpass and halls3.

## Players

The Players card kicks a player by name (`kick "…"`), as in the other Source games; not run with players on.

## Linux

The template runs on Linux nodes too: the agent's SteamCMD downloads the game's Linux files and starts `srcds_linux` itself
(Valve's start script is not used), a 32-bit program, with `bin` (as `srcds_run` does) as its library path. Checked for real on a Linux node
(Ubuntu 24.04): installed, started with the configured map, `status` over RCON, stopped
with `quit` and deleted. Like every 32-bit Steam server it needs the 32-bit C++ library, which the agent's installer adds.

## Metamod:Source and SourceMod (1.1.0)

The **Mods** tab offers Metamod:Source and SourceMod, each as its latest stable release or its latest development build (Metamod:Source 2.0, SourceMod 1.13), from AlliedModders' GitHub releases, unpacked into `hl2mp`. A build and its other one exclude each other: remove one to install the other. SourceMod, stable or development, needs Metamod:Source's stable release. Its admins (`addons/sourcemod/configs/admins_simple.ini`) and core settings are kept as edited when it is updated, removed or switched to its other build. Checked on 2026-11-30 with Counter-Strike: Source's Windows server and the agent's installer: Metamod:Source 1.12 with SourceMod 1.12 or 1.13 loaded (`meta version`, `sm version`, 17 plugins); on Metamod:Source 2.0 SourceMod did not load (`Function CreateInterface not found`); an admin added by hand stayed through an update, a removal and an install again.
