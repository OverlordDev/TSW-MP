# TSW:MP core

The next server core, for .NET 8: rooms, permissions, commands and events, with an API for your own modules.

**Version 0.1.0 works in memory only.** It opens no ports and is not connected to the game. The game runs on the [Python server](../server/README.md) for now.

```powershell
powershell -ExecutionPolicy RemoteSigned -File check.ps1
```

This builds the solution, runs the tests and the sample. It needs the .NET 8 SDK and no packages. In an IDE open [TswMp.sln](TswMp.sln) and start `OfflineHost`.

| Project | What is in it |
|---|---|
| [TswMp.Api](src/TswMp.Api/Modules.cs) | What module authors use: contracts, world state, events, requests |
| [TswMp.Core](src/TswMp.Core/ServerRoom.cs) | The room, permissions, input checks, event dispatch |
| [SpeedWatch](samples/SpeedWatch/SpeedWatchModule.cs) | A sample module with `/speed` and `/limit 100` |
| [OfflineHost](samples/OfflineHost/Program.cs) | A run with two made-up players |
| [TswMp.Tests](tests/TswMp.Tests/Program.cs) | Tests |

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

Reference your library from the host and call `room.AddModule(new Welcome())` before `room.Start()`. To try it, call `room.Execute(driver, "/online")` after a player has joined and read `room.DrainOutput()`. Modules are chosen by the host when it is built. Loading any DLL from a folder is not supported.

## Rules for modules

- Make a new module instance for every room. Its fields can hold counters or rules of that room. Nothing is saved between runs.
- `Configure` registers commands without the slash and handlers for [events](src/TswMp.Api/Events.cs). If a command name is taken, the whole module is refused.
- Permissions are given by the host on joining: `room.Join(dispatcher, "Sasha", "dispatch.limit")`.
- Handlers run one after another and must finish inside the call. No background work and no `async void`. To do something later, compare `ServerTick.Number`.
- If a handler throws, its messages and requests are dropped, the host gets a `ModuleFault`, and the other handlers go on.
- Modules run inside the host's process. There is no sandbox, so only use code you trust.

## What a module can read

| Area | Notes |
|---|---|
| Players | A player's pose and the right to drive are separate things |
| Trains | One driver per train and one train per driver |
| Movement | `TrainMoved` comes for every accepted frame, metres and signed m/s. Readings are cleared after 650 ms without data |
| Cab | BR 146 only. Up to 42 fields from the driver, 30 of them shared. Values are 0…1, or `null` if missing |
| Switches | Positions with revisions. A change puts the room back on `Hold` |
| Signals | Observations per player, gone after three seconds. No data means unknown |

Field names are in [Br146.cs](src/TswMp.Api/Br146.cs). Inside a `CabUpdated` handler, `e.State.Read(Br146Control.CabDoor_FL)` returns a value or `null`.

## Asking the world to change

A module can ask with `s.Request(new SetSwitch(id, 1, revision))`. There are also `SpawnTrain`, `RemoveTrain`, `SetSignal`, `SetPassengerDoors` and `SetCabControl`, see [Requests.cs](src/TswMp.Api/Requests.cs).

**Nothing carries these out yet.** They wait in a local queue. The host reads them with `DrainOutput()` and answers with `CompleteRequest(id, accepted, reason)`. After five seconds without an answer the request fails. An accepted request does not change the state by itself: that happens when the host reports what it sees, for example with `ObserveSwitch`.

## For hosts

Create one `ServerRoom` per room and call it from one thread. The defaults are 8 players, 64 trains and 20 ticks a second. There is no timer inside: call `Advance()` yourself and take the output after each step.

| Task | Methods |
|---|---|
| Life cycle | `AddModule`, `Start`, `Advance`, `DrainOutput`, `Stop` |
| Players and chat | `Join`, `Leave`, `ReportPerson`, `ReceiveChat`, `Execute` |
| Trains and drivers | `RegisterTrain`, `UnregisterTrain`, `ClaimDriver`, `ReleaseDriver` |
| Readings | `ReportMotion`, `ReportDriverCab`, `ObserveSharedCab` |
| Track | `ObserveSwitch`, `SetGate`, `ObserveSignal`, `CompleteRequest` |

Not included yet: networking, sign-in, saving to disk, physics and route setting.
