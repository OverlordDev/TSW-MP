"""End-to-end offline test: built-in UDP server, spectator bridge, file IPC and tswmp.lua.

Run: python -B test_multi_bot.py --lua path/to/lua.exe
Add --station for BR 422, BR 185.5 + 10 wagons and signal disagreement/recovery.
Only TSW, its telemetry and native movement are doubles. Never opens the real game or run/.
"""
import argparse
import asyncio
import json
import math
import tempfile
import time
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch, AsyncMock

import paths  # noqa: F401  puts the bridge and the server on the path
import bridge
import replay
from bridge import P, worlds
from test_bridge import free_port

SRC = Path(__file__).resolve().parent
MODELS = ("br146", "br185", "class323", "sd40")
SPEEDS = (140 / 3.6, -100 / 3.6, 13, -4)
DURATION = 52


def trajectory(i, t):
    """Signed trapezoid with common duration, different acceleration and direction."""
    v = SPEEDS[i]
    a = math.copysign(1.8 if i < 2 else 1, v)
    ramp = v / a
    end = (DURATION - ramp) * v
    if t <= 0:
        return 0.0, 0.0
    if t < ramp:
        return a * t**2 / 2, a * t
    if t < DURATION - ramp:
        return (t - ramp / 2) * v, v
    left = max(0.0, DURATION - t)
    return end - a * left**2 / 2, a * left


def geo(i, s):
    return 49 + i * .001, 7 + math.degrees(s / 6371000 / math.cos(math.radians(49 + i * .001)))


async def exercise(lua, run, playback=False, station=False):
    models = ("br422", "br185x10", "br146", "sd40") if station else MODELS
    route = 'Osten' if station else 'TrainingCentre'
    process = await asyncio.create_subprocess_exec(
        str(lua), str(SRC / 'test_kin.lua'), str(paths.LUA / 'loader.lua'), str(run) + '/',
        str(paths.LUA / 'tswmp.lua'), 'pipe', 'station' if station else 'default', stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE)
    players, jobs = [], []
    try:
        def send_frame():
            process.stdin.write(f'{bridge.game_clock() / 1000:.7f}\n'.encode())

        async def line():
            text = await asyncio.wait_for(process.stdout.readline(), 3)
            assert text, 'Lua exited unexpectedly'
            return text.decode().split()

        send_frame()
        cars = [await line() for _ in models]
        local = {i: row[0] for i, row in enumerate(cars, 1)}
        states = {vid: (i, 0., 0.) for i, (vid, _) in enumerate(cars)}
        errors = [[] for _ in cars]
        peaks = [0.] * 4
        start = None
        dropped = False
        async def pump():
            while True:
                sent = time.perf_counter()
                send_frame()
                values = [float(x) for x in await line()]
                for i, (vid, _) in enumerate(cars):
                    s, v = values[2*i:2*i+2]
                    states[vid] = i, s, v
                    peaks[i] = max(peaks[i], abs(v))
                    if start and (i != 3 or not dropped):
                        errors[i].append(abs(s - trajectory(i, sent - start)[0]))
                await asyncio.sleep(.012)

        address = ('127.0.0.1', free_port())
        args = SimpleNamespace(serve=True, server=None, bind=address[0], port=address[1], route=route,
                               run=run, max_players=8, spectate=True, drive='me', name='observer',
                               kinematic=None, max_speed=41, max_distance=100000, gain=2.9)
        room = worlds.room_for(args.route)
        rows = [[i, name, 'A' * 32, i / 10, 0] for i, name in enumerate(models, 1)]
        save = worlds.storage(run, route)
        save.mkdir(exist_ok=True)
        (save / 'server-trains.json').write_text(json.dumps({room: rows}))
        ready = asyncio.Event()

        async def preplaced(world):
            if station:
                world.session, world.ready = 'Station@7', True
            world.local.update(local)
            world.trains.update({row[0]: P.Train(*row) for row in rows})
            if not station:
                ready.set()
                await asyncio.Future()
            # Only the physical levers are simulated. Use the same UDP world
            # and installation ID as the spectator for the departure check.
            from test_switch_sync import Game
            game = Game(run)
            game.session = world.session
            world.switches.mod = game
            await world.open()
            try:
                await world.poll_switches()
                await world.poll_switches()
                assert world.switches.ready
                ready.set()
                while True:
                    await asyncio.sleep(.4)
                    await world.poll_switches()
            finally:
                world.transport.close()

        def check_jobs():
            for job in jobs:
                if job.done():
                    job.result()
                    raise AssertionError('bridge or game exited')

        def position(vid):
            i, s, _ = states[vid]
            return geo(i, s)

        with (patch.object(bridge.watch, 'key', return_value='test'),
              patch.object(worlds.World, 'run', preplaced),
              patch.object(worlds.World, 'level', AsyncMock(return_value=worlds.ROUTES[route][0])),
              patch.object(bridge, 'LOG', run / 'bridge.log'),
              patch.object(bridge, 'position', position),
              patch.object(bridge, 'velocity', lambda vid: states[vid][2])):
            jobs.extend([asyncio.create_task(pump()), asyncio.create_task(bridge.run(args))])
            await asyncio.wait_for(ready.wait(), 4)
            await asyncio.sleep(.2)
            if playback:
                (save / 'trains.json').write_text(json.dumps({'local': local}))
                specs = []
                for i, (vid, kind) in enumerate(cars):
                    path = run / f'{i}.jsonl'
                    data = []
                    for n in range(81):
                        # A smooth, different 8 s run on each track, including reverse.
                        t = n / 10
                        gain = (i+1) * (-1 if i%2 else 1)
                        s = gain * (1 - math.cos(math.pi * t / 8))
                        v = gain * math.pi / 8 * math.sin(math.pi * t / 8)
                        data.append(dict(t=t, pos=(s, *geo(i,s)), speed=v))
                    replay.write_run(path, data, dict(train=models[i], kind=kind, route=args.route))
                    specs.append(f'{i+1}={path}')
                opts = SimpleNamespace(file=specs[0], more=specs[1:], route=args.route, run=run, tail=4,
                                       server=f'{address[0]}:{address[1]}', patience=6)
                with patch.object(bridge, 'LOG', run / 'bridge.log'):
                    with patch.object(bridge, 'position', lambda vid: geo(2,2.) if vid == local[3] else position(vid)):
                        try:
                            await replay.play_fleet(opts)
                            raise AssertionError('bad start accepted')
                        except ValueError as why:
                            assert 'net:3 must be stationary' in str(why), why
                    assert not list(run.glob('target-*.txt'))
                    await replay.play_fleet(opts)
                    await asyncio.sleep(1)
                for i, (vid, _) in enumerate(cars):
                    assert abs(states[vid][1] - 2*(i+1)*(-1 if i%2 else 1)) < .05, states
                assert not list(run.glob('target-*.txt'))
                print('PASS: rejected wrong start, four real replay streams, stopped at four endpoints')
                return
            for i, (vid, kind) in enumerate(cars, 1):
                p = bridge.Peer()
                players.append(p)
                await p.join(address, P.Hello(f'bot{i}', room, args.route, f'net:{i}|{kind}', switch_peer=0))

            def log():
                return (run / 'mod.log').read_text(errors='replace')

            signal_key = 'AB'*16, '12'*16
            occupied = P.Signal(*signal_key, 'Asp_Hp0_C', 0, 2, 11)
            clear = P.Signal(*signal_key, 'Asp_Hp1_C', 0, 0, 0)
            next_report = 0.

            def send(t):
                nonlocal next_report
                if station and t >= next_report and not 12 <= t <= 18:
                    players[0].send_signals([clear if 3 <= t < 7 else occupied])
                    next_report = t + .6
                for i, p in enumerate(players):
                    if i == 3 and dropped:
                        continue
                    s, v = trajectory(i, t)
                    p.send_state(P.TrainState(pos=(s, *geo(i, s)), speed=v))

            for _ in range(100):
                check_jobs()
                send(0.)
                await asyncio.sleep(.1)
                if log().count('follow: started (kinematic)') == 4:
                    break
            assert log().count('follow: started (kinematic)') == 4, log()[-1800:]
            assert len(list(run.glob('target-*.txt'))) == 4
            if station:
                await replay.require_switches(route, players)
            start = time.perf_counter()
            while (t := time.perf_counter() - start) < DURATION + 4:
                check_jobs()
                if t > 10 and not dropped:
                    assert all(abs(v) > 3 for _, _, v in states.values()), states
                    dropped = True
                    players[3].bye()
                send(t)
                await asyncio.sleep(.092)
            text = log()
            assert text.count('follow: started (kinematic)') == 4, text[-1200:]
            assert text.count('follow: stopped') == 1 and f'copy {local[4]} follow: stopped (release)' in text
            assert len(list(run.glob('target-*.txt'))) == 3 and not (run / 'target.txt').exists()
            assert ' error: ' not in text and 'step failed' not in text
            for i, (vid, _) in enumerate(cars):
                _, s, v = states[vid]
                worst = max(errors[i])
                p95 = sorted(errors[i])[int(.95 * len(errors[i]))]
                residual = abs(s - trajectory(i, DURATION)[0]) if i != 3 else None
                print(f'bot {i+1}: peak {peaks[i]*3.6:.2f} km/h, p95 {p95:.3f} m, max {worst:.3f} m, '
                      + (f'final {residual:.4f} m' if residual is not None else 'disconnected, stopped'))
                assert peaks[i] >= abs(SPEEDS[i]) - .5 and abs(v) < .05
                assert worst < 5 and (residual is None or residual < .1)
            if station:
                report = (run / 'bridge.log').read_text()
                assert 'shared=1 different=1' in report, report
                assert 'aspect=Asp_Hp0_C/Asp_Hp1_C occupation=2/0 count=11/0' in report, report
                assert 'matched again' in report and 'unknown (no fresh shared signals)' in report, report
                assert 'shared=1 different=0' in report.split('unknown (no fresh shared signals)')[-1], report
                assert any(view.get(signal_key) == occupied for pid,view in players[0].recent_signals().items()
                           if pid != players[0].pid)
                print('PASS: two mode-3 consists, signal disagreement, match, expiry, recovery')
            for peer in players[:3]:
                peer.bye()
            await asyncio.sleep(1)
            assert not list(run.glob('target-*.txt')) and log().count('follow: stopped (release)') == 4
            print('PASS: four UDP drivers, one observer, isolated release, clean shutdown')
    finally:
        for player in players:
            if player.transport:
                player.transport.close()
        for job in reversed(jobs):
            job.cancel()
            await asyncio.gather(job, return_exceptions=True)
        process.stdin.close()
        await process.wait()


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--lua', default='lua')
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument('--playback', action='store_true')
    mode.add_argument('--station', action='store_true')
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix='tswmp-fleet-') as folder:
        asyncio.run(exercise(args.lua, Path(folder), args.playback, args.station))
