# TSW:MP

English · [Русский](README_RU.md)

**An unofficial multiplayer server core and mod for Train Sim World 7.** Rooms, permissions, your own modules in C#. Early version.

Everyone drives their own train in their own copy of the game. For the other players, an empty copy of that train, moved by the mod, repeats what it does. The server passes on trains, cab controls, switches and chat.

> This project is not affiliated with or endorsed by Dovetail Games. You need your own copy of Train Sim World 7 to play.

## Written in C#

The server, the module API and the bridge next to the game are in [core](core/README.md), for .NET 8. The part inside the game is Lua, in [mod](mod). The bridge of the hosting player runs the server inside itself, and there is also a [dedicated server](core/README.md#dedicated-server).

The first version had the server and the bridge in Python, and the C# code has replaced them. **The C# version has been tried in the game on one PC only, not yet on two.** From this repository it loaded Rhein-Ruhr Osten, opened the chat window, read signals and switches, moved switches to the positions the server keeps, added and removed trains with `train.cmd`, and mirrored a 1.9 km drive at up to 139 km/h, replayed by a bot in place of a second player: the copy was never more than 4.9 m from the bot's train (5.2–5.4 m with the Python version on the same drive), and 1 cm from it after the stop. Cab controls, doors and other players shown as people have not been tried with C#.

## What has been tested

The tests below took place on the Rhein-Ruhr Osten route on 28–30 December 2026, with the Python version of the server and the bridge.

**On two PCs**

- A friend's train is mirrored at speeds up to 133 km/h. In that run the copy was never more than 2.08 m away from the real train. The second PC also drove its own BR 146, up to 25 km/h.
- BR 146 cab: doors, headlights, cab light, blinds, wipers. Any player near the train can change them.
- Four-car BR 422: a run between two stations, passenger doors, exterior lights, destination boards, cab light. Only the driver's actions are passed on.
- Riding as a passenger in the copy of a friend's train. Some rocking can still be felt.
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

- By default the server does not control signals or reserve routes, it only compares what the games show. Setting signals from the server is experimental and needs route data that is not in the repository.
- Weather and time are not shared between players.
- Driving two trains on the same track has not been tested.
- Once, a player's character started walking on its own and the controls stopped responding. The cause has not been found.

## Security

Play only on a local network or over a VPN, with people you trust. **Do not open UDP port 27777 to the internet.** `play.cmd` lets only players who have joined the room change trains and switches, but the lists can be read without joining and nothing is encrypted.

## What you can run from source

You don't need the game for this, only the .NET 8 SDK.

```powershell
cd core
powershell -ExecutionPolicy RemoteSigned -File check.ps1
```

The script builds the solution, runs the tests and a sample with two made-up players. A server on your own PC, stop it with Ctrl+C:

```powershell
dotnet run --project src\TswMp.Server -- --host 127.0.0.1 --port 27777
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

Build it as a DLL, put it into a folder and start the server with `--modules` and that folder. A bigger example with `/speed` and `/limit` commands: [SpeedWatch](core/samples/SpeedWatch/SpeedWatchModule.cs). Events, permissions and limits are described in the [core documentation](core/README.md).

## What you need to play

**There is no ready-made build for players yet.** The mod will not start from the sources alone: UE4SS and the compiled `tswkin4.dll` and `TSWChat.exe` are not in the repository. [Building](docs/building.md) explains how to get them and make a package.

Each PC needs:

- Windows and Train Sim World 7 from Steam, build `27382530`. The mod will not install on any other build.
- The Rhein-Ruhr Osten add-on. The Training Centre works without it.
- The .NET 8 Runtime, 64-bit. To run from the sources, the .NET 8 SDK.
- A shared local network or a VPN.
- The same version of the mod for every player.

While it runs, the mod places `dwmapi.dll` and a `ue4ss` folder next to the game. If another UE4SS mod is already there, the installation stops and replaces nothing.

Starting together, trains, chat and the bot are described in the [player guide](docs/playing.md).

## Where things are

| Folder | Contents |
|---|---|
| [mod](mod) | The mod: the part inside the game, the launcher, the train files, tests |
| [core](core/README.md) | Server, module API, the bridge next to the game, samples |
| [tools](tools) | Package for players, bot |
| [docs](docs/README.md) | Playing, how it works, protocol, building, test results |

`play.cmd` starts the game with the mod, `train.cmd` adds and removes trains.

## License

TSW:MP is open source under the [MIT](LICENSE) license. You can use, change and share it, including in paid projects, as long as you keep the license text and the copyright line. There is no warranty.

The mod uses [UE4SS](https://github.com/UE4SS-RE/RE-UE4SS) and [Lua](https://www.lua.org/), both under the MIT license. Train Sim World belongs to Dovetail Games.
