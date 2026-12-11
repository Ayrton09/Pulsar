# tModLoader

Checked on 2026-12-11 with tModLoader's latest GitHub release, on Ubuntu 24.04 (WSL) as an unprivileged user, the
console in a pseudo terminal as Pulsar gives it:

- The release's `tModLoader.zip` carries Terraria's server code, so no Steam account and no copy of the game are needed
  (Steam's app 1281930 installs nothing anonymously). Its `tModLoader.runtimeconfig.json` asks for .NET 8, which the
  `dotnetRuntime` step installs in the server's `dotnet` folder (8.0.34); .NET 8 left Microsoft's support on 2026-11-10
  and the template follows the runtime tModLoader asks for.
- Pulsar runs `dotnet tModLoader.dll -server -nosteam -noupnp -config serverconfig.txt` with the port, slots, world
  and save folder (`-tmlsavedirectory save`). A missing world is made at the start (`-autocreate` with its size and
  `-worldname`); `serverconfig.txt`, which the release ships and an update keeps, takes the difficulty of a new world
  and the message of the day.
- Ready on `Server started` (22 s with a small new world). It listens on TCP only (7777 by default).
- Its console needs a terminal: with pipes it says "Console input not connected". In a pseudo terminal `say` reached
  the chat, `save` saved the world ending with `Saving modded world data` (the backup waits for it), and `exit` saved
  again (`Saving before exit...`) and exited in about 1 s with code 0, the world's files rewritten.
- Mods: `.tmod` files in `save/Mods`, listed by name in `save/Mods/enabled.json`; both are backed up with the worlds and
  the mods' settings (`save/ModConfigs`).
