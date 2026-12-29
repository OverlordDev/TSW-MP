"""Mirror the two cabs of the player's BR 146 on active, unoccupied kinematic copies.

Driving controls go from the driver to the copies (run). Doors, windows, blinds, lights and wipers
belong to everybody near the train, and the last change wins (share).
"""
import asyncio
import re
import time

import drive_log
from tswmp import cab


def parse(line, vehicle):
    prefix = f'cabread: {vehicle} '
    if not line or prefix not in line:
        return None
    data = line.split(prefix, 1)[1].strip()
    if not re.fullmatch(r'[0-9]{1,5}(,[0-9]{1,5}){41}', data):
        return None
    values = tuple(map(int, data.split(',')))
    return values if cab.valid(values) else None


def target(fleet, client, pid, now):
    frame = client.cabs.get(pid)
    if not frame or now - frame[0] >= cab.TTL or now - client.changed.get(pid, -1e10) >= cab.TTL:
        return
    _, seq, net, values = frame
    state = client.others.get(pid)
    if not state or ((state.seq - seq) & 0xffffffff) > 24:
        return  # wait for the motion packet if the cab packet arrived first
    world = fleet.world
    tag = f'net:{net}'
    vehicle = world.vehicle_of(tag)
    train = world.trains.get(net)
    if (not vehicle or vehicle in (fleet.mine, world.mine) or not train or train.formation != 'br146'
            or client.roster.get(pid, ('', ''))[1] != cab.formation(net)
            or sum(form.partition('|')[0] == tag for _, form in client.roster.values()) != 1):
        return
    owner, task = fleet.workers.get(vehicle, (None, None))
    if owner == pid and not task.done():
        return vehicle, task, values


async def run(fleet, say):
    world, mod, link = fleet.world, fleet.mod, fleet.link
    previous = None
    sent, applied, warnings = None, {}, {}
    while True:
        await asyncio.sleep(.20)
        client, session = link.client, world.session
        if not client or not world.ready or not session:
            continue
        if previous != (client, session):
            previous, sent = (client, session), None
            applied.clear()
            warnings.clear()
        try:
            mine = fleet.mine
            if mine and mine == world.mine and link.hello.formation.endswith('|' + cab.MODEL):
                tag = world.tag(mine)
                if tag.startswith('net:') and world.vehicle_of(tag) == mine:
                    net = int(tag[4:])
                    if link.hello.formation == cab.formation(net):
                        line = await mod.ask(f'cabread {mine}', f'cabread: {mine} ', timeout=.7)
                        values = parse(line, mine)
                        if client is not link.client or session != world.session:
                            continue
                        if values is not None:
                            client.send_cab(net, values)
                            if values != sent:
                                drive_log.note('cab_tx', net, values)
                            if not sent:
                                say(f'cab: sending net:{net} controls={len(values)-values.count(cab.MISSING)}')
                            sent = values
                            world.own_cab = mine, values, time.monotonic()
                        elif sent is not False:
                            sent = False
                            say('cab: waiting for local driver controls')

            for pid in list(applied):
                if pid not in client.cabs:
                    del applied[pid]
            for pid in list(client.cabs):
                if client is not link.client or session != world.session:
                    break
                now = time.monotonic()
                item = target(fleet, client, pid, now)
                if not item:
                    continue
                vehicle, task, values = item
                if vehicle in world.near:  # share() looks after those; far away the driver's cab will do
                    values = (cab.MISSING,) * cab.LOOSE + values[cab.LOOSE:]
                    item = vehicle, task, values
                old, last = applied.get(pid, (None, -1e10))
                if old == item and now - last < 1.0:
                    continue
                csv = ','.join(map(str, values))
                prefix = f'cabapply: {vehicle} '
                reply = await mod.ask(f'cabapply {vehicle} {csv}', prefix, timeout=.7)
                if reply and prefix in reply:
                    matched = reply.split('matched=')[-1].strip()
                    if old != item:
                        drive_log.note('cab_rx', pid, values, matched)
                    expected = len(values) - values.count(cab.MISSING)
                    fine = matched == str(expected)
                    if not old or warnings.get(pid) != (fine or matched):
                        say(f'cab: copy pid={pid} matched={matched}/{expected}')
                    warnings[pid] = fine or matched
                    applied[pid] = (item, now)
                elif warnings.get(pid) != 'waiting':
                    warnings[pid] = 'waiting'
                    say(f'cab: waiting for active kinematic copy pid={pid}')
        except (OSError, ValueError, RuntimeError) as exc:
            if warnings.get(None) != str(exc):
                warnings[None] = str(exc)
                say(f'cab: sample skipped ({exc})')



def nearby(line):
    """{vehicle: its doors and lights} from the answer to cabnear; None if there was no answer."""
    if not line or 'cabnear: ' not in line:
        return None
    found = {}
    for part in line.partition('cabnear: ')[2].split():
        vehicle, _, data = part.partition('/')
        values = parse(f'cabread: {vehicle} {data}', vehicle)
        if values:
            found[vehicle] = values
    return found


class Doors:
    """What this game shows on one BR 146, and what of the server's answer was already acted on.

    A door is only ever told to open or to close and then moves by itself, so its entry in seen is
    where it is going. Anything else is a position.
    """
    SETTLE = .6    # a control just set by us may still be moving; what it shows after that counts
    CLICK = 1.2    # it may also have clicked into its place while the friend still turns his: wait for his next
    TURN = .5      # a door told to close may still be seen opening
    TRAVEL = 2.0   # by then it has arrived, or the game refused

    def __init__(self, values):
        self.raw = [None if v == cab.MISSING else v for v in values[:cab.LOOSE]]
        self.seen = [v if i >= cab.DOORS or v in (0, 10000) else None for i, v in enumerate(self.raw)]
        self.acted = [None] * cab.LOOSE
        self.set_at = [-1e10] * cab.LOOSE

    def look(self, values, now):
        """{control: value} changed here by hand since the last look."""
        changes = {}
        for i, v in enumerate(values[:cab.LOOSE]):
            if v == cab.MISSING:
                continue
            old, self.raw[i] = self.raw[i], v
            since = now - self.set_at[i]
            if i < cab.DOORS:
                if old is None or (v == old and v not in (0, 10000)):
                    continue
                going = v if v == old else 10000 if v > old else 0
                if going == self.seen[i] or since < (self.TRAVEL if v == old else self.TURN):
                    continue
                if self.seen[i] is not None or v != old:
                    changes[i] = going
                self.seen[i] = going
            else:
                if since < self.SETTLE:
                    continue
                if since < self.CLICK and v == old and self.seen[i] is not None and abs(v - self.seen[i]) > 1:
                    continue
                before, self.seen[i] = self.seen[i], v
                if before is not None and abs(v - before) > 1:
                    changes[i] = v
        return changes

    def wanted(self, values, mine):
        """What the server has, this game has not, and nobody here is changing right now."""
        want = {}
        for i, v in enumerate(values):
            if v == cab.MISSING or v == self.acted[i] or i in mine or self.seen[i] is None:
                continue
            if abs(v - self.seen[i]) <= 1:
                self.acted[i] = v
            else:
                want[i] = v
        return want

    def done(self, want, now):
        for i, v in want.items():
            self.seen[i] = self.acted[i] = v
            self.set_at[i] = now


class Shared:
    """Doors, windows, blinds, lights and wipers of every BR 146 a player here can reach.

    What somebody here changed by hand goes to the server until it is taken; what the server has
    and this game has not is applied. The last change wins, also over the driver: the game keeps
    naming a player the driver long after they left the cab, and a friend at the door has hands too.
    Only trains near the player count: the game need not keep the cab of a distant one.
    world.doors outlives a connection, so a door opened while sitting down is not lost.
    """
    HOLD = 2.0  # what moves while a copy is taken over or let go is not a hand

    def __init__(self, fleet, say):
        self.fleet, self.say = fleet, say
        self.world, self.mod, self.link = fleet.world, fleet.mod, fleet.link
        self.client = self.session = None
        self.number, self.pending = 0, {}      # net -> (number, {control: value}) not taken yet
        self.asked, self.retry, self.warned = {}, {}, {}
        self.drivers, self.hold = {}, {}
        self.peek_at, self.missed = -1e10, 0

    def trains(self):
        """{net: vehicle} of the single BR 146s here."""
        return {net: vehicle for net, vehicle in self.world.local.items()
                if (train := self.world.trains.get(net)) and train.formation == 'br146'}

    def current(self, client):
        return client is self.link.client and self.session == self.world.session

    def connect(self, client):
        """Numbers belong to a connection; what was not taken yet goes out again under a new one."""
        self.client, self.session, self.number = client, self.world.session, 0
        self.peek_at = -1e10
        self.world.near = {}
        for memory in (self.asked, self.retry, self.warned):
            memory.clear()
        for net, (_, changes) in list(self.pending.items()):
            self.number += 1
            self.pending[net] = self.number, changes
        for vehicle in self.world.doors.keys() - self.world.local.values():
            del self.world.doors[vehicle]

    def warn(self, about, text, reply):
        why = (reply or 'no answer').split(' error: ')[-1].strip()[-90:]
        if self.warned.get(about) != why:
            self.warned[about] = why
            self.say(f'doors: {text} ({why})')

    def send(self, client, net, vehicle, now):
        number, changes = self.pending.get(net, (0, {}))
        got, doors = client.loose.get(net), self.world.doors.get(vehicle)
        if not number and got and doors and vehicle in self.world.near:
            # The server knows nothing about these yet: number 0 only fills the gaps.
            changes = {i: v for i, v in enumerate(doors.seen) if v is not None and got[2][i] == cab.MISSING}
        client.send_touch(net, number, changes)
        self.asked[net] = now

    async def read(self, client, now):
        """The controls within reach: the other trains from cabnear, the player's own from run()."""
        world, own = self.world, self.world.own_cab
        mine = {own[0]: own[1]} if own and own[0] == self.fleet.mine and now - own[2] < 1.5 else {}
        others = set(self.trains().values()) - {self.fleet.mine}
        if others and now - self.peek_at >= (1.0 if self.fleet.mine else .25):  # a driver's own readings come first
            self.peek_at = now
            line = await self.mod.ask('cabnear', 'cabnear: ', timeout=.7)
            near = nearby(line)
            if not self.current(client):
                return
            if near is None:
                self.peek_at = time.monotonic() + 1.75  # leave the mailbox to the others
                self.warn('near', 'cannot be read here', line)
                self.missed += 1
                if self.missed < 3:
                    return mine.keys()  # one busy moment is no reason to forget what was seen
            else:
                self.warned.pop('near', None)
                self.missed = 0
            world.near = {**(near or {}), **mine}
            return world.near.keys() | others | mine.keys()
        if mine:
            world.near = {**{v: c for v, c in world.near.items() if v in others}, **mine}
        elif not others:
            world.near = {}
        return mine.keys()

    async def step(self, now):
        client, world = self.link.client, self.world
        if not client or not world.ready or not world.session:
            return
        if (client, world.session) != (self.client, self.session):
            self.connect(client)
        fresh = await self.read(client, now)
        if fresh is None:
            return
        trains = self.trains()
        for net in self.pending.keys() - trains.keys():
            del self.pending[net]
        now = time.monotonic()
        for net, vehicle in trains.items():
            driver = next((pid for pid, (_, form) in client.roster.items() if form.partition('|')[0] == f'net:{net}'), None)
            if self.drivers.get(net) != driver:
                self.drivers[net], self.hold[net] = driver, now + self.HOLD
            if vehicle in fresh:
                self.look(client, net, vehicle, now)
        for net, vehicle in trains.items():
            if vehicle in world.near and now >= self.retry.get(net, -1e10):
                await self.take(client, net, vehicle, now)
                if not self.current(client):
                    return
            if now - self.asked.get(net, -1e10) >= (.25 if net in self.pending else 1.0):
                self.send(client, net, vehicle, now)

    def look(self, client, net, vehicle, now):
        values, doors = self.world.near.get(vehicle), self.world.doors.get(vehicle)
        if values is None:
            self.world.doors.pop(vehicle, None)  # compare with the server afresh on coming back
        elif doors is None or (vehicle != self.fleet.mine and now < self.hold.get(net, -1e10)):
            self.world.doors[vehicle] = Doors(values)
        elif changes := doors.look(values, now):
            self.number += 1
            self.pending[net] = self.number, {**self.pending.get(net, (0, {}))[1], **changes}
            drive_log.note('door_tx', net, changes)
            self.send(client, net, vehicle, now)

    async def take(self, client, net, vehicle, now):
        got, doors = client.loose.get(net), self.world.doors.get(vehicle)
        if not got or not doors:
            return
        _, taken, values = got
        number, mine = self.pending.get(net, (0, {}))
        if number and taken >= number:
            del self.pending[net]
            mine = {}
        want = doors.wanted(values, mine)
        if not want:
            return
        prefix = f'cabset: {vehicle} '
        csv = ','.join(str(want.get(i, cab.MISSING)) for i in range(cab.LOOSE))
        reply = await self.mod.ask(f'cabset {vehicle} {csv}', prefix, timeout=.7)
        if not reply or prefix not in reply:
            self.retry[net] = now + 1.0
            return self.warn(net, f'net:{net} not changed here yet', reply)
        self.warned.pop(net, None)
        doors.done(want, time.monotonic())
        drive_log.note('door_rx', net, want, reply.split(prefix)[1].strip())


async def share(fleet, say):
    shared, problem = Shared(fleet, say), None
    while True:
        await asyncio.sleep(.1)
        try:
            await shared.step(time.monotonic())
            problem = None
        except (OSError, ValueError, RuntimeError) as exc:
            if str(exc) != problem:
                problem = str(exc)
                say(f'doors: skipped ({exc})')
