# Working Salvagers and Miners

A Barotrauma mod that gives NPC salvager and mining subs real work to do. They travel to a wreck or a cave, send out divers with armed guards, bring back loot or ore, and move on.

- Works with and without the Home & Harbor DLC
- Only takes extra items and ore that the mod adds, never what the game puts there
- Made for Barotrauma v1.15.41.0

## Report a bug

Please attach the log file, `WorkingSalvagersAndMiners_log.txt`. It's next to your saves, which is here on Windows:

`%LOCALAPPDATA%\Daedalic Entertainment GmbH\Barotrauma`

It has what the crews did, the level they were in and the list of mods you use. If you host a multiplayer game, there's also one that ends in `_server_log.txt`. To follow along in the console (F3), use the command `salvagerslog`.

## Build it

You need the .NET 8 SDK and the game. `./build.sh` builds the mod and puts it in the game's LocalMods folder. `./build.sh 2.2.14` changes the version first. If the game isn't in the default Steam folder, set `GAME_DIR`.

Or build the DLLs by hand:

```
cd Source
dotnet build -c Release -p:GameDir="<Barotrauma folder>"
dotnet build -c Release -p:GameDir="<Barotrauma folder>" -p:Server=true
```

The second one is the build for multiplayer servers. `PluginInfo.xml` lists the file names that the game expects for both DLLs.

## About the history

The first commits were put together afterwards, from source snapshots that were kept during development. The author dates are when each version was built. The commit dates show when it was added here. Versions without a surviving snapshot are left out, and so are the XML files of older versions.

Each of these commits builds into exactly the same DLL that was tested at the time. The commit messages have its SHA-256, so you can check. Add `-p:IncludeSourceRevisionInInformationalVersion=false` when you build, because otherwise .NET puts the commit ID in the DLL.

## Credits

Idea, direction and testing by CreLox. Code written with Claude.
