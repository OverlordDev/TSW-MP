"""Players as people: where mine stands goes to the server, the others go to the game.

The game and the bridge talk through run/people-me.txt and run/people.txt (see people.lua), not
through the command mailbox: ten lines a second would hold up the trains, doors and switches.
"""
import asyncio
import base64
import hashlib
import os
import subprocess
import time
from pathlib import Path

from tswmp import chat, people

PERIOD = .1
PAINTER = Path(__file__).resolve().parents[1] / 'native' / 'TSWChat.exe'
FRESH = 2.0  # s: somebody not heard of for this long is not passed on


def parse(text):
    """(number, vehicle or None, place in it, place on the ground, the rest) or None while half written."""
    words = text.split()
    if len(words) != 15 or words[-1] != 'end':
        return None
    try:
        n, pose, gender = int(words[0]), int(words[10]), int(words[11])
        place = [float(v) for v in words[2:10]]
    except ValueError:
        return None
    names = ['' if v == '-' else v for v in words[12:14]]
    return n, None if words[1] == '-' else words[1], place[:4], place[4:], (pose, gender, *names)


def carriage(vehicle, world):
    """(net, which car of it), or (0, 0) for a vehicle the other games would not find."""
    tag = world.tag(vehicle) if vehicle else ''
    if not tag.startswith('net:'):
        return 0, 0
    net = int(tag[4:])
    if world.local.get(net) == vehicle:
        return net, 0
    cars = world.members.get(net, ())  # the same order in every game
    return (net, cars.index(vehicle)) if vehicle in cars else (0, 0)


def vehicle_at(p, world):
    front = world.vehicle_of(f'net:{p.net}')
    cars = world.members.get(p.net, ())
    if not front or not p.car:
        return front
    return cars[p.car] if p.car < len(cars) and cars[0] == front else None


def person(mine, world):
    """In a train both games have, the place is told in the train; anywhere else, on the ground."""
    n, vehicle, inside, ground, look = mine
    net, car = carriage(vehicle, world)
    *pos, yaw = inside if net else ground
    out = people.Person(n, net, pos, yaw, *look, car=car)
    return out if out.valid() else None


class Plates:
    """Pictures of the names: the game has no font with Russian letters for text in the world.

    The chat window's program draws them, once for every name. A figure goes without one until it is there."""
    def __init__(self, folder, say, painter=PAINTER):
        self.folder, self.say, self.painter = folder, say, painter
        self.jobs, self.ready = {}, set()

    def key(self, name):
        name = chat.display_name(name) if name else ''
        if not name:
            return '-'
        key = hashlib.sha256(name.encode('utf-8')).hexdigest()[:24]
        if key not in self.ready and key not in self.jobs:
            self.jobs[key] = asyncio.create_task(self.paint(key, name))
        return key if key in self.ready else '-'

    async def paint(self, key, name):
        done, part = self.folder / f'{key}.png', self.folder / f'{key}.part'
        try:
            if not done.exists():
                self.folder.mkdir(parents=True, exist_ok=True)
                proc = await asyncio.create_subprocess_exec(
                    str(self.painter), '--nick', str(part), base64.b64encode(name.encode('utf-8')).decode('ascii'),
                    creationflags=subprocess.CREATE_NO_WINDOW if os.name == 'nt' else 0)
                try:
                    code = await asyncio.wait_for(proc.wait(), 15)
                finally:
                    if proc.returncode is None:
                        proc.kill()
                if code or part.read_bytes()[:4] != b'\x89PNG':
                    raise OSError(f'code {code}')
                os.replace(part, done)
            self.ready.add(key)
        except (OSError, asyncio.TimeoutError) as exc:
            self.say(f'people: no name over a player ({exc!r})')

    def close(self):
        for job in self.jobs.values():
            job.cancel()


def lines(known, world, now, plate=lambda name: '-'):
    out = []
    for who, (when, p) in sorted(known.items()):
        vehicle = vehicle_at(p, world) if p.net else '-'
        if now - when < FRESH and vehicle:
            out.append(f'{who} {p.seq} {vehicle} {p.pos[0]:.1f} {p.pos[1]:.1f} {p.pos[2]:.1f} {p.yaw:.1f} '
                       f'{p.pose} {p.gender} {p.head or "-"} {p.hair or "-"} {plate(p.name)}\n')
    return out


async def run(link, folder, world, say):
    plates = Plates(folder / 'names', say)
    try:
        await exchange(link, folder, world, say, plates)
    finally:
        plates.close()


async def exchange(link, folder, world, say, plates):
    last, told, problem, known, lost = None, set(), None, world.people, False
    while True:
        await asyncio.sleep(PERIOD)
        client, now = link.client, time.monotonic()
        try:
            if client:
                try:
                    mine = parse((folder / 'people-me.txt').read_text('ascii'))
                except (FileNotFoundError, UnicodeError):
                    mine = None
                if mine and last is not None and mine[0] != last:  # the first may be from another day
                    told_me = person(mine, world)
                    if told_me:
                        client.send_person(told_me)
                    if lost != (told_me is None):
                        lost = not lost
                        say(f'people: my place makes no sense, others do not see me: {mine[1:4]}' if lost
                            else 'people: my place is known again')
                if mine:
                    last = mine[0]
                for who, news in client.people.items():
                    if who not in known or news[0] > known[who][0]:
                        known[who] = news
            for who in [who for who, (when, _) in known.items() if now - when > FRESH]:
                del known[who]
            for who in known.keys() - told:
                say(f'people: {who} is with you' + (f' ({known[who][1].name})' if known[who][1].name else ''))
            for who in told - known.keys():
                say(f'people: {who} is out of sight')
            told = set(known)
            # Whole lines and a last word: the game skips a file it catches half written.
            (folder / 'people.txt').write_text(
                f'{int(time.time() * 10)}\n' + ''.join(lines(known, world, now, plates.key)) + 'end\n', 'ascii')
            problem = None
        except (OSError, ValueError) as exc:
            if str(exc) != problem:
                problem = str(exc)
                say(f'people: skipped ({exc})')
