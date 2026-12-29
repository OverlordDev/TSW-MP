# Protocol

UDP, little-endian, version 2, port 27777 by default. A packet is at most 1200 bytes. The code is the reference: [protocol.py](../server/tswmp/protocol.py), with a complete client in [client.py](../server/tswmp/client.py).

## Packet

| Field | Size | Meaning |
|---|---:|---|
| magic | 4 | `TSW7` |
| version | 1 | 2 |
| type | 1 | see below |
| flags | 2 | reserved, 0 |
| player id, token | 4 + 4 | after joining; left out where no join is needed |
| payload | | depends on the type |

A string is one length byte and up to 64 bytes of UTF-8.

## Joining

The client sends `HELLO` with a name, room, route, train, password and an installation id. The server answers `WELCOME` with a player id and a token, or `ERROR`. After ten seconds without packets the player is dropped.

## Messages

| Topic | Types | What for |
|---|---|---|
| Session | `HELLO` 1, `WELCOME` 2, `PING` 5, `PONG` 6, `BYE` 7, `ERROR` 8, `PLAYER_INFO` 9 | Joining, leaving, who is here |
| Movement | `STATE` 3, `SNAPSHOT` 4 | Own train up, everybody else's down, 20 times a second |
| Room trains | `TRAIN_PUT` 10, `TRAIN_LIST` 11, `TRAINS` 12 | Which trains exist and where they stand |
| Switches | `SWITCH_PUT` 13, `SWITCH_LIST` 14, `SWITCHES` 15, `SWITCH_WATCH` 18, `SWITCH_STATUS` 19, `SWITCH_GATE` 20, `SWITCH_VERDICT` 21, `SWITCH_COMPARE` 27, `SWITCH_PLAN` 28 | Changes with revisions, and the check that all games agree |
| Signals | `SIGNAL_REPORT` 16, `SIGNALS` 17 | Observations to compare, never commands |
| Joining a moving train | `RAIL_FIX` 22, `LIVE_QUERY` 23, `LIVE_REPLY` 24 | Where a train is right now |
| Chat | `CHAT_SYNC` 25, `CHAT_PAGE` 26 | Room chat |
| Cab | `CAB_REPORT` 29, `CAB_STATE` 30, `CAB_TOUCH` 31, `CAB_SHARED` 32 | Controls of a BR 146 |
| People | `PERSON` 33, `PERSON_AT` 34 | Where a player stands or sits |

## Limits

- Trains, switches and their lists can be read and changed without joining, and the room password does not protect them. Use a local network or a VPN.
- Traffic is not encrypted.
- Data gets old on purpose: a train state counts as live for 0.65 s, a signal observation for 3 s, a switch confirmation for 4 s.
- A client never sends a component name or a command. Cab fields are a fixed list, numbered.
