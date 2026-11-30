# Unturned

Checked on 2026-10-24 on Windows 11 Pro (build 26200), with the server of build 25613089 (app 1110390, about 1.9 GB),
through a development panel and agent:

- SteamCMD installs it anonymously. `Unturned.exe -batchmode -nographics +InternetServer/pulsar` runs the server
  whose folder is `Servers/pulsar`: its settings (`Server/Commands.dat`, `Config.txt`) and its world (`Level`).
- `Commands.dat` takes one `Command value` per line; Pulsar changes only the commands it sets and the game says so
  for each (`Successfully set gamemode to hard!`, `Successfully enabled PvE.`). `PvE` takes no value: Pulsar writes
  `PvE on` for PvE and removes the line for PvP.
- Ready on `Loading level: 100%` in 16 to 21 s. A2S on the game port answers with the name, the map, the slots and
  whether a password is needed (also on loopback). The server also prints a Server Code that friends can join with.
- Without a game server login token it says it is neither listed on the internet nor joinable over it.
- `Shutdown` from its console saves the world and exits with code 0 in about 2 s.

## Options added in 1.0.8

Day length (`Cycle`), chat delay (`Chatrate`), ping timeout (`Timeout`), decay time (`Decay`) and starting items (`Loadout`), in `Commands.dat`. The gameplay file (`Config.txt`) is not covered: Pulsar has no format for it.

They come from AMP's template and the game's server documentation; none was tried on a real server.

## Players (1.0.11)

The Players card kicks (`Kick`) and makes or unmakes admins (`Admin`, `Unadmin`) by name; names may have spaces, since Unturned's arguments end at `/`. Its ban's default length differs between sources, so the template has none yet. From the game's and hosting providers' documentation; not run on a server yet.

## Linux

The template runs on Linux nodes too: the agent starts `Unturned_Headless.x86_64` with `linux64` as its library path.
There the game reads commands only from a terminal (with pipes it takes none), so its Linux runtime's console is
`pty`: the agent gives it a pseudo terminal of its own. Checked for real on a Linux node (Ubuntu 24.04): installed,
started, `Players` from the console page answered (also after the agent restarted with the game running), stopped
with `Shutdown` and deleted.

## Workshop (1.5.0)

**Workshop items** lists Steam Workshop maps and mods (app 304930), written as numbers in `File_IDs` of `Servers/pulsar/WorkshopDownloadConfig.json`, the file the server reads to download them at its start and to watch them for updates (`Should_Monitor_Updates`). The game's other settings in that file stay, items added there by hand stay, and an item taken out in the panel is taken out of the file. A map from the Workshop is then chosen by its name in **Map**. Checked on 2026-11-30 on Windows: with two items listed the server logged `2 workshop item(s) requested`, downloaded and installed both into `Servers/pulsar/Workshop/Steam/content/304930`, ready in 24 s; a new file holding only `File_IDs` was completed by the game.
