"""Reference client: used by tests and as a spec for the in-game (UE4SS/HTTP API) bridge."""
from __future__ import annotations

import asyncio
import struct
import time
import secrets

from . import protocol as P
from . import chat, cab, people


class Client(asyncio.DatagramProtocol):
    def __init__(self):
        self.transport = None
        self.pid = None
        self.token = 0
        self.seq = 0
        self.welcome = asyncio.get_event_loop().create_future()
        self.others: dict[int, P.TrainState] = {}
        self.roster: dict[int, tuple[str, str]] = {}
        self.errors: list[tuple[int, str]] = []
        self.t0 = time.monotonic()
        self.gate = None
        self.switch_permit = 0
        self.live_queries = {}
        self.chat_query = None
        self.signal_query = 0
        self.signal_sent = 0.
        self.signal_views = {}  # observer -> (request, sample time, rows), for this connection
        self.cabs = {}  # driver -> (received, motion sequence, net, full values)
        self.loose = {}  # net -> (revision, last touch taken, values)
        self.people = {}  # who -> (received, Person)

    def connection_made(self, t):
        self.transport = t

    def datagram_received(self, data, addr):
        try:
            pkt = P.parse(data)
        except ValueError:
            return
        p = pkt.payload
        if pkt.ptype == P.PType.WELCOME and not self.welcome.done():
            self.pid, self.token, hz, n = struct.unpack_from("<IIBB", p, 0)
            self.welcome.set_result((hz, n))
        elif pkt.ptype == P.PType.CHAT_PAGE:
            if (not self.chat_query or pkt.version != P.VERSION or pkt.player_id != self.pid
                    or pkt.token != self.token):
                return
            q, cursor, number, future = self.chat_query
            try:
                page = chat.Page.unpack(p)
            except (ValueError, IndexError, struct.error):
                return
            if (page.query == q and page.number == number and page.event >= cursor
                    and (not page.kind or page.event > cursor) and not future.done()):
                future.set_result(page)
        elif pkt.ptype == P.PType.LIVE_REPLY:
            if pkt.version != P.VERSION or pkt.player_id != self.pid or pkt.token != self.token:
                return
            try:
                query, report = P.LiveTrain.unpack(p)
            except (ValueError, IndexError, struct.error):
                return
            out = self.live_queries.get((query, report.net))
            if out and not out.done():
                out.set_result(report)
        elif pkt.ptype == P.PType.SWITCH_VERDICT:
            if (not self.gate or pkt.version != P.VERSION or pkt.player_id != self.pid
                    or pkt.token != self.token):
                return
            try:
                query, challenge, status = P.unpack_status(p)
            except ValueError:
                return
            expected, future = self.gate
            if query == expected and bool(challenge) == status.ready and not future.done():
                future.set_result((status, challenge))
        elif pkt.ptype == P.PType.CAB_STATE:
            if (pkt.version != P.VERSION or pkt.player_id != self.pid or pkt.token != self.token
                    or len(p) != cab.SOURCE.size + cab.FRAME.size):
                return
            source, = cab.SOURCE.unpack_from(p)
            try:
                seq, net, values = cab.unpack(p[cab.SOURCE.size:])
            except ValueError:
                return
            old = self.cabs.get(source)
            if (source == self.pid or self.roster.get(source, ('', ''))[1] != cab.formation(net)
                    or (old and not 0 < ((seq - old[1]) & 0xffffffff) < 0x80000000)):
                return
            self.cabs[source] = (time.monotonic(), seq, net, values)
        elif pkt.ptype == P.PType.PERSON_AT:
            if pkt.version != P.VERSION or pkt.player_id != self.pid or pkt.token != self.token:
                return
            try:
                who, person = people.unpack_told(p)
            except (ValueError, struct.error):
                return
            now = time.monotonic()
            old = self.people.get(who)
            # After a pause any number is good: their game may have been started again.
            if not old or now - old[0] > 1 or people.newer(person.seq, old[1].seq):
                self.people[who] = now, person
        elif pkt.ptype == P.PType.CAB_SHARED:
            if pkt.version != P.VERSION or pkt.player_id != self.pid or pkt.token != self.token:
                return
            try:
                net, revision, taken, values = cab.unpack_shared(p)
            except ValueError:
                return
            old = self.loose.get(net)
            if not old or revision >= old[0]:  # a reordered older answer must not undo a newer one
                self.loose[net] = revision, max(taken, old[1] if old else 0), values
        elif pkt.ptype == P.PType.SIGNALS:
            if (pkt.version != P.VERSION or pkt.player_id != self.pid or pkt.token != self.token
                    or len(p) < P.SIGNAL_SOURCE.size or not self.signal_sent):
                return
            request, source, age = P.SIGNAL_SOURCE.unpack_from(p)
            when = self.signal_sent - age / 1000
            if (request != self.signal_query or time.monotonic() - when >= P.SIGNAL_TTL
                    or (source != self.pid and source not in self.roster)):
                return
            try:
                seq, rows = P.unpack_signals(p[P.SIGNAL_SOURCE.size:])
            except ValueError:
                return
            if source == self.pid and (seq != request or age != 0):
                return
            self.signal_views[source] = (request, when, rows)
        elif pkt.ptype == P.PType.SNAPSHOT:
            n = p[0]
            off = 1
            for _ in range(n):
                pid = struct.unpack_from("<I", p, off)[0]
                off += 4
                state = P.TrainState.unpack(p, off)
                old = self.others.get(pid)
                # Reordered broadcasts and duplicates must not refresh an idle train.
                if old is None or 0 < ((state.seq - old.seq) & 0xFFFFFFFF) < 0x80000000:
                    self.others[pid] = state
                off += P.STATE.size
        elif pkt.ptype == P.PType.PLAYER_INFO:
            pid, joined, name, form = P.unpack_player_info(p)
            if joined:
                self.roster[pid] = (name, form)
            else:
                self.roster.pop(pid, None)
                self.others.pop(pid, None)
                self.signal_views.pop(pid, None)
                self.cabs.pop(pid, None)
        elif pkt.ptype == P.PType.ERROR:
            self.errors.append((p[0], P.unpack_str(p, 1)[0]))

    async def join(self, addr, hello: P.Hello, timeout=2.0):
        loop = asyncio.get_running_loop()
        await loop.create_datagram_endpoint(lambda: self, remote_addr=addr)
        self.transport.sendto(P.build(P.PType.HELLO, P.pack_hello(hello)))
        return await asyncio.wait_for(self.welcome, timeout)

    def send_state(self, st: P.TrainState):
        self.seq = (self.seq + 1) & 0xFFFFFFFF
        st.seq = self.seq
        st.t_ms = int((time.monotonic() - self.t0) * 1000) & 0xFFFFFFFF
        self.transmit_state(st)

    def transmit_state(self, st):
        suffix = P.QUERY.pack(self.switch_permit) if self.switch_permit else b''
        self.transport.sendto(P.build(P.PType.STATE, st.pack() + suffix, self.pid, self.token))

    def send_fix(self, fix):
        self.transport.sendto(P.build(P.PType.RAIL_FIX, fix.pack(), self.pid, self.token))

    async def live_train(self, net, timeout=.35):
        query = secrets.randbits(64)
        key = query, net
        future = self.live_queries[key] = asyncio.get_running_loop().create_future()
        try:
            self.transport.sendto(P.build(P.PType.LIVE_QUERY, P.LIVE_REQUEST.pack(*key),
                                          self.pid, self.token))
            return await asyncio.wait_for(future, timeout)
        except asyncio.TimeoutError:
            return None  # Silence is not a parked train.
        finally:
            self.live_queries.pop(key, None)

    async def check_switches(self, timeout=.45):
        """One departure check. Neither a cached verdict nor a late reply can authorize a start."""
        if self.gate:
            raise RuntimeError('switch check already pending')
        query, future = secrets.randbits(64), asyncio.get_running_loop().create_future()
        self.gate = query, future
        self.switch_permit = 0
        sent = time.monotonic()
        try:
            self.transport.sendto(P.build(P.PType.SWITCH_GATE, P.QUERY.pack(query), self.pid, self.token))
            status, permit = await asyncio.wait_for(future, timeout)
            if status.ready and time.monotonic() - sent >= status.lease_ms/1000:
                return P.SwitchStatus(P.SwitchResult.STALE, 0, status.required)
            self.switch_permit = permit
            return status
        except asyncio.TimeoutError:
            return P.SwitchStatus(P.SwitchResult.UNKNOWN, 0, 0)
        finally:
            self.gate = None

    async def chat_sync(self, cursor, number=0, text='', timeout=.65):
        """Retry with the same number and cursor after a lost reply."""
        if self.chat_query:
            raise RuntimeError('one outstanding chat poll per client')
        query = secrets.randbits(64)
        payload = chat.request(query, cursor, number, text)
        future = asyncio.get_running_loop().create_future()
        self.chat_query = query, cursor, number, future
        try:
            self.transport.sendto(P.build(P.PType.CHAT_SYNC, payload, self.pid, self.token))
            return await asyncio.wait_for(future, timeout)
        finally:
            self.chat_query = None

    def send_cab(self, net, values):
        self.transport.sendto(P.build(P.PType.CAB_REPORT, cab.pack(self.seq, net, values),
                                      self.pid, self.token))

    def send_person(self, person):
        self.transport.sendto(P.build(P.PType.PERSON, person.pack(), self.pid, self.token))

    def send_touch(self, net, number=0, changes=None):
        self.transport.sendto(P.build(P.PType.CAB_TOUCH, cab.pack_touch(net, number, changes or {}),
                                      self.pid, self.token))

    def send_signals(self, rows):
        self.signal_query = (self.signal_query + 1) & 0xffffffff
        payload = P.pack_signals(self.signal_query, rows)
        self.signal_sent = time.monotonic()
        self.transport.sendto(P.build(P.PType.SIGNAL_REPORT, payload, self.pid, self.token))

    def recent_signals(self, *, current=False):
        """current restricts comparisons to replies to the same report, even after packet loss."""
        now = time.monotonic()
        return {pid: rows for pid, (query, when, rows) in self.signal_views.items()
                if now - when < P.SIGNAL_TTL and (not current or query == self.signal_query)}

    def bye(self):
        self.transport.sendto(P.build(P.PType.BYE, b"", self.pid, self.token))
