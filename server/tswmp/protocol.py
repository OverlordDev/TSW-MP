"""Binary wire protocol for TSW7 multiplayer (UDP). Little-endian.

Header (8 bytes): magic 'TSW7'(4) | version u8 | type u8 | token u16-hi? -> see below
Layout:  4s magic, B version, B type, H flags(reserved)
Then, except for NO_AUTH: I player_id, I token, then payload.
"""
from __future__ import annotations

import hashlib
import re
import struct
from dataclasses import dataclass, field
from enum import IntEnum

MAGIC = b"TSW7"
VERSION = 2
MAX_PACKET = 1200  # stay under typical MTU
MAX_STR = 64

HEADER = struct.Struct("<4sBBH")
AUTH = struct.Struct("<II")  # player_id, token


class PType(IntEnum):
    HELLO = 1      # c->s  join request
    WELCOME = 2    # s->c  join accepted
    STATE = 3      # c->s  own train state
    SNAPSHOT = 4   # s->c  other players' states
    PING = 5       # c->s
    PONG = 6       # s->c
    BYE = 7        # c->s  leave
    ERROR = 8      # s->c
    PLAYER_INFO = 9  # s->c  roster change (join/leave/formation)
    # The room's trains. No join needed; a server that does not know these drops them.
    TRAIN_PUT = 10   # c->s  add one (answered with TRAINS)
    TRAIN_LIST = 11  # c->s  what trains are there
    TRAINS = 12      # s->c  some of them; together the packets of one answer hold all
    SWITCH_PUT = 13   # changed junctions + revisions seen by the writer
    SWITCH_LIST = 14  # request the room's overrides, also while walking
    SWITCHES = 15     # one part of a snapshot, correlated to the request
    SIGNAL_REPORT = 16  # authenticated observation, never a command
    SIGNALS = 17        # one recent observer's report for the requesting player
    SWITCH_WATCH = 18   # world poll with previous snapshot readback
    SWITCH_STATUS = 19  # correlated room result and next challenge
    SWITCH_GATE = 20    # joined replay client's departure check
    SWITCH_VERDICT = 21
    RAIL_FIX = 22       # driver -> server: spawn end at a measured odometer value
    LIVE_QUERY = 23     # joined bridge asks about a specific net ID
    LIVE_REPLY = 24
    CHAT_SYNC = 25     # room cursor and optional numbered post
    CHAT_PAGE = 26     # one event, online count and post result
    SWITCH_COMPARE = 27  # read-only watch with stationary game positions, during MISMATCH
    SWITCH_PLAN = 28     # HOLD plus a one-poll correction for the joining game only
    CAB_REPORT = 29      # driver -> server, full state for one server train
    CAB_STATE = 30       # server -> room, tagged with source player
    CAB_TOUCH = 31       # client -> server, doors and lights changed by hand, or only a question
    CAB_SHARED = 32      # server -> client, what they are now
    PERSON = 33          # client -> server, where its player stands or sits
    PERSON_AT = 34       # server -> room, tagged with who it is


class ErrCode(IntEnum):
    BAD_PACKET = 1
    BAD_VERSION = 2
    SESSION_FULL = 3
    ROUTE_MISMATCH = 4
    NOT_JOINED = 5
    RATE_LIMITED = 6
    BAD_NAME = 7
    SWITCH_HOLD = 8


# ---------- strings ----------

def pack_str(s: str) -> bytes:
    b = s.encode("utf-8")[:MAX_STR]
    return struct.pack("<B", len(b)) + b


def unpack_str(buf: memoryview, off: int) -> tuple[str, int]:
    n = buf[off]
    off += 1
    if off + n > len(buf):
        raise ValueError("string overflow")
    return bytes(buf[off:off + n]).decode("utf-8", "replace"), off + n


# ---------- train state ----------

# seq, client_time_ms, pos(3 f64), rot pyr(3 f32), vel(3 f32), speed, throttle, brake, reverser(i8), flags u16
STATE = struct.Struct("<II3d3f3f3fbH")


class StateFlags:
    HORN = 1 << 0
    HEADLIGHTS = 1 << 1
    DOORS_OPEN = 1 << 2
    EMERGENCY = 1 << 3
    ON_FOOT = 1 << 4   # player left the cab


@dataclass
class TrainState:
    seq: int = 0
    t_ms: int = 0
    pos: tuple = (0.0, 0.0, 0.0)       # (signed distance along the track m, latitude deg, longitude deg)
    rot: tuple = (0.0, 0.0, 0.0)       # pitch, yaw, roll (deg)
    vel: tuple = (0.0, 0.0, 0.0)       # cm/s
    speed: float = 0.0                 # m/s along track
    throttle: float = 0.0
    brake: float = 0.0
    reverser: int = 0                  # -1,0,1
    flags: int = 0

    def pack(self) -> bytes:
        return STATE.pack(self.seq, self.t_ms, *self.pos, *self.rot, *self.vel,
                          self.speed, self.throttle, self.brake, self.reverser, self.flags)

    @classmethod
    def unpack(cls, buf, off: int = 0) -> "TrainState":
        v = STATE.unpack_from(buf, off)
        return cls(v[0], v[1], tuple(v[2:5]), tuple(v[5:8]), tuple(v[8:11]),
                   v[11], v[12], v[13], v[14], v[15])


# ---------- framing ----------

def build(ptype: PType, payload: bytes = b"", player_id: int | None = None, token: int = 0) -> bytes:
    out = HEADER.pack(MAGIC, VERSION, int(ptype), 0)
    if player_id is not None:
        out += AUTH.pack(player_id, token)
    return out + payload


@dataclass
class Packet:
    ptype: PType
    version: int
    player_id: int | None
    token: int
    payload: memoryview


NO_AUTH = {PType.HELLO, PType.WELCOME, PType.ERROR, PType.TRAIN_PUT, PType.TRAIN_LIST, PType.TRAINS,
           PType.SWITCH_PUT, PType.SWITCH_LIST, PType.SWITCHES, PType.SWITCH_WATCH, PType.SWITCH_STATUS,
           PType.SWITCH_COMPARE, PType.SWITCH_PLAN}


def parse(data: bytes) -> Packet:
    if len(data) < HEADER.size or len(data) > MAX_PACKET:
        raise ValueError("bad size")
    magic, ver, t, _ = HEADER.unpack_from(data)
    if magic != MAGIC:
        raise ValueError("bad magic")
    try:
        pt = PType(t)
    except ValueError:
        raise ValueError("unknown type")
    mv = memoryview(data)
    off = HEADER.size
    pid, tok = None, 0
    if pt not in NO_AUTH:
        if len(data) < off + AUTH.size:
            raise ValueError("short auth")
        pid, tok = AUTH.unpack_from(data, off)
        off += AUTH.size
    return Packet(pt, ver, pid, tok, mv[off:])


# ---------- payload helpers ----------

@dataclass
class Hello:
    name: str
    session: str
    route: str
    formation: str   # loco/consist identifier, e.g. "DB_BR146"
    password: str = ""
    switch_peer: int | None = None  # absent = legacy, zero = replay without a game


def pack_hello(h: Hello) -> bytes:
    body = b"".join(pack_str(x) for x in (h.name, h.session, h.route, h.formation, h.password))
    return body if h.switch_peer is None else body + QUERY.pack(h.switch_peer)


def unpack_hello(p: memoryview) -> Hello:
    off = 0
    vals = []
    for _ in range(5):
        s, off = unpack_str(p, off)
        vals.append(s)
    if off == len(p):
        return Hello(*vals)
    if len(p)-off != QUERY.size:
        raise ValueError('bad bridge id')
    return Hello(*vals, QUERY.unpack_from(p, off)[0])


def pack_error(code: ErrCode, msg: str = "") -> bytes:
    return build(PType.ERROR, struct.pack("<B", int(code)) + pack_str(msg))


def pack_player_info(pid: int, name: str, formation: str, joined: bool) -> bytes:
    return struct.pack("<IB", pid, 1 if joined else 0) + pack_str(name) + pack_str(formation)


def unpack_player_info(p: memoryview) -> tuple[int, bool, str, str]:
    pid, j = struct.unpack_from("<IB", p, 0)
    name, off = unpack_str(p, 5)
    formation, _ = unpack_str(p, off)
    return pid, bool(j), name, formation


# ---------- the room's trains ----------

# net id, track ribbon GUID, share of its length (0..1), direction (0/1); then the formation name
TRAIN = struct.Struct("<I16sdB")
GONE = "gone"  # the formation of a train that has been removed: it stays that way
# The formation ends up in a command to the game, so nothing but a short name or an asset path.
FORMATION = re.compile(r"[A-Za-z0-9_]{1,32}|/[A-Za-z0-9_/.\-]{1,63}")


@dataclass(frozen=True)
class Train:
    net: int
    formation: str
    ribbon: str  # 32 hex digits
    pos: float
    direction: int

    def valid(self) -> bool:
        return (bool(FORMATION.fullmatch(self.formation)) and len(self.ribbon) == 32
                and all(c in "0123456789ABCDEF" for c in self.ribbon)
                and 0.0 <= self.pos <= 1.0 and self.direction in (0, 1))


def pack_train(t: Train) -> bytes:
    return TRAIN.pack(t.net, bytes.fromhex(t.ribbon), t.pos, t.direction) + pack_str(t.formation)


def unpack_train(p: memoryview, off: int = 0) -> tuple[Train, int]:
    net, ribbon, pos, direction = TRAIN.unpack_from(p, off)
    formation, off = unpack_str(p, off + TRAIN.size)
    return Train(net, formation, ribbon.hex().upper(), pos, direction), off


def pack_trains(trains: list[Train]) -> list[bytes]:
    """TRAINS packets; at least one, so an empty room is answered too."""
    packets, body, count = [], b"", 0
    for t in trains:
        one = pack_train(t)
        if count == 255 or len(body) + len(one) > MAX_PACKET - 64:
            packets.append(build(PType.TRAINS, bytes([count]) + body))
            body, count = b"", 0
        body, count = body + one, count + 1
    packets.append(build(PType.TRAINS, bytes([count]) + body))
    return packets


def unpack_trains(p: memoryview) -> list[Train]:
    out, off = [], 1
    for _ in range(p[0]):
        train, off = unpack_train(p, off)
        out.append(train)
    return out


# A client only sends junctions changed by the player. Revision zero means
# nobody has changed this junction on the server yet. A retry must not undo
# another player's more recent change, even if it arrived out of order.
MAX_SWITCHES = 2048
SWITCH = struct.Struct("<16sBI")     # GUID, position, per-junction revision
QUERY = struct.Struct("<Q")
PART = struct.Struct("<QHH")         # query id, zero-based index, total
SWITCH_BATCH = (MAX_PACKET - HEADER.size - MAX_STR - 1 - QUERY.size) // SWITCH.size
PER_PART = (MAX_PACKET - HEADER.size - PART.size) // SWITCH.size
MAX_PARTS = (MAX_SWITCHES + PER_PART - 1) // PER_PART


def _switch_bytes(changes):
    return b"".join(SWITCH.pack(bytes.fromhex(guid), state, rev)
                    for guid, (state, rev) in changes)


def _switch_rows(buf, *, reply):
    if len(buf) % SWITCH.size:
        raise ValueError("short switch")
    rows = {}
    for guid, state, rev in SWITCH.iter_unpack(buf):
        key = guid.hex().upper()
        if state > 3 or key in rows or (reply and not rev):
            raise ValueError("bad switch")
        rows[key] = state, rev
    return rows


def switch_request(room, query, changes):
    if len(changes) > SWITCH_BATCH:
        raise ValueError("switch batch too large")
    kind = PType.SWITCH_PUT if changes else PType.SWITCH_LIST
    return build(kind, pack_str(room) + QUERY.pack(query) + _switch_bytes(changes.items()))


def unpack_switch_request(pkt):
    room, off = unpack_str(pkt.payload, 0)
    query, = QUERY.unpack_from(pkt.payload, off)
    rows = _switch_rows(pkt.payload[off + QUERY.size:], reply=False)
    if (not room or len(room.encode()) > MAX_STR or len(rows) > SWITCH_BATCH
            or bool(rows) != (pkt.ptype == PType.SWITCH_PUT)):
        raise ValueError("bad switch request")
    return room, query, rows


def pack_switches(query, switches):
    rows = list(switches.items())
    total = max(1, (len(rows) + PER_PART - 1) // PER_PART)
    for index in range(total):
        batch = rows[index * PER_PART:(index + 1) * PER_PART]
        yield build(PType.SWITCHES, PART.pack(query, index, total) + _switch_bytes(batch))


def unpack_switches(payload):
    query, index, total = PART.unpack_from(payload)
    if not 0 <= index < total <= MAX_PARTS:
        raise ValueError("bad switch part")
    rows = _switch_rows(payload[PART.size:], reply=True)
    if (index < total - 1 and len(rows) != PER_PART) or (total > 1 and not rows):
        raise ValueError("bad switch part size")
    return query, index, total, rows


# World polling is available before a driver joins. A watch returns the usual
# snapshot plus a short-lived challenge. Only the NEXT game read can satisfy it.
SWITCH_TTL = 4.0
WATCH = struct.Struct("<QQQB16s16s16s")   # node, request, challenge, result, overrides, layout, issue
WATCH_BATCH = (MAX_PACKET - HEADER.size - MAX_STR - 1 - WATCH.size) // SWITCH.size
STATUS = struct.Struct("<QQBBBH16s")      # request, next challenge, reason, confirmed, required, lease ms, issue
EMPTY = bytes(16)


class SwitchResult(IntEnum):
    WAIT = 0
    APPLIED = 1
    BLOCKED = 2
    UNKNOWN = 3
    STALE = 4
    MISMATCH = 5
    MISSING = 6
    LEGACY = 7
    DUPLICATE = 8


@dataclass(frozen=True)
class SwitchStatus:
    result: SwitchResult
    confirmed: int
    required: int
    lease_ms: int = 0
    issue: bytes = EMPTY

    @property
    def ready(self):
        return (self.result == SwitchResult.APPLIED and self.confirmed == self.required
                and self.required > 0 and self.lease_ms > 0)

    def describe(self):
        text = 'READY' if self.ready else 'HOLD ' + self.result.name
        issue = ' switch=' + self.issue.hex().upper() if self.issue != EMPTY else ''
        return f'{text} {self.confirmed}/{self.required}{issue}'

    def pack(self, query, challenge):
        return STATUS.pack(query, challenge, self.result, self.confirmed, self.required,
                           self.lease_ms, self.issue)


def unpack_status(data):
    if len(data) != STATUS.size:
        raise ValueError('bad switch status size')
    query, challenge, result, count, total, lease, issue = STATUS.unpack(data)
    status = SwitchStatus(SwitchResult(result), count, total, lease, issue)
    if (count > total or lease > SWITCH_TTL*1000 or (result == SwitchResult.APPLIED) != status.ready
            or (not status.ready and lease)):
        raise ValueError('inconsistent switch status')
    return query, challenge, status


def switch_digest(rows):
    """Canonical fingerprint of (GUID, actual position, revision), independent of packet order."""
    return hashlib.blake2s(_switch_bytes(sorted(rows.items())), digest_size=16).digest()


def watch_request(room, node, query, challenge, result, proof, layout, issue, changes):
    if len(changes) > WATCH_BATCH:
        raise ValueError('switch watch batch too large')
    header = WATCH.pack(node, query, challenge, result, proof, layout, issue)
    return build(PType.SWITCH_WATCH, pack_str(room) + header + _switch_bytes(changes.items()))


def unpack_watch(data):
    room, off = unpack_str(data, 0)
    node, query, challenge, result, proof, layout, issue = WATCH.unpack_from(data, off)
    changes = _switch_rows(data[off + WATCH.size:], reply=False)
    if (not room or len(room.encode()) > MAX_STR or not node or len(changes) > WATCH_BATCH
            or result > SwitchResult.UNKNOWN):
        raise ValueError('bad switch watch')
    return room, node, query, challenge, SwitchResult(result), proof, layout, issue, changes


# Sorted GUIDs are implicit. The embedded host supplies the actual list and
# recomputes the sender's full layout digest before trusting any index.
COMPARE = struct.Struct("<BH")  # still joining, number of positions (two bits each)
ALIGN = struct.Struct("<16sB")
MAX_ALIGN = 3


def compare_request(room, node, query, challenge, proof, layout, joining, states):
    if not 0 < len(states) <= MAX_SWITCHES:
        raise ValueError("bad comparison size")
    packed = bytearray((len(states) + 3) // 4)
    for i, state in enumerate(states):
        if not 0 <= state <= 3:
            raise ValueError("bad position")
        packed[i // 4] |= state << (2 * (i % 4))
    header = WATCH.pack(node, query, challenge, SwitchResult.APPLIED, proof, layout, EMPTY)
    return build(PType.SWITCH_COMPARE, pack_str(room) + header + COMPARE.pack(joining, len(states)) + packed)


def unpack_compare(data):
    _, off = unpack_str(data, 0)
    end = off + WATCH.size
    watch = unpack_watch(data[:end])
    joining, count = COMPARE.unpack_from(data, end)
    packed = data[end + COMPARE.size:]
    if (not watch[3] or watch[4] != SwitchResult.APPLIED or watch[7] != EMPTY
            or joining > 1 or not 0 < count <= MAX_SWITCHES or len(packed) != (count + 3) // 4
            or (count % 4 and packed[-1] >> (2 * (count % 4)))):
        raise ValueError("bad comparison")
    states = bytes((packed[i // 4] >> (2 * (i % 4))) & 3 for i in range(count))
    return watch, (bool(joining), states)


def pack_plan(status, query, challenge, plan):
    if status.result != SwitchResult.MISMATCH or not 0 < len(plan) <= MAX_ALIGN:
        raise ValueError("bad alignment")
    return build(PType.SWITCH_PLAN, status.pack(query, challenge) +
                 b"".join(ALIGN.pack(bytes.fromhex(g), s) for g, s in plan.items()))


def unpack_plan(data):
    query, challenge, status = unpack_status(data[:STATUS.size])
    tail = data[STATUS.size:]
    if (status.result != SwitchResult.MISMATCH or not challenge
            or not 0 < len(tail) <= MAX_ALIGN * ALIGN.size or len(tail) % ALIGN.size):
        raise ValueError("bad alignment")
    plan = {}
    for guid, target in ALIGN.iter_unpack(tail):
        key = guid.hex().upper()
        if key in plan or target > 3:
            raise ValueError("bad alignment row")
        plan[key] = target
    return query, challenge, status, plan


# The persisted TRAIN address has no time reference. A moving join uses a
# separately measured spawn end, tied to the signed odometer of a live driver.
FIX = struct.Struct("<Id")       # source STATE seq, odometer at the nose measurement
LIVE_REQUEST = struct.Struct("<QI")
LIVE_HEADER = struct.Struct("<QIIIB")  # request, net, driver, latest seq, status
LIVE_TTL = .65
FIX_TTL = 3.0


class LiveStatus(IntEnum):
    PARKED = 0
    MOVING = 1
    WAIT = 2
    CONFLICT = 3
    MISSING = 4
    HOLD = 5


@dataclass(frozen=True)
class RailFix:
    train: Train
    seq: int
    distance: float

    def pack(self):
        return FIX.pack(self.seq, self.distance) + pack_train(self.train)

    @classmethod
    def unpack(cls, data):
        seq, distance = FIX.unpack_from(data)
        train, end = unpack_train(data, FIX.size)
        if (end != len(data) or not train.valid() or train.formation in (GONE, 'clear')
                or not abs(distance) < 1e8 or not int(train.ribbon, 16)):
            raise ValueError('invalid rail fix')
        return cls(train, seq, distance)


@dataclass(frozen=True)
class LiveTrain:
    net: int
    driver: int
    seq: int
    status: LiveStatus
    fix: RailFix | None = None

    def pack(self, query):
        header = LIVE_HEADER.pack(query, self.net, self.driver, self.seq, self.status)
        return header + (self.fix.pack() if self.fix else b'')

    @classmethod
    def unpack(cls, data):
        query, net, driver, seq, status = LIVE_HEADER.unpack_from(data)
        fix = RailFix.unpack(data[LIVE_HEADER.size:]) if len(data) > LIVE_HEADER.size else None
        if (status == LiveStatus.MOVING) != bool(fix) or (fix and (not driver or net != fix.train.net)):
            raise ValueError('inconsistent live train')
        return query, cls(net, driver, seq, LiveStatus(status), fix)


# Only the nearest loaded signals. A missing signal is unknown, never "clear".
# A full observation fits a single datagram, so no partially assembled snapshots.
SIGNAL_LIMIT = 16
SIGNAL_TTL = 3.0
SIGNAL_HEADER = struct.Struct("<IB")  # sequence, count
SIGNAL_SOURCE = struct.Struct("<IIH")  # request, observer, age in ms at relay
SIGNAL_ROW = struct.Struct("<16s16shbh32s")
assert HEADER.size + AUTH.size + SIGNAL_SOURCE.size + SIGNAL_HEADER.size + SIGNAL_LIMIT * SIGNAL_ROW.size <= MAX_PACKET


@dataclass(frozen=True)
class Signal:
    ribbon: str
    guid: str
    aspect: str
    route: int
    occupation: int   # -1 unknown, 0 Clear, 1 ClearCallOn, 2 Occupied
    count: int        # -1 unavailable

    @property
    def key(self):
        return self.ribbon, self.guid

    def valid(self):
        return (all(re.fullmatch("[0-9A-F]{32}", v) and int(v, 16) for v in self.key)
                and bool(re.fullmatch("[A-Za-z0-9_]{1,32}", self.aspect))
                and -1 <= self.route <= 32767
                and ((self.occupation == self.count == -1) or
                     (self.route >= 0 and 0 <= self.occupation <= 2 and 0 <= self.count <= 32767)))


def pack_signals(seq, rows):
    if len(rows) > SIGNAL_LIMIT or len({r.key for r in rows}) != len(rows):
        raise ValueError('invalid signal batch')
    buf = bytearray(SIGNAL_HEADER.pack(seq, len(rows)))
    for r in rows:
        if not r.valid():
            raise ValueError('invalid signal')
        buf.extend(SIGNAL_ROW.pack(bytes.fromhex(r.ribbon), bytes.fromhex(r.guid), r.route,
                                   r.occupation, r.count, r.aspect.encode('ascii')))
    return bytes(buf)


def unpack_signals(payload):
    if len(payload) < SIGNAL_HEADER.size:
        raise ValueError('short signal header')
    seq, n = SIGNAL_HEADER.unpack_from(payload)
    if n > SIGNAL_LIMIT or len(payload) != SIGNAL_HEADER.size + n * SIGNAL_ROW.size:
        raise ValueError('invalid signal count')
    rows = {}
    for a, g, route, occ, count, label in SIGNAL_ROW.iter_unpack(payload[SIGNAL_HEADER.size:]):
        row = Signal(a.hex().upper(), g.hex().upper(), label.rstrip(bytes(1)).decode('ascii'), route, occ, count)
        if not row.valid() or row.key in rows:
            raise ValueError('invalid signal')
        rows[row.key] = row
    return seq, rows
