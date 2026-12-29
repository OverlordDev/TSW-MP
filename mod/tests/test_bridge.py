"""Offline co-op test: two fake games, two real bridge processes and the real server.

  python test_bridge.py               the copy is driven with effort
  python test_bridge.py --kinematic   the copy's speed is written directly (kfollow)

The fake mod answers with the same log lines as tswmp.lua (test_mock.lua checks those there).
"""
import json
import math
import os
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import paths  # noqa: F401  puts the bridge and the server on the path
from bridge import game_clock

SERVER = paths.SERVER
LAT, LON = 51.1173, 6.2239
ONE, TWO, THREE = 'AAAA0001', 'BBBB0002', 'CCCC0003'  # both games hold the same locos


class Game:
    """One PC: two locos, the HTTP API and a stand-in for the mod."""

    def __init__(self, run, sits_in):
        self.run, self.sits_in = Path(run), sits_in
        self.run.mkdir()
        self.locos = {ONE: {'x': 0.0, 'y': 0.0, 'v': 0.0, 'class': 'RVM_A_C'},
                      TWO: {'x': 0.0, 'y': 20.0, 'v': 0.0, 'class': 'RVM_B_C'},
                      THREE: {'x': 0.0, 'y': 40.0, 'v': 0.0, 'class': 'RVM_C_C'}}
        self.follow = self.selected = None
        self.last_command = None
        self.alive = True
        self.stall_until = 0.0
        self.drop_every, self.requests = 0, 0  # the real game drops some connections
        self.kinematic_starts, self.ages = 0, []
        self.forward = ''  # what the real mod adds to its answer to kadd
        game = self

        class Api(BaseHTTPRequestHandler):
            def do_GET(self):
                assert self.headers['DTGCommKey'] == 'test'
                time.sleep(max(0.0, game.stall_until - time.monotonic()))
                game.requests += 1
                if game.drop_every and game.requests % game.drop_every < 3:
                    self.close_connection = True
                    return
                if self.path == '/list/Timetable':
                    return self.reply({'Result': 'Success', 'Nodes': [{'Name': n} for n in game.locos]})
                path = self.path[len('/get/Timetable/'):]
                vehicle = path.split('/')[0].split('.')[0]
                loco = game.locos.get(vehicle)
                if not loco:
                    values = None
                elif path.endswith('.LatLon'):
                    lat, lon = game.geo(vehicle)
                    values = {'Lat': lat, 'Lon': lon}
                elif path.endswith(('IsDerailed', 'SimulationComponentsEnabled')):
                    values = {'ReturnValue': False}
                else:
                    values = {'ReturnValue': loco['v']}
                self.reply({'Result': 'Success', 'Values': values} if values else {})

            def reply(self, data):
                body = json.dumps(data).encode()
                self.send_response(200)
                self.send_header('Content-Length', str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def log_message(self, *args):
                pass

        self.api = ThreadingHTTPServer(('127.0.0.1', 0), Api)
        self.port = self.api.server_address[1]
        threading.Thread(target=self.api.serve_forever, daemon=True).start()
        threading.Thread(target=self.tick, daemon=True).start()

    def geo(self, vehicle):
        loco = self.locos[vehicle]
        return (LAT + math.degrees(loco['y'] / 6371000),
                LON + math.degrees(loco['x'] / 6371000 / math.cos(math.radians(LAT))))

    def log(self, text):
        with open(self.run / 'mod.log', 'a') as f:
            f.write(time.strftime('%H:%M:%S ') + text + '\n')

    def command(self):
        try:
            words = (self.run / 'cmd.txt').read_text().split()
        except OSError:
            return
        if len(words) < 2 or words[0] == self.last_command:
            return
        self.last_command, name = words[0], words[1]
        self.log('> ' + ' '.join(words))
        if name == 'level':
            self.log('level: TrainingCentreMap')
        elif name == 'count':
            self.log(f'count: vehicles={len(self.locos)} session=PC_1')
        elif name == 'jids':
            self.log('jids: -')
        elif name == 'me' and not self.sits_in:
            self.log('me: none')
        elif name == 'me':
            self.log(f"me: id={self.sits_in} class={self.locos[self.sits_in]['class']}")
        elif name == 'select' and words[2] in self.locos:
            self.stop_follow()
            self.selected = words[2]
            self.log(f"select: id={words[2]} class={self.locos[words[2]]['class']}")
        elif name == 'kinfo' and words[2] in self.locos:
            self.log(f"kinfo: id={words[2]} class={self.locos[words[2]]['class']}")
        elif name == 'kdrop':
            if self.follow and self.follow['loco'] == words[2]:
                self.stop_follow()
            self.log('kdrop: done ' + words[2])
        elif name in ('follow', 'kadd'):
            self.stop_follow()
            kin = name == 'kadd'
            if kin:
                self.selected = words[2]
            self.follow = {'loco': self.selected, 's': 0.0, 'seq': None, 'seen': -9.0, 'ts': 0.0, 'tv': 0.0,
                           'kin': kin, 'stamp': None,
                           'max_v': float(words[4]), 'max_s': float(words[5])}
            self.kinematic_starts += kin
            self.log(f'copy {self.selected} follow: started (kinematic){self.forward}' if kin else 'follow: started')
        elif name == 'stop':
            self.stop_follow()
            self.log('stop: done')
        else:
            self.log('error: unknown ' + name)

    def stop_follow(self):
        if self.follow:
            self.locos[self.follow['loco']]['v'] = 0.0
            self.follow = None
            self.log('follow: stopped (revert)')

    def tick(self):
        last = time.monotonic()
        while self.alive:
            time.sleep(0.02)
            now = time.monotonic()
            dt, last = now - last, now
            self.command()
            f = self.follow
            if f:
                loco = self.locos[f['loco']]
                try:
                    target = f"target-{f['loco']}.txt" if f['kin'] else 'target.txt'
                    seq, s, v, *stamp = (self.run / target).read_text().split()
                    if seq != f['seq']:
                        f.update(seq=seq, ts=float(s), tv=float(v), seen=now)
                        if f['kin']:
                            f['stamp'] = float(stamp[0])
                            self.ages.append(game_clock() - f['stamp'])
                except (OSError, ValueError):
                    pass
                age = (game_clock() - f['stamp']) / 1000 if f['stamp'] else now - f['seen']
                err = f['ts'] + f['tv'] * min(age, 1) - f['s']
                if now - f['seen'] > 1 or (abs(f['tv']) < 0.05 and abs(err) < 0.1):
                    want = 0.0
                else:
                    want = f['tv'] + 1.0 * err
                # driven with effort it cannot change speed faster than about 1.3 m/s2
                slower, faster = (-2.5, 2.5) if f['kin'] else (-1.3, 1.2)
                loco['v'] += max(slower * dt, min(faster * dt, want - loco['v']))
                if abs(want) == 0.0 and abs(loco['v']) < 0.05:
                    loco['v'] = 0.0
                f['s'] += loco['v'] * dt
                if abs(loco['v']) > f['max_v'] or abs(f['s']) > f['max_s']:
                    loco['v'], self.follow = 0.0, None
                    self.log((f"copy {f['loco']} " if f['kin'] else '') + 'follow: stopped (limit)')
            for loco in self.locos.values():
                loco['x'] += loco['v'] * dt * loco.get('sign', 1)


def free_port():
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
        s.bind(('127.0.0.1', 0))
        return s.getsockname()[1]


def main():
    kinematic = ['--kinematic'] if sys.argv[1:] == ['--kinematic'] else []
    temp = Path(tempfile.mkdtemp(prefix='tswmp-bridge-'))
    port = free_port()
    a, b = Game(temp / 'a', ONE), Game(temp / 'b', TWO)
    procs = {}

    def start(name, argv, env=None, cwd=None):
        out = open(temp / (name + '.out'), 'a')
        procs[name] = subprocess.Popen([sys.executable, '-B', '-u', *argv], stdout=out, stderr=out,
                                       cwd=cwd, env={**os.environ, **(env or {})})

    def bridge(name, game):
        start(name, [str(paths.BRIDGE / 'bridge.py'), '--server', f'127.0.0.1:{port}', '--run', str(game.run), *kinematic],
              {'TSWMP_API_PORT': str(game.port), 'TSWMP_API_KEY': 'test'})

    def relay():
        start('server', ['-m', 'tswmp.server', '--host', '127.0.0.1', '--port', str(port)], cwd=SERVER)

    def kill(name):
        procs[name].kill()
        procs[name].wait()

    def output(name):
        return (temp / (name + '.out')).read_text(errors='replace')

    def wait(what, condition, seconds=20):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            if condition():
                print('ok  ', what, flush=True)
                return
            time.sleep(0.05)
        for name in procs:
            print(f'--- {name}\n{output(name)[-1500:]}')
        raise AssertionError(what)

    def following(game):
        return game.follow is not None

    def drive(game, loco, speed, seconds):
        game.locos[loco]['v'] = speed
        time.sleep(seconds)
        game.locos[loco]['v'] = 0.0

    def copy_matches(limit=0.6):
        return abs(b.locos[ONE]['x'] - a.locos[ONE]['x']) < limit

    try:
        bridge('a', a)
        bridge('b', b)
        wait('bridges keep trying while there is no server', lambda: 'no answer' in output('a'))
        relay()
        wait('both sides start following', lambda: following(a) and following(b))
        assert b.follow['loco'] == ONE and a.follow['loco'] == TWO, 'copied the wrong loco'
        drive(a, ONE, 1.5, 5)
        wait('the copy follows 7 m forwards', lambda: copy_matches() and a.locos[ONE]['x'] > 6)
        drive(a, ONE, -1.0, 3)
        wait('and backwards', copy_matches)
        drive(b, TWO, 1.0, 3)
        wait('the other direction works too', lambda: abs(a.locos[TWO]['x'] - b.locos[TWO]['x']) < 0.6)

        a.locos[ONE]['v'] = 1.0
        time.sleep(2)
        kill('server')
        time.sleep(2)
        wait('a silent link stops the copy', lambda: b.locos[ONE]['v'] == 0.0, 3)
        a.locos[ONE]['v'] = 0.0
        a.locos[ONE]['x'] = b.locos[ONE]['x'] + 1.0  # stopped a little further on
        relay()
        wait('both reconnect after a server restart and line up again',
             lambda: following(b) and copy_matches(1.2), 30)
        drive(a, ONE, 1.0, 4)
        wait('the copy drifts no more than the gap it restarted with', lambda: copy_matches(1.3))
        time.sleep(3)
        wait('a standing copy is corrected to the exact spot', lambda: copy_matches(0.5))
        assert 'correcting' in output('b')

        kill('a')
        time.sleep(1)
        bridge('a', a)
        time.sleep(4)
        drive(a, ONE, 1.0, 4)
        wait("the friend's bridge restarted: following resumes", copy_matches, 30)
        kill('b')
        b.stop_follow()
        time.sleep(1)
        bridge('b', b)
        wait('the follower restarted: following resumes', lambda: following(b), 30)
        drive(a, ONE, 1.0, 3)
        wait('and the copy matches', copy_matches)

        # road speed with a hiccup of the game's API on the sending side
        leader, peak = a.locos[ONE], 6.5
        started = time.monotonic()
        last, stalled = started, False
        while (t := time.monotonic() - started) < 21:
            leader['v'] = max(0.0, min(peak, 0.8 * t, 0.8 * (20.2 - t)))
            if t > 10 and not stalled:
                a.stall_until, stalled = time.monotonic() + 1.0, True
            time.sleep(0.02)
        leader['v'] = 0.0
        wait('a 6.5 m/s run with a stalled API is followed to the end', lambda: copy_matches(0.8), 20)
        assert 'jumped' not in output('a'), 'a slow reply was taken for a level restart'
        assert 'STOPPED' not in output('b'), output('b')

        time.sleep(1)
        a.locos[ONE]['y'] += 4.0  # the friend is on the next track
        wait('a sideways offset stops following', lambda: 'another track' in output('b') and not following(b))

        for game in (a, b):  # both restart the level
            game.locos[ONE].update(x=-30.0, y=0.0)
        wait('after a stop, a level restart is enough to carry on', lambda: following(b), 30)
        drive(a, ONE, 1.0, 3)
        wait('and the copy matches again', copy_matches)

        a.sits_in = THREE  # the friend takes another loco without restarting anything
        wait('a change of loco is picked up', lambda: following(b) and b.follow['loco'] == THREE, 30)
        a.sits_in = ONE
        wait('and back', lambda: following(b) and b.follow['loco'] == ONE, 30)
        b.locos[ONE]['x'] = a.locos[ONE]['x']

        kill('b')
        b.locos[ONE]['x'] += 30.0
        time.sleep(1)
        bridge('b', b)
        wait('a copy 30 m away is not driven', lambda: 'restart the level' in output('b'))
        assert not following(b)

        # one copy of the game: record a run, restart the level, play it back as the friend
        for name in ('a', 'b'):
            kill(name)
        for game in (a, b):
            game.stop_follow()
            for loco, y in ((ONE, 0.0), (TWO, 20.0)):
                game.locos[loco].update(x=0.0, y=y, v=0.0)
        kill('server')
        relay()
        record = temp / 'run.jsonl'
        address = f'127.0.0.1:{port}'
        bridge('a', a)
        start('rec', [str(paths.BRIDGE / 'replay.py'), 'record', str(record), '--server', address, '--seconds', '14'])
        time.sleep(4)
        drive(a, ONE, 1.0, 4)
        time.sleep(1)
        drive(a, ONE, -1.0, 1)
        wait('the run is recorded', lambda: procs['rec'].poll() is not None and 'saved' in output('rec'))
        kill('a')
        bridge('b', b)
        start('play', [str(paths.BRIDGE / 'replay.py'), 'play', str(record), '--server', address,
                       '--lead-in', '8', '--tail', '6'], {'TSWMP_API_PORT': str(b.port), 'TSWMP_API_KEY': 'test'})
        wait('playback moves the copy and reports the error', lambda: procs['play'].poll() is not None, 60)
        print('    ', output('play').strip().splitlines()[-1])
        assert copy_matches(0.6) and b.locos[ONE]['x'] > 2, (a.locos[ONE]['x'], b.locos[ONE]['x'])
        if kinematic:
            ages = sorted(a.ages + b.ages)
            assert a.kinematic_starts and b.kinematic_starts and ages, 'the kinematic follow was not used'
            print(f'     age of a target when the game reads it: median {ages[len(ages) // 2]:.0f} ms, '
                  f'95% under {ages[len(ages) * 95 // 100]:.0f} ms')
        else:
            assert not (a.kinematic_starts or b.kinematic_starts)
        print('PASS')
    finally:
        for proc in procs.values():
            proc.kill()
            proc.wait()
        for game in (a, b):
            game.alive = False
            game.api.shutdown()
        time.sleep(0.2)
        shutil.rmtree(temp, ignore_errors=True)


if __name__ == '__main__':
    main()
