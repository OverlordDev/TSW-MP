# TSW:MP server

The server the game runs on today. It keeps rooms, passes on what the players do, and never talks to the game itself. Python 3.10 or newer, no packages needed.

```powershell
cd server
python -m tswmp.server --host 127.0.0.1 --port 27777 -v
```

`play.cmd` starts it by itself on the hosting PC, so you only need this for development or a separate server.

| Option | Meaning |
|---|---|
| `--host`, `--port` | Address to listen on. The default is every network, port 27777: give the address of your local network or VPN |
| `--max-players` | Up to 8, bots and observers included |
| `--trains FILE` | Keep the trains of the rooms in this file, and changed switches in a second file beside it |
| `--min-switch-peers N` | How many games must confirm the switches. Use 2 for two PCs |

**Use it on a local network or a VPN only.** Trains and switches can be read and changed without joining, and the room password does not protect them.

| File | What is in it |
|---|---|
| [protocol.py](tswmp/protocol.py) | Every message, see also the [protocol](../docs/protocol.md) |
| [server.py](tswmp/server.py) | Rooms, players, checks, limits, sending 20 times a second |
| [client.py](tswmp/client.py) | Reference client, used by the bridge |
| [switch_board.py](tswmp/switch_board.py) | Whether all games agree on the switches |
| [cab.py](tswmp/cab.py), [people.py](tswmp/people.py), [chat.py](tswmp/chat.py) | Cab controls, players, chat |

Tests, from the same folder:

```powershell
pip install pytest pytest-asyncio
python -m pytest -q
```
