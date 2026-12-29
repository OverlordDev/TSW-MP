"""The trains that live on the server: whoever joins gets them put in the same places.

The server keeps model + address on the track (ribbon, share of its length, direction). The game
gives every spawned vehicle its own id, so each PC keeps a table: net id on the server -> vehicle
here. The bridge runs this by itself. By hand:

  python world.py --server 127.0.0.1                                  pull the trains into the game
  python world.py --server 127.0.0.1 --put br146 <ribbon> <pos> <dir>  add one without the game
  train.cmd add class66                                               put one beside you, for everyone
  train.cmd remove [all]                                              take the one beside you away

The server decides what stands on the track: as soon as it has a train, the ones the level starts
with are taken away without asking. A server with no trains leaves the level as it is. The address
of the train I drive is kept up to date.
"""
import argparse
import asyncio
import json
import random
import re
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(ROOT / 'bridge'), str(ROOT.parent / 'server')]
from tswmp import protocol as P  # noqa: E402
from switch_sync import SwitchSync  # noqa: E402
import late_join  # noqa: E402

LEVEL = 'TrainingCentreMap'
# Keep existing Training Centre saves and the original room name unchanged.
ROUTES = {'TrainingCentre': (LEVEL, 'coop'), 'Osten': ('WuppertalMap', 'coop-osten')}


def storage(run, route):
    if route not in ROUTES:
        raise ValueError('unsupported route: ' + str(route))
    return Path(run) / 'osten' if route == 'Osten' else Path(run)


def room_for(route):
    return ROUTES[route][1]


SAME_TRAIN = 16.0  # m: a vehicle this near the address is the train itself (its middle is half a length off)
CLEAR = 30.0       # m: as in spawn.lua
RETRY = 30.0       # s: before trying a place again
CHECK = 10.0       # s: how often a placed train is looked for again
FOLLOW = 5.0       # s: how often the address of the train I drive is brought up to date
MOVED = 2.0        # m: less than this is not worth telling while the train is on the move
STOOD = 0.05       # m: a standing train is told to this: a copy is placed from the address
CLEAN = 'clear'    # a room entry that is no train: the level's own trains are taken away
GONE = P.GONE      # a train that has been removed from the server
REACH = 50.0       # m: train.cmd remove takes the server train this near the player, no farther
PLACE_LOST = 'cannot tell which track your train is on here (a switch?): the server keeps the last sure place, drive on'
PLACE_FOUND = 'the place of your train is saved again'


class World(asyncio.DatagramProtocol):
    def __init__(self, address, mod, say, room=None, route='TrainingCentre'):
        self.route, self.expected_level = route, ROUTES[route][0]
        room = room or room_for(route)
        self.address, self.mod, self.say, self.room = address, mod, say, room
        self.switches = SwitchSync(room, mod, say)
        self.link = self.clock = None  # enabled by the Osten bridge, including on foot
        self.preparing = set()
        self.arrivals = set()
        self.tickets = {}   # net -> [unique request, model, predicted spawn address ...]
        self.relocated = {}  # cap automatic replacements per map
        self.lost = False  # the place of my train is not known just now
        self.transport = None
        self.trains = {}   # net -> Train, as the server has them
        self.local = {}    # net -> vehicle id in this game
        self.doors = {}    # vehicle id -> cab_sync.Doors, what this game shows on a BR 146
        self.own_cab = None  # (vehicle id, controls, when) of the player's own BR 146
        self.people = {}   # who -> (when, Person): the other players, kept over my own reconnects
        self.near = {}     # vehicle id -> its latest controls: the BR 146s a hand here can reach
        self.members = {}  # net -> ordered local IDs for multi-car trains, reference car first
        self.unsent = {}   # net -> Train added here, until the server lists it
        self.retry, self.seen, self.said, self.missed = {}, {}, {}, {}
        # The table outlives the program: a train that has been driven away is not at its address
        # any more, and only the id says it is still here.
        # base: net -> metres from the address to the vehicle as placed, counted the way the train faces
        self.was = {}  # net -> the id it had before we stopped seeing it
        self.looked = {}  # net -> metres from the address at the last look
        self.base, self.session, self.cleared = {}, None, None
        self.mine, self.counted, self.ready, self.moved_at = None, None, False, 0.0
        self.table = getattr(mod, 'run', None) and storage(mod.run, route) / 'trains.json'
        try:
            saved = json.loads(self.table.read_text(encoding='utf-8'))
            self.local = {int(net): str(vehicle) for net, vehicle in saved['local'].items()}
            self.base = {int(net): float(metres) for net, metres in saved['base'].items()}
            self.session, self.cleared = saved['session'], saved['cleared']
            for key, rec in saved.get('tickets', {}).items():
                net = int(key)
                if (len(rec) == 5 and re.fullmatch('[0-9a-f]{24}', rec[0]) and
                        P.Train(net, *rec[1:]).valid() and rec[1] in late_join.MODELS):
                    self.tickets[net] = rec
                    self.arrivals.add(net)
            for key, ids in saved.get('members', {}).items():
                net = int(key)
                if (isinstance(ids, list) and len(ids) > 1 and self.local.get(net) == ids[0]
                        and all(isinstance(v, str) and re.fullmatch('[0-9A-F]{32}', v) and int(v, 16) for v in ids)
                        and len(ids) == len(set(ids))):
                    self.members[net] = tuple(ids)
        except (AttributeError, KeyError, OSError, TypeError, ValueError):
            pass
        self.seen = dict.fromkeys(self.local, float('-inf'))  # look for these at once
        self.written = self.state()

    def remember_peer(self):
        """Use the same confirmation slot after a map load or process restart."""
        folder = storage(self.mod.run, self.route)
        folder.mkdir(parents=True, exist_ok=True)
        peer_file = folder / 'switch-peer.txt'
        if not peer_file.exists():
            peer_file.write_text(str(self.switches.node), encoding='ascii')
        self.switches.node = int(peer_file.read_text(encoding='ascii'))
        if not 0 < self.switches.node < 2**64:
            raise ValueError('invalid switch peer ID')

    def state(self):
        result = {'local': self.local, 'base': self.base, 'session': self.session, 'cleared': self.cleared}
        if self.tickets:
            result['tickets'] = self.tickets
        if self.members:
            result['members'] = self.members
        return json.dumps(result)

    def save(self):
        if self.table and self.state() != self.written:
            try:
                self.table.parent.mkdir(exist_ok=True)
                content = self.state()
                tmp = self.table.with_suffix('.json.tmp')
                tmp.write_text(content, encoding='utf-8')
                tmp.replace(self.table)
                self.written = content
            except OSError:
                pass

    def forget(self):
        """The level is gone, and every id with it."""
        if self.switches.timer:
            self.switches.show('HOLD map changed')
        self.switches = SwitchSync(self.room, self.mod, self.say, self.switches.node)
        self.preparing.clear()
        self.arrivals.clear()
        self.tickets.clear()
        self.relocated.clear()
        self.local.clear()
        self.members.clear()
        self.base.clear()
        self.retry.clear()
        self.was.clear()
        self.looked.clear()
        self.counted, self.ready = None, False

    # ----- network -----
    def connection_made(self, transport):
        self.transport = transport

    def datagram_received(self, data, addr):
        try:
            packet = P.parse(data)
            if packet.version != P.VERSION:
                return
            if packet.ptype in (P.PType.SWITCH_STATUS, P.PType.SWITCH_PLAN):
                self.switches.receive_status(packet.payload, packet.ptype == P.PType.SWITCH_PLAN)
                return
            if packet.ptype == P.PType.SWITCHES:
                self.switches.receive(packet.payload)
                return
            if packet.ptype != P.PType.TRAINS:
                return
            for train in P.unpack_trains(packet.payload):
                if not train.valid():
                    continue
                pending = self.unsent.get(train.net)
                if pending and pending.formation == GONE and train.formation != GONE:
                    continue  # the server has not heard of the removal yet
                self.trains[train.net] = train
                self.unsent.pop(train.net, None)
        except Exception:  # a damaged packet is not worth a word
            pass

    def error_received(self, exc):
        pass  # no server yet

    def ask_server(self):
        room = P.pack_str(self.room)
        for train in list(self.unsent.values()):
            self.transport.sendto(P.build(P.PType.TRAIN_PUT, room + P.pack_train(train)))
        self.transport.sendto(P.build(P.PType.TRAIN_LIST, room))

    async def open(self):
        loop = asyncio.get_running_loop()
        await loop.create_datagram_endpoint(lambda: self, remote_addr=self.address)

    # ----- ids for the bridge -----
    def reference(self, vehicle):
        """Use the same physical end on all PCs, even for a driver in the rear cab."""
        for net, ids in self.members.items():
            if vehicle in ids and self.local.get(net) == ids[0]:
                return ids[0]
        return vehicle

    def tag(self, vehicle):
        """What to call this vehicle when telling the friend which one is being driven."""
        anchor = self.reference(vehicle)
        return next((f'net:{net}' for net, mine in self.local.items() if mine == anchor), vehicle)

    def vehicle_of(self, tag):
        """The vehicle in this game for a friend's tag; None while it has not appeared."""
        if not tag.startswith('net:'):
            return tag
        if not tag[4:].isascii() or not tag[4:].isdigit():
            return None
        net = int(tag[4:])
        train = self.trains.get(net)
        if train is None or train.formation in (CLEAN, GONE):
            return None
        if net in self.preparing or (net in self.tickets and net not in self.base):
            return None
        return self.local.get(net)

    # ----- the game -----
    def note(self, key, text):
        if self.said.get(key) != text:
            self.said[key] = text
            self.say(text)

    async def level(self):
        # The same Wuppertal map also hosts timetables and scenarios.
        request = 'level osten' if self.route == 'Osten' else 'level'
        line = await self.mod.ask(request, 'level: ')
        if not line or 'error: ' in line or 'level: ' not in line:
            return None
        return line.split('level: ', 1)[1].strip() or None

    async def standing(self, vehicle):
        return await self.mod.ask(f'trains {vehicle}', f'trains: {vehicle}', timeout=2) is not None

    async def spawn(self, formation, ribbon, pos, direction):
        """IDs of all cars, starting at the spawn end. A single ID is valid for old mods."""
        line = await self.mod.ask(f'spawn {formation} {ribbon} {pos:.6f} {direction}', 'spawned:', timeout=12)
        return self.spawn_ids(formation, line)

    def spawn_ids(self, formation, line):
        got = re.search(r'spawned: id=([0-9A-F]{32})', line or '')
        if not got:
            why = (line.split(' error: ', 1)[-1].split('spawned: ', 1)[-1]
                   if line else 'no new vehicle seen')
            self.note('spawn', f'could not place {formation}: {why}')
            return None
        packed = re.search(r' cars=(\S+)', line)
        ids = tuple(packed.group(1).split(',')) if packed else (got.group(1),)
        wanted = {'br422': 4, 'br185x10': 11, 'br146': 1, 'class66': 1}.get(formation)
        if (ids[0] != got.group(1) or len(set(ids)) != len(ids) or (wanted and len(ids) != wanted)
                or not all(re.fullmatch('[0-9A-F]{32}', uid) and int(uid, 16) for uid in ids)):
            self.note('spawn', 'incomplete train, check mod version and active vehicles')
            return None
        return ids

    def bind(self, net, ids):
        self.local[net], self.seen[net] = ids[0], time.monotonic()
        self.members.pop(net, None)
        if len(ids) > 1:
            self.members[net] = ids

    async def moving_copy(self, net, train):
        # Journal the request before issuing it. If the response is lost we
        # only ask for its receipt, even after a bridge restart.
        if net in self.tickets:
            ticket, *args = self.tickets[net]
            if args[0] != train.formation:
                return
            target = P.Train(net, *args)
            command = f'receipt {ticket}'
        else:
            target = train
            ticket = f'{random.getrandbits(96):024x}'
            self.tickets[net] = [ticket, train.formation, train.ribbon, train.pos, train.direction]
            self.save()
            if self.table and self.written != self.state():
                self.tickets.pop(net)
                return self.note(net, 'cannot save placement request')
            command = (f'spawn {train.formation} {train.ribbon} {train.pos:.9f} '
                       f'{train.direction} moving {ticket}')
        line = await self.mod.ask(command, 'spawned:', timeout=8)
        if line and 'spawned: refused ' in line:
            self.tickets.pop(net, None)
            self.save()
            return self.note(net, line)
        ids = self.spawn_ids(train.formation, line)
        if not ids:
            return self.note(net, f'net:{net} awaiting placement receipt, no second spawn')
        if any(self.tag(uid).startswith('net:') for uid in ids):
            return self.note(net, f'net:{net} vehicle already bound')
        self.preparing.add(net)
        self.arrivals.add(net)
        self.bind(net, ids)
        self.base.pop(net, None)
        self.save()
        try:
            await self.measure(net, target)
            self.save()
        finally:
            self.preparing.discard(net)

    async def replace_distant(self, net, vehicle):
        # Only a copy made by moving_copy can be retired, never an original.
        # Lua checks the actual consist, driver, distance, speed and controller.
        if (net not in self.tickets or self.local.get(net) != vehicle or self.mine
                or self.relocated.get(net, 0) >= 2 or not self.switches.ready
                or time.monotonic() < self.retry.get(('retire',net), 0)):
            return
        ticket = self.tickets[net][0]
        ids = self.members.get(net, (vehicle,))
        self.retry['retire',net] = time.monotonic() + 3
        line = await self.mod.ask(f"retire {ticket} {','.join(ids)}", 'retired:', timeout=6)
        if (not line or not line.endswith(f'retired: {ticket} gone')
                or self.local.get(net) != vehicle):
            return self.note(('retire',net), f'net:{net} distant copy retained, waiting for safe alignment')
        self.relocated[net] = self.relocated.get(net, 0) + 1
        for table in (self.local, self.members, self.base, self.tickets, self.retry, self.seen):
            table.pop(net, None)
        self.arrivals.discard(net)
        self.save()
        self.say(f'net:{net} empty distant copy retired, requesting a fresh live position')

    async def place(self, net, train):
        if net in self.local or time.monotonic() < self.retry.get(net, 0):
            return
        if net in self.tickets:
            return await self.moving_copy(net, train)
        if self.clock:
            choice = await late_join.spawn_point(self, train)
            if not choice or self.trains.get(net, train).formation != train.formation:
                return
            train, moving = choice
            if moving:
                # Spawn checks occupancy on the same tick; don't use a stale 'at'.
                return await self.moving_copy(net, train)
        self.retry[net] = time.monotonic() + RETRY
        line = await self.mod.ask(f'at {train.ribbon} {train.pos:.6f}', 'at: ')
        got = re.search(r'nearest=([\d.]+)m (\S+)', line or '')
        if not got:
            return self.note(net, f'cannot look at the place of {train.formation}')
        gap, there = float(got.group(1)), got.group(2)
        # Only the vehicle that was this train before: a neighbouring track is this close too.
        if gap <= SAME_TRAIN and there == self.was.get(net):
            ids = self.members.get(net, (there,))
            self.say(f'{train.formation} from the server is already standing there')
        elif gap < CLEAR:
            return self.note(net, f'{train.formation}: its place is taken by something {gap:.0f} m away')
        else:
            ids = await self.spawn(train.formation, train.ribbon, train.pos, train.direction)
            if not ids:
                return
            self.say(f'{train.formation} from the server is on the track')
        self.bind(net, ids)
        await self.measure(net, train)

    async def along(self, vehicle, train):
        """Metres along the track from the train's address to the vehicle, or None."""
        line = await self.mod.ask(f'where {vehicle} {train.ribbon} {train.pos:.6f}', 'where: ')
        got = re.search(r'along=(-?[\d.]+)', line or '')
        return got and float(got.group(1))

    async def measure(self, net, train):
        metres = await self.along(self.local[net], train)
        if metres is not None:
            self.base[net] = -metres if train.direction else metres

    def sure(self, known):
        """Say when the place of my train stops being known, and when it is known again."""
        if known == self.lost:
            self.say(PLACE_FOUND if known else PLACE_LOST)
            self.lost = not known

    async def follow(self):
        """Keep the server's address of the train I drive where the train is, for who joins later."""
        if time.monotonic() < self.moved_at:
            return
        self.moved_at = time.monotonic() + FOLLOW
        for net, vehicle in list(self.local.items()):
            train = self.trains.get(net)
            if vehicle != self.mine or net not in self.base or not train or train.formation == GONE:
                continue
            metres = await self.along(vehicle, train)
            got = None
            if metres is not None:
                sign = -1 if train.direction else 1
                gone = metres - sign * self.base[net]  # along the address's ribbon
                stood = abs(metres - self.looked.get(net, float('inf'))) < STOOD
                self.looked[net] = metres
                if abs(gone) <= (STOOD if stood else MOVED):
                    self.sure(True)
                    continue
                line = await self.mod.ask(f'shift {train.ribbon} {train.pos:.6f} {gone:.2f}', 'shift: ')
                got = re.search(r'ribbon=([0-9A-F]{32}) pos=([\d.]+) flip=([01])', line or '')
            if got:
                facing = train.direction ^ int(got.group(3))
            else:  # the walk from the old address did not get there: ask for the track beside me
                line = await self.mod.ask(f'locate {vehicle} {train.ribbon} {train.pos:.6f} '
                                          f'{train.direction} {self.base[net]:.2f}', 'locate: ')
                got = re.search(r'ribbon=([0-9A-F]{32}) pos=([\d.]+) dir=([01])', line or '')
                if not got:
                    self.sure(False)
                    continue
                facing = int(got.group(3))
            self.sure(True)
            moved = P.Train(net, train.formation, got.group(1), float(got.group(2)), facing)
            if moved.valid():  # if this is lost, the next look sends it again
                self.transport.sendto(P.build(P.PType.TRAIN_PUT, P.pack_str(self.room) + P.pack_train(moved)))

    async def settled(self):
        """True once the level is loaded and its vehicles have stopped appearing."""
        line = await self.mod.ask('count', 'count: ')
        got = re.search(r'count: vehicles=(\d+) session=(\S+)', line or '')
        if not got:
            return False
        count, session = int(got.group(1)), got.group(2)
        if session != self.session:
            self.forget()
            self.session = session
        if not self.ready:
            self.ready, self.counted = count == self.counted, count
        return self.ready

    async def clear(self):
        keep = ','.join(uid for n, v in self.local.items() for uid in self.members.get(n, (v,))) or '-'
        line = await self.mod.ask(f'clear {keep}', 'cleared:', timeout=180)
        if line and 'cleared:' in line:
            self.cleared = self.session
            self.say(line.split(' ', 1)[1])
        else:
            why = line.split(' error: ', 1)[1] if line else 'no answer'
            self.note('clear', f'could not take the old trains away: {why}')

    async def add(self, formation):
        """Put a new train where the game would put one beside the player, and tell the server."""
        if not re.fullmatch(P.FORMATION, formation) or formation == GONE:
            return self.say(f'not a train name: {formation!r}')
        if formation == CLEAN:
            if not any(t.formation == CLEAN for t in self.trains.values()):
                net = random.getrandbits(32)
                self.trains[net] = self.unsent[net] = P.Train(net, CLEAN, '0' * 32, 0.0, 0)
            return self.say('from now on only trains from the server stand in this room')
        line = await self.mod.ask('near 25', 'near: ')
        got = re.search(r'ribbon=([0-9A-F]{32}) pos=([\d.]+) dir=([01]) .*nearest=([\d.]+)m', line or '')
        if not got:
            return self.say('no track found beside you: stand next to a free track')
        ribbon, pos, direction = got.group(1), float(got.group(2)), int(got.group(3))
        if float(got.group(4)) < CLEAR:
            return self.say('the track beside you is taken: walk to an empty one')
        ids = await self.spawn(formation, ribbon, pos, direction)
        if not ids:
            return
        net = random.getrandbits(32)
        train = P.Train(net, formation, ribbon, pos, direction)
        self.trains[net] = self.unsent[net] = train
        self.bind(net, ids)
        await self.measure(net, train)
        self.say(f'{formation} added: your friend will get it too')

    def drop(self, net):
        self.trains[net] = self.unsent[net] = P.Train(net, GONE, '0' * 32, 0.0, 0)

    async def remove(self, everything):
        """Remove from the server the train beside the player, or every one of them."""
        live = [net for net, train in self.trains.items() if train.formation != GONE]
        if everything:
            for net in live:
                self.drop(net)
            return self.say('the server is empty now: the level trains come back after a level restart')
        nearest = None
        for net, vehicle in list(self.local.items()):
            if net not in live:
                continue
            for uid in self.members.get(net, (vehicle,)):
                line = await self.mod.ask(f'trains {uid}', f'trains: {uid}', timeout=2)
                got = re.search(r'from_player=([\d.]+)m', line or '')
                if got and (not nearest or float(got.group(1)) < nearest[0]):
                    nearest = float(got.group(1)), net
        if not nearest or nearest[0] > REACH:
            return self.say(f'no train from the server within {REACH:.0f} m of you: walk up to it')
        formation = self.trains[nearest[1]].formation
        self.drop(nearest[1])
        self.say(f'{formation} removed from the server: it goes for your friend too')

    async def take(self, net, vehicle):
        """The train was removed from the server: take this game's copy off the track."""
        if time.monotonic() < self.retry.get(('take', net), 0):
            return
        line = await self.mod.ask(f'remove {vehicle}', 'removed:', timeout=8)
        if line and ('is gone' in line or 'no vehicle with id' in line):
            del self.local[net]
            self.members.pop(net, None)
            self.arrivals.discard(net)
            self.tickets.pop(net, None)
            self.base.pop(net, None)
            return self.say('a train removed from the server is off the track')
        self.retry['take', net] = time.monotonic() + 5.0
        why = line.split(' error: ', 1)[1] if line and ' error: ' in line else 'it is still there'
        self.note(('take', net), f'could not take a removed train away yet: {why}')

    def request(self):
        path = storage(self.mod.run, self.route) / 'add.txt'
        try:
            wanted = path.read_text(encoding='utf-8', errors='replace').split()
            path.unlink()
        except OSError:
            return None
        return ' '.join(wanted[:2]) or None

    async def step(self):
        wanted = self.request()
        if wanted and wanted.split() == ['remove', 'all']:
            await self.remove(True)  # needs only the server's list: works from the menus too
            wanted = None
        level = await self.level()
        if level is None:
            return  # the game is busy or not running: that says nothing about the trains
        if level != self.expected_level:
            self.forget()
            if wanted:
                self.say(f'load {self.expected_level} in Free Roam first, then ask again')
            return
        if not await self.settled():
            if wanted:  # ask again on the next step
                (storage(self.mod.run, self.route) / 'add.txt').write_text(wanted, encoding='utf-8')
            return
        await self.poll_switches()
        if wanted:
            verb, *rest = wanted.split()
            if verb != 'remove':
                await self.add(verb)
            elif rest in ([], ['all']):
                await self.remove(bool(rest))
            else:
                self.say('train.cmd remove takes nothing or "all"')
        # Osten opens with a cleared timetable. Never delete unrelated stock there.
        if self.route == 'Osten':
            self.cleared = self.session
        # Training Centre replaces its default roster when the room has trains.
        if self.cleared != self.session and any(t.formation != GONE for t in self.trains.values()):
            await self.clear()
            if self.cleared != self.session:
                return  # not on top of the old trains
        await self.follow()
        for net, train in list(self.trains.items()):
            if train.formation == CLEAN:
                continue
            vehicle = self.local.get(net)
            if train.formation == GONE:
                if vehicle:
                    await self.take(net, vehicle)
                continue
            if vehicle:
                if net in self.tickets and net not in self.base:
                    await self.measure(net, P.Train(net, *self.tickets[net][1:]))
                    continue
                if time.monotonic() - self.seen[net] < CHECK:
                    continue
                if await self.standing(vehicle):
                    self.seen[net], self.missed[net] = time.monotonic(), 0
                    continue
                if net in self.tickets:
                    # An unanswered IPC call is not evidence a live car disappeared.
                    continue
                self.missed[net] = self.missed.get(net, 0) + 1
                if self.missed[net] < 2:  # one lost answer must not put a second copy on the track
                    continue
                if self.clock:
                    # If the roster says the driver is moving, the original
                    # spot may now be far away. Never infer absence from two
                    # timeouts and then spawn a duplicate at that new spot.
                    missing = True
                    for uid in self.members.get(net, (vehicle,)):
                        reply = await self.mod.ask(f'kinfo {uid}', 'kinfo: ')
                        if not reply or f'no vehicle with id {uid}' not in reply:
                            missing = False
                            break
                    if not missing:
                        continue
                self.was[net] = self.local.pop(net)  # the level was restarted
                self.retry.pop(net, None)
            await self.place(net, train)

    async def poll_switches(self):
        if self.transport and self.ready:
            try:
                await self.switches.poll(self.transport, self.session)
            except Exception as error:
                self.switches.show('HOLD switch poll failed')
                self.note('switches', f'cannot sync switches: {error!r}')

    async def run(self, period=2.0):
        await self.open()
        try:
            while True:
                self.ask_server()
                # Poll switches between slower train checks, including when on foot.
                # Lua verifies the session again on every read and every throw.
                deadline = time.monotonic() + period
                while self.ready and self.switches.ids and deadline - time.monotonic() > 0.6:
                    await asyncio.sleep(0.4)
                    await self.poll_switches()
                await asyncio.sleep(max(0, deadline - time.monotonic()))
                try:
                    await self.step()
                    self.save()
                except Exception as error:  # trains from the server must never stop the co-op itself
                    self.note('step', f'trains from the server: {error!r}')
        finally:
            self.transport.close()


async def put(address, train, room):
    """Add a train on the server without a game; True once the server lists it."""
    world = World(address, None, print, room)
    await world.open()
    world.unsent[train.net] = train
    for _ in range(10):
        world.ask_server()
        await asyncio.sleep(0.2)
        if train.net in world.trains:
            break
    world.transport.close()
    return train.net in world.trains


def main():
    parser = argparse.ArgumentParser(description='TSW7 trains from the server')
    parser.add_argument('--server', default='127.0.0.1')
    parser.add_argument('--port', type=int, default=27777)
    parser.add_argument('--room', help='custom server room')
    parser.add_argument('--route', choices=ROUTES, default='TrainingCentre')
    parser.add_argument('--run', default=ROOT / 'run')
    parser.add_argument('--put', nargs=4, metavar=('FORMATION', 'RIBBON', 'POS', 'DIR'))
    args = parser.parse_args()
    args.room = args.room or room_for(args.route)
    host, _, port = args.server.partition(':')
    address = (host, int(port or args.port))
    if args.put:
        formation, ribbon, pos, direction = args.put
        train = P.Train(random.getrandbits(32), formation, ribbon.upper(), float(pos), int(direction))
        if not train.valid():
            parser.error('usage: --put <formation> <32 hex digits> <pos 0..1> <0|1>')
        ok = asyncio.run(put(address, train, args.room))
        print('added' if ok else 'the server did not take it')
        return
    import bridge
    try:
        world = World(address, bridge.Mod(args.run), bridge.say, args.room, args.route)
        world.remember_peer()
        asyncio.run(world.run())
    except KeyboardInterrupt:
        pass


if __name__ == '__main__':
    main()
