"""Osten: tie a live distance stream to a measured spawn end, never to the saved parking spot."""
import asyncio
import math
import re
import time

from tswmp import protocol as P

MODELS = {'br146', 'class66', 'br422', 'br185x10'}
LEAD = 2.20          # spawn, identify the cars, measure and arm on the game thread
MAX_GAP = 12.       # last check in Lua, at the moment it consumes the timed target
MAX_WALK = 5000.    # replay start can be further away than a live driver's latest fix


def interpolate(samples, at):
    """Estimate signed odometer at the Lua tick from the two surrounding HTTP readings."""
    for (left, d0), (right, d1) in zip(samples, list(samples)[1:]):
        if left <= at <= right and 0 < right-left <= .45:
            return d0 + (d1-d0) * (at-left) / (right-left)
    return None


async def publish(world, link, vehicle):
    """One fix per second. Missed fixes expire independently of the persisted train table."""
    while True:
        await asyncio.sleep(1)
        client = link.client
        tag = world.tag(vehicle)
        if not client or not tag.startswith('net:') or not world.ready or vehicle != world.mine:
            continue
        net = int(tag[4:])
        t, ahead = world.trains.get(net), world.base.get(net)
        if not t or t.formation not in MODELS or ahead is None or not client.samples:
            continue
        try:
            line = await world.mod.ask(f'rail fix {vehicle} {t.ribbon} {t.pos:.9f} {t.direction} {ahead:.3f}',
                                       'rail: ')
            m = re.search(r'rail: ribbon=([A-F0-9]{32}) pos=([\d.]+) dir=([01]) ms=([\d.]+)', line or '')
            if not m:
                world.note(('fix', net), f'net:{net} waiting for a precise track address for late arrivals')
                continue
            point = P.Train(net, t.formation, m[1], float(m[2]), int(m[3]))
            stamp = float(m[4]) / 1000
            # Wait for the next reading without delaying STATE transmission.
            for _ in range(20):
                if client.samples and client.samples[-1][0] >= stamp:
                    break
                await asyncio.sleep(.02)
            d = interpolate(client.samples, stamp)
            if (d is None or client is not link.client or not point.valid() or world.mine != vehicle
                    or world.local.get(net) != vehicle or world.trains.get(net, t).formation != t.formation):
                continue
            client.send_fix(P.RailFix(point, client.seq, d))
            world.said.pop(('fix', net), None)
        except (OSError, ValueError) as why:
            world.note(('fix', net), f'net:{net} rail fix unavailable: {why}')


def sample(client, report, clock):
    """Require the named driver's current stream, at least as new as the queried server sample."""
    pid = report.driver
    state = client.others.get(pid)
    if (not state or client.roster.get(pid, ('',''))[1].partition('|')[0] != f'net:{report.net}'
            or pid not in client.changed or pid not in client.stamps
            or (state.seq - report.seq) & 0xffffffff >= 0x80000000
            or time.monotonic() - client.changed[pid] > .45):
        return None
    age = (clock() - client.stamps[pid]) / 1000
    if not (-.05 <= age <= .35 and abs(state.speed) <= 40.9):
        return None
    if report.status == P.LiveStatus.PARKED:
        if abs(state.speed) >= .05:
            return None
    elif not report.fix or not abs(state.pos[0] - report.fix.distance) < MAX_WALK:
        return None
    return state, max(age, 0.)


async def lookup(world, train, expected=None):
    """No response, ambiguous owner or old trajectory means wait, never spawn from disk."""
    client = world.link and world.link.client
    if not client:
        return None
    report = await client.live_train(train.net)
    if not report or report.net != train.net or world.link is None or world.link.client is not client:
        return None
    if report.status == P.LiveStatus.PARKED and expected is None:
        return report
    parked = report.status == P.LiveStatus.PARKED and expected and train.net in world.tickets
    if (not world.switches.ready or train.formation not in MODELS
            or (not parked and (report.status != P.LiveStatus.MOVING or not report.fix
                                or report.fix.train.formation != train.formation))
            or (expected is not None and expected != report.driver)):
        world.note(('join', train.net), f'net:{train.net} waiting for live track data ({report.status.name})')
        return None
    # A WELCOME can precede the initial roster or the first two snapshots.
    for _ in range(10):
        if not world.link or world.link.client is not client:
            return None
        if sample(client, report, world.clock):
            return report
        await asyncio.sleep(.025)
    return None


async def spawn_point(world, train):
    """Walk the actual track graph in the train's frame, accounting for reversed ribbons."""
    client = world.link and world.link.client
    report = await lookup(world, train)
    if not report:
        return None
    if report.status == P.LiveStatus.PARKED:
        return train, False
    point = report.fix.train
    reading = sample(client, report, world.clock)
    if not reading:
        return None
    st, age = reading
    travel = st.pos[0] - report.fix.distance + st.speed * (age + LEAD)
    step = -travel if point.direction else travel
    line = await world.mod.ask(f'shift {point.ribbon} {point.pos:.9f} {step:.3f}', 'shift: ')
    m = re.search(r'shift: ribbon=([0-9A-F]{32}) pos=([\d.]+) flip=([01])', line or '')
    if not m or not world.link or world.link.client is not client or not world.switches.ready:
        return None
    if not sample(client, report, world.clock):
        return None
    target = P.Train(train.net, train.formation, m[1], float(m[2]), point.direction ^ int(m[3]))
    if not target.valid() or not int(target.ribbon, 16):
        return None
    world.say(f'net:{train.net} joining in motion, driver={report.driver} v={st.speed:+.2f} m/s '
              f'track offset={travel:+.2f} m')
    return target, True


async def align(world, client, net, pid, vehicle, here, distance):
    """Return the driver's odometer at the local anchor, or refuse an uncertain join."""
    train = world.trains.get(net)
    ahead = world.base.get(net)
    if not train or ahead is None or not abs(ahead) <= 25:
        return None
    report = await lookup(world, train, pid)
    if not report or not world.link or world.link.client is not client:
        return None
    checked = time.monotonic()
    here_ms = world.clock()
    parked = report.status == P.LiveStatus.PARKED
    origin = train if parked else report.fix.train
    line = await world.mod.ask(f'rail align {vehicle} {origin.ribbon} {origin.pos:.9f} {origin.direction}',
                               'rail: ')
    m = re.search(r'rail: along=(-?[\d.]+) off=([\d.]+) v=(-?[\d.]+) ms=([\d.]+)', line or '')
    if not m or not float(m[2]) < .35:
        return None
    local_v, measured = float(m[3]), float(m[4])
    if parked:
        # A bridge restart restores the receipt for an existing copy. A driver
        # who hasn't moved since reconnect has no moving fix. Use the saved end
        # only as an independent direction/track check, never as a motion target.
        reading = sample(client, report, world.clock)
        if (not reading or not world.switches.ready or not world.link or world.link.client is not client
                or world.local.get(net) != vehicle or world.trains.get(net) != train
                or net not in world.tickets or not -.02 <= (world.clock()-measured)/1000 < .45
                or abs(local_v) >= .02 or abs(float(m[1])-ahead) > .35
                or not distance(here, reading[0].pos[1:]) <= .25):
            return None
        return reading[0].pos[0]
    base = report.fix.distance + float(m[1]) - ahead
    # If spawned slightly ahead, wait until the leader almost reaches this point.
    # Use the fresh state each time, including its direction, never a fixed delay.
    predicted_here = base + local_v * (here_ms-measured)/1000
    for _ in range(115):
        reading = sample(client, report, world.clock)
        if (not reading or not world.switches.ready or not world.link or world.link.client is not client
                or world.local.get(net) != vehicle or world.trains.get(net, train).formation != train.formation):
            return None
        state, age = reading
        duration = (world.clock() - measured) / 1000
        if not -.02 <= duration < 2.4 or not math.isfinite(base) or not abs(local_v) <= 41:
            return None
        current = base + local_v * duration
        raw = state.pos[0] - current
        gap = raw + state.speed * age
        if abs(local_v) < .1 and gap * state.speed < 0 and abs(gap) > max(.15, abs(state.speed)*.10):
            await asyncio.sleep(.02)
            continue
        # Cross-check the game's independent lat/lon, including on a replay
        # whose start address may be on the other side of a junction.
        if time.monotonic() - checked > .55:
            # The train may have changed owners, lost its fix or lost a
            # switch confirmation while this copy was waiting ahead.
            report = await lookup(world, train, pid)
            if not report or world.link.client is not client:
                return None
            checked = time.monotonic()
            continue
        if not abs(distance(here, state.pos[1:]) - abs(state.pos[0] - predicted_here)) <= 2.5:
            return None
        if abs(gap) > MAX_GAP - 2 or abs(raw) > 25:
            if (abs(local_v) < .02 and abs(gap) > MAX_GAP and gap * state.speed >= 0
                    and net in world.tickets):
                await world.replace_distant(net, vehicle)
            return None
        return current
    return None
