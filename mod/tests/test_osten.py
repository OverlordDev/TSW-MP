"""Offline checks for route isolation and replay. No TSW installation required."""
import asyncio
import json
from pathlib import Path
from types import SimpleNamespace
import tempfile
import unittest
import paths  # noqa: F401  puts the bridge and the server on the path
import replay
from test_world import Game, RIBBON
import world
from tswmp import protocol as P
from tswmp.server import TswServer


class OstenTests(unittest.IsolatedAsyncioTestCase):
    async def test_route_and_train_storage(self):
        g = Game()
        stock = dict(g.vehicles)
        train = P.Train(7, 'class66', RIBBON, .4, 0)
        tc = world.World(None, g, print)
        tc.local[7] = '0' * 32
        tc.save()
        baseline = tc.table.read_bytes()
        w = world.World(None, g, print, route='Osten')
        self.assertEqual(w.local, {})
        self.assertNotEqual(tc.room, w.room)
        w.trains[7] = train
        for wrong in ('TrainingCentreMap', 'not-free-roam', 'FrontendLevel'):
            g.level = wrong
            await w.step()
            await w.step()
            self.assertEqual(g.vehicles, stock)
        g.level = 'WuppertalMap'
        await w.step()
        await w.step()
        w.save()
        self.assertEqual(g.spawned, 1)
        self.assertEqual(g.cleared, 0)
        self.assertIn('0' * 32, g.vehicles)
        self.assertEqual(tc.table.read_bytes(), baseline)
        (tc.table.parent / 'add.txt').write_text('remove all')
        self.assertIsNone(w.request())
        (w.table.parent / 'add.txt').write_text('class66')
        self.assertEqual(w.request(), 'class66')
        self.assertEqual(tc.request(), 'remove all')
        self.assertEqual(world.World(None, g, print, route='Osten').local, w.local)
        self.assertEqual(replay.Bridge(g.run, 'Osten').placed()['7'], w.local[7])

    async def test_catalog_and_bot(self):
        srv = TswServer(2)
        tr, _ = await asyncio.get_running_loop().create_datagram_endpoint(
            lambda: srv, local_addr=('127.0.0.1', 0))
        addr = tr.get_extra_info('sockname')
        try:
            for route, kind in [('Osten', 'br146'), ('TrainingCentre', 'class66')]:
                await replay.tell(addr, route, P.Train(7, kind, RIBBON, .1, 0))
            self.assertEqual((await replay.server_trains(addr, 'Osten'))[7].formation, 'br146')
            self.assertEqual((await replay.server_trains(addr, 'TrainingCentre'))[7].formation, 'class66')
        finally:
            tr.close()

    async def test_different_recording(self):
        with tempfile.TemporaryDirectory() as folder:
            p = Path(folder) / 'run.jsonl'
            for route, meta in [('TrainingCentre', {'route': 'Osten'}), ('Osten', {})]:
                p.write_text(json.dumps(dict(meta, train='br146')))
                with self.assertRaisesRegex(SystemExit, 'another map'):
                    await replay.play(SimpleNamespace(file=p, route=route))


if __name__ == '__main__':
    unittest.main()

