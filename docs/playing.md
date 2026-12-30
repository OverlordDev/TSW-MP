# Playing

[На русском](playing_RU.md)

> There is no ready-made package yet. You can build one yourself, see [building](building.md).

## What each PC needs

- Train Sim World 7 from Steam, build `27382530`. The mod refuses any other build.
- The Rhein-Ruhr Osten add-on. The Training Centre works without it.
- The [.NET 8 Runtime](https://dotnet.microsoft.com/download/dotnet/8.0), 64-bit.
- A shared local network or a VPN. Do not open UDP port 27777 to the internet.
- The same package of the mod.

Unblock the ZIP before unpacking (right click, Properties, Unblock). Use a folder with only English letters in its path.

## Starting

1. Close the game. Start `play.cmd` on both PCs.
2. The first time, it asks for an address. The host presses Enter, the other player types the host's IP. It is saved in `mod\server.txt`.
3. The game and a link window open. Keep the windows open. Handle profile and sign-in prompts yourself, the mod walks through the rest of the menus.
4. You appear on foot at Wuppertal Hbf. Wait for `READY 2/2` in the link window.

`play.cmd solo` starts Osten on one PC, for bots. `play.cmd training` starts the Training Centre.

The mod is removed from the game folder when the game closes.

## Trains

Stand on foot beside a free track and run:

```
train.cmd add br146
```

The train appears for everybody. There is also `class66`, `br422` (four cars) and `br185x10` (ten wagons). Nothing else may stand within 30 m. For the long ones leave 80 m and 170 m of free track.

`train.cmd remove` takes away the train beside you, `train.cmd remove all` takes away every train of the room. The host keeps the list, so the trains are there again next time.

Everybody drives their own train or rides along as a passenger. Before you leave, wait for `following your friend's` on the other PC.

## On the way

- `READY` means the switches are the same in both games. It is not a permission to pass a signal: watch the signals in your game.
- Set your route while standing. Do not leave on `HOLD` or `MISMATCH`.
- Stop at least 10 m from other trains and buffer stops. The copy can overrun a little under hard braking.
- Do not take the driver's seat in your friend's train: the mod stops moving the copy. Following each other on one track has not been tested.
- The mod switches off the pause and the failure for passing a signal at danger. Menus and the map do not stop your train.
- If the copy freezes in place and the link window says `STOPPED`, restart the level on both PCs.

You can join while a friend is already driving. Come in on foot and wait for `joined moving train`.

## Doors, lights and people

On a BR 146 anybody within 40 m can use the cab doors, windows, blinds, lights and wipers. The last change wins. The driving controls belong to the driver.

On a BR 422 the others see what the driver does with the passenger doors, exterior lights, destination boards and cab light. The passenger doors are passed on only if `play.cmd` was started without options.

You see other players standing, walking and sitting, with their nickname above them. Put yours on one line in `mod\nickname.txt` before starting.

## Chat

Press F6 in windowed or borderless mode. Enter sends, Esc closes. `/me` describes an action, `/r` marks a radio message. Everybody in the room sees both.

## A bot instead of a friend

1. Start `play.cmd solo`, add a train and sit in it.
2. Run `tools\bot.cmd record` and wait for `DRIVE now`. Drive, stop, stand still for 20 seconds. The run is saved by itself.
3. Get up, step aside and run `tools\bot.cmd play`. The train returns to the start and repeats your run.

Do not move the switches in between. The recording does not store their positions: if a switch on the way stands differently, for example in another session of the game, the link stops the copy with `it is on another track`.

## If something is wrong

Look at `mod\run\bridge.log` (the link) and `mod\run\mod.log` (inside the game).

| Switch message | What it means |
|---|---|
| `WAIT` | A new reading is needed after a change |
| `BLOCKED` | The game refused to move a switch, the bridge tries again |
| `UNKNOWN` | No steady reading, a lever may be moving |
| `MISMATCH` | The games differ. Stand still, the host's positions are taken over where possible |
| `MISSING` | Not every expected game is connected |
| `STALE` | The confirmation is too old, check the connection |
| `LEGACY` | Somebody has an older version of the mod |
| `DUPLICATE` | Two bridges use the same `mod\run` folder |

`play.cmd` also records the drive to `mod\run\osten\drives`: positions, cab controls and your nickname, no chat. The file stays on your PC.
