# TSW:MP core

The server, the API for your own modules and the bridge next to the game, for .NET 8. No NuGet packages are needed.

```powershell
powershell -ExecutionPolicy RemoteSigned -File check.ps1
```

This builds the solution, runs the tests and the sample. It needs the .NET 8 SDK. Some tests of the Osten route need data taken out of the game, in `mod/data`; it is not in the repository, so they are skipped, and `-RequireOsten` makes that an error. In an IDE open [TswMp.sln](TswMp.sln).

| Project | What is in it |
|---|---|
| [TswMp.Api](src/TswMp.Api/Modules.cs) | What module authors use: contracts, world state, events, requests, the BR 146 and BR 422 |
| [TswMp.Core](src/TswMp.Core/ServerRoom.cs) | Rooms, permissions, input checks, event dispatch |
| [TswMp.Protocol](src/TswMp.Protocol/PacketCodec.cs) | [UDP version 2](../docs/protocol.md), switches, stations, signals |
| [TswMp.Server](src/TswMp.Server/UdpServerHost.cs) | Rooms over UDP, saved trains and switches, modules from a folder |
| [TswMp.Client](src/TswMp.Client/BridgeSession.cs) | The bridge next to the game. With `--serve` it runs the server inside |
| [SpeedWatch](samples/SpeedWatch/SpeedWatchModule.cs) | A sample module with `/speed` and `/limit 100` |
| [OfflineHost](samples/OfflineHost/Program.cs) | A run with two made-up players, without a network |
| [TswMp.Tests](tests/TswMp.Tests/Program.cs) | Tests |

## Dedicated server

```powershell
dotnet run --project src\TswMp.Server -- --host 127.0.0.1 --port 27777
```

Without `--host` it listens on every adapter. UDP version 2 is not encrypted: use a local network or a VPN and do not open the port to the internet.

| Option | What it does |
|---|---|
| `--config server.json` | Settings from a file, see [server.example.json](server.example.json) |
| `--password` | A password for the room |
| `--strict-auth` | Only players who have joined may change trains and switches |
| `--trains path` | Keep the room's trains in this file between restarts |
| `--modules folder` | Load modules from the DLLs in this folder |
| `--storage folder` | Where modules keep their data |
| `--http-port 8080` | A read-only status page in JSON at `http://127.0.0.1:8080/api/rooms` |
| `--server-signals` | Experimental: the server sets the signals on Osten. Needs `--stations` with data from `mod/data` |

The players' bridges connect with `--server` and the address of the server.

## Your first module

Make a class library for `net8.0` that references `TswMp.Api`, like [SpeedWatch.csproj](samples/SpeedWatch/SpeedWatch.csproj).

```csharp
using TswMp.Api;

public sealed class Welcome : IServerModule
{
    public string Name => "Welcome";

    public void Configure(IModuleBuilder builder)
    {
        builder.On<PlayerJoined>((s, e) =>
            s.SendMessage(e.Player.Id, $"Hello, {e.Player.Name}! The route is {s.Room.Route}."));

        builder.Command("online", (s, cmd) =>
            s.SendMessage(cmd.Sender.Id, $"Players online: {s.Players.Count} of {s.Room.MaxPlayers}."));
    }
}
```

Build it, put the DLL into a folder and start the server with `--modules` and that folder. The server makes a new instance for every room. Players type the commands in the chat with a slash.

## Rules for modules

- A module's fields can hold counters or rules of its room. To keep something between runs, use the module storage.
- `Configure` registers commands without the slash and handlers for [events](src/TswMp.Api/Events.cs). If a command name is taken, the whole module is refused.
- Permissions come from the server's settings. Settings that give a permission by name are only as safe as the players: anybody can join under any name.
- Handlers run one after another and must finish inside the call. No background work and no `async void`. To do something later, compare `ServerTick.Number`.
- If a handler throws, its messages and requests are dropped, the host gets a `ModuleFault`, and the other handlers go on.
- Modules run inside the server's process. There is no sandbox, so only use code you trust.

## What a module can read

| Area | Notes |
|---|---|
| Players | A player's pose and the right to drive are separate things |
| Trains | One driver per train and one train per driver |
| Movement | `TrainMoved` comes for every accepted frame, metres and signed m/s. Readings are cleared after 650 ms without data |
| Cab | BR 146 and BR 422. For the BR 146 up to 42 fields from the driver, 30 of them shared. Values are 0…1, or `null` if missing |
| Switches | Positions with revisions. A change puts the room back on `Hold` |
| Signals | Observations per player, gone after three seconds. No data means unknown |

Field names are in [Br146.cs](src/TswMp.Api/Br146.cs) and [Br422.cs](src/TswMp.Api/Br422.cs). Inside a `CabUpdated` handler, `e.State.Read(Br146Control.CabDoor_FL)` returns a value or `null`.

## Asking the world to change

A module asks with `s.Request(...)`, for example `new SetSwitch(id, 1, revision)`, see [Requests.cs](src/TswMp.Api/Requests.cs). The server carries out `SpawnTrain`, `RemoveTrain`, `SetSwitch`, `SetCabControl` for the BR 146, `KickPlayer` and `SetSignal`, which it sends to the games (experimental). `SetEnvironment` only changes the room's record of time and weather, nothing in the games, and `SetRouteReservation` is a trial check of a route with `--authority-shadow`. The others are answered as not wired to the game yet.

## Embedding the core

`TswMp.Core` works without the network: create one `ServerRoom` per room and call it from one thread. The defaults are 8 players, 64 trains and 20 ticks a second. There is no timer inside: call `Advance()` yourself and take the output after each step, as [OfflineHost](samples/OfflineHost/Program.cs) does. A request then waits until the host reads it with `DrainOutput()` and answers with `CompleteRequest(id, accepted, reason)`; after five seconds without an answer it fails.

| Task | Methods |
|---|---|
| Life cycle | `AddModule`, `Start`, `Advance`, `DrainOutput`, `Stop` |
| Players and chat | `Join`, `Leave`, `ReportPerson`, `ReceiveChat`, `Execute` |
| Trains and drivers | `RegisterTrain`, `UnregisterTrain`, `ClaimDriver`, `ReleaseDriver` |
| Readings | `ReportMotion`, `ReportDriverCab`, `ObserveSharedCab` |
| Track | `ObserveSwitch`, `SetGate`, `ObserveSignal`, `CompleteRequest` |
