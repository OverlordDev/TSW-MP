# TSW:MP

English · [Русский](README_RU.md)

**An unofficial multiplayer server core and mod for Train Sim World 7.** Rooms, permissions, your own modules in C#. Early version.

Everyone drives their own train in their own copy of the game. For the other players, an empty copy of that train, moved by the mod, repeats what it does. The server passes on trains, cab controls, switches and chat.

> This project is not affiliated with or endorsed by Dovetail Games. You need your own copy of Train Sim World 7 to play.

## Two server parts

| Folder | What it is | Status |
|---|---|---|
| [server](server/README.md) | Python server, UDP | The game runs on this one today |
| [core](core/README.md) | C# core with a module API: rooms, permissions, commands, events | Works in memory only. Not connected to the network or the game yet |

The goal is to let people build their own servers and rules as C# modules without touching the mod itself. For now modules only run in the offline sample.

## What has been tested

The tests below took place on the Rhein-Ruhr Osten route on 28–29 December 2026.

**On two PCs**

- A friend's train is mirrored at speeds up to 133 km/h. In that run the copy was never more than 2.08 m away from the real train. The second PC also drove its own BR 146, up to 25 km/h.
- BR 146 cab: doors, headlights, cab light, blinds, wipers. Any player near the train can change them.
- Four-car BR 422: a run between two stations, passenger doors, exterior lights, destination boards, cab light. Only the driver's actions are passed on. The code for this train's doors, lights and boards is still in progress and is not in the repository yet.
- Switch positions compared before departure, and room chat.
- Other players are visible as people, with their nickname above their head.

**On two PCs, with a caveat**

- Joining a train that was already moving worked in the only attempt so far, at 18 km/h.
- If the game on the second PC freezes for a moment, the copy falls behind and takes a few seconds to catch up. This happened twice, by up to 5.94 m. We don't know yet why the game froze.

**On one PC only, with bots**

- Four BR 146 at the same time, up to 10 km/h.
- A BR 185.5 freight train with ten wagons.

**Not tested**

- More than two live players. The server accepts up to eight connections, including bots and observers.
- Routes other than Osten and the Training Centre.

Distances and gaps for each run are in the [test results](docs/results.md).

## What is missing

- The server does not control signals or reserve routes. It only compares what the two games show.
- Weather and time are not shared between players.
- Sitting in a friend's train, or driving two trains on the same track, has not been tested.
- Once, a player's character started walking on its own and the controls stopped responding. The cause has not been found.

## Security

Play only on a local network or over a VPN, with people you trust. **Do not open UDP port 27777 to the internet.** The room password does not protect messages about trains and switches.

## What you can run from source

You don't need the game for this.

**Python server, Python 3.10 or newer.** Runs on your own PC, stop it with Ctrl+C:

```powershell
cd server
python -m tswmp.server --host 127.0.0.1 --port 27777 -v
```

Server tests, from the same folder:

```powershell
pip install pytest pytest-asyncio
python -m pytest -q
```

**C# core.** Needs the .NET 8 SDK. The script builds the solution, runs the tests and a sample with two made-up players:

```powershell
cd core
powershell -ExecutionPolicy RemoteSigned -File check.ps1
```

## Your own module

```csharp
using TswMp.Api;

public sealed class Welcome : IServerModule
{
    public string Name => "Welcome";

    public void Configure(IModuleBuilder builder)
    {
        builder.On<PlayerJoined>((s, e) =>
            s.SendMessage(e.Player.Id, $"Hello, {e.Player.Name}!"));

        builder.Command("online", (s, cmd) =>
            s.SendMessage(cmd.Sender.Id, $"Players online: {s.Players.Count}."));
    }
}
```

A bigger example with `/speed` and `/limit` commands: [SpeedWatch](core/samples/SpeedWatch/SpeedWatchModule.cs). Events, permissions and limits are described in the [core documentation](core/README.md). The API has cab fields for the BR 146 only so far.

## What you need to play

**There is no ready-made build for players yet.** The mod will not start from the sources alone: UE4SS and the compiled `tswkin4.dll` and `TSWChat.exe` are not in the repository. [Building](docs/building.md) explains how to get them and make a package.

Each PC needs:

- Windows and Train Sim World 7 from Steam, build `27382530`. The mod will not install on any other build.
- The Rhein-Ruhr Osten add-on. The Training Centre works without it.
- Python 3.10 or newer.
- A shared local network or a VPN.
- The same version of the mod for every player.

While it runs, the mod places `dwmapi.dll` and a `ue4ss` folder next to the game. If another UE4SS mod is already there, the installation stops and replaces nothing.

Starting together, trains, chat and the bot are described in the [player guide](docs/playing.md).

## Where things are

| Folder | Contents |
|---|---|
| [mod](mod) | The mod: the part inside the game, the bridge to the server, the launcher, tests |
| [server](server/README.md) | Python server |
| [core](core/README.md) | C# core, module API, samples |
| [tools](tools) | Package for players, bot |
| [docs](docs/README.md) | Playing, how it works, protocol, building, test results |

`play.cmd` starts the game with the mod, `train.cmd` adds and removes trains.

## License

TSW:MP is open source under the [MIT](LICENSE) license. You can use, change and share it, including in paid projects, as long as you keep the license text and the copyright line. There is no warranty.

The mod uses [UE4SS](https://github.com/UE4SS-RE/RE-UE4SS) and [Lua](https://www.lua.org/), both under the MIT license. Train Sim World belongs to Dovetail Games.
