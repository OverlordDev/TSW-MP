"""A friend made of your own run: drive once, then watch a second train repeat it.

  tools\\bot.cmd record  sit in a train from the server, stand, drive, stop: it is saved by itself
  tools\\bot.cmd play    stand up: your train goes back to the start and drives the run by itself

Needs play.cmd running on the hosting PC. Record with only one driver in the room.
By hand:
  python replay.py record run.jsonl
  python replay.py play run.jsonl
  python replay.py fleet 7=one.jsonl 9=two.jsonl --route Osten  (preplaced, distinct tracks)

With a train the level starts with (not one from the server) it works as it did before: restart
the level, then play, and the recorded loco is moved. Either way the position of the moving copy
is compared with the recording.
"""
import argparse
import asyncio
import bisect
import json
import math
import random
import time
from pathlib import Path

import bridge as link
from bridge import P, Peer, distance, position, say, worlds

ROOT = Path(__file__).resolve().parents[1]
STILL = 0.05   # m/s: slower than this is standing
SETTLE = 15.0  # s to stand before driving: the server's address of the train is then exact (world.py tells
#              the last metres at its second look after the stop, and it looks every 7 s or so)
DONE = 20.0    # s of standing after the drive: the run is over, and the address has caught up
FAST = 39.0    # m/s (140 km/h): the copy is stopped above 41, and overshoots a little while catching up


def keep_log(args):
    """What the bot says is also in run\\bot.log, to be read after its window is gone."""
    link.LOG = Path(args.run) / 'bot.log'


def server_of(args):
    host, _, port = args.server.partition(':')
    return host, int(port or 27777)


async def join(args, formation):
    end, told = time.monotonic() + 15, False  # a bot whose window was closed holds its place for 10 s
    while True:
        peer = Peer()
        try:
            await peer.join(server_of(args), P.Hello('replay', worlds.room_for(args.route), args.route, formation, switch_peer=0))
            return peer
        except asyncio.TimeoutError:
            peer.transport.close()
            full = any(code == P.ErrCode.SESSION_FULL for code, _ in peer.errors)
            if not full or time.monotonic() > end:
                raise SystemExit('the server is full: is a friend connected?' if full else
                                 f'the server did not accept us: {peer.errors or "no answer: is play.cmd running?"}')
        if not told:
            say('the server is full, waiting a moment')
            told = True
        await asyncio.sleep(1)


def ping(peer):
    peer.transport.sendto(P.build(P.PType.PING, b'replaypp', peer.pid, peer.token))


async def server_trains(address, route):
    """net -> Train, as the server has them."""
    listing = worlds.World(address, None, say, route=route)
    await listing.open()
    for _ in range(10):
        listing.ask_server()
        await asyncio.sleep(0.2)
        if listing.trains:
            break
    listing.transport.close()
    return listing.trains


async def tell(address, route, train):
    if not await worlds.put(address, train, worlds.room_for(route)):
        raise SystemExit('the server does not answer')


def gone(net):
    return P.Train(net, P.GONE, '0' * 32, 0.0, 0)


def at(train):
    return {'ribbon': train.ribbon, 'pos': train.pos, 'direction': train.direction}


def place_unknown(args):
    """True while the link says it cannot tell where the train I drive is."""
    said = Bridge(args.run, args.route).since(0)
    said = said[max(0, said.rfind('distance model:')):]  # what the link said since it was started
    return said.rfind(worlds.PLACE_LOST) > said.rfind(worlds.PLACE_FOUND)


def write_run(path, rows, train):
    temp = Path(f'{path}.tmp')
    temp.write_text(''.join(json.dumps(row) + '\n' for row in [*rows, train]))
    temp.replace(path)


# ----- recording -----
async def record(args):
    peer = await join(args, 'recorder|none')
    say('waiting for your train: sit in it')
    start, seen, count, beat = time.monotonic(), None, 0, 0.0
    end = start + args.seconds
    out = None
    try:
        while time.monotonic() < end:
            await asyncio.sleep(0.02)
            if time.monotonic() - beat > 1:
                beat = time.monotonic()
                ping(peer)
            for pid, state in list(peer.others.items()):
                info = peer.roster.get(pid)
                if len(peer.others) > 1:
                    raise SystemExit('record with just one active driver')
                if not info or state.seq == seen:
                    continue
                if not out and info[1].startswith('net:'):
                    return await record_train(args, peer, pid)
                if not out:
                    out = open(args.file, 'w')
                    say('recording: drive now, Ctrl+C when finished')
                seen, count = state.seq, count + 1
                out.write(json.dumps({'t': round(time.monotonic() - start, 3), 'formation': info[1],
                                      'pos': state.pos, 'speed': state.speed}) + '\n')
                out.flush()
    finally:
        peer.bye()
        if out:
            out.close()
            say(f'saved {count} states to {args.file}')


async def record_train(args, peer, pid):
    """A train from the server: note where it starts and ends, and stop by itself."""
    keep_log(args)
    formation = peer.roster[pid][1]
    tag, _, kind = formation.partition('|')
    net = int(tag[4:])
    seen, beat, began = None, 0.0, time.monotonic()

    async def states():
        nonlocal seen, beat
        while time.monotonic() - began < args.seconds:
            await asyncio.sleep(0.02)
            if time.monotonic() - beat > 1:
                beat = time.monotonic()
                ping(peer)
            info = peer.roster.get(pid)
            if not info or info[1] != formation:
                raise SystemExit('the link started over (another train? level restarted?): record again')
            state = peer.others.get(pid)
            if state and state.seq != seen:
                seen = state.seq
                yield state

    say('stand still for a moment')
    still = None
    async for state in states():
        now = time.monotonic()
        still = (still or now) if abs(state.speed) < STILL else None
        if still and now - still >= args.settle:
            break
    start = (await server_trains(server_of(args), args.route)).get(net)
    if not start or start.formation == P.GONE:
        raise SystemExit('the server does not have this train')
    if place_unknown(args):  # the run would start wherever the server last was sure of the train
        raise SystemExit('the server does not know where your train is (a switch?): nothing recorded, '
                         'roll on a little, stop and start the recording again')
    say(f'DRIVE now, up to 140 km/h. Then stop and stand for {args.done:.0f} s: it saves by itself')
    rows, moving, t0 = [], [], None
    async for state in states():
        now = time.monotonic()
        # the sender's clock, not the time of arrival: the link's jitter is not part of the drive
        t0 = state.t_ms if t0 is None else t0
        t = (((state.t_ms - t0 + 0x80000000) & 0xFFFFFFFF) - 0x80000000) / 1000
        if rows and t <= rows[-1]['t']:
            continue  # overtaken by a newer one on the way
        rows.append({'t': t, 'formation': formation, 'pos': state.pos, 'speed': state.speed})
        if abs(state.speed) >= STILL:
            moving.append((len(rows) - 1, now))
        if moving and now - moving[-1][1] >= args.done:
            break
    if not moving:
        raise SystemExit('the train did not move: nothing saved')
    if time.monotonic() - moving[-1][1] < args.done:  # the time limit ended the loop, not a stop
        raise SystemExit(f'the {args.seconds:.0f} s of a recording are over and you had not stopped: nothing saved')
    last = (await server_trains(server_of(args), args.route)).get(net)
    if not last or last.formation == P.GONE:
        raise SystemExit('the train is gone from the server: nothing saved')
    rows = rows[max(0, moving[0][0] - 10):moving[-1][0] + 11]  # a second of standing at either end
    meta = {'train': start.formation, 'route': args.route, 'kind': kind, 'net': net,
            'start': at(start), 'end': at(last)}
    spare = Path(args.file).with_name('bot-drive-raw.jsonl')  # a refusal below must not cost the whole drive
    write_run(spare, rows, meta)
    if at(last) == at(start) and distance(rows[0]['pos'][1:], rows[-1]['pos'][1:]) > 5:
        raise SystemExit(f'the server still has the train at the start: not saved, the drive is kept in {spare.name}')
    if place_unknown(args):
        raise SystemExit('the server does not know where you stopped (a switch?): not saved, '
                         f'the drive is kept in {spare.name}')
    write_run(args.file, rows, meta)
    top = max(abs(row['speed']) for row in rows)
    if top > FAST:
        say(f'you reached {top * 3.6:.0f} km/h: the copy keeps up to 140, record a slower run')
    say(f'saved: {rows[-1]["t"] - rows[0]["t"]:.0f} s, {abs(rows[-1]["pos"][0] - rows[0]["pos"][0]):.0f} m. '
        'Stand up and start tools\\bot.cmd play')


# ----- playback -----
class Bridge:
    """What the running bridge writes down; the bot gives the mod no commands of its own."""

    def __init__(self, run, route='TrainingCentre'):
        self.run = Path(run)
        self.store = worlds.storage(self.run, route)

    def placed(self):
        try:
            return json.loads((self.store / 'trains.json').read_text(encoding='utf-8'))['local']
        except (OSError, ValueError, KeyError):
            return {}

    def size(self):
        try:
            return (self.run / 'bridge.log').stat().st_size
        except OSError:
            return 0

    def since(self, offset):
        try:
            with open(self.run / 'bridge.log', 'rb') as f:
                f.seek(offset)
                return f.read().decode('utf-8', 'replace')
        except OSError:
            return ''

    async def until(self, net, there, seconds):
        """True once the bridge has the train on the track (there) or has taken it off."""
        for _ in range(int(seconds * 5)):
            if (str(net) in self.placed()) == there:
                return True
            await asyncio.sleep(0.2)
        return False


async def require_switches(route, peers):
    if route != 'Osten':
        return
    results = await asyncio.gather(*(peer.check_switches() for peer in peers))
    for result in results:
        if not result.ready:
            raise ValueError('no replay departure: switches ' + result.describe())
    say('switches: ' + results[0].describe() + ' before departure')


async def drive(args, rows, vehicle, formation, bridge=None):
    """Be the friend: stand at the start until the copy follows, then repeat the run."""
    offset = bridge.size() if bridge else 0
    peer = await join(args, formation)
    moving, errors, final = False, [], None

    times = [row['t'] for row in rows]

    def friend_at(t):
        i = min(max(bisect.bisect_right(times, t), 1), len(rows) - 1)
        a, b = rows[i - 1], rows[i]
        part = min(max((t - a['t']) / max(b['t'] - a['t'], 1e-3), 0.0), 1.0)
        return [a['pos'][k] + (b['pos'][k] - a['pos'][k]) * part for k in (1, 2)]

    def copy_position():
        here = position(vehicle)
        return here, time.perf_counter()

    async def measure(row):
        nonlocal final
        here, when = await asyncio.to_thread(copy_position)
        if here:
            # The game says where the copy is as of its reply, so compare with that moment of the run:
            # the time the question took is metres at speed, and not an error of the copy.
            final = distance(here, friend_at(rows[0]['t'] + when - start) if moving else row['pos'][1:])
            if moving:
                errors.append(final)

    async def hold(row, seconds):
        for _ in range(int(seconds * 10)):
            peer.send_state(P.TrainState(pos=tuple(row['pos']), speed=0.0))
            ping(peer)
            await asyncio.sleep(0.1)

    label = f"[{formation.partition('|')[0]}]"

    def stopped():
        if not bridge:
            return
        lines = [line for line in bridge.since(offset).splitlines() if 'STOPPED' in line and label in line]
        if lines:
            raise SystemExit('the link stopped the copy: ' + lines[-1])

    try:
        say('standing at the recorded start, the bridge should begin following')
        if args.lead_in is None:
            waited = time.monotonic() + args.patience
            while f"{label} following your friend's" not in bridge.since(offset):
                stopped()
                if time.monotonic() > waited:
                    said = bridge.since(offset).strip().splitlines()
                    raise SystemExit('the link does not follow. Sit in any train once, stand up and try again. '
                                     + (f'It says: {said[-1]}' if said else 'It says nothing: is play.cmd running?'))
                await hold(rows[0], 0.5)
            await hold(rows[0], 2)
        else:
            await hold(rows[0], args.lead_in)
        await require_switches(args.route, [peer])
        say('playing: watch')
        moving, start, measured = True, time.perf_counter(), None
        for row in rows:
            due = start + row['t'] - rows[0]['t']
            await asyncio.sleep(max(0.0, due - time.perf_counter() - 0.016))
            while time.perf_counter() < due:  # a plain sleep is up to 15 ms late: 0.6 m at 140 km/h
                pass
            if any(code == P.ErrCode.SWITCH_HOLD for code, _ in peer.errors):
                raise ValueError('server cancelled replay departure: switch state changed')
            peer.send_state(P.TrainState(pos=tuple(row['pos']), speed=row['speed']))
            if measured is None or measured.done():
                stopped()
                ping(peer)
                measured = asyncio.create_task(measure(row))
        moving = False
        say('standing at the recorded end')
        for _ in range(int(args.tail)):
            await hold(rows[-1], 1)
            await measure(rows[-1])
        stopped()
    finally:
        peer.bye()
    worst = f'{max(errors):.2f} m' if errors else 'n/a'
    say(f'moving: max error {worst}; final error {final:.2f} m' if final is not None
        else 'could not read the copy position')


async def play_train(args, rows, meta):
    """Swap your train for one at the start, drive it, and leave it where your run ended."""
    keep_log(args)
    address, bridge = server_of(args), Bridge(args.run, args.route)
    note = bridge.store / 'bot.json'  # the bot's train, so an interrupted run can be cleared up
    kind, model, start, end = meta['kind'], meta['train'], meta['start'], meta['end']
    try:
        left = json.loads(note.read_text())['net']
    except (OSError, ValueError, KeyError):
        left = None
    trains = await server_trains(address, args.route)
    if left in trains and trains[left].formation != P.GONE:
        await tell(address, args.route, gone(left))
        await bridge.until(left, False, 30)
    live = {net: t for net, t in trains.items() if t.formation == model and net != left}
    mine = [net for net, t in live.items()
            if net == meta['net'] or (t.ribbon == end['ribbon'] and abs(t.pos - end['pos']) < 0.001)]
    net, done = None, False
    try:
        for old in mine:
            # the mod itself will not take a train from under a seated player
            say('taking your train off the end of the run (stand up, if you are still in the seat)')
            await tell(address, args.route, gone(old))
            if not await bridge.until(old, False, args.patience):
                raise SystemExit('your train could not be removed: stand up, check that play.cmd runs')
        net = random.getrandbits(32)
        note.write_text(json.dumps({'net': net}))
        await tell(address, args.route, P.Train(net, model, start['ribbon'], start['pos'], start['direction']))
        say('putting it at the start')
        if not await bridge.until(net, True, args.patience):
            raise SystemExit('it did not appear at the start: is something standing within 30 m of it?')
        await drive(args, rows, bridge.placed()[str(net)], f'net:{net}|{kind}', bridge)
        await tell(address, args.route, P.Train(net, model, end['ribbon'], end['pos'], end['direction']))
        done = True
        say('done: the train stays at the end of the run')
    finally:
        if not done:  # put the train back where the run ended
            if net is not None:
                await tell(address, args.route, gone(net))
            net = random.getrandbits(32)
            await tell(address, args.route, P.Train(net, model, end['ribbon'], end['pos'], end['direction']))
            say('your train goes back to the end of the run')
        write_run(args.file, rows, dict(meta, net=net))
        note.unlink(missing_ok=True)


def fleet_records(specs, route):
    """NET=recording pairs, all checked before a bot connects or any train moves."""
    if not 2 <= len(specs) <= 4:
        raise ValueError('fleet needs 2 to 4 NET=recording.jsonl pairs')
    runs = {}
    for spec in specs:
        number, eq, path = spec.partition('=')
        if not eq or not number.isascii() or not number.isdigit() or not path:
            raise ValueError('expected NET=recording.jsonl')
        net = int(number)
        if net in runs or not 0 <= net <= 0xffffffff:
            raise ValueError(f'duplicate or invalid train id {number}')
        *rows, meta = [json.loads(line) for line in Path(path).read_text(encoding='utf-8').splitlines() if line]
        if (not meta.get('kind') or not meta.get('train') or meta.get('route', 'TrainingCentre') != route
                or len(rows) < 2):
            raise ValueError(f'{path}: need a complete server train recording for {route}')
        for n, row in enumerate(rows):
            if (len(row['pos']) != 3 or not all(map(math.isfinite, (*row['pos'], row['speed'], row['t'])))
                    or abs(row['speed']) > FAST or (n and not 0 < row['t'] - rows[n-1]['t'] <= 0.8)):
                raise ValueError(f'{path}: bad position, speed or sample interval at row {n+1}')
        if max(abs(rows[0]['speed']), abs(rows[-1]['speed'])) >= STILL:
            raise ValueError(f'{path}: must begin and end at rest')
        runs[net] = (rows, meta)
    return runs


async def play_fleet(args):
    """Run an isolated test on existing server trains. No remove, spawn or registry writes."""
    runs = fleet_records([args.file, *args.more], args.route)
    server = server_of(args)
    bridge = Bridge(args.run, args.route)
    placed = bridge.placed()
    trains = await server_trains(server, args.route)
    vehicles = {}
    for net, (rows, meta) in runs.items():
        vehicle = placed.get(str(net))
        if (not vehicle or vehicle in vehicles.values() or net not in trains
                or trains[net].formation != meta['train']):
            raise ValueError(f'net:{net} missing, duplicated or wrong formation')
        here, speed, _ = await link.read(vehicle)
        if (not here or speed is None or not abs(speed) < STILL
                or not distance(here, rows[0]['pos'][1:]) <= 1):
            raise ValueError(f'net:{net} must be stationary within 1 m of its recorded start')
        vehicles[net] = vehicle
    peers, indices = {}, dict.fromkeys(runs, 0)
    mark = bridge.size()
    confirmed = set()
    try:
        for net, (_, meta) in runs.items():
            peers[net] = await join(args, f"net:{net}|{meta['kind']}")
        began = time.perf_counter()
        start = None
        checked = False
        longest = max(rows[-1]['t'] - rows[0]['t'] for rows, _ in runs.values())
        check_at = 0
        while True:
            now = time.perf_counter()
            if now >= check_at:
                check_at = now + .25
                log = bridge.since(mark)
                log = log[:log.rfind('\n') + 1]
                mark += len(log.encode('utf-8'))
                for net, peer in peers.items():
                    if any(form.partition('|')[0] == f'net:{net}' for _, form in peer.roster.values()):
                        raise ValueError(f'net:{net} already has a driver')
                    if any(code == P.ErrCode.SWITCH_HOLD for code, _ in peer.errors):
                        raise ValueError(f'net:{net} departure cancelled: switches not confirmed')
                    if peer.errors or now - peer.heard > 3:
                        raise ValueError(f'net:{net} lost server connection')
                    tag = f'[net:{net}]'
                    if any(f"{tag} following your friend's" in text and text.endswith(f'pid={peer.pid}')
                           for text in log.splitlines()):
                        confirmed.add(net)
                    if (f'{tag} STOPPED' in log or f'{tag} driver has left' in log
                            or f'{tag} cannot follow' in log or f'{tag} controller lost' in log
                            or 'reconnecting' in log):
                        raise ValueError(f'net:{net} lost its controller, ending test')
                    ping(peer)
                if start is None:
                    if len(confirmed) == len(runs):
                        start = now + 1
                        say(f'{len(runs)} copies ready, simultaneous playback')
                    elif now - began > args.patience:
                        raise ValueError('not all fleet controllers ready, no departure')
            if start is not None and now >= start and not checked:
                await require_switches(args.route, peers.values())
                checked = True
                start = now = time.perf_counter()
            elapsed = now - start if start else -1
            for net, (rows, _) in runs.items():
                index = indices[net]
                while index + 1 < len(rows) and rows[index+1]['t'] - rows[0]['t'] <= elapsed:
                    index += 1
                # Only fresh rows count as motion. During setup and at the end, hold at zero.
                hold = elapsed < 0 or index == len(rows)-1
                if not hold and index == indices[net]:
                    continue
                indices[net] = index
                row = rows[index]
                at = now if hold else start + row['t'] - rows[0]['t']
                peers[net].send_state(P.TrainState(pos=tuple(row['pos']), speed=0. if hold else row['speed']), at)
            if elapsed > longest + max(3, args.tail):
                break
            await asyncio.sleep(.035)
        for net, (rows, _) in runs.items():
            here = await asyncio.to_thread(link.position, vehicles[net])
            gap = distance(here, rows[-1]['pos'][1:]) if here else None
            say(f'net:{net} final error {gap:.3f} m' if gap is not None else f'net:{net} telemetry unavailable')
    finally:
        for peer in peers.values():
            peer.bye()
            peer.transport.close()


async def play(args):
    with open(args.file) as f:
        lines = [json.loads(line) for line in f]
    rows = [line for line in lines if 'pos' in line]
    meta = next((line for line in lines if 'train' in line), None)
    if meta:
        if meta.get('route', 'TrainingCentre') != args.route:
            raise SystemExit('recorded on another map, no trains changed')
        return await play_train(args, rows, meta)
    formation = rows[0]['formation']
    if args.lead_in is None:
        args.lead_in = 10
    await drive(args, rows, formation.partition('|')[0], formation)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('mode', choices=['record', 'play', 'fleet'])
    parser.add_argument('file', help='recording, or NET=path.jsonl for fleet')
    parser.add_argument('more', nargs='*', help='additional NET=path.jsonl pairs for fleet')
    parser.add_argument('--server', default='127.0.0.1')
    parser.add_argument('--route', choices=worlds.ROUTES, default='TrainingCentre')
    parser.add_argument('--run', default=ROOT / 'run', help="the bridge's run folder")
    parser.add_argument('--seconds', type=float, default=3000, help='longest recording')
    parser.add_argument('--settle', type=float, default=SETTLE)
    parser.add_argument('--done', type=float, default=DONE)
    parser.add_argument('--patience', type=float, default=60, help='longest wait for the bridge')
    parser.add_argument('--lead-in', type=float, help='stand this long instead of waiting for the bridge')
    parser.add_argument('--tail', type=float, default=12)
    args = parser.parse_args()
    if args.mode != 'fleet' and args.more:
        parser.error('only fleet accepts multiple recordings')
    if args.file == '@active':
        try:
            args.route = (Path(args.run) / 'route.txt').read_text(encoding='ascii').strip()
        except OSError:
            parser.error('start play.cmd first')
        if args.route not in worlds.ROUTES:
            parser.error('unknown route')
        args.file = worlds.storage(args.run, args.route) / 'bot-run.jsonl'
    try:
        operation = {'record': record, 'play': play, 'fleet': play_fleet}[args.mode]
        asyncio.run(operation(args))
    except (ValueError, KeyError, TypeError, AttributeError) as why:
        parser.error(str(why))
    except KeyboardInterrupt:
        pass
    except (SystemExit, FileNotFoundError) as why:
        say(str(why) if isinstance(why, SystemExit) else 'nothing recorded yet: start tools\\bot.cmd record first')
        raise SystemExit(1)


if __name__ == '__main__':
    main()
