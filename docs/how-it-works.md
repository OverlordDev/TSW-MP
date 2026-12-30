# How it works

Every player runs their own copy of Train Sim World 7. Nobody's game controls anybody else's. The mod only shows, in each game, what the others are doing.

```
 PC 1, hosting                                     PC 2
┌───────────────┐                                ┌───────────────┐
│ game          │                                │ game          │
│  mod/lua      │                                │  mod/lua      │
│  tswkin4.dll  │                                │  tswkin4.dll  │
└──────┬────────┘                                └──────┬────────┘
       │ files in mod/run, local HTTP API               │
┌──────┴────────┐                                ┌──────┴────────┐
│ bridge        │<───────────── UDP ────────────>│ bridge        │
│ with a server │                                │               │
└───────────────┘                                └───────────────┘
```

A [dedicated server](../core/README.md#dedicated-server) can take the place of the one inside the host's bridge.

## The parts

**[mod/lua](../mod/lua)** runs inside the game through UE4SS. `loader.lua` is installed into the game folder and loads `tswmp.lua` from this folder, so the mod can be changed and reloaded without restarting the game. `tswmp.lua` moves the copies. The other files each handle one thing: `spawn.lua` places trains, `switches.lua` and `signals.lua` read and set the track, `cab.lua` mirrors the controls of a BR 146 and `passenger.lua` the doors and lights of a BR 422, `people.lua` shows the players, `autoenter.lua` and `directload.lua` start the route. `mp_guards.lua` switches off the pause and the failure for passing a signal at danger.

**[The bridge](../core/src/TswMp.Client)** is a C# program next to the game. It reads your train from the game's local HTTP API (`127.0.0.1:31270`), sends it to the server and tells the mod where the copies should be. The bridge and the mod talk through small files in `mod/run`.

**[The server](../core/src/TswMp.Server)** keeps the rooms, passes messages on and runs the [modules](../core/README.md). The hosting player's bridge runs it inside itself. See the [protocol](protocol.md).

**[mod/native](../mod/native)** holds `kin.cpp`, the source of `tswkin4.dll`, which sets the speed of an empty copy, and `ChatHud.cs`, the chat window.

**[mod/launcher](../mod/launcher)** installs the mod, starts the bridge and the game and removes the mod when the game closes. In the game folder it only touches its own files and checks their hashes first.

**[mod/bridge](../mod/bridge)** holds the Python tools that [read a train into a file](trains.md).

## How a train is mirrored

1. The driver's bridge sends the distance travelled, position and speed with the time of the measurement.
2. The server sends the states of the room to everybody else 20 times a second.
3. The other bridge works out where the train is right now and writes a target for the mod.
4. The mod sets the speed of the empty copy. The game itself moves the cars along the rails.

The position error is taken out gradually, by at most 1.5 m/s, and more gently while a passenger rides in the copy. That keeps the movement smooth, but after a freeze the copy needs a few seconds to catch up.

A copy is only moved while you are not at its controls and its own physics is off; riding in it as a passenger is fine. If a check fails, the mod lets go of it and says why in `mod/run/mod.log`.

## Trains, switches and signals

**Trains** belong to the room. The server remembers the model and the address on the track, and each game places its own copy there.

**Switches** are compared before departure. `READY 2/2` means both games read the same position for every switch. It does not give permission to pass a signal.

**Signals** are decided by each game on its own. The bridges compare them and report differences. With `--server-signals` the server sets them instead; this is experimental and needs route data that is not in the repository.
