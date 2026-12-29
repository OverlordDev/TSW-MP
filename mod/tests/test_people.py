"""Two bridges, a real server and two folders where a game would read and write."""
import asyncio
import math
import tempfile
import time
import types
import unittest
from pathlib import Path

import paths  # noqa: F401  puts the bridge and the server on the path
import bridge
import people_sync
import world as worlds
from tswmp import people, protocol as P
from tswmp.server import TswServer

A, B = 'A' * 32, 'B' * 32  # the same train in the two games
LONG = {A: tuple(f'{i:032X}' for i in range(1, 5)), B: tuple(f'{i:032X}' for i in range(11, 15))}  # and a set of four cars


class Codec(unittest.TestCase):
    def test_round_trip_and_refusals(self):
        p = people.Person(7, 123, (738.5, 60, 185), -90.5, people.SIT, 0, 'CH_M_White02', 'Male_Hair_LowPonytail', car=3)
        q = people.Person.unpack(p.pack())
        self.assertEqual([getattr(p, k) for k in p.__slots__], [getattr(q, k) for k in q.__slots__])
        self.assertLess(len(p.pack()), 150)
        for change in (dict(head='../x'), dict(hair='a b'), dict(head='x' * 49), dict(pose=2), dict(car=64), dict(net=0), dict(gender=2), dict(yaw=math.nan),
                       dict(pos=(math.inf, 0, 0)), dict(pos=(2e4, 0, 0))):
            bad = people.Person.unpack(p.pack())
            for k, v in change.items():
                setattr(bad, k, v)
            with self.assertRaises(ValueError):
                bad.pack()
        raw = p.pack()
        for data in (raw[:-1], raw + b'x', raw[:10], b'', raw[:people.BODY.size] + b'\xff\x00', raw[:people.BODY.size] + b'\x02\xff\xff\x00'):
            with self.assertRaises(ValueError):
                people.Person.unpack(data)

    def test_told_with_a_name(self):
        p = people.Person(7, 0, (1, 2, 3), 0, 0, 0)
        who, q = people.unpack_told(people.pack_told(5, 'Машинист', p.pack()))
        self.assertEqual((who, q.name, q.seq), (5, 'Машинист', 7))
        data = people.pack_told(5, 'Ник', p.pack())
        for bad in (data[:4], data[:6], data[:-1], data + b'x', data[:4] + b'\xff' + data[5:], data[:5] + b'\xff' + data[6:]):
            with self.assertRaises(ValueError):
                people.unpack_told(bad)

    def test_half_written_file(self):
        line = f'5 {A} 1 2 3 4 5 6 7 8 1 0 CH_M_White02 - end\n'
        self.assertEqual(people_sync.parse(line), (5, A, [1, 2, 3, 4], [5, 6, 7, 8], (1, 0, 'CH_M_White02', '')))
        for cut in range(len(line) - 1):
            self.assertIsNone(people_sync.parse(line[:cut]))


class Together(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        loop = asyncio.get_running_loop()
        self.server = TswServer()
        tr, _ = await loop.create_datagram_endpoint(lambda: self.server, local_addr=('127.0.0.1', 0))
        self.addr = tr.get_extra_info('sockname')
        self.server.trains['coop-osten'] = {
            123: P.Train(123, 'br146', '0' * 32, .5, 0), 456: P.Train(456, 'br422', '0' * 32, .6, 0)}
        ticks = asyncio.create_task(self.server.tick_loop())
        self.addCleanup(tr.close)
        self.addCleanup(ticks.cancel)
        self.said = []

    async def join(self, link, node, name='Ник'):
        c = bridge.Peer()
        await c.join(self.addr, P.Hello(name, 'coop-osten', 'Osten', 'spectator|none', switch_peer=node))
        if link.client:
            link.client.transport.close()
        link.client = c

    async def player(self, node, vehicle):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        world = worlds.World(None, None, self.said.append, route='Osten')
        world.trains = dict(self.server.trains['coop-osten'])
        world.bind(123, (vehicle,))
        world.bind(456, LONG[vehicle])
        link = types.SimpleNamespace(client=None)
        await self.join(link, node)
        task = asyncio.create_task(people_sync.run(link, Path(folder.name), world, self.said.append))
        self.addAsyncCleanup(self.stop, task, link)
        return types.SimpleNamespace(folder=Path(folder.name), link=link, node=node, world=world, n=0)

    async def stop(self, task, link):
        task.cancel()
        await asyncio.gather(task, return_exceptions=True)
        link.client.transport.close()

    @staticmethod
    def stand(p, vehicle='-', at=(0, 0, 0, 0), ground=(0, 0, 0, 0), pose=0):
        p.n += 1
        numbers = ' '.join(f'{v:.1f}' for v in (*at, *ground))
        (p.folder / 'people-me.txt').write_text(f'{p.n} {vehicle} {numbers} {pose} 0 CH_M_White02 - end\n')

    @staticmethod
    def seen(p):
        text = (p.folder / 'people.txt').read_text().split('\n') if (p.folder / 'people.txt').exists() else ['']
        return [r.split() for r in text[1:-1] if r != 'end'] if text[-2:] == ['end', ''] else None

    async def show(self, p, seconds, **where):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            self.stand(p, **where)
            await asyncio.sleep(.1)

    async def test_ground_train_and_new_seat(self):
        a, b = await self.player(1, A), await self.player(2, B)
        await self.show(a, .8, ground=(1000380.5, -199450, 66, 56))
        (who, _, frame, x, y, z, yaw, pose, gender, head, hair, name), = self.seen(b)
        self.assertEqual((frame, x, y, z, yaw, pose, gender, head, hair),
                         ('-', '1000380.5', '-199450.0', '66.0', '56.0', '0', '0', 'CH_M_White02', '-'))
        self.assertEqual(self.seen(a), [])  # nobody sees themselves
        # in the train: the friend's own id of it, and the place inside
        await self.show(a, .5, vehicle=A, at=(738, 60, 185, 0), ground=(1, 2, 3, 4), pose=1)
        row, = self.seen(b)
        self.assertEqual((row[0], *row[2:8]), (who, B, '738.0', '60.0', '185.0', '0.0', '1'))
        # sitting down makes a new connection: still the same person, not a second one
        await self.join(a.link, a.node)
        await self.show(a, .6, vehicle=A, at=(700, 60, 185, 0), pose=1)
        row, = self.seen(b)
        self.assertEqual((row[0], row[3]), (who, '700.0'))
        # in the third car of a set: that very car for the friend, not the first one
        for car in (0, 2, 3):
            await self.show(a, .4, vehicle=LONG[A][car], at=(100, 20, 110, 0), ground=(1, 2, 3, 4))
            row, = self.seen(b)
            self.assertEqual(row[2:4], [LONG[B][car], '100.0'])
        # a train the friend does not have: nobody in the air
        b.world.members.clear()  # its cars are not known there
        await self.show(a, .4, vehicle=LONG[A][2], at=(100, 20, 110, 0))
        self.assertEqual(self.seen(b), [])
        del b.world.local[123]
        await self.show(a, .4, vehicle=A, at=(700, 60, 185, 0), pose=1)
        self.assertEqual(self.seen(b), [])
        # a train only this game knows: the place on the ground
        await self.show(a, .4, vehicle='C' * 32, at=(1, 2, 3, 0), ground=(500, 600, 70, 9))
        self.assertEqual(self.seen(b)[0][2:6], ['-', '500.0', '600.0', '70.0'])

    async def test_game_stops_and_starts_again(self):
        a, b = await self.player(1, A), await self.player(2, B)
        a.n = 5000
        await self.show(a, .8, ground=(1, 2, 3, 4))
        self.assertEqual(len(self.seen(b)), 1)
        beat = (b.folder / 'people.txt').read_text().split()[0]
        await asyncio.sleep(people_sync.FRESH + .5)  # the same file is no news
        self.assertEqual(self.seen(b), [])
        self.assertNotEqual(beat, (b.folder / 'people.txt').read_text().split()[0])
        a.n = 0
        await self.show(a, .8, ground=(9, 2, 3, 4))
        self.assertEqual(self.seen(b)[0][3], '9.0')
        self.assertEqual([s.split()[1:] for s in self.said].count(['1', 'is', 'with', 'you', '(Ник)']), 2)

    @unittest.skipUnless(people_sync.PAINTER.is_file(), 'needs mod/native/TSWChat.exe')
    async def test_name_over_the_head(self):
        a, b = await self.player(1, A), await self.player(2, B)
        await self.show(a, 1.5, ground=(1, 2, 3, 4))
        row, = self.seen(b)
        picture = b.folder / 'names' / f'{row[11]}.png'
        self.assertRegex(row[11], '^[0-9a-f]{24}$')
        self.assertEqual(picture.read_bytes()[:4], b'\x89PNG')
        self.assertEqual([p.name for p in (b.folder / 'names').iterdir()], [picture.name])
        self.assertTrue(any(s.endswith('(Ник)') for s in self.said))
        # another name after a new connection: another picture
        await self.join(a.link, a.node, name='Другой')
        await self.show(a, 1.5, ground=(1, 2, 3, 4))
        self.assertNotIn(self.seen(b)[0][11], ('-', row[11]))
        self.assertEqual(len(list((b.folder / 'names').iterdir())), 2)

    async def test_no_painter_no_harm(self):
        said = []
        with tempfile.TemporaryDirectory() as d:
            for painter in (Path(d) / 'nothing.exe', Path(d)):
                plates = people_sync.Plates(Path(d) / 'names', said.append, painter)
                self.assertEqual((plates.key(''), plates.key('Ник')), ('-', '-'))
                await asyncio.gather(*plates.jobs.values())
                self.assertEqual(plates.key('Ник'), '-')
                self.assertEqual(len(plates.jobs), 1)  # one try
        self.assertEqual(len(said), 2)

    async def test_server_refuses(self):
        a, b = await self.player(1, A), await self.player(2, B)
        c = a.link.client
        c.send_person(people.Person(1, 999, (1, 2, 3), 0, 0, 0))  # no such train
        await asyncio.sleep(.1)
        good = people.Person(1, 0, (1, 2, 3), 0, 0, 0).pack()
        for data in (good[:-1], good + b'!', b''):
            c.transport.sendto(P.build(P.PType.PERSON, data, c.pid, c.token))
        c.transport.sendto(P.build(P.PType.PERSON, good, c.pid, c.token ^ 1))  # somebody else's number
        await asyncio.sleep(.3)
        self.assertEqual(b.link.client.people, {})
        passed, send, start = [], self.server._send, time.monotonic()
        self.server._send = lambda addr, data: (passed.append(1) if P.parse(data).ptype == P.PType.PERSON_AT else None, send(addr, data))
        for i in range(60):  # a flood is thinned out
            c.send_person(people.Person(2 + i, 0, (1, 2, 3), 0, 0, 0))
        await asyncio.sleep(.2)
        self.assertTrue(1 <= len(passed) <= (time.monotonic() - start) / .04 + 1, len(passed))
        self.assertLess(len(passed), 20)


if __name__ == '__main__':
    unittest.main()
