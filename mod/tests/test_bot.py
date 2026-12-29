"""Offline test of the bot: a real hosting bridge, the real replay.py and a fake game.

  python test_bot.py

The fake game is test_bridge's, with one straight track and the commands for server trains.
"""
import json
import os
import random
import subprocess
import sys
import tempfile
import time
from pathlib import Path

import paths  # noqa: F401  puts the bridge and the server on the path
from test_bridge import Game, free_port
from world import PLACE_FOUND, PLACE_LOST

RIBBON = 'F890A3FF4281C9DBCF76E891805D7049'
LENGTH = 1000.0  # m: the track runs east, address pos * LENGTH; a train's middle is 10 m behind it


class Yard(Game):
    def __init__(self, run):
        super().__init__(run, None)
        self.locos = {'0' * 32: {'x': 900.0, 'y': 0.0, 'v': 0.0, 'class': 'RVM_stock_C'}}

    def nearest(self, x):
        return min(((abs(loco['x'] - x), vid) for vid, loco in self.locos.items()), default=(99999, '-'))

    def command(self):
        try:
            words = (self.run / 'cmd.txt').read_text().split()
        except OSError:
            return
        if len(words) < 2 or words[0] == self.last_command:
            return
        name, args = words[1], words[2:]
        if name not in ('level', 'count', 'at', 'spawn', 'trains', 'where', 'shift', 'remove', 'clear'):
            return super().command()
        self.last_command = words[0]
        self.log('> ' + ' '.join(words))
        if name == 'level':
            self.log('level: TrainingCentreMap')
        elif name == 'count':
            self.log(f'count: vehicles={len(self.locos)} session=PC_1')
        elif name == 'at':
            gap, vid = self.nearest(float(args[1]) * LENGTH)
            self.log(f'at: ribbon={args[0]} pos={args[1]} dir=0 nearest={gap:.1f}m {vid}')
        elif name == 'spawn':
            vid = f'{random.getrandbits(128):032X}'
            self.locos[vid] = {'x': float(args[2]) * LENGTH - 10.0, 'y': 0.0, 'v': 0.0, 'class': f'RVM_{args[0]}_C'}
            self.log(f'spawned: id={vid}')
        elif name == 'trains':
            if args[0] in self.locos:
                self.log(f'trains: {args[0]} at=0,0,0 from_player={self.locos[args[0]]["x"]:.1f}m')
        elif name == 'where':
            self.log(f'where: id={args[0]} along={self.locos[args[0]]["x"] - float(args[2]) * LENGTH:.2f} off=0.00')
        elif name == 'shift':
            self.log(f'shift: ribbon={args[0]} pos={float(args[1]) + float(args[2]) / LENGTH:.6f} flip=0')
        elif name == 'remove':
            if self.sits_in:
                self.log('error: stand up first: the train you sit in would go too')
            else:
                if self.follow and self.follow['loco'] == args[0]:
                    self.follow = None
                del self.locos[args[0]]
                self.log(f'removed: {args[0]} is gone')
        elif name == 'clear':
            keep = set(args[0].split(','))
            for vid in [vid for vid in self.locos if vid not in keep]:
                del self.locos[vid]
            self.log(f'cleared: 1 trains removed, {len(self.locos)} vehicles left')


def main():
    temp = Path(tempfile.mkdtemp(prefix='tswmp-bot-'))
    port = free_port()
    yard = Yard(temp / 'run')
    (yard.run / 'server-trains.json').write_text(json.dumps({'coop': [[7, 'class66', RIBBON, 0.3, 0]]}))
    env = {**os.environ, 'TSWMP_API_PORT': str(yard.port), 'TSWMP_API_KEY': 'test'}
    record = temp / 'run' / 'bot-run.jsonl'
    procs = []

    def start(name, argv):
        out = open(temp / (name + '.out'), 'w')
        proc = subprocess.Popen([sys.executable, '-B', '-u', *argv], stdout=out, stderr=out, env=env)
        procs.append(proc)
        return proc

    def output(name):
        return (temp / (name + '.out')).read_text(errors='replace')

    def wait(what, condition, seconds=40):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            if condition():
                print('ok  ', what)
                return
            time.sleep(0.1)
        logs = {p.name: p.read_text(errors='replace')[-1500:] for p in temp.glob('*.out')}
        raise AssertionError(f'{what}: {json.dumps(logs, indent=1)}')

    def bot(name, mode, *extra):
        return start(name, [str(paths.BRIDGE / 'replay.py'), mode, str(record), '--server', f'127.0.0.1:{port}',
                            '--run', str(yard.run), *extra])

    def placed():
        try:
            return json.loads((yard.run / 'trains.json').read_text())['local']
        except (OSError, ValueError):
            return {}

    def on_server():
        rows = json.loads((yard.run / 'server-trains.json').read_text())['coop']
        return [row for row in rows if row[1] != 'gone']

    def trains():
        return [loco for loco in yard.locos.values() if loco['class'] == 'RVM_class66_C']

    def one_train_at(x, what):
        wait(what + ': one train, where the run ended',
             lambda: len(trains()) == 1 and abs(trains()[0]['x'] - x) < 3
             and len(on_server()) == 1 and abs(on_server()[0][3] * LENGTH - 10 - x) < 3, 20)

    def drive_user(vehicle, speed, seconds):
        yard.locos[vehicle]['v'] = speed
        time.sleep(seconds)
        yard.locos[vehicle]['v'] = 0.0

    try:
        start('bridge', [str(paths.BRIDGE / 'bridge.py'), '--serve', '--port', str(port), '--run', str(yard.run)])
        wait('the server train is placed', lambda: '7' in placed())
        mine = placed()['7']
        yard.sits_in = mine
        wait('the player is in it', lambda: 'connected to the server' in output('bridge'))

        rec = bot('record', 'record', '--settle', '2', '--done', '8')
        wait('the recorder asks to drive', lambda: 'DRIVE now' in output('record'))
        drive_user(mine, 3.0, 20)
        wait('it saves by itself', lambda: rec.poll() == 0 and 'saved:' in output('record'))
        meta = json.loads(record.read_text().splitlines()[-1])
        first, last = meta['start']['pos'] * LENGTH - 10, meta['end']['pos'] * LENGTH - 10
        assert abs(first - 290) < 1 and abs(last - 350) < 4, meta

        # the time runs out while the train still moves: nothing is saved, the old run stays
        before = record.read_text()
        cut = bot('cut', 'record', '--settle', '2', '--done', '8', '--seconds', '12')
        wait('the recorder asks to drive again', lambda: 'DRIVE now' in output('cut'))
        drive_user(mine, 3.0, 14)
        wait('a run cut off while moving is refused',
             lambda: cut.poll() == 1 and 'had not stopped' in output('cut'), 30)
        assert record.read_text() == before

        # the link has lost the train's place (a switch): no run may start from a stale address
        def link_says(text):
            with open(yard.run / 'bridge.log', 'a', encoding='utf-8') as log:
                log.write(f'00:00:00 {text}\n')

        assert (yard.run / 'bot-drive-raw.jsonl').read_text() == before  # the spare of the saved run
        link_says(PLACE_LOST)
        lost = bot('lost', 'record', '--settle', '2', '--done', '8')
        wait('with the place unknown nothing is recorded',
             lambda: lost.poll() == 1 and 'roll on' in output('lost'), 30)
        assert record.read_text() == before and 'DRIVE now' not in output('lost')
        link_says(PLACE_FOUND)

        seated = bot('seated', 'play', '--tail', '4')
        wait('the bot waits while the player sits', lambda: 'stand up' in output('seated'))
        time.sleep(6)
        assert mine in yard.locos and seated.poll() is None
        yard.sits_in = None
        wait('and goes on once the player stands', lambda: seated.poll() == 0, 90)
        one_train_at(last, 'seated')

        for name in ('first', 'again'):
            played = bot(name, 'play', '--tail', '4')
            wait(f'{name}: the train goes back to the start and follows', lambda: 'playing: watch' in output(name))
            assert abs(trains()[0]['x'] - first) < 3 and len(trains()) == 1, trains()
            wait(f'{name}: the run ends', lambda: played.poll() is not None, 60)
            assert played.returncode == 0 and 'done:' in output(name), output(name)
            moving = next(line for line in output(name).splitlines() if 'moving: max error' in line)
            print('    ', moving)
            one_train_at(last, name)
            wait(f'{name}: the copy is let go', lambda: yard.follow is None and 'has left' in output('bridge'), 15)

        yard.locos['F' * 32] = {'x': first + 15, 'y': 0.0, 'v': 0.0, 'class': 'RVM_stock_C'}
        blocked = bot('blocked', 'play', '--patience', '10')
        wait('with the start taken it gives up', lambda: blocked.poll() == 1 and 'within 30 m' in output('blocked'))
        del yard.locos['F' * 32]
        one_train_at(last, 'blocked')

        killed = bot('killed', 'play')
        wait('the window is closed in the middle of a run', lambda: 'playing: watch' in output('killed'))
        time.sleep(6)
        killed.kill()
        killed.wait()
        assert (yard.run / 'bot.json').exists()
        after = bot('after', 'play', '--tail', '4')
        wait('the next run clears up and plays', lambda: after.poll() is not None, 90)
        assert after.returncode == 0, output('after')
        one_train_at(last, 'after')
        kept = (yard.run / 'bot.log').read_text()
        assert 'saved:' in kept and 'moving: max error' in kept, kept
        print('PASS')
    finally:
        yard.alive = False
        yard.api.shutdown()
        for proc in procs:
            proc.kill()


if __name__ == '__main__':
    main()
