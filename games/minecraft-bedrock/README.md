# Minecraft: Bedrock Edition

Checked on 2026-10-24 on Windows 11 Pro (build 26200), with Bedrock Dedicated Server 1.26.52.3, through a
development panel and agent:

- The `minecraftBedrock` step asks Mojang's download list for the latest Windows build
  (`bedrock-server-1.26.52.3.zip`, 86 MB), downloads it from www.minecraft.net and checks that `bedrock_server.exe`
  carries a valid Authenticode signature of Microsoft Corporation's before anything is installed. Unpacking its
  3,000 files took about 2 minutes; the console showed the download every 10 % and each stage.
- An update keeps `server.properties`, `allowlist.json`, `permissions.json` and `packetlimitconfig.json` (the worlds
  are not in the download), and the same version is not downloaded again (`.pulsar/bedrock-version.txt`).
- This release accepts players only over NetherNet: with `transport=raknet` it starts but says players cannot connect.
  NetherNet listens on one dual-stack TCP socket on the game port (`Accepting clients on [::]:19132`) for the
  handshake; the game traffic then goes over UDP. `server-udp-ports` takes one port shared by every player (Mojang's
  `server.properties` notes), so template 1.4.0 sets it to the game port's number and the game port declares TCP and
  UDP: Pulsar's firewall rules and the router rule for the game port cover both. Checked on 2026-11-30 with 1.26.66.1:
  the server starts with `server-udp-ports` equal to `server-port`; the UDP socket is only opened once a player joins.
- LAN visibility takes UDP port 7551 whatever the game port is, so it is off by default: turn it on for one server of
  the machine at most.
- Backups: `save hold` answers `Saving...` at once, but files are ready only once `save query` says `Data saved. Files
  are now ready to be copied.` (a query sent right after the hold answered `A previous save has not been completed.`,
  one 3 s later was ready). The hook cannot ask again, so template 1.4.0 waits 15 s after `save hold` before copying,
  then sends `save resume`.
- Ready on `Server started.` in about 4 s; `stop` saves and exits with code 0 in about 2 s. The console is a pseudo
  console (`pty`); commands typed in the panel run as in the game's own window.
- The server signs in to Microsoft's signaling service at start, so it needs the internet.
- There is no query: the classic RakNet ping is gone with NetherNet, so the panel shows no player count.

The EULA option records that whoever creates the server accepts Mojang's terms; Bedrock's server has no file for it.

## Players (1.0.11)

The Players card kicks (`kick "…"`), adds to and takes off the allowlist (`allowlist add|remove "…"`, which applies once `allow-list` is on in the server's settings) and makes operators (`op`/`deop`); gamertags may have spaces. It shows `allowlist.json`. Bedrock has no ban command, and keeps its operators in `permissions.json` by Xbox user id only, so that list is not shown. Bedrock answers no query listing its players, so the card acts by name. From the game's and hosting providers' documentation; not run on a server yet.

## Linux

The template runs on Linux nodes too, with Mojang's Linux build (`bedrock_server`, its folder as its library path, as
Mojang's guide says) on a terminal of its own. That build has no signature to check: only Mojang's hosts over HTTPS vouch
for it there. Checked for real on a Linux node (Ubuntu 24.04) with Bedrock 1.26.66.1: installed, started, answered
`list` from the console, stopped with `stop` and deleted.

## Game rules, preview and more settings (1.1.1, template 1.5.0)

- **Game rules**, set each time the server starts, once it is ready (console commands, doc 04 "Ready commands"):
  keep inventory, show coordinates, PvP, mobs changing blocks, fire spreading, the day and weather cycles, health
  regeneration, respawning at once, death messages, mob spawning, fall damage, TNT, command blocks, phantoms, days
  played, the share of players who must sleep and the respawn radius. Left empty, a rule is not touched. Checked on
  2026-11-30 with 1.26.66.1: each rule answered `Game rule ... has been updated`.
- **`preview`** as the version installs Mojang's latest preview build, for players on Minecraft Preview. Checked on a
  Linux node: 1.26.70.26, ready, its rules set.
- From `server.properties` (the keys Mojang's 1.26.66 server lists): blocking custom skins, players ignoring each
  other, clients generating far chunks, strict movement checks, the attack range and attack type checks, the network
  compression threshold and algorithm, and add-on errors in the console or a file.
- Backups also take every `.properties` and `.json` file of the server, `config` (per-player permissions) and the
  development behavior and resource packs.

## Backups wait for the save (template 1.6.0)

Bedrock answers `save hold` with only `Saving...`; it says its files are ready only in answer to `save query`:
`Data saved. Files are now ready to be copied.` followed by the files. Template 1.6.0 asks `save query` every 2 s
until that line shows (at most 120 s), then captures the world and sends `save resume` (agents announcing
`manifest.save_poll`). Before, the backup waited a fixed 15 s, which a large world could outlast. Checked on
2026-12-11 with the Linux server 1.26.70.3: `save hold`, then `save query` gave the line and the file list,
`save resume` answered `Changes to the world are resumed.`, and `stop` quit correctly.
