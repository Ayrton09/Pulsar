# Killing Floor 2

Checked on 2026-10-26 on Windows 11 Pro (build 26200), with the server of build 14007421 (app 232130, about 25 GB),
through a development panel and agent:

- SteamCMD installs it anonymously. Pulsar runs `Binaries/Win64/KFServer.exe` from that folder, with the travel URL
  (map, game mode, difficulty, length, slots), `-Port` and `-QueryPort`. It opens a window of its own and writes nothing
  to standard output: its log, `KFGame/Logs/Launch.log`, is the server's console (pipes with a log file, agents of 1.0.12).
- Its settings are `KFGame/Config/PCServer-KFGame.ini` and the other `PCServer-*` files, which it writes at its first
  start around the keys Pulsar set there: the name in `[Engine.GameReplicationInfo]`, the join and admin passwords in
  `[Engine.AccessControl]`, the message of the day, friendly fire and the votes in `[KFGame.KFGameInfo]`. Its web admin
  stays off (`KFWeb.ini`, `bEnabled=false`).
- Ready when the Steam query answers, about 12 s after the start; A2S answers with the name, the map, the slots and
  whether a password is needed. The very first start after the install ended by itself with code -1 after 12 s, before
  any map was loaded, and Pulsar started it again (a crash restart); a start with the settings files deleted afterwards
  ran at once.
- It reads no commands from its console. Ctrl+C, sent by the server's host to the console the game opened (agents of
  1.0.12), ends it with code 0 in about 2 s (`Exit: Exiting.`). It keeps no world.

## Linux

The template runs on Linux nodes too: the agent starts `Binaries/Win64/KFGameSteamServer.bin.x86_64` (the Linux
build keeps that folder's name) with `Binaries/Win64/lib64` as its library path, and the settings go to
`KFGame/Config/LinuxServer-KFGame.ini`, the file the Linux server reads. Its log is its own output there. Checked for
real on a Linux node (Ubuntu 24.04): installed, started (ready once the Steam query answered), the server's name and
message of the day written to `LinuxServer-KFGame.ini` by the next start, stopped with Ctrl+C and deleted.

## Workshop (1.3.0)

**Workshop items** lists Steam Workshop maps and mods (app 232090; collections do not work), each a `ServerSubscribedWorkshopItems=id` line in `[OnlineSubsystemSteamworks.KFWorkshopSteamworks]` of `KFGame/Config/PCServer-KFEngine.ini` (`LinuxServer-KFEngine.ini` on Linux). The template also puts `DownloadManagers=OnlineSubsystemSteamworks.SteamWorkshopDownload` first in `[IpDrv.TcpNetDriver]`, before the game's HTTP and channel download managers, so players download Workshop content from Steam. A Workshop map is started by its file name in **Custom map**; for the map vote it also needs a `KFMapSummary` section and a place in `GameMapCycles` of `PCServer-KFGame.ini`, which stay the admin's.

Checked on 2026-11-30 on Windows: after its first start wrote `PCServer-KFEngine.ini`, the panel's writer added both (the download manager above `IpDrv.HTTPDownload` and `Engine.ChannelDownload`, the section at the end); the server logged `Downloading item 1559879733.`, put `KF-Chroma_Key.kfm` in `KFGame/Cache/1559879733/0`, kept the lines, and started on `KF-Chroma_Key` when that was the map of its travel URL.
