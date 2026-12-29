"""The recorder and the comparison, against a drive whose true error and clock error are known."""
import io
import json
import math
import random
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path

import paths  # noqa: F401  puts the bridge and the server on the path
import bridge
import compare_drives as cd
import drive_log

LAT, LON = 51.2540, 7.1500
_, N = bridge.flat((LAT, LON), (LAT + 1e-3, LON))
E, _ = bridge.flat((LAT, LON), (LAT, LON + 1e-3))


def geo(d, angle=.7):
    return LAT + d * math.sin(angle) / N * 1e-3, LON + d * math.cos(angle) / E * 1e-3


def drive(behind, offset=5e6, drift=40e-6, trip=3.0, seconds=150, top=33.0):
    """The driver's clock is ms; the watcher's is offset + (1+drift)*ms. Returns the watcher's rows."""
    rng = random.Random(7)
    local = lambda t: offset + t * (1 + drift)

    def at(t):  # speed up at 1 m/s2, hold, slow down, stand for the last 20 s
        s, up = t / 1000, top
        hold = seconds - 20 - 2 * up
        if s < up: return s * s / 2, s
        if s < up + hold: return up * up / 2 + top * (s - up), top
        left = max(0.0, 2 * up + hold - s)
        return up * up + top * hold - left * left / 2, left
    rows = {'rx': [], 'copy': [], 'rtt': []}
    for seq, t in enumerate(range(0, seconds * 1000, 100)):
        d, v = at(t)
        if rng.random() > .05:
            rows['rx'].append((local(t + trip + rng.expovariate(1 / 12)), 2, seq, t, d, *geo(d), v))
    for t in range(1000, seconds * 1000 - 500, 230):
        d, v = at(t)
        rows['copy'].append((local(t), 2, 'net:7', 'A', *geo(d - behind), v, 0.0))
    for t in range(0, seconds * 1000, 500):
        rows['rtt'].append((local(t), 2 * trip + rng.expovariate(1 / 4)))
    rows['rx'].sort()
    return rows


class Compare(unittest.TestCase):
    def test_known_gap_is_found_whatever_the_clocks_say(self):
        for offset, drift in ((0.0, 0.0), (5e6, 40e-6), (-3e5, -40e-6)):
            samples = cd.compare(drive(1.5, offset, drift))
            fast = [s for s in samples if abs(s[2]) > 32]
            self.assertGreater(len(fast), 100)
            for s in fast:  # 1.5 ms of clock error is 5 cm at this speed
                self.assertAlmostEqual(s[3], -1.5, delta=.12)
                self.assertLess(s[4], .02)
            rest = [s for s in samples if abs(s[2]) < .01 and s[1] > samples[-1][1] - 10000]
            for s in rest:
                self.assertAlmostEqual(s[3], -1.5, delta=.005)

    def test_ping_correction_matters(self):
        rows = drive(0.0, trip=30.0)
        fixed = [abs(s[3]) for s in cd.compare(rows) if abs(s[2]) > 32]
        rows['rtt'] = []
        raw = [abs(s[3]) for s in cd.compare(rows) if abs(s[2]) > 32]
        self.assertLess(max(fixed), .15)
        self.assertGreater(min(raw), .8)  # 30 ms at 33 m/s

    def test_limits(self):
        self.assertTrue(cd.table(cd.compare(drive(0.05)))[1])
        self.assertFalse(cd.table(cd.compare(drive(4.0)))[1])


class Record(unittest.TestCase):
    def tearDown(self):
        drive_log.stop()

    def test_round_trip_and_report(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp:
            said = []
            path = drive_log.start(temp, said.append, role='guest', name='Артём', room='r', route='Osten')
            rows = drive(.05, seconds=100)
            for kind, items in rows.items():
                for at, *rest in items:
                    drive_log.note(kind, *rest, at=at)
            drive_log.note('say', '12:00:00 joined moving train')
            text = path.read_text('utf-8')  # readable while still open: the bridge gets killed
            self.assertEqual(text.count('\n'), 2 + sum(map(len, rows.values())))
            path.with_name('cut.jsonl').write_text(text + '["rx",12', 'utf-8')
            out = io.StringIO()
            with redirect_stdout(out):
                self.assertEqual(cd.main([str(path.with_name('cut.jsonl')), str(path)]), 0)
            self.assertIn('builds: the same', out.getvalue())
            self.assertIn('joined moving train', out.getvalue())
            self.assertEqual(said, [])
            drive_log.stop()

    def test_an_error_only_ends_the_recording(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp:
            path = drive_log.start(temp, print, role='host', name='a', room='r', route='Osten')
            drive_log.note('copy', object())  # not JSON
            drive_log.note('copy', 1)
            self.assertIsNone(drive_log._out)
            self.assertEqual(len(path.read_text('utf-8').splitlines()), 1)
            said = []
            self.assertIsNone(drive_log.start(path, said.append, role='x'))  # a file, not a folder
            self.assertEqual(len(said), 1)
            drive_log.note('copy', 1)

    def test_ping(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp:
            path = drive_log.start(temp, print, role='host', name='a', room='r', route='Osten')
            sent = drive_log.ping()
            self.assertEqual(len(sent), 8)
            drive_log.pong(sent, drive_log.clock() + 5)
            for bad in (b'bridgepp', b'', b'\xff' * 8):
                drive_log.pong(bad, drive_log.clock())
            rows = [json.loads(line) for line in path.read_text('utf-8').splitlines()][1:]
            self.assertEqual(len(rows), 1)
            self.assertAlmostEqual(rows[0][2], 5, delta=3)
            drive_log.stop()


if __name__ == '__main__':
    unittest.main()
