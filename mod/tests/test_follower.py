"""Standing trains: a train that creeps, and a copy that starts beside its place and has never moved."""
import asyncio
import math
import os
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest import mock

import paths  # noqa: F401  puts the bridge and the server on the path
import test_bridge as T

sys.path.insert(0, str(T.SERVER))
import bridge  # noqa: E402

HERE = (51.2545, 7.1504)  # Osten
WEST_OF_9 = math.radians(HERE[1] - 9) * math.sin(math.radians(HERE[0]))
T.LAT, T.LON = HERE


class Axis(unittest.TestCase):
    def test_measured_drive(self):
        # 29.12.2026, 104.6 m by the host: the loco looked to 169.5 in the game, the path went to 168.1
        yaw = math.radians(169.5)
        got = bridge.axis(f'x fwd={math.cos(yaw):.5f},{math.sin(yaw):.5f}', (51.25447, 7.15047))
        path = math.radians(168.1)
        self.assertLess(math.dist(got, (math.cos(path), -math.sin(path))), .002)

    def test_unknown(self):
        self.assertIsNone(bridge.axis('started (kinematic) sign=1', HERE))
        self.assertIsNone(bridge.axis('started fwd=0.0,0.0', HERE))
        self.assertIsNone(bridge.axis('started fwd=1.0,0.0', (48.0, 2.0)))


class Creep(unittest.TestCase):
    def told(self, samples):
        """What the sender tells about these (metres to the east, speed)."""
        sent, rows = [], iter(samples)
        lon = 1 / bridge.distance(HERE, (HERE[0], HERE[1] + 1e-3)) * 1e-3

        async def read(vehicle):
            try:
                x, v = next(rows)
            except StopIteration:
                raise EOFError
            return (HERE[0], HERE[1] + x * lon), v, len(sent) * .1
        link = mock.Mock()
        link.client.send_state = lambda st, at: sent.append(st.pos[0])
        nap = asyncio.sleep
        with mock.patch.object(bridge, 'read', read), mock.patch.object(bridge.asyncio, 'sleep', lambda s: nap(0)):
            with self.assertRaises(EOFError):
                asyncio.run(bridge.send(link, 'x'))
        link.restart.assert_not_called()
        return sent

    def test_creeping_train_is_told(self):
        for v in (-.0028, .0028):
            told = self.told([(i * v * .1, v) for i in range(12000)])  # twenty minutes
            self.assertAlmostEqual(told[-1], 11999 * v * .1, delta=.01)

    def test_standing_noise_is_not(self):
        told = self.told([((i % 2) * .0005, (i % 3 - 1) * .0001) for i in range(3000)])
        self.assertEqual(told[-1], 0)

    def test_last_step_of_braking_goes_forwards(self):
        told = self.told([(0, 1.), (.1, 1.), (.15, .5), (.17, -.002), (.17, 0.)])
        self.assertAlmostEqual(told[-1], .17, delta=.001)


class Standing(unittest.TestCase):
    """Two games and two bridges: the copy stands three metres off, and nobody drives."""

    def play(self, sign, looks, gap):
        temp = Path(tempfile.mkdtemp(prefix='tswmp-follower-'))
        port = T.free_port()
        a, b = T.Game(temp / 'a', T.ONE), T.Game(temp / 'b', T.TWO)
        yaw = (0 if looks > 0 else math.pi) - WEST_OF_9
        for game in (a, b):
            game.forward = f' anchor=x fwd={math.cos(yaw):.5f},{math.sin(yaw):.5f}'
            for loco in game.locos.values():
                loco['sign'] = sign
        b.locos[T.ONE]['x'] = gap
        procs, out = [], open(temp / 'out.txt', 'w+')
        try:
            procs.append(subprocess.Popen([sys.executable, '-B', '-m', 'tswmp.server', '--host', '127.0.0.1',
                                           '--port', str(port)], cwd=T.SERVER, stdout=out, stderr=out))
            for game in (a, b):
                procs.append(subprocess.Popen(
                    [sys.executable, '-B', '-u', str(paths.BRIDGE / 'bridge.py'), '--server', f'127.0.0.1:{port}',
                     '--run', str(game.run), '--kinematic'], stdout=out, stderr=out,
                    env={**os.environ, 'TSWMP_API_PORT': str(game.port), 'TSWMP_API_KEY': 'test'}))
            end, far = time.monotonic() + 40, 0.
            settled = None
            while time.monotonic() < end:
                off = abs(b.locos[T.ONE]['x'] - a.locos[T.ONE]['x'])
                far = max(far, off)
                settled = (settled or time.monotonic()) if b.follow and off < .1 else None
                if settled and time.monotonic() - settled > 3:
                    break
                time.sleep(.05)
            out.seek(0)
            text = out.read()
            self.assertIsNotNone(settled, text[-2500:])
            self.assertEqual(a.locos[T.ONE]['x'], 0)
            return far, text
        finally:
            for p in procs:
                p.kill()
                p.wait()
            a.alive = b.alive = False
            out.close()

    def test_looking_east_copy_ahead(self):
        far, text = self.play(1, 1, 3.3)
        self.assertLess(far, 3.4)
        self.assertNotIn('made it worse', text)

    def test_looking_west_copy_ahead(self):
        far, _ = self.play(-1, -1, 3.3)
        self.assertLess(far, 3.4)

    def test_looking_west_copy_behind(self):
        far, _ = self.play(-1, -1, -2.)
        self.assertLess(far, 2.1)

    def test_wrong_direction_is_taken_back(self):
        far, text = self.play(1, -1, 1.5)
        self.assertLess(far, 3.2)
        self.assertIn('made it worse', text)


if __name__ == '__main__':
    unittest.main()
