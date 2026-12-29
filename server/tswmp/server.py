"""Authoritative-relay UDP server for TSW7 multiplayer.

Each client drives its own train locally and uploads its state; the server validates,
keeps sessions (rooms), and broadcasts snapshots of the *other* players at a fixed tick.
"""
from __future__ import annotations

import argparse
import asyncio
import json
import logging
import math
import os
import re
import secrets
import struct
import time
from dataclasses import dataclass, field
from pathlib import Path

from . import protocol as P
from . import chat, cab, people
from .switch_board import SwitchBoard

log = logging.getLogger("tswmp")

TICK_HZ = 20
TIMEOUT_S = 10.0
MAX_PLAYERS = 8
MAX_TRAINS = 64              # per room; as many removed ones are remembered
MAX_STATE_RATE = 60          # packets/sec per client before drop
MAX_SPEED_MS = 120.0         # sanity limit (m/s), ~430 km/h


@dataclass
class Player:
    pid: int
    token: int
    addr: tuple
    name: str
    formation: str
    session: "Session"
    state: P.TrainState = field(default_factory=P.TrainState)
    last_seen: float = field(default_factory=time.monotonic)
    dirty: bool = False
    rate_window: float = 0.0
    rate_count: int = 0
    last_seq: int = -1
    roster_at: float = 0.0
    signal_seq: int = -1
    signal_at: float = 0.0
    signal_data: bytes = b""
    cab_seq: int = -1
    cab_at: float = -math.inf
    touched: dict[int, int] = field(default_factory=dict)  # net -> last number taken
    person_at: float = -math.inf
    switch_peer: int | None = None
    replay_started: bool = False
    replay_permit: int = 0
    state_at: float = 0.
    rail_fix: P.RailFix | None = None
    fix_at: float = 0.
    has_moved: bool = False
    motion_at: float = -math.inf
    chat: chat.Reader = field(default_factory=chat.Reader)


@dataclass
class Session:
    code: str
    route: str
    password: str = ""
    max_players: int = MAX_PLAYERS
    players: dict[int, Player] = field(default_factory=dict)
    chat: chat.Room = field(default_factory=chat.Room)


class TswServer(asyncio.DatagramProtocol):
    def __init__(self, max_players: int = MAX_PLAYERS, store: Path | None = None, min_switch_peers=1):
        if not 1 <= min_switch_peers <= MAX_PLAYERS:
            raise ValueError('invalid minimum switch peers')
        self.min_switch_peers = min_switch_peers
        self.boards = {}
        self.transport: asyncio.DatagramTransport | None = None
        self.sessions: dict[str, Session] = {}
        self.by_addr: dict[tuple, Player] = {}
        self.by_id: dict[int, Player] = {}
        # room -> net id -> train. Kept when everyone leaves; with a store file, also when the server stops.
        self.trains: dict[str, dict[int, P.Train]] = {}
        self.store = store
        self._load_trains()
        self.switches: dict[str, dict[str, tuple[int, int]]] = {}
        # room -> net -> [revision, values]: doors and lights, in memory only
        self.cabs: dict[str, dict[int, list]] = {}
        self.persons: dict[int, int] = {}  # number of a game -> number of its player for the others
        self.switch_store = None
        if store:
            path = Path(store)
            stem = path.stem.removesuffix("trains")
            self.switch_store = path.with_name(stem + ("" if path.stem.endswith("trains") else "-")
                                               + "switches.json")
            self._load_switches()
        self._next_id = 1
        self.max_players = max_players

    # ----- trains on disk -----
    def _load_trains(self):
        if not self.store:
            return
        try:
            saved = json.loads(Path(self.store).read_text(encoding="utf-8"))
            for room, rows in saved.items():
                for net, formation, ribbon, pos, direction in rows:
                    train = P.Train(int(net), str(formation), str(ribbon), float(pos), int(direction))
                    if train.valid():
                        self.trains.setdefault(room, {})[train.net] = train
        except FileNotFoundError:
            pass
        except (OSError, ValueError, TypeError, AttributeError) as error:
            log.warning("cannot read %s, starting with no trains: %s", self.store, error)

    def _save_trains(self):
        if not self.store:
            return
        saved = {room: [[t.net, t.formation, t.ribbon, t.pos, t.direction] for t in trains.values()]
                 for room, trains in self.trains.items()}
        temp = Path(f"{self.store}.tmp")
        try:
            temp.write_text(json.dumps(saved), encoding="utf-8")
            os.replace(temp, self.store)
        except OSError as error:
            log.warning("cannot save %s: %s", self.store, error)

    def _load_switches(self):
        try:
            saved = json.loads(self.switch_store.read_text(encoding="utf-8"))
            for room, rows in saved.items():
                if not room or not isinstance(rows, dict) or len(rows) > P.MAX_SWITCHES:
                    continue
                for guid, pair in rows.items():
                    if (re.fullmatch(r"[0-9A-F]{32}", guid) and isinstance(pair, list)
                            and len(pair) == 2 and all(type(v) is int for v in pair)
                            and 0 <= pair[0] <= 3 and 0 < pair[1] <= 0xFFFFFFFF):
                        self.switches.setdefault(room, {})[guid] = tuple(pair)
        except FileNotFoundError:
            pass
        except (OSError, ValueError, TypeError, AttributeError) as error:
            log.warning("cannot read %s: %s", self.switch_store, error)

    def _save_switches(self):
        if not self.switch_store:
            return
        temp = self.switch_store.with_suffix(".json.tmp")
        try:
            temp.write_text(json.dumps(self.switches), encoding="utf-8")
            os.replace(temp, self.switch_store)
        except OSError as error:
            log.warning("cannot save %s: %s", self.switch_store, error)

    # ----- asyncio hooks -----
    def connection_made(self, transport):
        self.transport = transport

    def datagram_received(self, data: bytes, addr):
        try:
            pkt = P.parse(data)
        except ValueError:
            return  # silently drop garbage
        if pkt.version != P.VERSION:
            self._send(addr, P.pack_error(P.ErrCode.BAD_VERSION, f"server v{P.VERSION}"))
            return
        try:
            if pkt.ptype == P.PType.HELLO:
                self._on_hello(pkt, addr)
                return
            if pkt.ptype in (P.PType.TRAIN_PUT, P.PType.TRAIN_LIST):
                self._on_trains(pkt, addr)
                return
            if pkt.ptype in (P.PType.SWITCH_PUT, P.PType.SWITCH_LIST, P.PType.SWITCH_WATCH, P.PType.SWITCH_COMPARE):
                self._on_switches(pkt, addr)
                return
            player = self._auth(pkt, addr)
            if player is None:
                self._send(addr, P.pack_error(P.ErrCode.NOT_JOINED))
                return
            player.last_seen = time.monotonic()
            handler = {
                P.PType.STATE: self._on_state,
                P.PType.SIGNAL_REPORT: self._on_signals,
                P.PType.CAB_REPORT: self._on_cab,
                P.PType.CAB_TOUCH: self._on_touch,
                P.PType.PERSON: self._on_person,
                P.PType.CHAT_SYNC: self._on_chat,
                P.PType.SWITCH_GATE: self._on_gate,
                P.PType.RAIL_FIX: self._on_fix,
                P.PType.LIVE_QUERY: self._on_live,
                P.PType.PING: self._on_ping,
                P.PType.BYE: self._on_bye,
            }.get(pkt.ptype)
            if handler:
                handler(player, pkt)
        except (struct.error, ValueError, IndexError):
            self._send(addr, P.pack_error(P.ErrCode.BAD_PACKET))

    # ----- helpers -----
    def _send(self, addr, data: bytes):
        if self.transport:
            self.transport.sendto(data, addr)

    def _auth(self, pkt: P.Packet, addr) -> Player | None:
        p = self.by_id.get(pkt.player_id)
        if p and p.token == pkt.token and p.addr == addr:
            return p
        return None

    # ----- handlers -----
    def _on_hello(self, pkt: P.Packet, addr):
        h = P.unpack_hello(pkt.payload)
        # re-sent HELLO from known addr (lost WELCOME) -> resend
        existing = self.by_addr.get(addr)
        if existing:
            self._send_welcome(existing)
            return
        name = h.name.strip()
        if not name or not h.session:
            self._send(addr, P.pack_error(P.ErrCode.BAD_NAME, "name/session required"))
            return
        sess = self.sessions.get(h.session)
        if sess is None:
            sess = Session(h.session, h.route, h.password, self.max_players)
            self.sessions[h.session] = sess
            log.info("session %s created (route=%s)", h.session, h.route)
        elif sess.route != h.route:
            self._send(addr, P.pack_error(P.ErrCode.ROUTE_MISMATCH, f"session route: {sess.route}"))
            return
        elif sess.password and sess.password != h.password:
            self._send(addr, P.pack_error(P.ErrCode.BAD_PACKET, "wrong password"))
            return
        if len(sess.players) >= sess.max_players:
            self._send(addr, P.pack_error(P.ErrCode.SESSION_FULL))
            return
        pid = self._next_id
        self._next_id += 1
        p = Player(pid, secrets.randbits(32), addr, name, h.formation, sess)
        p.switch_peer = h.switch_peer
        if h.switch_peer:
            self._board(h.session).require(h.switch_peer)
        sess.players[pid] = p
        sess.chat.join(p)
        self.by_addr[addr] = p
        self.by_id[pid] = p
        log.info("join: %s (#%d) %s session=%s", name, pid, addr, sess.code)
        self._send_welcome(p)
        # tell newcomer about existing players, and everyone about newcomer
        for o in sess.players.values():
            if o is p:
                continue
            self._send(p.addr, P.build(P.PType.PLAYER_INFO,
                       P.pack_player_info(o.pid, o.name, o.formation, True), p.pid, p.token))
            self._send(o.addr, P.build(P.PType.PLAYER_INFO,
                       P.pack_player_info(p.pid, p.name, p.formation, True), o.pid, o.token))

    def _on_chat(self, p: Player, pkt: P.Packet):
        payload = p.session.chat.reply(p, pkt.payload, time.monotonic())
        if payload is not None:
            self._send(p.addr, P.build(P.PType.CHAT_PAGE, payload, p.pid, p.token))

    def _on_cab(self, p: Player, pkt: P.Packet):
        now = time.monotonic()
        if not p.switch_peer or p.last_seq < 0 or now - p.state_at >= P.LIVE_TTL or now - p.cab_at < .12:
            return
        seq, net, _ = cab.unpack(pkt.payload)
        train = self.trains.get(p.session.code, {}).get(net)
        if (not train or train.formation != 'br146' or p.formation != cab.formation(net)
                or (p.last_seq - seq) & 0xffffffff > 10
                or (p.cab_seq >= 0 and not 0 < ((seq - p.cab_seq) & 0xffffffff) < 0x80000000)):
            return
        if any(q is not p and q.formation.partition('|')[0] == f'net:{net}'
               for q in p.session.players.values()):
            return
        p.cab_seq, p.cab_at = seq, now
        data = cab.SOURCE.pack(p.pid) + bytes(pkt.payload)
        for other in p.session.players.values():
            if other is not p and other.switch_peer:
                self._send(other.addr, P.build(P.PType.CAB_STATE, data, other.pid, other.token))

    def _merge_cab(self, room, net, changes):
        """True if anything is new."""
        shared = self.cabs.setdefault(room, {}).setdefault(net, [0, [cab.MISSING] * cab.LOOSE])
        fresh = {i: v for i, v in changes.items() if v != cab.MISSING and v != shared[1][i]}
        for i, v in fresh.items():
            shared[1][i] = v
        shared[0] += bool(fresh)
        return bool(fresh)

    def _on_touch(self, p: Player, pkt: P.Packet):
        net, number, changes = cab.unpack_touch(pkt.payload)
        room = p.session.code
        train = self.trains.get(room, {}).get(net)
        if not p.switch_peer or not train or train.formation != 'br146':
            return
        fresh = number and changes and 0 < ((number - p.touched.get(net, 0)) & 0xffffffff) < 0x80000000
        if fresh:
            p.touched[net] = number
        if changes and not number:  # what a parked train looks like, only where nothing is known yet
            known = self.cabs.get(room, {}).get(net, (0, [cab.MISSING] * cab.LOOSE))[1]
            changes = {i: v for i, v in changes.items() if known[i] == cab.MISSING}
        changed = bool(changes) and (fresh or not number) and self._merge_cab(room, net, changes)
        revision, values = self.cabs.get(room, {}).get(net, (0, [cab.MISSING] * cab.LOOSE))
        for q in p.session.players.values():
            if q is p or (changed and q.switch_peer):
                data = cab.SHARED.pack(net, revision, q.touched.get(net, 0), *values)
                self._send(q.addr, P.build(P.PType.CAB_SHARED, data, q.pid, q.token))

    def _on_person(self, p: Player, pkt: P.Packet):
        now = time.monotonic()
        person = people.Person.unpack(pkt.payload)
        if not p.switch_peer or now - p.person_at < .04:
            return
        if person.net and person.net not in self.trains.get(p.session.code, {}):
            return
        p.person_at = now
        # A player gets a new id with every seat they take. The number of their game does not change.
        who = self.persons.setdefault(p.switch_peer, len(self.persons) + 1)
        data = people.pack_told(who, chat.display_name(p.name), pkt.payload)
        for other in p.session.players.values():
            if other is not p and other.switch_peer and other.switch_peer != p.switch_peer:
                self._send(other.addr, P.build(P.PType.PERSON_AT, data, other.pid, other.token))

    def _on_signals(self, p: Player, pkt: P.Packet):
        # Ephemeral observations belong only to this player in this room.
        now = time.monotonic()
        if p.signal_seq >= 0 and now - p.signal_at < 0.15:
            return
        seq, _ = P.unpack_signals(pkt.payload)
        if p.signal_seq >= 0 and not 0 < ((seq - p.signal_seq) & 0xffffffff) < 0x80000000:
            return
        p.signal_seq, p.signal_at, p.signal_data = seq, now, bytes(pkt.payload)
        for other in p.session.players.values():
            age = now - other.signal_at
            if other.signal_data and 0 <= age < P.SIGNAL_TTL:
                header = P.SIGNAL_SOURCE.pack(seq, other.pid, int(age * 1000))
                self._send(p.addr, P.build(P.PType.SIGNALS, header + other.signal_data, p.pid, p.token))

    def _on_trains(self, pkt: P.Packet, addr):
        room, off = P.unpack_str(pkt.payload, 0)
        if pkt.ptype == P.PType.TRAIN_PUT:
            train, _ = P.unpack_train(pkt.payload, off)
            trains = self.trains.setdefault(room, {})
            old = trains.get(train.net)
            if train.formation == P.GONE:
                fits = old is not None  # only a train that is there can be taken away
            elif old:
                # moved, not turned into another one; so a removed one cannot be brought back
                fits = old.formation == train.formation
            else:
                fits = sum(t.formation != P.GONE for t in trains.values()) < MAX_TRAINS
            if train.valid() and fits and train != old:
                trains[train.net] = train
                removed = [net for net, t in trains.items() if t.formation == P.GONE]
                for net in removed[:-MAX_TRAINS]:
                    del trains[net]
                self._save_trains()
                log.info("train %08X: %s ribbon=%s pos=%.6f room=%s", train.net, train.formation,
                         train.ribbon, train.pos, room)
        for data in P.pack_trains(list(self.trains.get(room, {}).values())):
            self._send(addr, data)

    def _board(self, room):
        if room not in self.boards:
            self.boards[room] = SwitchBoard(MAX_PLAYERS, self.min_switch_peers)
        return self.boards[room]

    def switch_status(self, room):
        session = self.sessions.get(room)
        players = session.players.values() if session else ()
        return self._board(room).status(time.monotonic(), players)

    def bind_switch_host(self, room, node, read_ids):
        self._board(room).bind_host(node, read_ids)

    def _on_gate(self, p, pkt):
        query, = P.QUERY.unpack(pkt.payload)
        verdict = self.switch_status(p.session.code)
        # Recordings may start with several seconds of standstill. Validate
        # fresh room readings again when the first moving sample arrives.
        # Echoing this permit with STATE proves the replay received the verdict.
        # A lost reply or a delayed GATE cannot authorize motion on its own.
        if not verdict.ready:
            p.replay_permit = 0
        elif not p.replay_permit:
            p.replay_permit = secrets.randbits(64) or 1
        self._send(p.addr, P.build(P.PType.SWITCH_VERDICT, verdict.pack(query, p.replay_permit),
                                   p.pid, p.token))

    def _on_switches(self, pkt, addr):
        watching = pkt.ptype in (P.PType.SWITCH_WATCH, P.PType.SWITCH_COMPARE)
        comparison = None
        if watching:
            if pkt.ptype == P.PType.SWITCH_COMPARE:
                watch, comparison = P.unpack_compare(pkt.payload)
            else:
                watch = P.unpack_watch(pkt.payload)
            room, node, query, challenge, result, proof, layout, issue, changes = watch
            if not self._board(room).begin(node, addr, query, time.monotonic()):
                return
        else:
            room, query, changes = P.unpack_switch_request(pkt)
        rows = self.switches.get(room, {})
        dirty = False
        for guid, (state, base) in changes.items():
            old, revision = rows.get(guid, (None, 0))
            if revision != base or state == old:
                continue  # duplicate, stale, or already set
            if not revision and len(rows) >= P.MAX_SWITCHES:
                continue
            rows[guid] = (state, (revision + 1) & 0xFFFFFFFF or 1)
            dirty = True
        if dirty:
            self.switches[room] = rows
            self._save_switches()
            if room in self.sessions:
                for player in self.sessions[room].players.values():
                    player.replay_permit = 0
            if room in self.boards:
                self.boards[room].changed()
        if watching:
            board = self._board(room)
            ticket = board.observe(node, addr, time.monotonic(), rows,
                                   challenge, result, proof, layout, issue, comparison)
            status = self.switch_status(room)
            plan = {}
            if comparison and status.result == P.SwitchResult.MISMATCH:
                session = self.sessions.get(room)
                players = session.players.values() if session else ()
                plan = board.alignment(node, time.monotonic(), rows, players)
            if plan:
                board.changed(recipient=node)
                for player in players:
                    player.replay_permit = 0
                log.info("switch baseline room=%s peer=%d plan=%s", room, node, plan)
                self._send(addr, P.pack_plan(status, query, ticket, plan))
            else:
                self._send(addr, P.build(P.PType.SWITCH_STATUS, status.pack(query, ticket)))
        for packet in P.pack_switches(query, rows):
            self._send(addr, packet)

    def _send_welcome(self, p: Player):
        payload = struct.pack("<IIBB", p.pid, p.token, TICK_HZ, len(p.session.players)) + P.pack_str(p.session.code)
        self._send(p.addr, P.build(P.PType.WELCOME, payload))

    def _on_fix(self, p, pkt):
        fix = P.RailFix.unpack(pkt.payload)
        train = self.trains.get(p.session.code, {}).get(fix.train.net)
        now = time.monotonic()
        if (not train or train.formation != fix.train.formation or p.switch_peer == 0
                or p.formation.partition('|')[0] != f'net:{train.net}'
                or p.last_seq < 0 or now - p.state_at > P.LIVE_TTL
                or (p.last_seq - fix.seq) & 0xffffffff > 5
                or abs(fix.distance - p.state.pos[0]) > 35):
            return
        if p.rail_fix and not 0 < ((fix.seq - p.rail_fix.seq) & 0xffffffff) < 0x80000000:
            return
        p.rail_fix, p.fix_at = fix, now

    def live_train(self, room, net, now):
        L = P.LiveStatus
        train = self.trains.get(room, {}).get(net)
        if not train or train.formation in (P.GONE, 'clear'):
            return P.LiveTrain(net, 0, 0, L.MISSING)
        session = self.sessions.get(room)
        owners = [p for p in session.players.values()
                  if p.formation.partition('|')[0] == f'net:{net}'] if session else []
        if not owners:
            return P.LiveTrain(net, 0, 0, L.PARKED)
        if len(owners) != 1:
            return P.LiveTrain(net, 0, 0, L.CONFLICT)
        p = owners[0]
        def report(status, fix=None):
            return P.LiveTrain(net, p.pid, max(0, p.last_seq), status, fix)
        if p.last_seq < 0 or now - p.state_at >= P.LIVE_TTL:
            return report(L.WAIT)
        if not p.has_moved and abs(p.state.speed) < .05:
            return report(L.PARKED)
        if not p.rail_fix or (p.switch_peer != 0 and now - p.fix_at >= P.FIX_TTL):
            return report(L.WAIT)
        if session.route == 'Osten' and not self.switch_status(room).ready:
            return report(L.HOLD)
        return report(L.MOVING, p.rail_fix)

    def _on_live(self, p, pkt):
        query, net = P.LIVE_REQUEST.unpack(pkt.payload)
        answer = self.live_train(p.session.code, net, time.monotonic())
        self._send(p.addr, P.build(P.PType.LIVE_REPLY, answer.pack(query), p.pid, p.token))

    def _on_state(self, p: Player, pkt: P.Packet):
        now = time.monotonic()
        if now - p.rate_window >= 1.0:
            p.rate_window, p.rate_count = now, 0
        p.rate_count += 1
        if p.rate_count > MAX_STATE_RATE:
            return
        st = P.TrainState.unpack(pkt.payload)
        # drop old/duplicate (wrap-safe)
        if p.last_seq >= 0 and not 0 < ((st.seq - p.last_seq) & 0xFFFFFFFF) < 0x80000000:
            return
        if not abs(st.speed) <= MAX_SPEED_MS or not all(map(math.isfinite, st.pos)):
            return
        # Recheck on the first moving replay sample. An update between the
        # verdict and actual departure must not start a bot on an unconfirmed path.
        if (p.session.route == 'Osten' and p.switch_peer == 0 and not p.replay_started
                and (st.speed != 0 or (p.last_seq >= 0 and st.pos[0] != p.state.pos[0]))):
            if (not p.replay_permit or pkt.payload[P.STATE.size:] != P.QUERY.pack(p.replay_permit)
                    or not self.switch_status(p.session.code).ready):
                p.replay_permit = 0
                self._send(p.addr, P.pack_error(P.ErrCode.SWITCH_HOLD, 'switches not confirmed'))
                return
            p.replay_started = True
        # Replay metadata places the train at its recorded start before the
        # first stationary STATE. Never infer this reference from a moving sample.
        if p.switch_peer == 0 and p.last_seq < 0 and st.speed == 0:
            tag = p.formation.partition('|')[0]
            if re.fullmatch(r'net:[0-9]{1,10}', tag):
                train = self.trains.get(p.session.code, {}).get(int(tag[4:]))
                if train and train.formation not in (P.GONE, 'clear'):
                    p.rail_fix = P.RailFix(train, st.seq, st.pos[0])
                    p.fix_at = now
        displaced = p.last_seq >= 0 and abs(st.pos[0]-p.state.pos[0]) > .01
        if abs(st.speed) >= .02 or displaced:
            p.motion_at = now
        if abs(st.speed) >= .05 or displaced:
            p.has_moved = True
        p.state_at = now
        p.last_seq = st.seq
        p.state = st
        p.dirty = True

    def _on_ping(self, p: Player, pkt: P.Packet):
        self._send(p.addr, P.build(P.PType.PONG, bytes(pkt.payload[:8]), p.pid, p.token))
        # Repair a lost PLAYER_INFO without forcing a spectator to reconnect all trains.
        now = time.monotonic()
        if now >= p.roster_at:
            p.roster_at = now + 3
            for other in p.session.players.values():
                if other is not p:
                    self._send(p.addr, P.build(P.PType.PLAYER_INFO,
                               P.pack_player_info(other.pid, other.name, other.formation, True), p.pid, p.token))

    def _on_bye(self, p: Player, pkt: P.Packet):
        self._remove(p, "bye")

    def _remove(self, p: Player, why: str):
        sess = p.session
        sess.players.pop(p.pid, None)
        sess.chat.add(p, chat.LEAVE)
        self.by_addr.pop(p.addr, None)
        self.by_id.pop(p.pid, None)
        log.info("leave: %s (#%d) %s", p.name, p.pid, why)
        for o in sess.players.values():
            self._send(o.addr, P.build(P.PType.PLAYER_INFO,
                       P.pack_player_info(p.pid, p.name, p.formation, False), o.pid, o.token))
        if not sess.players:
            self.sessions.pop(sess.code, None)
            log.info("session %s closed", sess.code)

    # ----- loops -----
    async def tick_loop(self):
        dt = 1.0 / TICK_HZ
        while True:
            await asyncio.sleep(dt)
            self.broadcast()
            self.reap()

    def broadcast(self):
        for sess in self.sessions.values():
            if len(sess.players) < 2:
                continue
            for p in sess.players.values():
                others = [o for o in sess.players.values() if o is not p and o.dirty or (o is not p and o.last_seq >= 0)]
                if not others:
                    continue
                # chunk to fit MTU: each entry = 4 (id) + STATE.size
                per = (P.MAX_PACKET - 32) // (4 + P.STATE.size)
                for i in range(0, len(others), per):
                    chunk = others[i:i + per]
                    body = struct.pack("<B", len(chunk)) + b"".join(
                        struct.pack("<I", o.pid) + o.state.pack() for o in chunk)
                    self._send(p.addr, P.build(P.PType.SNAPSHOT, body, p.pid, p.token))
            for p in sess.players.values():
                p.dirty = False

    def reap(self):
        now = time.monotonic()
        for p in [p for p in self.by_id.values() if now - p.last_seen > TIMEOUT_S]:
            self._remove(p, "timeout")


async def run(host: str, port: int, max_players: int, store: Path | None = None, min_switch_peers=1):
    loop = asyncio.get_running_loop()
    srv = TswServer(max_players, store, min_switch_peers)
    transport, _ = await loop.create_datagram_endpoint(lambda: srv, local_addr=(host, port))
    log.info("TSW7 MP server on udp://%s:%d (tick %d Hz)", host, port, TICK_HZ)
    try:
        await srv.tick_loop()
    finally:
        transport.close()


def main():
    ap = argparse.ArgumentParser(description="TSW7 multiplayer relay server")
    ap.add_argument("--host", default="0.0.0.0")
    ap.add_argument("--port", type=int, default=27777)
    ap.add_argument("--max-players", type=int, default=MAX_PLAYERS)
    ap.add_argument("--trains", type=Path, help="file to keep the trains in between runs")
    ap.add_argument("--min-switch-peers", type=int, choices=range(1, MAX_PLAYERS+1), default=1)
    ap.add_argument("-v", "--verbose", action="store_true")
    a = ap.parse_args()
    logging.basicConfig(level=logging.DEBUG if a.verbose else logging.INFO,
                        format="%(asctime)s %(levelname)s %(message)s")
    try:
        asyncio.run(run(a.host, a.port, a.max_players, a.trains, a.min_switch_peers))
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
