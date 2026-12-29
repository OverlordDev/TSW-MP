"""Doors and lights of a BR 146 in anybody's hands: two games, the real server and client over UDP."""
import asyncio
import time
import unittest
from types import SimpleNamespace as NS

import paths  # noqa: F401  puts the bridge and the server on the path
import world  # adds the server folder to the path
import bridge
import cab_sync
from tswmp import cab, protocol as P
from tswmp.server import TswServer

NET, DOOR, LIGHT, HANDLE = 123, 3, 18, 34
START = [0] * 42


class Game:
    """The mod's answers for one loco. Its doors behave like the real ones: see test_cab.lua."""
    def __init__(self, vehicle):
        self.vehicle, self.values = vehicle, list(START)
        self.near, self.refuse, self.snap, self.sets = True, False, False, []
        self.broken, self.peeks, self.own = False, 0, False
        self.target = [0] * cab.DOORS
        self.applied, self.moves = [], []

    async def move(self):
        then = time.monotonic()
        while True:  # a door travels for a second
            await asyncio.sleep(.03)
            now = time.monotonic()
            step, then = int((now - then) * 10000), now
            for i, to in enumerate(self.target):
                v = self.values[i]
                self.values[i] = min(to, v + step) if to > v else max(to, v - step)

    def hand(self, door=DOOR):
        """Press the door: it turns round, but only once it has arrived."""
        assert self.values[door] == self.target[door], 'still moving'
        self.target[door] = 10000 - self.target[door]

    def set(self, i, v):
        if i < cab.DOORS:
            assert v in (0, 10000)
            if self.target[i] != v:
                self.target[i] = v
                self.moves.append((i, v))
        elif self.values[i] != v:
            self.values[i] = v
            self.moves.append((i, v))

    async def ask(self, command, expect, timeout=3.):
        await asyncio.sleep(.05)  # what the real mailbox costs
        name, *args = command.split()
        text = f'{self.vehicle}/' + ','.join(map(str, self.values))
        if name == 'cabnear':
            self.peeks += 1
            if self.broken:
                return 'x error: tswmp.lua:1: no driver pawn'
            return 'x cabnear: ' + (text if self.near and not self.own else '-')
        if name == 'cabread':
            return f'x cabread: {text.replace("/", " ")}' if self.own else 'x error: driver changed'
        values = [int(v) for v in args[1].split(',')]
        assert args[0] == self.vehicle
        want = {i: v for i, v in enumerate(values) if v != cab.MISSING}
        if name == 'cabapply':
            assert len(values) == 42 and not self.own
            self.applied.append(want)
            for i, v in want.items():
                if i >= cab.DOORS or v in (0, 10000):
                    self.set(i, v)
            return f'x cabapply: {self.vehicle} written=0 matched={len(want)}'
        assert name == 'cabset' and len(values) == cab.LOOSE
        if self.refuse:
            return 'x error: no player'
        self.sets.append(want)
        for i, v in want.items():
            self.set(i, v)
        if self.snap and LIGHT in want:  # a switch that does not stay half way
            asyncio.get_running_loop().call_later(.1, lambda: self.values.__setitem__(
                LIGHT, 0 if self.values[LIGHT] < 10000 else 10000))
        return f'x cabset: {self.vehicle} written={len(want)} failed=0'


class DoorTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.server = TswServer()
        self.server.trains['room'] = {NET: P.Train(NET, 'br146', 'AB' * 16, .4, 0)}
        self.tr, _ = await asyncio.get_running_loop().create_datagram_endpoint(
            lambda: self.server, local_addr=('127.0.0.1', 0))
        self.addCleanup(self.tr.close)
        ticks = asyncio.create_task(self.server.tick_loop())
        self.addCleanup(ticks.cancel)
        self.said = []

    async def client(self, node, form='spectator|none'):
        c = bridge.Peer()
        await c.join(self.tr.get_extra_info('sockname'), P.Hello(str(node), 'room', 'Osten', form, switch_peer=node))
        self.addCleanup(c.transport.close)
        return c

    async def player(self, node):
        game = Game(f'car{node}')
        w = NS(ready=True, session='s', local={NET: game.vehicle}, doors={}, near={}, own_cab=None, mine=None,
               trains=self.server.trains['room'], tag=lambda v: f'net:{NET}', vehicle_of=lambda tag: game.vehicle)
        fleet = NS(world=w, mod=game, mine=None, workers={},
                   link=NS(client=await self.client(node), hello=NS(formation='spectator|none')))
        for job in (cab_sync.share(fleet, self.said.append), cab_sync.run(fleet, self.said.append), game.move()):
            task = asyncio.create_task(job)
            self.addCleanup(task.cancel)
        return game, fleet

    async def drive(self, game, fleet, node):
        """Sit down: a new connection that drives the train and sends its motion."""
        fleet.link.client.bye()
        fleet.link.client = client = await self.client(node, cab.formation(NET))
        fleet.link.hello.formation = cab.formation(NET)
        game.own, fleet.mine, fleet.world.mine = True, game.vehicle, game.vehicle
        async def motion():
            while client is fleet.link.client:
                client.send_state(P.TrainState())
                await asyncio.sleep(.1)
        task = asyncio.create_task(motion())
        self.addCleanup(task.cancel)
        return client

    async def follow(self, fleet):
        """The bridge of a watcher keeps a worker for the copy."""
        client = fleet.link.client
        await self.until(lambda: any(f == cab.formation(NET) for _, f in client.roster.values()))
        pid = next(p for p, (_, f) in client.roster.items() if f == cab.formation(NET))
        task = asyncio.create_task(asyncio.sleep(60))
        self.addCleanup(task.cancel)
        fleet.workers = {fleet.world.local[NET]: (pid, task)}

    def went(self, game, door=DOOR):
        return [v for i, v in game.moves if i == door]

    async def until(self, test, limit=2.):
        start = time.monotonic()
        while not test():
            self.assertLess(time.monotonic() - start, limit, 'did not happen')
            await asyncio.sleep(.01)
        return time.monotonic() - start

    async def test_open_here_close_there(self):
        (a, _), (b, _) = await self.player(1), await self.player(2)
        await asyncio.sleep(1.2)
        waits = []
        for _ in range(2):
            for one, other in ((a, b), (b, a)):
                one.hand()
                waits.append(await self.until(lambda: other.target == one.target))
                await self.until(lambda: other.values == one.values and other.values[DOOR] in (0, 10000))
        print(f'door starts at the friend after {min(waits):.2f}-{max(waits):.2f} s')
        self.assertLess(max(waits), 1.0)
        await asyncio.sleep(2.5)
        self.assertEqual((self.went(a), self.went(b)), ([0, 0], [10000, 10000]))  # nobody echoes anything back

    async def test_friend_closes_the_door_of_a_driver(self):
        """What failed on 29.12.2026: the player outside still counts as the driver."""
        (a, fa), (b, fb) = await self.player(1), await self.player(2)
        await self.drive(a, fa, 1)
        await self.follow(fb)
        await asyncio.sleep(2.6)
        a.hand()
        await self.until(lambda: b.values[DOOR] == 10000)
        b.hand()
        took = await self.until(lambda: a.target[DOOR] == 0)
        await asyncio.sleep(3.)
        self.assertEqual((a.values[DOOR], b.values[DOOR], self.went(a), self.went(b)), (0, 0, [0], [10000]))
        print(f"the driver's door starts closing {took:.2f} s after the friend's")
        a.values[LIGHT], a.values[HANDLE] = 6000, 4000
        await self.until(lambda: (b.values[LIGHT], b.values[HANDLE]) == (6000, 4000))
        b.values[LIGHT] = 2000
        await self.until(lambda: a.values[LIGHT] == 2000)
        self.assertEqual(a.values[HANDLE], 4000)
        self.assertTrue(all(min(w) >= cab.LOOSE for w in b.applied[-3:]))  # handles only
        fb.link.client.send_touch(NET, 99, {0: 0})
        with self.assertRaises(ValueError):
            fb.link.client.send_touch(NET, 100, {HANDLE: 0})

    async def test_far_copy_follows_the_driver_and_near_one_takes_hands(self):
        (a, fa), (b, fb) = await self.player(1), await self.player(2)
        b.near = False
        await asyncio.sleep(1.)
        await self.drive(a, fa, 1)
        await self.follow(fb)
        a.values[LIGHT] = 7000
        a.hand()
        await self.until(lambda: b.values[LIGHT] == 7000 and b.values[DOOR] == 10000, 3.)
        self.assertEqual(b.sets, [])
        b.near = True
        await asyncio.sleep(2.6)
        b.hand()
        await self.until(lambda: a.values[DOOR] == 0, 3.)

    async def test_half_way_switch_does_not_fight(self):
        (a, _), (b, _) = await self.player(1), await self.player(2)
        b.snap = True
        await asyncio.sleep(.9)
        for v in (2000, 4500, 7000, 9000, 10000):
            a.values[LIGHT] = v
            await asyncio.sleep(.2)
        await self.until(lambda: b.values[LIGHT] == 10000)
        await asyncio.sleep(1.)
        self.assertEqual((a.values[LIGHT], b.values[LIGHT], a.moves), (10000, 10000, []))

    async def test_click_into_place_is_not_a_hand(self):
        # 29.12.2026: the driver turned a switch slowly, it clicked into place in the friend's game,
        # and that went back as the friend's change and pulled the switch out of the driver's hand.
        (a, _), (b, _) = await self.player(1), await self.player(2)
        b.snap = True
        await asyncio.sleep(.9)
        for v in (2000, 3270, 4500, 3000, 1500, 2500):
            a.values[LIGHT] = v
            await asyncio.sleep(.8)
            self.assertEqual((a.values[LIGHT], b.values[LIGHT], a.moves), (v, 0, []))
        await self.until(lambda: a.values[LIGHT] == 0)  # he let go half way: both games end the same
        a.values[LIGHT] = 10000
        await self.until(lambda: b.values[LIGHT] == 10000)
        await asyncio.sleep(1.)
        b.values[LIGHT] = 0  # a real hand there still counts
        await self.until(lambda: a.values[LIGHT] == 0)

    async def test_different_controls_at_once(self):
        (a, _), (b, _) = await self.player(1), await self.player(2)
        await asyncio.sleep(1.2)
        a.hand()
        b.values[LIGHT] = 5000
        await self.until(lambda: a.values == b.values and a.values[DOOR] == 10000 and a.values[LIGHT] == 5000, 3.)
        a.hand(), b.hand()                         # the same door at the same moment
        await asyncio.sleep(2.5)
        self.assertEqual((a.values, a.values[DOOR]), (b.values, 0))
        a.hand()
        await asyncio.sleep(.1)
        b.hand()
        await asyncio.sleep(2.5)
        self.assertEqual((a.values, a.values[DOOR]), (b.values, 10000))

    async def test_refused_door_ends_the_same_in_both_games(self):
        (a, _), (b, _) = await self.player(1), await self.player(2)
        await asyncio.sleep(1.2)
        real, b.set = b.set, lambda i, v: None     # the friend's game says yes and does nothing
        a.hand()
        await self.until(lambda: a.values[DOOR] == 10000)
        await self.until(lambda: a.values[DOOR] == 0, 5.)
        b.set = real
        await asyncio.sleep(1.)
        self.assertEqual(a.values, b.values)

    async def test_games_that_start_different_agree_and_late_joiner_gets_it(self):
        a, _ = await self.player(1)
        a.values[DOOR] = a.target[DOOR] = 10000
        await asyncio.sleep(1.5)
        b, _ = await self.player(2)
        await self.until(lambda: b.values[DOOR] == 10000, 3.)
        await asyncio.sleep(.5)
        self.assertEqual((a.values[DOOR], a.moves), (10000, []))

    async def test_far_train_waits_and_does_not_undo(self):
        (a, _), (b, _) = await self.player(1), await self.player(2)
        await asyncio.sleep(1.2)
        b.near = False
        await asyncio.sleep(.5)
        a.hand()
        await asyncio.sleep(1.5)
        self.assertEqual((b.values[DOOR], b.moves), (0, []))
        b.near = True
        await self.until(lambda: b.values[DOOR] == 10000, 3.)
        await asyncio.sleep(.5)
        self.assertEqual(a.values[DOOR], 10000)

    async def test_lost_packets_and_refusal(self):
        (a, fleet), (b, _) = await self.player(1), await self.player(2)
        await asyncio.sleep(1.2)
        real, drops = fleet.link.client.send_touch, []
        def lossy(*args):
            drops.append(args)
            if len(drops) > 3:
                real(*args)
        fleet.link.client.send_touch = lossy
        b.refuse = True
        a.hand()
        await asyncio.sleep(1.6)
        self.assertEqual(b.values[DOOR], 0)
        self.assertEqual(len(self.said), 1)
        b.refuse = False
        await self.until(lambda: b.values[DOOR] == 10000, 3.)

    async def test_door_opened_while_leaving_and_release_of_the_copy(self):
        (a, fa), (b, fb) = await self.player(1), await self.player(2)
        await asyncio.sleep(1.)
        driver = await self.drive(a, fa, 1)
        await self.follow(fb)
        a.values[LIGHT] = 7000
        await self.until(lambda: b.values[LIGHT] == 7000)
        await asyncio.sleep(2.2)
        a.hand()                                       # opened while getting out
        driver.bye()
        b.values[LIGHT], fb.workers = 3000, {}         # the released copy moves by itself: not a hand
        fa.link.client = await self.client(1)
        a.own, fa.link.hello.formation, fa.mine, fa.world.mine = False, 'spectator|none', None, None
        await self.until(lambda: b.values[DOOR] == 10000 and b.values[LIGHT] == 7000, 4.)
        await asyncio.sleep(1.)
        self.assertEqual((a.values[DOOR], a.values[LIGHT], a.moves), (10000, 7000, []))

    async def test_unreadable_game_says_so_and_stays_quiet(self):
        a, _ = await self.player(1)
        a.broken = True
        await asyncio.sleep(2.6)
        self.assertLessEqual(a.peeks, 2)
        self.assertEqual(len(self.said), 1)
        self.assertIn('no driver pawn', self.said[0])

    async def test_wire(self):
        data = cab.pack_touch(NET, 7, {DOOR: 10000, 0: 0})
        self.assertEqual(cab.unpack_touch(data), (NET, 7, {DOOR: 10000, 0: 0}))
        self.assertEqual(cab.unpack_touch(cab.pack_touch(NET, 0, {})), (NET, 0, {}))
        for bad in (data[:-1], data + b'x', data[:-2] + b'\xff\xff', data[:9] + b'\x1e' + data[10:]):
            with self.assertRaises(ValueError):
                cab.unpack_touch(bad)
        for changes in ({cab.LOOSE: 1}, {0: 10001}):
            with self.assertRaises(ValueError):
                cab.pack_touch(NET, 1, changes)
        a, b = await self.client(1), await self.client(2)
        a.send_touch(NET, 0, {DOOR: 1000, 0: 5})
        await asyncio.sleep(.05)
        b.send_touch(NET, 0, {DOOR: 9000, 1: 6})  # only fills gaps
        await asyncio.sleep(.05)
        self.assertEqual((a.loose[NET][2][:4], a.loose), ((5, 6, cab.MISSING, 1000), b.loose))
        a.send_touch(NET, 2, {DOOR: 2000})
        a.send_touch(NET, 1, {DOOR: 3000})        # late packet
        a.send_touch(NET + 1, 3, {DOOR: 1})       # no such train
        await asyncio.sleep(.05)
        self.assertEqual((a.loose[NET][1], b.loose[NET][2][DOOR], list(b.loose)), (2, 2000, [NET]))


if __name__ == '__main__':
    unittest.main()
