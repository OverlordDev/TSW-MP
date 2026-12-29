# How it works

Every player runs their own copy of Train Sim World 7. Nobody's game controls anybody else's. The mod only shows, in each game, what the others are doing.

```
 PC 1                                              PC 2
┌───────────────┐                                ┌───────────────┐
│ game          │                                │ game          │
│  mod/lua      │                                │  mod/lua      │
│  tswkin4.dll  │                                │  tswkin4.dll  │
└──────┬────────┘                                └──────┬────────┘
       │ files in mod/run, local HTTP API               │
┌──────┴────────┐        ┌──────────────┐        ┌──────┴────────┐
│ mod/bridge    │──UDP──>│   server     │<──UDP──│ mod/bridge    │
└───────────────┘        └──────────────┘        └───────────────┘
```

## The parts

**[mod/lua](../mod/lua)** runs inside the game through UE4SS. `loader.lua` is installed into the game folder and loads `tswmp.lua` from this folder, so the mod can be changed and reloaded without restarting the game. `tswmp.lua` moves the copies. The other files each handle one thing: `spawn.lua` places trains, `switches.lua` and `signals.lua` read and set the track, `cab.lua` mirrors the controls, `people.lua` shows the players, `autoenter.lua` walks through the menus.

**[mod/bridge](../mod/bridge)** is a Python program next to the game. It reads your train from the game's local HTTP API (`127.0.0.1:31270`), sends it to the server and tells the mod where the copies should be. The bridge and the mod talk through small files in `mod/run`.

**[mod/native](../mod/native)** holds `kin.cpp`, the source of `tswkin4.dll`, which sets the speed of an empty copy, and `ChatHud.cs`, the chat window.

**[mod/launcher](../mod/launcher)** installs the mod, starts the game and removes the mod when the game closes. It only touches its own files and checks their hashes first.

**[server](../server)** keeps the rooms and passes messages on. See the [protocol](protocol.md).

**[core](../core)** is the next server core, in C#, with an API for modules. It is not connected to the game yet.

## How a train is mirrored

1. The driver's bridge sends the distance travelled, position and speed with the time of the measurement.
2. The server sends the states of the room to everybody else 20 times a second.
3. The other bridge works out where the train is right now and writes a target for the mod.
4. The mod sets the speed of the empty copy. The game itself moves the cars along the rails.

The position error is taken out gradually, by at most 1.5 m/s. That keeps the movement smooth, but after a freeze the copy needs a few seconds to catch up.

A copy is only moved while it is empty and its own physics is off. If a check fails, the mod lets go of it and says why in `mod/run/mod.log`.

## Trains, switches and signals

**Trains** belong to the room. The server remembers the model and the address on the track, and each game places its own copy there.

**Switches** are compared before departure. `READY 2/2` means both games read the same position for every switch. It does not give permission to pass a signal.

**Signals** are decided by each game on its own. The bridges compare them and report differences, nothing more.
