"""Multi-copy selection, packet ordering, independent stops and playback preflight."""
import struct
import tempfile
from pathlib import Path
from types import SimpleNamespace
import unittest
from unittest.mock import AsyncMock, patch

import paths  # noqa: F401  puts the bridge and the server on the path
import bridge
import replay
from bridge import P


class FleetTests(unittest.IsolatedAsyncioTestCase):
    def test_choose_keeps_incumbent_and_excludes_my_train(self):
        world = SimpleNamespace(vehicle_of=lambda tag: tag.removeprefix("net:"))
        fleet = bridge.Fleet(None, None, "mine", SimpleNamespace(kinematic=None), world)
        peer = SimpleNamespace(changed=dict.fromkeys(range(1, 7), 10), others=dict.fromkeys(range(1, 7)),
                               roster={i: ("bot", tag + "|RVM") for i, tag in enumerate(
                                   ("net:A", "net:A", "net:B", "net:mine", "net:C", "stock"), 1)})
        self.assertEqual(fleet.choose(peer, 10), {"A":1, "B":3, "C":5})
        fleet.workers["A"] = (2, None)
        self.assertEqual(fleet.choose(peer, 10)["A"], 2)
        peer.changed[2] -= 2
        self.assertEqual(fleet.choose(peer, 10)["A"], 1)
        self.assertEqual(fleet.choose(peer, 20), {})
        fleet.args.kinematic = False
        self.assertEqual(len(fleet.choose(peer, 10)), 1)

    async def test_packet_order_and_wrap(self):
        client = bridge.Peer()
        def batch(n, m):
            body = bytes([2]) + b"".join(struct.pack("<I", i) + P.TrainState(seq=seq).pack()
                                          for i, seq in enumerate((n, m), 1))
            client.datagram_received(P.build(P.PType.SNAPSHOT, body, 42, 123), None)
        batch(8, 0xFFFFFFFF)
        self.assertFalse(client.changed)
        batch(9, 0)
        updates = client.changed.copy()
        batch(7, 0xFFFFFFFE)
        batch(9, 0)
        self.assertEqual(client.changed, updates)
        self.assertEqual([s.seq for s in client.others.values()], [9, 0])
        batch(10, 0)
        self.assertEqual(client.others[1].seq, 10)
        self.assertEqual(client.changed[2], updates[2])

    async def test_log_only_stops_matching_controller(self):
        line = "00:00:01 copy B follow: stopped (limit)\n"
        mod = SimpleNamespace(since=lambda _: line)
        for vehicle in ("A", "B"):
            f = bridge.Follower(None, mod, None, SimpleNamespace(kinematic=True))
            f.vehicle, f.offset, f.halt = vehicle, 0, AsyncMock()
            with patch.object(bridge, "read", AsyncMock(return_value=(None,None,None))):
                await f.check(None)
            self.assertEqual(f.halt.await_count, int(vehicle == "B"))
            self.assertEqual(f.offset, len(line))

    def test_playback_rejects_bad_record_or_duplicates(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "bot.jsonl"
            specs = [f"1={path}", f"2={path}"]
            rows = [dict(pos=[0, 51, 7], speed=0, t=t) for t in (0, .1, .2)]
            meta = dict(route="Osten", train="br146", kind="RVM_test")
            replay.write_run(path, rows, meta)
            self.assertEqual(len(replay.fleet_records(specs, "Osten")), 2)
            with self.assertRaises(ValueError):
                replay.fleet_records(specs, "TrainingCentre")
            with self.assertRaises(ValueError):
                replay.fleet_records(specs * 2, "Osten")
            for invalid in (dict(speed=50), dict(speed=float("nan")), dict(t=1), dict(t=0)):
                replay.write_run(path, [rows[0], dict(rows[1], **invalid), rows[2]], meta)
                with self.assertRaises(ValueError):
                    replay.fleet_records(specs, "Osten")


if __name__ == "__main__":
    unittest.main()
