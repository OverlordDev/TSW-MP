"""Co-op bridge, one per PC: sends the loco you drive and follows independent remote trains.

  python bridge.py --serve                  on the PC that hosts
  python bridge.py --server 192.168.1.5     on the other one

Both games are started by play.cmd with the same route loaded, and the players take
different locos. Each game then moves its own, unoccupied, copy of the friend's loco:
the corresponding local vehicle for the shared server ID, or the same stock ID.

TrainState.pos here is (signed distance along the track in m, latitude, longitude).

Server trains use one Kinematic controller per local formation. --kinematic also enables
it for stock trains. Legacy effort follow can only manage one stock train at a time.
--spectate joins without occupying or transmitting a train.
"""
import argparse
import asyncio
import collections
import ctypes
import math
import os
import re
import tempfile
import sys
import time
import traceback
from pathlib import Path

if os.name == 'nt':
    import msvcrt
else:
    import fcntl

ROOT = Path(__file__).resolve().parents[1]
# A portable Python does not add the script's own folder by itself.
sys.path[:0] = [str(ROOT / 'bridge'), str(ROOT.parent / 'server')]
import watch  # noqa: E402
import world as worlds  # noqa: E402
import late_join  # noqa: E402
import chat_hud  # noqa: E402
import cab_sync  # noqa: E402
import people_sync  # noqa: E402
import drive_log  # noqa: E402
from tswmp import protocol as P  # noqa: E402
from tswmp.client import Client  # noqa: E402
from tswmp.server import MAX_PLAYERS, TswServer  # noqa: E402

SAME_SPOT = 5.0   # m: the copy may start this far from the friend's loco
SIDE = 3.0        # m: further sideways than this means another track
LOST = 35.0       # m: further apart than this and following is pointless


LOG = None  # set by main: the same lines are kept in run/bridge.log


def say(text):
    line = f"{time.strftime('%H:%M:%S')} {text}"
    print(line, flush=True)
    if LOG:
        with open(LOG, 'a', encoding='utf-8') as f:
            f.write(line + '\n')
    drive_log.note('say', line)


def training_area(point):
    # Tested near the two spawn sites. Other routes retain the old projection.
    return 51.05 < point[0] < 51.19 and 6.10 < point[1] < 6.35


def surveyed(point):
    return training_area(point) or (51.18 < point[0] < 51.43 and 7.00 < point[1] < 7.58)


def flat(a, b):
    """East/north components in metres on the local grid for short position steps."""
    lat = math.radians((a[0] + b[0]) * 0.5)
    dlon = math.radians(b[1] - a[1])
    dlat = math.radians(b[0] - a[0])
    if not (surveyed(a) and surveyed(b)):
        return dlon * 6371000 * math.cos(math.radians(a[0])), dlat * 6371000
    # WGS84 meridional and prime vertical radii at the midpoint.
    e2 = 0.0066943799901413165
    cos_lat = math.cos(lat)
    w = 1.0 - e2 * math.sin(lat)**2
    n = 6378137.0 / math.sqrt(w)
    m = n * (1.0 - e2) / w
    # Local scale of transverse Mercator in zone 32N, to second order.
    # Keep axes aligned to east/north for dot products. Grid rotation is immaterial
    # for the length of an individual step. Do not scale velocities from the game.
    a_lon = math.radians((a[1] + b[1]) * 0.5 - 9.0) * cos_lat
    grid = 0.9996 * (1.0 + 0.5 * a_lon**2 * (1.0 + e2 / (1.0 - e2) * cos_lat**2))
    return dlon * cos_lat * n * grid, dlat * m * grid


def initial_axis(vehicle, here):
    """Known direction only on the surveyed, near-straight sidings at spawn."""
    origins = {
        'E006B2E642D2A39979B223AED16FCAA4': (51.11733712108, 6.22391471067, 100.0),
        'DE0E54984E5ED2D8C451539E1A78FBF8': (51.11743854413, 6.22391193150, 65.0),
    }
    if vehicle not in origins:
        return None
    lat, lon, reach = origins[vehicle]
    east, north = flat((lat, lon), here)
    hx, hy = math.cos(0.06116), math.sin(0.06116)
    if -reach <= east*hx + north*hy <= 2 and abs(east*hy - north*hx) < 0.35:
        return hx, hy
    return None


def distance(a, b):
    return math.hypot(*flat(a, b))


def axis(line, here):
    """Where the copy looks, as flat() counts it. The game's X is grid east and its Y grid south."""
    m = re.search(r' fwd=(-?[\d.]+),(-?[\d.]+)', line)
    if not m or not surveyed(here):
        return None
    x, y = float(m[1]), float(m[2])
    if not .9 < math.hypot(x, y) < 1.1:
        return None
    # Grid north of zone 32 and true north differ by 1.4 degrees at Wuppertal.
    yaw = math.atan2(y, x) + math.radians(here[1] - 9) * math.sin(math.radians(here[0]))
    return math.cos(yaw), -math.sin(yaw)


def position(vehicle):
    got = watch.call('GET', f'get/Timetable/{vehicle}.LatLon', tries=2).get('Values')
    return (got['Lat'], got['Lon']) if got else None


def velocity(vehicle):
    return watch.value(f'Timetable/{vehicle}/RailVehiclePhysicsComponent0.Function.GetForwardsVelocity',
                       'ReturnValue')


def timed_position(vehicle):
    here = position(vehicle)
    return here, time.perf_counter()  # the game says where the train is as of its answer


async def read(vehicle):
    """(position, velocity, perf_counter at which the position was true). The velocity now and then
    answers 0.1 s later: 4 m at 140 km/h if the position were taken to be true that late."""
    (here, at), v = await asyncio.gather(asyncio.to_thread(timed_position, vehicle),
                                         asyncio.to_thread(velocity, vehicle))
    return here, v, at


class Mod:
    """The game side: commands go to run/cmd.txt, answers come from run/mod.log."""

    def __init__(self, run):
        self.run = Path(run)
        self.log = self.run / 'mod.log'
        self.lock = asyncio.Lock()

    def size(self):
        try:
            return self.log.stat().st_size
        except OSError:
            return 0

    def since(self, offset):
        try:
            with open(self.log, 'rb') as f:
                f.seek(offset)
                return f.read().decode('utf-8', 'replace')
        except OSError:
            return ''

    def write(self, name, text):
        # The game and diagnostic clients share a mailbox. Never rename another
        # writer's temporary file or leave a partial command for the game.
        with tempfile.NamedTemporaryFile('w', dir=self.run, prefix=name + '.', suffix='.tmp',
                                         delete=False) as out:
            temp = Path(out.name)
            out.write(text)
        # Never stall the other trains for 100 ms on a busy target file.
        # feed() retries the latest sample on the next frame.
        attempts = 1 if name.startswith('target-') else 20
        for _ in range(attempts):
            try:
                os.replace(temp, self.run / name)
                return True
            except PermissionError:  # the mod is reading it
                if attempts > 1:
                    time.sleep(0.005)
            except FileNotFoundError:
                return False
        temp.unlink(missing_ok=True)
        return False

    @staticmethod
    def claim(handle):
        """The OS releases this mailbox lock on close, cancellation or process exit."""
        try:
            if os.name == 'nt':
                msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
            return True
        except OSError:
            return False

    async def ask(self, command, expect, timeout=3.0):
        """Send one command, return the log line that answers it, or None."""
        async with self.lock:
            # Serialize the whole request/reply, not just os.replace. target.txt
            # is independent and continues to update while a command is pending.
            with (self.run / 'cmd.lock').open('a+b') as handle:
                deadline = time.monotonic() + timeout
                while not self.claim(handle):
                    if time.monotonic() >= deadline:
                        return None
                    await asyncio.sleep(0.025)
                return await self._request(command, expect, timeout)

    async def _request(self, command, expect, timeout):
        try:
            last = int((self.run / 'cmd.txt').read_text().split()[0])
        except (OSError, ValueError, IndexError):
            last = 0
        number, offset = last + 1, self.size()
        if self.write('cmd.txt', f'{number} {command}\n') is False:
            return None
        echo = f'> {number} {" ".join(command.split())}'
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            await asyncio.sleep(0.05)
            matched = False
            for line in self.since(offset).split('\n')[:-1]:
                if ' > ' in line:
                    if matched:
                        return None  # another command took the mailbox
                    matched = line.rstrip('\r').endswith(' ' + echo)
                    continue
                if not matched:
                    continue
                if expect in line or ' error: ' in line:
                    return line.rstrip('\r')
        return None


def game_clock():
    """ms on the clock tswkin4.dll reads: the Windows performance counter, shared by all programs."""
    count, frequency = ctypes.c_int64(), ctypes.c_int64()
    ctypes.windll.kernel32.QueryPerformanceCounter(ctypes.byref(count))
    ctypes.windll.kernel32.QueryPerformanceFrequency(ctypes.byref(frequency))
    return count.value * 1000 / frequency.value


class Peer(Client):
    def __init__(self):
        super().__init__()
        self.heard = time.monotonic()
        self.samples = collections.deque(maxlen=32)
        self.seen_seq, self.offsets, self.stamps = {}, {}, {}
        self.changed = {}  # Last actual update, never refreshed by repeated server snapshots.

    def send_state(self, st, at=None):
        """As Client's, with a finer time stamp than time.monotonic gives on Windows.
        at: time.perf_counter() when the position was true, if that was before now."""
        self.seq = (self.seq + 1) & 0xFFFFFFFF
        st.seq = self.seq
        st.t_ms = int((time.perf_counter() if at is None else at) * 1000) & 0xFFFFFFFF
        self.transmit_state(st)
        if at is not None:
            self.samples.append((at, st.pos[0]))
            drive_log.note('tx', st.seq, st.t_ms, *st.pos, st.speed, at=at * 1000)

    def datagram_received(self, data, addr):
        arrived = game_clock()
        self.heard = time.monotonic()
        super().datagram_received(data, addr)
        if len(data) <= 64:
            self.heard_pong(data, arrived)
        for pid in self.seen_seq.keys() - self.others.keys():
            for table in (self.seen_seq, self.offsets, self.stamps, self.changed):
                table.pop(pid, None)
        for pid, state in self.others.items():
            if state.seq == self.seen_seq.get(pid):
                continue
            if pid in self.seen_seq:  # require two distinct samples before binding
                self.changed[pid] = self.heard
            self.seen_seq[pid] = state.seq
            # The other PC's clock is unknown. The fastest trip of the last 10 s stands for
            # "no delay", so a state that was slow to arrive still gets its true age.
            offsets = self.offsets.setdefault(pid, collections.deque(maxlen=100))
            if offsets and abs(arrived - state.t_ms - offsets[-1]) > 60000:
                offsets.clear()  # their clock wrapped round
            offsets.append(arrived - state.t_ms)
            self.stamps[pid] = state.t_ms + min(offsets)
            drive_log.note('rx', pid, state.seq, state.t_ms, *state.pos, state.speed, at=arrived)

    @staticmethod
    def heard_pong(data, arrived):
        try:
            pkt = P.parse(data)
        except ValueError:
            return
        if pkt.ptype == P.PType.PONG:
            drive_log.pong(bytes(pkt.payload), arrived)

    def error_received(self, exc):
        pass  # nobody listening yet; the join timeout handles it


class Link:
    """Keeps one connection to the server alive, however often either side restarts."""

    def __init__(self, address, hello):
        self.address, self.hello = address, hello
        self.client = None
        self.again = False

    def restart(self):
        self.client, self.again = None, True

    async def keep(self):
        complaint = None
        while True:
            client = Peer()
            try:
                await client.join(self.address, self.hello)
            except (asyncio.TimeoutError, OSError):
                why = (f'server refused: {client.errors[-1][1] or client.errors[-1][0]}' if client.errors
                       else f'no answer from {self.address[0]}:{self.address[1]}, trying again')
                if why != complaint:
                    say(why)
                    complaint = why
                if client.transport:
                    client.transport.close()
                await asyncio.sleep(1)
                continue
            say('connected to the server')
            self.client, self.again, complaint = client, False, None
            try:
                while (not self.again and time.monotonic() - client.heard < 3
                       and not any(code == P.ErrCode.NOT_JOINED for code, _ in client.errors)):
                    client.transport.sendto(P.build(P.PType.PING, drive_log.ping(), client.pid, client.token))
                    await asyncio.sleep(0.5)
            finally:
                self.client = None
                client.bye()
                client.transport.close()
            say('reconnecting')


async def send(link, vehicle, world=None):
    """Distance is added up from position steps; the velocity only gives its sign."""
    travelled, last, then, speed = 0.0, None, 0.0, 0.0
    while True:
        await asyncio.sleep(0.1)
        here, v, at = await read(vehicle)
        if here is None or v is None:
            continue
        if last:
            step = distance(last, here)
            # a slow reply at speed covers real ground; only more than that is a jump
            if step > 5 + 1.5 * max(abs(v), abs(speed)) * min(at - then, 1.5):
                say('your loco jumped (level restarted?), starting over')
                travelled = 0.0
                link.restart()  # a new player id tells the friend to line up again
            elif abs(v) > 0.05:
                travelled += math.copysign(step, v)
            elif surveyed(here):
                # Final displacement can arrive in the sample already showing zero. And a train that
                # stands without its brake creeps: 3 mm/s made 3.3 m in 20 minutes.
                way = speed if abs(speed) > 0.05 else v
                if abs(way) > 0.0002:
                    travelled += math.copysign(step, way)
        if (world is not None and abs(v) > .05 and abs(speed) <= .05 and not world.switches.ready):
            say('WARNING: departing without switch confirmation, check the route in both games')
        last, then, speed = here, at, v
        if link.client:
            link.client.send_state(P.TrainState(pos=(travelled, *here), speed=v), at)


class Fleet:
    """One worker per vehicle. Command/response is serialized, continuous targets are independent."""

    def __init__(self, link, mod, mine, args, world):
        self.link, self.mod, self.mine, self.args, self.world = link, mod, mine, args, world
        self.workers = {}  # local vehicle -> (pid, task)

    def choose(self, client, now):
        moving, legacy = {}, {}
        for pid in sorted(client.changed):
            if pid not in client.roster or pid not in client.others:
                continue
            tag = client.roster[pid][1].partition('|')[0]
            vehicle = self.world.vehicle_of(tag)
            if not vehicle or vehicle == self.mine:
                continue
            current = self.workers.get(vehicle, (None,))[0]
            stale = now - client.changed[pid]
            if stale >= 1 and (current != pid or stale >= 5):
                continue
            # A new driver may take over a silent connection. A live incumbent keeps its train.
            multi = tag.startswith('net:') if self.args.kinematic is None else self.args.kinematic
            choices = moving if multi else legacy
            old = choices.get(vehicle)
            if old is None or (stale < 1 and (current == pid or now - client.changed[old] >= 1)):
                choices[vehicle] = pid
        if moving:
            return dict(list(moving.items())[:MAX_PLAYERS - 1])
        # Legacy effort uses global select/stop and cannot coexist with kadd.
        for vehicle in (*self.workers, *legacy):
            if vehicle in legacy:
                return {vehicle: legacy[vehicle]}
        return {}

    async def reconcile(self, client, wanted):
        retired = []
        for vehicle, (pid, task) in list(self.workers.items()):
            if wanted.get(vehicle) != pid or task.done():
                self.workers.pop(vehicle)
                task.cancel()
                retired.append(task)
        # A late kdrop from the old owner must not stop a replacement.
        for result in await asyncio.gather(*retired, return_exceptions=True):
            if isinstance(result, Exception):
                say(f'copy failed: {result!r}')
        for vehicle, pid in wanted.items():
            if vehicle not in self.workers:
                follower = Follower(self.link, self.mod, self.mine, self.args, self.world)
                task = asyncio.create_task(follower.run(client, pid, vehicle))
                self.workers[vehicle] = pid, task

    async def run(self):
        previous = None
        try:
            while True:
                client = self.link.client
                if client is not previous:
                    await self.reconcile(None, {})
                    previous = client
                if client:
                    await self.reconcile(client, self.choose(client, time.monotonic()))
                await asyncio.sleep(0.05)
        finally:
            await self.reconcile(None, {})


class Follower:
    def __init__(self, link, mod, mine, args, world=None):
        self.link, self.mod, self.mine, self.args = link, mod, mine, args
        self.world = world or worlds.World(None, mod, say)
        self.kinematic = bool(args.kinematic)
        self.tag = self.vehicle = None
        self.armed = self.halted = None
        self.retry_at = 0.0
        self.warned = None
        self.checking = None
        self.requested = False
        self.moved_by = None  # the last correction at rest

    def report(self, text):
        say(f'[{self.tag}] {text}' if self.tag else text)

    def warn(self, text):
        if text != self.warned:
            self.report(text)
            self.warned = text

    async def run(self, client, pid, vehicle):
        next_check = 0.0
        try:
            while client is self.link.client and pid in client.roster and pid in client.others:
                if self.checking and self.checking.done():
                    self.checking.result()
                    self.checking = None
                if self.halted:
                    if self.checking or not await self.released(pid):
                        await asyncio.sleep(0.2)
                        continue
                if not self.armed:
                    if self.world.vehicle_of(client.roster[pid][1].partition('|')[0]) != vehicle:
                        return
                    if time.monotonic() - client.changed[pid] < 1:
                        await self.arm(client, pid)
                    await asyncio.sleep(0.05)
                    continue
                if (self.world.vehicle_of(self.tag) != vehicle or self.vehicle != vehicle
                        or client is not self.link.client or pid not in client.others):
                    return
                self.feed(client, pid)
                if time.monotonic() >= next_check and not self.checking:
                    next_check = time.monotonic() + 0.2
                    self.checking = asyncio.create_task(self.check(client.others[pid]))
                await asyncio.sleep(0.02 if self.kinematic else 0.05)
        finally:
            # The roster can disappear just before the manager cancels this task.
            cleanup = asyncio.create_task(self.release())
            try:
                await asyncio.shield(cleanup)
            except asyncio.CancelledError:
                await cleanup
                raise

    async def release(self):
        if self.checking:
            self.checking.cancel()
            await asyncio.gather(self.checking, return_exceptions=True)
        if self.requested:
            await self.stop()
            self.report('driver has left or train changed, the copy is let go')

    async def stop(self):
        if self.kinematic:
            reply = await self.mod.ask(f'kdrop {self.vehicle}', f'kdrop: done {self.vehicle}')
            if not reply or ' error: ' in reply:
                self.warn('no confirmation of kdrop, waiting for Lua timeout')
                return False
            try:
                (Path(self.mod.run) / self.filename).unlink(missing_ok=True)
            except OSError:
                pass
        else:
            await self.mod.ask('stop', 'stop: done')
        self.requested = False
        return True

    def feed(self, client, pid):
        state = client.others[pid]
        if state.seq != self.fed:
            line = f'{state.seq} {state.pos[0] - self.base + self.shift:.3f} {state.speed:.3f}'
            if self.kinematic:
                line += f' {client.stamps[pid]:.1f}'
            if self.mod.write(self.filename, line + '\n') is not False:
                self.fed = state.seq

    async def arm(self, client, pid):
        if time.monotonic() < self.retry_at:
            return
        self.retry_at = time.monotonic() + 3
        self.armed = None
        info = client.roster.get(pid)
        if not info:
            return
        tag, _, kind = info[1].partition('|')
        vehicle = self.world.vehicle_of(tag)
        if vehicle is None:
            return self.warn("your friend's train has not appeared in your game yet")
        if vehicle == self.mine:
            return self.warn('your friend is on the same loco as you: take different ones')
        self.tag = tag
        self.kinematic = tag.startswith('net:') if self.args.kinematic is None else self.args.kinematic
        if not vehicle.isascii() or not vehicle.isalnum() or len(vehicle) > 32:
            return self.warn('invalid local vehicle id')
        self.vehicle = vehicle
        self.filename = f'target-{vehicle}.txt' if self.kinematic else 'target.txt'
        if self.kinematic and (Path(self.mod.run) / self.filename).exists():
            # The previous bridge may have died without retiring this exact controller.
            # It must never consume a new owner's first packet while alignment is pending.
            if not await self.stop():
                return
        lookup = 'kinfo' if self.kinematic else 'select'
        line = await self.mod.ask(f'{lookup} {vehicle}', lookup + ': ')
        if line is None:
            return self.warn('the mod does not answer: start the game with play.cmd and load the level')
        if ' error: ' in line:
            return self.warn('mod: ' + line.split(' error: ')[1])
        if not kind or not line.rsplit('class=', 1)[-1].strip().startswith(kind):
            return self.warn(f'your game has a different vehicle under that id, not {kind}')
        here = await asyncio.to_thread(position, vehicle)
        state = client.others.get(pid)
        if not here or not state:
            return self.warn('cannot read the position of your copy')
        gap = distance(here, state.pos[1:])
        live_base = None
        if self.kinematic and self.world.clock and tag.startswith('net:') and (
                gap > SAME_SPOT or abs(state.speed) >= .05 or int(tag[4:]) in self.world.arrivals):
            net = int(tag[4:])
            live_base = await late_join.align(self.world, client, net, pid, vehicle, here, distance)
            if live_base is None:
                self.retry_at = time.monotonic() + .4
                return self.warn('waiting for matching live position, direction and switches')
            state = client.others.get(pid)
            if not state or abs(state.speed) > self.args.max_speed - .1:
                return self.warn('moving join exceeds speed limit')
        elif gap > SAME_SPOT:
            return self.warn(f"your copy of the friend's loco is {gap:.0f} m away from the friend's: "
                             'restart the level on both PCs')
        if (self.world.vehicle_of(tag) != vehicle or self.link.client is not client
                or pid not in client.roster or client.roster[pid] != info):
            return self.warn('the server train changed while it was being selected')
        self.base = state.pos[0] if live_base is None else live_base
        self.shift, self.fed = 0.0, None
        self.feed(client, pid)
        if self.fed is None:
            return self.warn('could not write initial target')
        speed, length = self.args.max_speed, self.args.max_distance
        if not self.kinematic:  # the effort follow was never tried faster or further than this
            speed, length = min(speed, 10.0), min(length, 2000.0)
        limits = f'{speed} {length}'
        command = f'kadd {vehicle} 3600 {limits}' if self.kinematic else f'follow 3600 {self.args.gain} {limits}'
        if live_base is not None:
            command += f' {self.fed}'
        expect = f'copy {vehicle} follow: started (kinematic)' if self.kinematic else 'follow: started'
        self.requested = True
        self.offset = self.mod.size()
        line = await self.mod.ask(command, expect)
        if line and 'auto physics was on' in line:
            line = await self.mod.ask(command, expect)
        if not line or ' error: ' in line:
            if line:
                self.requested = False
            else:
                await self.stop()  # a missed reply could mean the controller actually started
            return self.warn('cannot follow: ' + (line.split(' error: ')[1] if line else 'no answer from the mod'))
        if live_base is not None:
            self.world.arrivals.discard(net)
            self.report(f'joined moving train at {state.speed * 3.6:+.1f} km/h')
        self.armed = (client, pid)
        self.anchor = self.still = self.stuck = self.last = None
        self.reported_stop = False
        self.moved_by = None
        self.heading = None
        if self.kinematic:
            self.heading = axis(line, here) or (initial_axis(vehicle, here) if gap <= 0.5 else None)
        self.warned = None
        mode = 'kinematic' if self.kinematic else 'effort'
        self.report(f"following your friend's {kind} ({mode}, {tag} -> {vehicle}) pid={pid}")

    async def halt(self, why):
        pid, self.armed = self.armed[1], None
        self.halted = {'pid': pid, 'where': None, 'checked': time.monotonic()}
        await self.stop()
        self.halted['where'] = await asyncio.to_thread(position, self.vehicle)
        self.report(f'STOPPED: {why}. Restart the level on both PCs, following resumes by itself.')

    async def released(self, pid):
        """A halt ends when either side starts over: a new friend id, or the copy back at its spawn."""
        halted = self.halted
        over = pid is not None and pid != halted['pid']
        if not over and time.monotonic() - halted['checked'] > 1:
            halted['checked'] = time.monotonic()
            here = await asyncio.to_thread(position, self.vehicle)
            over = bool(here and halted['where'] and distance(here, halted['where']) > 5)
        if over:
            self.halted, self.warned = None, None
        return over

    async def check(self, state):
        log = self.mod.since(self.offset)
        # Only consume complete lines, even when several trains write during the same frame.
        log = log[:log.rfind('\n') + 1]
        self.offset += len(log.encode('utf-8'))
        if self.kinematic:
            log = '\n'.join(line for line in log.splitlines()
                            if f'copy {self.vehicle} follow: ' in line or 'loaded Lua' in line)
        if 'follow: stopped (native: formation changed)' in log:
            return await self.halt('the consist changed during kinematic follow')
        if 'follow: stopped (native: WPH set changed)' in log:
            return await self.halt('a WPH vehicle changed mode or position within the consist')
        if 'follow: stopped (limit)' in log:
            return await self.halt('the copy reached the speed or distance limit')
        if 'follow: stopped' in log or 'follow: target disappeared' in log or 'loaded Lua' in log:
            self.report('controller lost, waiting for alignment')
            self.armed = None  # line up and start again
            return
        here, v, at = await read(self.vehicle)
        if here is None or v is None:
            return
        drive_log.note('copy', self.armed[1] if self.armed else None, self.tag, self.vehicle, *here, v,
                       round(self.shift, 4), at=at * 1000)
        if self.armed:
            client, pid = self.armed
            if pid not in client.others or time.monotonic() - client.changed[pid] > 0.8:
                return  # stale data triggers braking in Lua, not a wrong-track verdict
            state = client.others[pid]
        now, there = time.monotonic(), state.pos[1:]
        if distance(here, there) > LOST:
            return await self.halt(f'the copy is {distance(here, there):.0f} m away')
        if abs(v) > 0.5 and self.last and distance(here, self.last) < 0.02:
            self.stuck = self.stuck or now
            if now - self.stuck > 1.5:
                return await self.halt('the copy has speed but does not move (buffers?)')
        else:
            self.stuck = None
        self.last = here
        # Which way on the ground is "forwards" for this loco, learnt while it moves.
        if abs(v) > 0.2:
            if not self.anchor:
                self.anchor = here
            elif distance(self.anchor, here) > 1:
                east, north = flat(self.anchor, here)
                length = math.copysign(math.hypot(east, north), v)
                self.heading, self.anchor = (east / length, north / length), here
        else:
            self.anchor = None
        if abs(state.speed) > 0.05:
            self.moved_by = None
        # With both trains standing, the positions are exact: take out what has drifted.
        if not self.heading or abs(v) > 0.05 or abs(state.speed) > 0.05:
            self.still = None
            self.reported_stop = False
            return
        self.still = self.still or now
        if now - self.still < 2:
            return
        self.still = now
        east, north = flat(here, there)
        along = east * self.heading[0] + north * self.heading[1]
        side = abs(east * self.heading[1] - north * self.heading[0])
        if side > SIDE:
            return await self.halt(f'your copy is {side:.0f} m to the side: it is on another track')
        if self.moved_by is not None and abs(along) > abs(self.moved_by) + 0.3:
            self.report(f'the correction made it worse ({along:+.2f} m), taking it back')
            self.shift, self.fed = self.shift - self.moved_by, None
            self.heading = self.moved_by = None  # learnt again while it moves
            return
        # At rest only remove a small longitudinal residual, after the direction
        # is known and both sides have stopped. No fine adjustment across tracks.
        fine = self.kinematic and surveyed(here) and surveyed(there) and side < 0.05
        if fine and not self.reported_stop:
            self.report(f'at rest before correction: along={along:+.4f} m side={side:.4f} m '
                f'travel={state.pos[0] - self.base:+.4f} m shift={self.shift:+.4f} m')
            self.reported_stop = True
        if abs(along) > (0.015 if fine else 0.4) and abs(self.shift + along) < 10:
            self.shift, self.fed, self.moved_by = self.shift + along, None, along
            self.report(f'correcting the copy by {along:+.4f} m at rest, lateral gap {side:.4f} m')


async def own_loco(mod, wanted, allow_walking=False):
    """(vehicle id, class) of the loco this player drives."""
    complaint = None
    while True:
        if wanted == 'me':
            line = await mod.ask('me', 'me: ')
            why = ('the mod does not answer: start the game with play.cmd and load the level'
                   if line is None else 'sit down in your loco')
        else:
            line = await mod.ask(f'select {wanted}', 'select: ')
            why = 'cannot find that vehicle: is the level loaded?'
        if line and 'id=' in line:
            vehicle, kind = line.split('id=', 1)[1].split(' class=')
            return vehicle, kind
        if allow_walking and wanted == 'me' and line and 'me: none' in line:
            return None, None
        if why != complaint:
            say(why)
            complaint = why
        await asyncio.sleep(2)


async def watch_seat(mod, mine, world, tag, walking=False):
    """Change driver sessions only when the train or its binding changes."""
    while True:
        await asyncio.sleep(3)
        if await world.level() not in (None, world.expected_level):
            say('left the selected route, releasing the copy')
            return
        if mine is None and not walking:  # spectator, still watch for leaving the route
            continue
        line = await mod.ask('me', 'me: ')
        # Replay may remove and respawn the former train while the player
        # watches on foot. Keep the observer connected until a seat is occupied.
        if not line or 'id=' not in line:
            if mine is not None and world.clock and line and 'me: none' in line:
                say('left the driving seat, reconnecting on foot')
                return
            continue
        seat = line.split('id=', 1)[1].split()[0]
        if world.reference(seat) == world.mine and world.tag(seat) == tag:
            if seat != mine:
                mine = seat
                say('changed cab, keeping the same train')
            continue
        say('train or binding changed, starting over')
        return


def parse_signals(line):
    if not line or 'signals: ' not in line:
        raise ValueError('no signal sample')
    result, names = [], {}
    for record in line.split('signals: ', 1)[1].split():
        if record == '-':
            continue
        ribbon, guid, aspect, route, occ, total, label = record.split('/')
        row = P.Signal(ribbon, guid, aspect, int(route), int(occ), int(total))
        if row.valid() and row.key not in names:
            result.append(row)
            names[row.key] = label
    return result, names


def signal_difference(ours, theirs):
    shared = ours.keys() & theirs.keys()
    return len(shared), sorted(key for key in shared if ours[key] != theirs[key])


class SignalComparison:
    """Show changes only. A missing comparison must never look like agreement."""
    def __init__(self):
        self.shared = {}
        self.differences = {}

    def update(self, client, labels):
        views = client.recent_signals(current=True) if client else {}
        local = views.pop(client.pid, {}) if client else {}
        shared, differences = {}, {}
        for pid, remote in views.items():
            count, diff = signal_difference(local, remote)
            if not count:
                continue
            shared[pid] = local.keys() & remote.keys()
            keys = set(diff)
            old = self.shared.get(pid, set())
            changed = {k for k in old if (pid, k) in self.differences}
            if shared[pid] != old or keys != changed:
                say(f'signals: pid={pid} shared={count} different={len(diff)}')
            for key in diff:
                here, there = local[key], remote[key]
                details = ' '.join(f'{field}={getattr(here, field)}/{getattr(there, field)}'
                                   for field in ('aspect', 'route', 'occupation', 'count')
                                   if getattr(here, field) != getattr(there, field))
                name = f'{labels.get(key, "-")} [{key[1][:8]}]'
                differences[pid, key] = (name, details)
                if self.differences.get((pid, key)) != (name, details):
                    say(f'signals: pid={pid} signal {name} local/remote {details}')
        for pid in self.shared.keys() - shared.keys():
            say(f'signals: pid={pid} unknown (no fresh shared signals)')
        for (pid, key), (name, _) in self.differences.items():
            if pid in shared and (pid, key) not in differences:
                status = 'matched again' if key in shared[pid] else 'unknown (no longer shared)'
                say(f'signals: pid={pid} signal {name} {status}')
        self.shared, self.differences = shared, differences


async def report_signals(link, mod, world):
    # Observations only. A local dispatcher remains authoritative in its game.
    comparison = SignalComparison()
    active, previous, labels, warned = None, {}, {}, False
    while True:
        await asyncio.sleep(.65)
        client, current = link.client, world.session
        if not client or not current or not world.ready or active != (client, current):
            comparison.update(None, {})
            active, previous, labels = None, {}, {}
            if not client or not current or not world.ready:
                continue
        # Consume replies BEFORE the next request. The labels belong to that same sample.
        if active:
            comparison.update(client, labels)
        try:
            line = await mod.ask(f'signals {current}', 'signals: ', timeout=2)
            if client is not link.client or current != world.session or not world.ready:
                continue
            rows, names = parse_signals(line)
            client.send_signals(rows)
            active, labels = (client, current), names
            now = {r.key: r for r in rows}
            if not previous and now:
                say(f'signals: reporting {len(rows)} loaded signals in {world.room}')
            for key, row in now.items():
                if key in previous and previous[key] != row:
                    say(f'signal {labels[key]} [{row.guid[:8]}]: {row.aspect} route={row.route} '
                        f'occupation={row.occupation} count={row.count}')
            previous, warned = now, False
        except (OSError, ValueError) as error:
            comparison.update(None, {})
            active, previous, labels = None, {}, {}
            if not warned:
                say(f'signals: {error}, waiting for a new sample')
            warned = True


async def session(args, mod, address, world):
    """One connection for one loco."""
    if await world.level() != world.expected_level:
        say(f'waiting for {world.expected_level} (Free Roam)')
        while await world.level() != world.expected_level:
            await asyncio.sleep(2)
    mine, kind = (None, None) if args.spectate else await own_loco(mod, args.drive, bool(world.clock))
    walking = mine is None and not args.spectate
    if await world.level() not in (None, world.expected_level):
        return
    seat = mine
    if seat is not None and world.reference(seat) != seat:
        mine = world.reference(seat)
        line = await mod.ask(f'kinfo {mine}', f'kinfo: id={mine} class=')
        if not line or ' class=' not in line:
            say('waiting for the reference car of this train')
            await asyncio.sleep(1)
            return
        kind = line.split(' class=', 1)[1].strip()
    world.mine = mine
    if mine is not None:
        # Once driven locally this car is no longer an expendable replica.
        for net, anchor in world.local.items():
            if anchor == mine and net in world.tickets:
                world.tickets.pop(net)
                world.arrivals.discard(net)
                world.save()
    if walking:
        say('connected on foot, watching trains until you sit down')
    else:
        say('spectator' if mine is None else f'your loco: {kind} {mine}')
    tag = world.tag(mine) if mine is not None else None
    formation = 'spectator|none' if mine is None else f'{tag}|{kind}'
    link = Link(address, P.Hello(args.name, world.room, args.route, formation,
                                 switch_peer=world.switches.node))
    world.link = link
    fleet = Fleet(link, mod, mine, args, world)
    jobs = [link.keep(), fleet.run()]
    if world.route == 'Osten':
        jobs.append(report_signals(link, mod, world))
        if getattr(args, 'kinematic', None) is not False and not getattr(args, 'no_cab', False):
            jobs.append(cab_sync.run(fleet, say))
            jobs.append(cab_sync.share(fleet, say))
        if (getattr(args, 'kinematic', None) is not False and not getattr(args, 'no_people', False)
                and getattr(args, 'run', None)):
            jobs.append(people_sync.run(link, Path(args.run), world, say))
    if mine is not None:
        jobs.append(send(link, mine, world))
        if world.clock and tag.startswith('net:'):
            jobs.append(late_join.publish(world, link, mine))
    if args.drive == 'me' or mine is None:
        jobs.append(watch_seat(mod, seat, world, tag, walking))
    tasks = [asyncio.create_task(job) for job in jobs]
    try:
        done, _ = await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
        for task in done:
            task.result()
    finally:
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)
        world.mine = world.link = None


async def run(args):
    host, _, port = (args.server or '127.0.0.1').partition(':')
    port = int(port or args.port)
    server = ticker = None
    Path(args.run).mkdir(exist_ok=True)
    store = worlds.storage(args.run, args.route)
    store.mkdir(exist_ok=True)
    room = worlds.room_for(args.route)
    if args.serve:
        loop = asyncio.get_running_loop()
        relay = TswServer(args.max_players, store / 'server-trains.json', getattr(args, 'min_switch_peers', 1))
        kept = sum(t.formation not in (P.GONE, worlds.CLEAN) for t in relay.trains.get(room, {}).values())
        if kept:
            say(f'trains kept from last time: {kept} (train.cmd remove all takes them away)')
        server, _ = await loop.create_datagram_endpoint(lambda: relay, local_addr=(args.bind, port))
        ticker = asyncio.create_task(relay.tick_loop())
        say(f'server is listening on port {port}; give your friend the IP address of this PC')
        if args.route == 'Osten':
            say(f'switches: waiting for at least {relay.min_switch_peers} game(s) before replay departure')
    mod = Mod(args.run)
    # The loader and game IPC stay in run/. Saves and bot state belong to one map.
    (Path(args.run) / 'route.txt').write_text(args.route, encoding='ascii')
    say(f'distance model: {args.route} grid v1, room={room}')
    world, trains = worlds.World((host, port), mod, say, route=args.route), None
    world.remember_peer()
    if args.serve and args.route == 'Osten':
        relay.bind_switch_host(room, world.switches.node, lambda: world.switches.ids)
    hud = None
    if args.route == 'Osten' and args.kinematic is not False:
        world.clock = game_clock
    if getattr(args, 'record', False):
        path = drive_log.start(store / 'drives', say, role='host' if args.serve else 'guest', name=args.name,
                               route=args.route, room=room, mod_log=mod.size())
        if path:
            say(f'recording this drive: {path}')
    try:
        while True:
            try:
                watch.key()
                break
            except OSError:  # the game writes it on its first start with the HTTP API
                say('waiting for the game to start')
                await asyncio.sleep(5)
        trains = asyncio.create_task(world.run())
        if (os.name == 'nt' and not getattr(args, 'no_chat', False)
                and Path(args.run).resolve() == (ROOT / 'run').resolve()):
            hud = asyncio.create_task(chat_hud.run(world, args.name, say))
        while True:
            await session(args, mod, (host, port), world)
    finally:
        if hud:
            hud.cancel()
            await asyncio.gather(hud, return_exceptions=True)
        if trains:
            trains.cancel()
        if server:
            ticker.cancel()
            server.close()


def main():
    parser = argparse.ArgumentParser(description='TSW7 co-op bridge')
    parser.add_argument('--server', help='IP address of the hosting PC, with :port if not 27777')
    parser.add_argument('--serve', action='store_true', help='run the server here too')
    parser.add_argument('--port', type=int, default=27777)
    parser.add_argument('--max-players', type=int, choices=range(2, MAX_PLAYERS + 1), default=MAX_PLAYERS)
    parser.add_argument('--min-switch-peers', type=int, choices=range(1, MAX_PLAYERS + 1), default=1,
                        help='hosting: minimum number of games required to confirm the switches')
    parser.add_argument('--spectate', action='store_true', help='watch without transmitting a local train')
    parser.add_argument('--drive', default='me', help="your loco's id; default: the one you sit in")
    parser.add_argument('--name', help='nickname, default from nickname.txt')
    parser.add_argument('--no-chat', action='store_true', help='do not open the F6 chat overlay')
    parser.add_argument('--no-cab', action='store_true', help='disable BR 146 cab mirroring')
    parser.add_argument('--no-people', action='store_true', help='do not show the other players')
    parser.add_argument('--record', action='store_true', help='keep a drive recording for compare_drives.py')
    parser.add_argument('--route', choices=worlds.ROUTES, default='TrainingCentre')
    parser.add_argument('--bind', default='0.0.0.0', help='local address for --serve')
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument('--kinematic', action='store_true', help='use kfollow for stock trains too')
    mode.add_argument('--effort', dest='kinematic', action='store_false', help='legacy effort follow only')
    parser.set_defaults(kinematic=None)  # automatic: kinematic for server trains
    parser.add_argument('--gain', type=float, default=2.9)
    parser.add_argument('--max-speed', type=float, default=41.0)
    parser.add_argument('--max-distance', type=float, default=100000.0)
    parser.add_argument('--run', default=ROOT / 'run')
    args = parser.parse_args()
    if args.name is None:
        try:
            args.name = chat_hud.nickname(ROOT / 'nickname.txt')
        except (OSError, UnicodeError):
            args.name = 'player'
    global LOG
    Path(args.run).mkdir(exist_ok=True)
    LOG = Path(args.run) / 'bridge.log'
    if not args.serve and not args.server:
        answer = input("IP address of your friend's PC (empty if this PC hosts): ").strip()
        args.serve, args.server = not answer, answer or None
    try:
        asyncio.run(run(args))
    except KeyboardInterrupt:
        pass
    except Exception:  # keep the window open so the reason can be read
        say(traceback.format_exc())
        input('press Enter to close')


if __name__ == '__main__':
    main()
