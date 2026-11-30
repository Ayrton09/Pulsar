# Conan Exiles

Checked on 2026-10-26 on Windows 11 Pro (build 26200), with the server of build 25792439 (app 443030, its public branch,
the Unreal Engine 5 "Enhanced" version, about 4.5 GB), through a development panel and agent:

- SteamCMD installs it anonymously. Pulsar runs `ConanSandbox/Binaries/Win64/ConanSandboxServer-Win64-Shipping.exe`
  itself (the `ConanSandboxServer.exe` at the top only starts it), with `-log`: its log on standard output is the
  server's console (pipes), and it opens a console window of its own.
- Its settings are in `ConanSandbox/Saved/Config/WindowsServer`: the name and join password in `Engine.ini`
  (`[OnlineSubsystem]`), RCON in `Game.ini` (`[RconPlugin]`), the admin password and the game options in
  `ServerSettings.ini` (`[ServerSettings]`, which the game fills with its 220 settings at the first start). The game
  rewrites these files; Pulsar changes only the keys it sets.
- The world is `ConanSandbox/Saved/game_0.db` (SQLite, with the game's own `game_0_backup_*.db` beside it, which
  backups leave out).
- Ready when the Steam query answers, 20 to 40 s after the start; A2S answers with the name, the slots and whether a
  password is needed.
- RCON (Source protocol) answered `help`, `listplayers`, `broadcast` (`Message has been broadcast.`) and
  `GetServerSetting`, which read back the PvP, avatar, nudity, idle kick and message of the day settings Pulsar wrote. It
  prints decimal settings empty (`PlayerDamageMultiplier=` even untouched), so the multipliers were checked in the file
  only. The Players card's `kickplayer name …` and `banplayer name …` were not tried with players on.
- Ctrl+C, sent by the server's host to the console the game opened (agents of 1.0.12), ends it with code 0 in 87 to
  93 s, after writing its database (its `-wal` and `-shm` files are gone afterwards): the stop's timeout is 180 s.

## Linux

Template 1.3.0 runs Funcom's native Linux server, which app 443030 ships beside the Windows one
(`ConanSandbox/Binaries/Linux/ConanSandboxServer-Linux-Shipping`, as other panels run it). It reads its settings from
`ConanSandbox/Saved/Config/LinuxServer`, so the template writes the same files there on Linux. Checked on 2026-11-30 on
Ubuntu 24.04 (WSL) with the same arguments, as an unprivileged user: ready on the Steam query in 23 s with the name
from `LinuxServer/Engine.ini`, listening on UDP 7777, 7778 (the server list ping) and 27015 and on TCP 25575 for RCON,
which answered `listplayers`; Ctrl+C ended it in 32 s after shutting the engine down and writing `game_0.db`, with code
130 (a stop the panel asked for, whatever the code).

Templates up to 1.2.0 ran the Windows server with Wine and kept its settings in `WindowsServer`. Moving such a server
to 1.3.0 installs again: SteamCMD, now without the Windows platform, adds the Linux files (checked: an install made
with the Windows depots got `ConanSandboxServer-Linux-Shipping` from a plain `app_update`), and the install copies each
`WindowsServer` file to `LinuxServer` where that one is missing, so settings made by hand stay. On Windows those
copies are unused. The world (`game_*.db`) is the same file on both.

Template 1.2.0 declared the server list ping (UDP, the game port + 1), which the game always used. A server moves to
it only when its node has that allocation free (`ip:game port + 1`): when it does not, the move is refused and said
why, and the server stays on its version until the allocation is added to the node or its game port changed.

## Workshop mods (1.1.0)

**Workshop mods** (app 440900) are a setting, in their load order. The server does not download them itself: before every start Pulsar downloads them and their updates with SteamCMD, anonymously, into the server's `steamapps/workshop/content/440900`, and writes the full path of each mod's `.pak` into `ConanSandbox/Mods/modlist.txt`, in that order. Lines added there by hand stay after them; a mod taken out of the setting goes. Players subscribe to the same mods.

Only mods made for Conan Exiles Enhanced load: the server's current build skips older ones (Pippi, 880454836, was downloaded and not mounted). If Steam cannot be reached the server starts with the mods it has; a mod it does not have yet, or one that does not exist, stops the start and the console says why.

Checked on 2026-11-30 on Windows with the server's current build: SteamCMD's `workshop_download_item` downloaded Better Thralls (3720904511) and Fashionist (3720921242) anonymously; with their full paths in `modlist.txt` the log showed `Mounting mod 'Better Thralls v3.6.2 (Enhanced)'` and `Mounting mod 'Fashionist v5.1.4 (Enhanced)'`, in that order. A missing item printed `ERROR! Download item 1 failed (File Not Found)` and SteamCMD still exited with 0, which Pulsar counts as a failure.
