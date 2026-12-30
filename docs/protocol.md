# Protocol

UDP, little-endian, version 2, port 27777 by default. A packet is at most 1200 bytes. The code is the reference: [ProtocolTypes.cs](../core/src/TswMp.Protocol/ProtocolTypes.cs) and [PacketCodec.cs](../core/src/TswMp.Protocol/PacketCodec.cs), with a complete client in [UdpClientPeer.cs](../core/src/TswMp.Client/UdpClientPeer.cs).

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
| Session | `HELLO` 1, `WELCOME` 2, `PING` 5, `PONG` 6, `BYE` 7, `ERROR` 8, `PLAYER_INFO` 9, `ROSTER` 37 | Joining, leaving, who is here |
| Movement | `STATE` 3, `SNAPSHOT` 4 | Own train up, everybody else's down, 20 times a second |
| Room trains | `TRAIN_PUT` 10, `TRAIN_LIST` 11, `TRAINS` 12 | Which trains exist and where they stand |
| Switches | `SWITCH_PUT` 13, `SWITCH_LIST` 14, `SWITCHES` 15, `SWITCH_WATCH` 18, `SWITCH_STATUS` 19, `SWITCH_GATE` 20, `SWITCH_VERDICT` 21, `SWITCH_COMPARE` 27, `SWITCH_PLAN` 28 | Changes with revisions, and the check that all games agree |
| Signals | `SIGNAL_REPORT` 16, `SIGNALS` 17 | Observations to compare, never commands |
| Signals from the server | `SIGNAL_DIRECTIVE` 46 | What to show, only with `--server-signals` |
| Joining a moving train | `RAIL_FIX` 22, `LIVE_QUERY` 23, `LIVE_REPLY` 24 | Where a train is right now |
| Chat | `CHAT_SYNC` 25, `CHAT_PAGE` 26 | Room chat and the commands typed in it |
| Cab | `CAB_REPORT` 29, `CAB_STATE` 30, `CAB_TOUCH` 31, `CAB_SHARED` 32 | Controls of a BR 146 |
| People | `PERSON` 33, `PERSON_AT` 34 | Where a player stands or sits |
| BR 422 | `PASSENGER_REPORT` 35 and `PASSENGER_STATE` 36, `LIGHT_REPORT` 38 and `LIGHT_STATE` 39, `DESTINATION_REPORT` 40 and `DESTINATION_STATE` 41, `CAB_DOOR_REPORT` 42 and `CAB_DOOR_STATE` 43, `CAB_VISUAL_REPORT` 44 and `CAB_VISUAL_STATE` 45 | Passenger doors, exterior lights, destination boards, cab doors, cab light: the driver reports, the others get the state |

## Limits

- Trains and switches can be read without joining. With `--strict-auth` or a room password only players who have joined may change them; `play.cmd` starts its server with `--strict-auth`.
- Traffic is not encrypted. Use a local network or a VPN.
- Data gets old on purpose: a train state counts as live for 0.65 s, a signal observation for 3 s, a switch confirmation for 4 s.
- A client never sends another game a component name or a console command. Cab fields are a fixed list, numbered.
