# SE2BuildPlanner

Space Engineers 2 prototype plugin: Space Engineers 1's build planner. Queue the components that unfinished or projected blocks still need, then pull them from your conveyor network into your inventory with one click at a conveyor port.

## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space
Engineers 2 with the same access to your PC as any program you start, and it is not signed or
checked by anyone. Only run it if you trust where you got it from, and back up any
save you care about first.

**Playtests:** plugins should ideally not be used in Keen's playtests, because they can interfere
with the data Keen collects there. If you use them in a playtest anyway, that is at your own discretion.

## Download and install (no building needed)

**Needs greensutil:** this plugin requires `GreensUtil.dll` (greensutil, GreenDAS's shared helper plugin). GreensUtil is a **separate plugin and is not in this zip**: download it from **[GreensUtil releases](https://github.com/GreenDAS/GreensUtil/releases/latest)** and put `GreensUtil.dll` **first** in `-plugins:`, ahead of this plugin.

You only need the plugin zip below. The source code is separate: get it from the green **Code**
button if you want it (see [Build it yourself](#build-it-yourself)).

1. Download **[SE2BuildPlanner.zip](https://github.com/GreenDAS/SE2BuildPlanner/releases/latest/download/SE2BuildPlanner.zip)**. It holds only the plugin, no source code.
   (It's also on this repo's [Releases](https://github.com/GreenDAS/SE2BuildPlanner/releases) page, on the right.)
2. Unzip it anywhere. Keep `SE2BuildPlanner.dll` and `0Harmony.dll` together in the same folder;
   the plugin needs Harmony next to it.
   Download greensutil separately from [GreensUtil releases](https://github.com/GreenDAS/GreensUtil/releases/latest) (once, for all GreenDAS
   plugins) and unzip it next to these files, or into a `GreensUtil` folder beside this plugin's folder.
3. Double-click `launch.cmd`. It finds Space Engineers 2 through Steam and starts it with greensutil and the plugin.
   If it can't find Steam, run `.\find-game.ps1 -SteamDir "<folder containing steam.exe>"` once in PowerShell.
4. Load a world (use a COPY of a save while testing). Aim at an unfinished block or a projected (hologram) block with your hand welder and press Right Mouse. Then walk to a conveyor port or a cargo container on the same network and press Middle Mouse.

Prefer starting from Steam? In your Steam library, right-click Space Engineers 2, choose
**Properties**, and in **Launch Options** add the full paths to the DLLs, with **GreensUtil.dll first**:
`-plugins:"C:\full\path\to\GreensUtil.dll;C:\full\path\to\SE2BuildPlanner.dll"`

To run several plugins at once, list every DLL inside one `-plugins:"..."`, separated by semicolons.
The game loads plugins left to right, so greensutil has to come before every plugin that uses it.
If you already run another GreenDAS plugin, list GreensUtil.dll only once, at the start.

## What it does

- **Queue** (Right Mouse, holding a hand welder): aimed at an unfinished block, queues the components it is still missing (full cost minus what is already installed or in its welding pool). Aimed at a projected/hologram block, queues its full cost. Max 16 blocks (`QueueLimit` in planner.json). Like SE1, every click adds another entry, so right-click the same block (or hologram) 5 times to queue 5 of it. **Ctrl + Right Mouse** on a block (or hologram) removes the most recent queued entry of that block type ("Removed X").
- **Saved per world**: the queue is kept between sessions, one file per world in `%APPDATA%\SpaceEngineers2\BuildPlanner\queues\` (never inside your save). It is saved on every change and loaded when you enter that world. Delete the file to reset a world's queue.
- **Follows your welder's mode**: switch the hand welder between components and raw resources and the whole queue switches with it, straight away. In raw resources mode the queue, the panel and Withdraw use the ore the welder crafts parts from (Steel Plate, Steel Tube, Glass, Electronic Parts, Motor, Construction Component in vanilla); parts the welder can't craft stay as components. Blocks remember what they still need as components, so switching back and forth loses nothing.

- **Withdraw** (Middle Mouse at a conveyor port or any block with a conveyor-connected inventory): pulls the queued components from every inventory reachable over the conveyors into your inventory, until it is full. By default it only pulls what you don't already carry. Queue entries that are fully covered by what you now carry are removed.
- **Withdraw, keep queue** (Ctrl + Middle Mouse): pulls one full set of everything queued every time, ignoring what you already carry, and the queue stays - press it repeatedly to keep pulling more.
- **Send to assembler** (Shift + Middle Mouse at a port, like SE1): queues one set of everything in the planner into production in an assembler on that grid (the aimed one first, else any conveyor-connected one; another is tried if one's queue is full). **Shift + Ctrl + Middle Mouse** queues 10 sets. The planner queue is unchanged. Components no assembler there can make are listed.
- **Clear queue** (Numpad -). **Remove last queued block** (Numpad 0). **Show/hide the panel** (Numpad +).
- A small panel on the right lists the queued blocks and each component as carried/needed, plus short messages ("Queued X", "Queue full", "Pulled N items. Missing: ..."). It hides itself in the Esc menu, on loading screens and in the main menu.
- Depositing: SE2 already has its own "deposit non-essential items" action at conveyor ports, so the plugin doesn't add one.
- The game's own right/middle-mouse action is only blocked when the planner handled that press.

## Keys

- Right Mouse - queue the aimed block's missing components - `queue`
- Middle Mouse - withdraw queued components at a port - `withdraw`
- Ctrl + Right Mouse - remove one queued entry for the aimed block; Ctrl + Middle Mouse - withdraw but keep the queue - `modifier` (default `Keyboard::Control`)
- Shift + Middle Mouse - send the queue to an assembler (with Ctrl: 10 sets) - `produceModifier` (default `Keyboard::Shift`)
- Numpad - - clear the whole queue - `clearQueue`
- Numpad 0 - remove the most recently queued block - `removeLast`
- Numpad + - show/hide the planner panel - `toggleHud`

To rebind, create `keys.json` next to `SE2BuildPlanner.dll`, e.g. `{"withdraw": "Mouse::Middle", "modifier": "Keyboard::Alt"}`. Key names use the game's format (`Keyboard::X`, `Mouse::Right`, `Mouse::Middle`). If you rebind queue/withdraw away from the mouse, set `SwallowOnQueue` / `SwallowOnWithdraw` in planner.json to `[]` so no game action is blocked.

## Settings (planner.json, next to the DLL; written with defaults on first run)

- `QueueLimit` (16) - max queued blocks.
- `QueueTools` ("welder") - what you must hold to queue: "welder" (any hand welder, SE1 behaviour), "welderOrEmptyHands", or "any".
- `SubtractCarried` (true) - plain withdraw only pulls what you don't already carry (Ctrl + withdraw always pulls a full set).
- `AnyInventoryBlockIsPort` (true) - any block with a conveyor-connected inventory counts as an access point, not only conveyor ports.
- `SpreadProduction` (true) - Send to assembler splits each component evenly across every conveyor-connected production block on the grid that can make it (all assembler types, refineries...); a block with a full queue passes its share to the others. false = fill the first one that accepts.
- `ShowHud`, `HudRight`, `HudTop`, `HudFontSize`, `NotificationSeconds` - the panel.

## Turn it off

Start the game normally from Steam (without the `-plugins:` argument, and remove it from Launch Options if you added it). Nothing is saved into your world: the queue lives only in memory.

## Known limits

- Prototype: single player only (works on the in-process server). Not for multiplayer servers.
- The queue is not saved: it resets when you quit the game.
- Projected blocks are queued at full cost.
- Pulling ignores ownership/access settings on the containers (single player).
- If the aimed block has no inventory of its own (a plain conveyor block), another conveyor-connected inventory on the same grid is used as the network start; on a grid with separate conveyor networks that can be the wrong network.
- Built against Space Engineers 2 4.1.1.90 (Steam). A game update can break it.

## Logs

- Plugin: `%APPDATA%\SpaceEngineers2\BuildPlanner\`
- Game: `%APPDATA%\SpaceEngineers2\Temp\Logs\` (search for "Plugin NOT loaded" if nothing happens)

## Third-party

Uses [Harmony](https://github.com/pardeike/Harmony) (`0Harmony.dll`), MIT licence - see
`0Harmony-LICENSE.txt`.

## Build it yourself

You only need this if you want to change the code: the plugin zip above already has a built copy.

1. Install Space Engineers 2 from Steam. The build uses the game's DLLs from your own install;
   none are included in this repo.
2. Install the [.NET SDK](https://dotnet.microsoft.com/download), version 9 or newer
   (the game runs on .NET 9).
3. Get `GreensUtil.dll` from the [GreensUtil releases](https://github.com/GreenDAS/GreensUtil/releases/latest). The build looks for it at
   `..\Multiplayer\GreensUtil\bin\Deploy\GreensUtil.dll`; anywhere else, add
   `-p:GreensUtilDll=C:\full\path\to\GreensUtil.dll` to the build command. It is only referenced, never
   copied into the output.
4. Download this repo (green **Code** button, then **Download ZIP**, or `git clone`), open
   PowerShell in its folder and run:

   ```powershell
   dotnet build -c Release
   ```

   The first build finds the game through Steam by itself. `SE2BuildPlanner.dll` and `0Harmony.dll`
   appear in `bin\Release\`. Use them like the files in the plugin zip.

Handy scripts in the repo:

- `run-game.ps1` builds, deploys a copy to `bin\Deploy` and launches the game.
- `publish-release.ps1 -Version <x.y.z>` builds the plugin zip and publishes it as a GitHub release.
- `package.ps1` makes a shareable zip in `dist\`.

## Unofficial plugin and credits

This is an unofficial, fan-made plugin for Space Engineers 2. It is not made, endorsed or
supported by Keen Software House. Space Engineers 2 and its game code, assets and trademarks
belong to [Keen Software House](https://www.keenswh.com/).

The project was started from Keen's SE2 prototype plugin scaffold (the PrototypeEngineers
skill in [Se2PrototypeHubandSkill](https://github.com/KeenSoftwareHouse/Se2PrototypeHubandSkill)),
including the vendored `SE2Core\` folder (MIT licence, (c) Keen Software House s.r.o.; see
THIRD-PARTY-NOTICES.txt), and has been modified. This repository contains no
game files, game assets or decompiled game code: the game's DLLs are referenced from your own
Steam install at build time.

## Licence

The plugin's own code is MIT-licensed: see `LICENSE`. Keen's `SE2Core\` and template scripts keep their own MIT licence (`THIRD-PARTY-NOTICES.txt`).
