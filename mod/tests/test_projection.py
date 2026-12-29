"""Regression checks for Training Centre distances and parked copies (no game required)."""
import math
import time
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import AsyncMock, patch

import paths  # noqa: F401  puts the bridge and the server on the path
import bridge
from tswmp import protocol as P  # bridge puts the server folder on the path

SD = 'E006B2E642D2A39979B223AED16FCAA4'
EMU = 'DE0E54984E5ED2D8C451539E1A78FBF8'
PARKED = (51.11740931490745, 6.223151562665308)
LEADER = (51.11740921876142, 6.223149061956435)


class ProjectionTests(unittest.TestCase):
    def test_baseline_and_direction(self):
        self.assertAlmostEqual(bridge.distance(PARKED, LEADER), 0.175438, places=5)
        self.assertEqual(bridge.flat(PARKED, PARKED), (0, 0))
        for x, y in zip(bridge.flat(PARKED, LEADER), bridge.flat(LEADER, PARKED)):
            self.assertAlmostEqual(x, -y, places=10)
        self.assertIsNotNone(bridge.initial_axis(EMU, PARKED))
        self.assertIsNone(bridge.initial_axis(SD, PARKED))
        self.assertIsNone(bridge.initial_axis(EMU, (51.117, 6.19)))
        self.assertIsNone(bridge.initial_axis('unmapped', PARKED))

    def test_wuppertal_hbf_grid(self):
        # Independent centimetre XY readings are rounded in the in-game log.
        a = (51.2545586537741, 7.1501557583165205)
        b = (51.25431791366783, 7.149303099597148)
        self.assertAlmostEqual(bridge.distance(a,b), math.hypot(-8241+2224, 2364+163)/100, delta=.015)

    def test_outside_survey_preserves_old_model(self):
        self.assertEqual(bridge.flat((0, 0), (1, 1)), (math.radians(1) * 6371000,) * 2)



class StampTests(unittest.IsolatedAsyncioTestCase):
    async def test_position_keeps_its_time_when_the_speed_answers_late(self):
        class End(Exception):
            pass
        sent, answered = [], []

        def position(vehicle):
            if sent:
                raise End()
            answered.append(time.perf_counter())
            return LEADER

        def velocity(vehicle):
            time.sleep(0.15)  # seen in game: now and then the speed answers up to this much later
            return 38.0

        peer = bridge.Peer()
        peer.transport, peer.pid = SimpleNamespace(sendto=sent.append), 1
        with patch.object(bridge, 'position', position), patch.object(bridge, 'velocity', velocity), \
                self.assertRaises(End):
            await bridge.send(SimpleNamespace(client=peer), EMU)
        stamp = P.TrainState.unpack(P.parse(sent[0]).payload).t_ms
        late = (stamp - int(answered[0] * 1000)) & 0xFFFFFFFF
        self.assertLess(late, 40, f'stamped {late} ms after the position was true')


class RestTests(unittest.IsolatedAsyncioTestCase):
    async def test_last_step_both_directions(self):
        class End(Exception):
            pass
        for sign in (-1, 1):
            sent = []
            link = SimpleNamespace(client=SimpleNamespace(send_state=lambda state, at: sent.append(state)))
            samples = [(PARKED, float(sign), 0.0), (LEADER, 0., 0.1), (LEADER, 0., 0.2), End()]
            with patch.object(bridge, 'read', AsyncMock(side_effect=samples)), self.assertRaises(End):
                await bridge.send(link, EMU)
            self.assertAlmostEqual(sent[-1].pos[0], sign * bridge.distance(PARKED, LEADER))
            self.assertEqual(sent[-1].speed, 0.)

    async def test_fine_trim_only_when_parked_on_same_track(self):
        for dest, v, correct in [(LEADER, 0, True), (LEADER, 1, False),
                                 ((LEADER[0]+0.000001, LEADER[1]), 0, False),
                                 ((PARKED[0], PARKED[1]+0.0000001), 0, False)]:
            mod = SimpleNamespace(since=lambda offset: '')
            f = bridge.Follower(None, mod, SD, SimpleNamespace(kinematic=True))
            f.vehicle, f.offset, f.last = EMU, 0, None
            f.heading, f.anchor = bridge.initial_axis(EMU, PARKED), None
            f.base, f.still, f.shift, f.reported_stop = 0., -10., 0., False
            state = SimpleNamespace(speed=v, pos=(0., *dest))
            with patch.object(bridge, 'read', AsyncMock(return_value=(PARKED, 0., 0.))), patch.object(bridge, 'say'):
                await f.check(state)
            self.assertAlmostEqual(f.shift, -0.175438 if correct else 0., places=5)


if __name__ == '__main__':
    unittest.main()

