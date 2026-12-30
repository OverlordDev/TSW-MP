# Adding a train

**Not in use yet.** The command below writes down what a train has, and the mod can move the controls of a copy by that file. The link does not send these values yet: doors and lights are still mirrored by the code written for BR 146 and BR 422. So far this has been tried on fake trains only, not in the game.

## Reading a train

1. Start the game with `play.cmd`, sit in the train and stand still.
2. Run `train.cmd learn NAME`, for example `train.cmd learn br146`. It needs Python 3.10 or newer and takes up to a minute.
3. Look at the list it prints and at `mod\trains\NAME.json`.

The command only reads. It asks the game over the local HTTP API which parts each car has, what they are for and how they move. While it runs, the link may show `HOLD STALE` for a second, so do not do it on the move.

A file that is already there is never overwritten. The command shows the differences, and `train.cmd learn NAME replace` writes it anew.

## The file

Every kind of car has its groups:

| Group | Who may move it |
|---|---|
| `shared` | Anybody beside the train: cab doors, windows, blinds, lights, wipers |
| `driver` | Only the driver: throttle, brakes, reverser |
| `passenger_doors` | Only the driver, and never opened on the move. A door that is not clear is put here too |
| `by_hand` | Destination boards and the like: they differ from train to train and need their own code |
| `off` | Left alone, with the reason |

If the command got something wrong, move the line to another group. Then check the file, it names the mistake:

```
python mod\bridge\train_file.py br146
```

Behind each control is the way it moves: `door`, `lever`, `button`, or `spring` for a lever that returns by itself. The position of a `spring` does not tell what is switched on. A `button` may return by itself too, and the game does not say which ones do.

## How the mod uses it

`mod/bridge/train_file.py` checks the file and turns it into a plain list for the mod. `mod/lua/train.lua` reads the controls of the player's train (`trainread`) and moves those of a copy (`trainapply`). The hash of the list goes with every command, so two players with different files are never mixed up.

- A door gets an order to open, close or lock, never a position. Passenger doors are unlocked and opened only while the copy stands.
- A `button` or a `spring` is pressed once for each change.
- When a copy is let go, the handles of the driver go back to where they were. If the game wakes the copy up, it gets no handles any more.
- A control that is missing or does not answer is named in the log and does not hold up the others.

What the file cannot do:

- A quick click of a `spring` can be missed, because positions are read a few times a second.
- It is about controls, not about moving. A train of several cars may still need code of its own in `start_kin`, as BR 422 did.

## How well it sorts

The files for BR 146 and BR 422 contain everything that had been found by hand for these two trains, see [test_learn.py](../mod/tests/test_learn.py). Other trains have not been read in the game yet.
