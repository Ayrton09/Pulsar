<div align="center">

# Pulsar

**A self-hosted web panel for game servers, on Windows and Linux.**

[![CI](https://github.com/Ayrton09/Pulsar/actions/workflows/ci.yml/badge.svg)](https://github.com/Ayrton09/Pulsar/actions/workflows/ci.yml)
[![Latest release](https://img.shields.io/github/v/release/Ayrton09/Pulsar?label=release)](https://github.com/Ayrton09/Pulsar/releases/latest)
[![License: AGPL-3.0](https://img.shields.io/badge/license-AGPL--3.0-blue)](LICENSE)
![Windows 11 | Server 2022/2025 | Linux](https://img.shields.io/badge/platform-Windows%2011%20%7C%20Server%202022%2F2025%20%7C%20Linux-0078D4)

[Install](#install) · [Features](#features) · [Games](#supported-games) · [How it works](#how-it-works) · [Docs](#documentation) · [Contributing](#contributing)

</div>

Pulsar runs your game servers on your own Windows and Linux machines and manages all of them from one web panel. It
installs and updates them with SteamCMD, shows their consoles live, edits their files, backs them up, runs scheduled
tasks and gives every friend or staff member exactly the access they need, on one server or on all of them.

## Install

In PowerShell **run as administrator**:

```powershell
irm https://github.com/Ayrton09/Pulsar/releases/latest/download/install.ps1 | iex
```

It checks the newest release against the project's signing key and opens its setup wizard, which installs what the PC
lacks (.NET 10, PostgreSQL 18) and then the panel, this PC as a node, or both. Then open the panel in a browser and
sign in with the administrator account the wizard created.

Other ways: download `PulsarSetup-<version>.exe` from [Releases](https://github.com/Ayrton09/Pulsar/releases), or
automate it with the release ZIP's `Install-Pulsar.ps1` ([step by step](docs/guides/install.md)). Once installed,
updates come from the panel with one click (Administration → Updates), signed and checked, with an automatic rollback
if the new version does not come up.

**Requirements on Windows:** Windows 11 or Windows Server 2022/2025, 64-bit, with Windows updates installed (Windows
10 22H2 on a best-effort basis). The panel needs about 1 GB of RAM; each node needs the disk and memory of its games.

**On Linux:** the panel and the nodes also run on Linux, x86_64 with systemd: Debian 12 or later, Ubuntu 24.04 or
later. For the panel, as root, checked against the same signing key:

```bash
curl -fsSL https://github.com/Ayrton09/Pulsar/releases/latest/download/install.sh | sudo bash
```

It installs PostgreSQL from the distribution when there is none and runs the panel as a hardened systemd service
([Linux](docs/guides/install.md#linux)); a panel moves between Windows and Linux with its backup.

A Linux node is added from the panel (**Nodes → Add node**, **Install on Linux**), which gives the command to run on
it, as root: it installs the agent as a systemd service and enrolls the machine
([Linux nodes](docs/guides/install.md#linux-nodes)). A panel on either system manages nodes on both, and offers each
game only on the nodes where it runs.

## Features

**Servers**
- Create, install, start, stop, restart and update servers from the browser; SteamCMD does the downloads (with a Steam
  account and Steam Guard for games that need one).
- Live console with commands and history, search and filters; RCON where the game has it.
- CPU, memory, uptime and players live, a usage history, and CPU and memory limits per server.
- Kick, ban, whitelist and make admins from the server's player list (or by name), with the game's own commands.
- Restart after a crash, start with the machine, and server templates you can tweak or write yourself.

**Files and data**
- File manager in the browser with a code editor, uploads and downloads, zip and unzip, and SFTP access (passwords or
  SSH keys) for your favourite client.
- Backups on the node or on S3-compatible storage, on demand or on a schedule, that ask the game to save first;
  restores in place or clean.
- MySQL/MariaDB databases for game plugins, created per server.

**Mods and automation**
- One-click mod frameworks: Metamod:Source and CounterStrikeSharp for CS2, Oxide (uMod) and Carbon for Rust, EXILED
  for SCP: Secret Laboratory; Steam Workshop items where the game uses them.
- Scheduled tasks: start, stop, restart, back up, update or send a console command, in your time zone; or several steps in
  a row (warn the players, wait, restart), only when nobody plays or when a game update is out.
- Game updates checked every 15 minutes with Steam (or Mojang, or GitHub): shown, notified, or installed by themselves, warning
  the players first and, if you want, only when nobody plays.
- Each server can follow another Steam branch of its game, as Steam lists them: an older version or a test build. Changing
  it backs the server up first.
- Notifications to Discord, Slack, Telegram, Matrix, ntfy, Gotify, a signed webhook or email when a server crashes or fails to start, a backup or a scheduled task fails, or a
  node goes offline or runs low on disk.
- A REST API (OpenAPI) with API keys limited to the permissions you choose.

**Security**
- Every game server runs as its own account, with access to its own folder only: on Windows a local account in a Job
  Object; on Linux a system user, in a systemd service and a cgroup of its own.
- Roles for the whole panel, for one node or for one server; two-factor authentication (TOTP) with recovery codes,
  enforceable per role; an audit log of every change.
- Nodes connect out to the panel with their own keys (optionally TLS client certificates): no port to open on them.
- HTTPS from the first start, with a certificate for your PC's names and addresses, or a free Let's Encrypt
  certificate for your public IP.

The panel and its notifications speak **English, Spanish, Brazilian Portuguese, French, Italian, German, Japanese,
Korean and Simplified Chinese**: each user picks theirs in My account (until then, the browser's).

## Supported games

| Game | Installed with | Console | Extras | Linux node |
|---|---|---|---|---|
| Counter-Strike 2 | SteamCMD | log + RCON | Metamod:Source, CounterStrikeSharp | yes |
| Counter-Strike: Source | SteamCMD | log + RCON | | yes |
| Counter-Strike 1.6 | SteamCMD | log + RCON | | yes |
| Team Fortress 2 | SteamCMD | log + RCON | | yes |
| Left 4 Dead 2 | SteamCMD | log + RCON | | yes |
| Half-Life 2: Deathmatch | SteamCMD | log + RCON | | yes |
| Half-Life Deathmatch | SteamCMD | log + RCON | | yes |
| Pirates, Vikings, and Knights II | SteamCMD | log + RCON | | yes |
| Rust | SteamCMD | log + RCON | Oxide (uMod), Carbon, uMod plugins | yes |
| ARK: Survival Ascended | SteamCMD | log + RCON | CurseForge mods by name | with Wine |
| ARK: Survival Evolved | SteamCMD | log + RCON | Steam Workshop mods by name (Windows nodes) | yes |
| Palworld | SteamCMD | console + RCON | | yes |
| 7 Days to Die | SteamCMD | console + telnet | | yes |
| Project Zomboid | SteamCMD | console | Steam Workshop mods | yes |
| Valheim | SteamCMD | console | BepInEx, Thunderstore mods | yes |
| V Rising | SteamCMD | console + RCON | | with Wine |
| Enshrouded | SteamCMD | console | | with Wine |
| Sons of the Forest | SteamCMD | console | | with Wine |
| Arma Reforger | SteamCMD | console | Workshop mods by name | yes |
| Unturned | SteamCMD | console | | yes |
| SCP: Secret Laboratory | SteamCMD | console | EXILED | yes |
| Conan Exiles | SteamCMD | console + RCON | | yes |
| Insurgency: Sandstorm | SteamCMD | console + RCON | | yes |
| Squad | SteamCMD | console + RCON | | yes |
| Killing Floor 2 | SteamCMD | log | | yes |
| Space Engineers | SteamCMD | log | | no |
| Don't Starve Together | SteamCMD | console | | yes |
| Icarus | SteamCMD | console | | with Wine |
| Soulmask | SteamCMD | console | | yes |
| Abiotic Factor | SteamCMD | console | | with Wine |
| Terraria | TShock's release from GitHub, with its .NET runtime | console | | yes |
| tModLoader | tModLoader's release from GitHub, with its .NET runtime | console | .tmod mods | yes |
| Necesse | SteamCMD | console | | yes |
| Vintage Story | the game's own site, with its .NET runtime | console | | yes |
| Factorio | the game's own site (Linux only: the game has no Windows server) | console | Space Age | only |
| Satisfactory | SteamCMD | the game's API | | yes |
| Mindustry | GitHub release, with its Java runtime | console | | yes |
| OpenTTD | the game's own site (Linux only for now) | console | | only |
| Barotrauma | SteamCMD | console | | yes |
| Core Keeper | SteamCMD | log | | with a virtual display |
| Avorion | SteamCMD | console + RCON | | yes |
| Eco | SteamCMD | console + RCON | | yes |
| Empyrion - Galactic Survival | SteamCMD | log + telnet | | no |
| Myth of Empires | SteamCMD | log + RCON | | no |
| Day of Defeat: Source | SteamCMD | log + RCON | | yes |
| Insurgency (2014) | SteamCMD | log + RCON | | yes |
| No More Room in Hell | SteamCMD | log + RCON | | yes |
| Black Mesa | SteamCMD | log + RCON | | yes |
| Mordhau | SteamCMD | log + RCON | | yes |
| Holdfast: Nations At War | SteamCMD | log | | yes |
| Minecraft: Java Edition | Mojang's server, the version you choose | console | Paper, Purpur, Folia, Fabric, Forge, NeoForge; Modrinth and CurseForge mods and modpacks; game rules | yes |
| Minecraft: Bedrock Edition | Mojang's server (signed by Microsoft), the version you choose or the preview | console | game rules | yes |

On a Linux node, "with Wine" games run their Windows server with Wine when the node has it (the agent's install
takes `--wine`); "with a virtual display" games get one from Xvfb, which the agent's install adds.

Each game is a declarative [manifest](games/): how to install, start, stop, back up and query it. Adding one needs no
change to Pulsar ([guide](docs/guides/manifests.md)).

Each game's important settings are in the panel, from the map and slots to friendly fire, rates and multipliers, without
editing its files. Pulsar changes only the lines of what you set there: the rest of a game's configuration, yours
included, stays as it is.

## How it works

```mermaid
flowchart LR
    browser["Browser"] -- HTTPS --> panel["Panel<br/>ASP.NET Core + React"]
    panel --- db[("PostgreSQL")]
    agent1["Agent (node 1)<br/>Windows service"] -- "outbound WebSocket" --> panel
    agent2["Agent (node 2)<br/>Linux systemd service"] -- "outbound WebSocket" --> panel
    agent1 --> games1["Game servers<br/>one Windows account each"]
    agent2 --> games2["Game servers<br/>one system user each"]
```

| Part | Technology |
|---|---|
| Panel | ASP.NET Core (.NET 10), SignalR, OpenAPI; a modular monolith; a Windows service or a systemd service on Linux |
| Database | PostgreSQL (the panel's data only) |
| Web app | React, TypeScript, Vite and Tailwind, served by the panel |
| Agent | .NET 10: a Windows service (Job Objects, ConPTY, per-server accounts) or a systemd service on Linux (per-server users, services and cgroups) |

The design and its decisions are in [docs/architecture](docs/architecture/README.md) and the [ADRs](docs/adr/README.md).

## Documentation

| Guide | What it covers |
|---|---|
| [Install](docs/guides/install.md) | Requirements, the wizard, unattended and offline installs, nodes, HTTPS, troubleshooting |
| [Update](docs/guides/update.md) | One-click updates from the panel and updating by hand |
| [Backup](docs/guides/backup.md) | Backing up and restoring the panel itself |
| [Databases](docs/guides/databases.md) | MySQL/MariaDB hosts for game plugins |
| [SFTP](docs/guides/sftp.md) | Reaching server files with an SFTP client |
| [Manifests](docs/guides/manifests.md) | Adding a game |
| [Releasing](docs/guides/releasing.md) | How releases are built and signed |

## Building from source

Building requires .NET SDK 10.0.405 or a later 10.0.4xx patch and Node.js 22+.

```bash
dotnet build
dotnet test
```

The web app lives in `src/Pulsar.Web` (`npm ci`, `npm run dev`). The integration tests need PostgreSQL and, for some,
MariaDB and S3: [CONTRIBUTING.md](CONTRIBUTING.md) has the whole development setup.

```
docs/      architecture, ADRs, spikes and user guides
games/     the game manifests (MIT)
schemas/   public JSON schemas (MIT)
scripts/   install, update, backup and release scripts
src/       panel, agent and web app
tests/     automated tests
```

## Contributing

Contributions are welcome: read [CONTRIBUTING.md](CONTRIBUTING.md) and the [Code of Conduct](CODE_OF_CONDUCT.md)
first. Please report security issues privately, as [SECURITY.md](SECURITY.md) explains, not in public issues.

## License

Pulsar is licensed under the [GNU Affero General Public License v3.0](LICENSE) (`AGPL-3.0-only`). The game manifests
in [`games/`](games/) and the schemas in [`schemas/`](schemas/) are under the MIT License.
