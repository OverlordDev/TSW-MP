"""Trains from the server: the real server over localhost, a fake game instead of the mod."""
import asyncio
import math
import random
import sys
import tempfile
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

import paths  # noqa: F401  puts the bridge and the server on the path
import bridge  # noqa: E402
import world  # noqa: E402
from tswmp import protocol as P  # noqa: E402
from tswmp.server import TswServer  # noqa: E402

world.CHECK = world.RETRY = world.FOLLOW = 0.0
RIBBON = 'F890A3FF4281C9DBCF76E891805D7049'
LENGTH = 528.0  # m, a ribbon
NEXT = '6A8CBFA74DF02754117B3D89E26F84FC'  # carries on where the first ends, laid the other way round
SHOUT = []


def metre(ribbon, pos):
    """Where an address is, in metres along the whole line; and which way its ribbon runs."""
    return (pos * LENGTH, 1) if ribbon == RIBBON else (2 * LENGTH - pos * LENGTH, -1)


def address(at):
    return (RIBBON, at / LENGTH) if at <= LENGTH else (NEXT, (2 * LENGTH - at) / LENGTH)


class Game:
    """Answers like tswmp.lua + spawn.lua. Vehicles stand on the line, at metres along it."""

    def __init__(self):
        self.run = tempfile.mkdtemp(prefix='tswmp-world-')
        self.level, self.beside, self.spawned = world.LEVEL, 0.5, 0
        self.session, self.cleared = 1, 0
        self.vehicles = {'0' * 32: 0.99 * LENGTH}  # a parked one the level starts with
        self.stuck = set()  # vehicles the game will not take away
        self.player, self.seated = 0.5 * LENGTH, False
        self.switch = False  # the track beside the player is not the one the train is on
        self.reach, self.located = math.inf, 0  # how far the game can walk the track from an address

    def nearest(self, ribbon, pos):
        here = metre(ribbon, pos)[0]
        return min(((abs(at - here), vid) for vid, at in self.vehicles.items()), default=(math.inf, '-'))

    async def ask(self, command, expect, timeout=3.0):
        name, *args = command.split()
        if name == 'level':
            return f'10:00:00 level: {self.level}'
        if name == 'jids':
            return '10:00:00 jids: -'
        if name == 'count':
            return f'10:00:00 count: vehicles={len(self.vehicles)} session=PC_{self.session}'
        if name == 'clear':
            keep = set(args[0].split(',')) | self.stuck
            gone = [vid for vid in self.vehicles if vid not in keep]
            for vid in gone:
                del self.vehicles[vid]
            self.cleared += 1
            return f'10:00:00 cleared: {len(gone)} trains removed, {len(self.vehicles)} vehicles left'
        if name == 'where':
            if args[0] not in self.vehicles:
                return f'10:00:00 error: no vehicle with id {args[0]}'
            at, way = metre(args[1], float(args[2]))
            if abs(self.vehicles[args[0]] - at) > self.reach:
                return '10:00:00 error: spawn.lua:1: the track ends before the vehicle'
            return f'10:00:00 where: id={args[0]} along={(self.vehicles[args[0]] - at) * way:.2f} off=0.00'
        if name == 'shift':
            at, way = metre(args[0], float(args[1]))
            if abs(float(args[2])) > self.reach:
                return '10:00:00 error: spawn.lua:1: the track ends there'
            ribbon, pos = address(at + float(args[2]) * way)
            flip = int(metre(ribbon, pos)[1] != way)
            return f'10:00:00 shift: ribbon={ribbon} pos={pos:.6f} flip={flip}'
        if name == 'locate':
            self.located += 1
            if self.switch:
                return '10:00:00 error: spawn.lua:1: the track beside you is 0.6 m from the vehicle: another one'
            facing = metre(args[1], float(args[2]))[1] * (-1 if int(args[3]) else 1)  # on the ground
            ribbon, pos = address(self.vehicles[args[0]] - float(args[4]) * facing)
            turned = int(metre(ribbon, pos)[1] != facing)
            return f'10:00:00 locate: ribbon={ribbon} pos={pos:.6f} dir={turned}'
        if name == 'trains':
            if args[0] not in self.vehicles:
                return None
            return f'10:00:00 trains: {args[0]} at=0,0,0 from_player={abs(self.vehicles[args[0]] - self.player):.1f}m'
        if name == 'remove':
            if self.seated:
                return '10:00:00 error: spawn.lua:1: stand up first: the train you sit in would go too'
            if args[0] not in self.vehicles:
                return f'10:00:00 error: no vehicle with id {args[0]}'
            del self.vehicles[args[0]]
            return f'10:00:00 removed: {args[0]} is gone (answered at once, new window)'
        if name in ('at', 'near'):
            ribbon, pos = (args[0], float(args[1])) if name == 'at' else (RIBBON, self.beside)
            gap, vid = self.nearest(ribbon, pos)
            gap = min(gap, 99999)
            return f'10:00:00 {name}: ribbon={ribbon} pos={pos:.6f} dir=0 at=1,2,3 from_you=4.7m nearest={gap:.1f}m {vid}'
        assert name == 'spawn' and args[1] in (RIBBON, NEXT), command
        vid = f'{random.getrandbits(128):032X}'  # a new id every time, as the game does
        at, way = metre(args[1], float(args[2]))
        # the middle is half a length behind the address, the way the train faces
        self.vehicles[vid] = at - 10.0 * way * (-1 if int(args[3]) else 1)
        self.spawned += 1
        return f'10:00:00 spawned: id={vid} at=0,0,0 off_spot=10.0m'


async def until(condition, what, seconds=3.0):
    for _ in range(int(seconds / 0.05)):
        if condition():
            print('ok  ', what)
            return
        await asyncio.sleep(0.05)
    raise AssertionError(what + '\n' + '\n'.join(SHOUT[-10:]))


async def following_a_server_train():
    """The friend sits in server train 7; here it is a vehicle with another id."""
    mine, copy = '1' * 32, '2' * 32
    asked, targets = [], []

    class Mod:
        run = tempfile.mkdtemp(prefix='tswmp-world-')

        async def ask(self, command, expect, timeout=3.0):
            asked.append(command.split())
            return f'10:00:00 {expect}id={copy} class=RVM_X'

        def size(self):
            return 0

        def write(self, name, text):
            targets.append(text.split())

    table = world.World(None, Mod(), SHOUT.append)
    table.local[7] = copy
    table.trains[7] = P.Train(7, 'class66', RIBBON, 0.3, 0)
    client = SimpleNamespace(roster={2: ('friend', 'net:7|RVM_X')}, others={2: None}, stamps={2: 0.0})
    link = SimpleNamespace(client=client, restart=lambda: None)
    client.others[2] = SimpleNamespace(seq=1, pos=(0.0, 51.1176, 6.2244), speed=0.0, t_ms=0)
    for mode in (None, True, False):
        asked.clear()
        targets.clear()
        args = SimpleNamespace(kinematic=mode, gain=2.9, max_speed=8.0, max_distance=2000.0)
        follower = bridge.Follower(link, table.mod, mine, args, table)
        with patch.object(bridge, 'position', lambda vehicle: (51.1176, 6.2244)), patch.object(bridge, 'say'):
            await follower.arm(client, 2)
        assert follower.armed and ['select' if mode is False else 'kinfo', copy] in asked, asked
        if mode is False:
            assert asked[-1][0] == 'follow' and len(targets[0]) == 3
        else:
            assert asked[-1] == ['kadd', copy, '3600', '8.0', '2000.0'], asked
            assert len(targets[0]) == 4 and follower.kinematic
    table.drop(7)
    assert table.vehicle_of('net:7') is None
    print('ok   server trains bind by local ID with timed kadd, explicit effort override, no deleted copy')



async def main():
    loop = asyncio.get_running_loop()
    server = TswServer()
    transport, _ = await loop.create_datagram_endpoint(lambda: server, local_addr=('127.0.0.1', 0))
    address_ = ('127.0.0.1', transport.get_extra_info('sockname')[1])
    tasks = []

    def join(game, name):
        made = world.World(address_, game, lambda s: SHOUT.append(f'{name}: {s}'))
        tasks.append(asyncio.create_task(made.run(period=0.05)))
        return made

    first = P.Train(7, 'br146', RIBBON, 0.3, 0)
    assert await world.put(address_, first, 'coop')
    print('ok   a train is stored without any player')
    assert not await world.put(address_, P.Train(8, 'x reload', RIBBON, 0.1, 0), 'coop')
    assert not await world.put(address_, P.Train(9, 'br146', RIBBON, 1.5, 0), 'coop')
    print('ok   the server refuses a name with a space and an address_ off the track')

    a = Game()
    a.level = 'FrontendLevel'
    wa = join(a, 'a')
    await asyncio.sleep(0.4)
    assert a.spawned == 0
    print('ok   nothing is placed in the menus')
    a.level = world.LEVEL
    await until(lambda: a.spawned == 1 and 7 in wa.local, 'who joins gets the train')
    assert '0' * 32 not in a.vehicles and a.cleared == 1, a.vehicles
    print('ok   and the level trains are gone, with nothing asked of the player')
    await asyncio.sleep(0.4)
    assert a.spawned == 1
    print('ok   and gets it once')

    b = Game()
    wb = join(b, 'b')
    await until(lambda: 7 in wb.local, 'a second player gets it too')
    assert wb.local[7] != wa.local[7]
    mine = wb.local[7]
    assert wb.tag(mine) == 'net:7' and wa.vehicle_of('net:7') == wa.local[7]
    assert wa.vehicle_of('net:99') is None and wa.vehicle_of('0' * 32) == '0' * 32
    print('ok   different ids in the two games, one name on the server')

    b.beside = 0.6
    (Path(b.run) / 'add.txt').write_text('class66\n')
    await until(lambda: b.spawned == 2 and a.spawned == 2 and len(wa.local) == 2,
                'a train added by one appears for the other')
    b.beside = 0.6
    (Path(b.run) / 'add.txt').write_text('class66\n')
    await until(lambda: any('track beside you is taken' in s for s in SHOUT), 'no train on top of a train')
    assert len(server.trains['coop']) == 2 and b.spawned == 2

    tasks[0].cancel()
    for vid in wa.local.values():
        a.vehicles[vid] += 150.0 if a.vehicles[vid] < 250 else -150.0  # driven away from its address_
    again = join(a, 'a2')
    assert again.tag(wa.local[7]) == 'net:7', 'the id is known before the first look at the game'

    await until(lambda: len(again.trains) == 2, 'a restarted bridge hears of the trains')
    await asyncio.sleep(0.5)
    assert a.spawned == 2 and again.local == wa.local, (a.spawned, again.local)
    print('ok   and does not double one that has been driven away')

    again.mine = again.local[7]  # player a drives train 7 away
    where_was = server.trains['coop'][7].pos
    a.vehicles[again.mine] = 0.8 * LENGTH
    await until(lambda: abs(server.trains['coop'][7].pos - (0.8 + 10.0 / LENGTH)) < 0.005,
                'the server learns where the driven train is now')
    assert server.trains['coop'][7].pos != where_was and server.trains['coop'][7].formation == 'br146'
    a.vehicles[again.mine] = 0.8 * LENGTH + 1.5  # creeps up to the mark and stops there
    await until(lambda: abs(server.trains['coop'][7].pos - (0.8 + 11.5 / LENGTH)) < 0.1 / LENGTH,
                'the last metre or so is told once the train stands')
    a.vehicles[again.mine] = 0.8 * LENGTH
    await until(lambda: abs(server.trains['coop'][7].pos - (0.8 + 10.0 / LENGTH)) < 0.1 / LENGTH,
                'also the other way')
    late = Game()
    wl = join(late, 'late')
    await until(lambda: 7 in wl.local, 'who joins later')
    assert abs(late.vehicles[wl.local[7]] - 0.8 * LENGTH) < 3, late.vehicles
    print('ok   finds it there')
    wherever = LENGTH + 100.0  # on over the joint, to the ribbon that runs the other way
    a.vehicles[again.mine] = wherever
    await until(lambda: server.trains['coop'][7].ribbon == NEXT, 'the address moves to the next ribbon')
    assert server.trains['coop'][7].direction == 1, server.trains['coop'][7]
    # further than the game can walk from the old address, and back over the joint
    assert a.located == 0
    a.reach, far = 20.0, 0.3 * LENGTH
    a.vehicles[again.mine] = far
    await until(lambda: server.trains['coop'][7].ribbon == RIBBON, 'the address is found anew')
    newcomer = Game()
    wn = join(newcomer, 'newcomer')
    await until(lambda: 7 in wn.local, 'who joins after that')
    assert a.located >= 1 and abs(newcomer.vehicles[wn.local[7]] - far) < 3, newcomer.vehicles
    print('ok   finds it there too, facing the same way')
    # Stop its polling loop before the transport closes.
    tasks[-1].cancel()
    await asyncio.gather(tasks[-1], return_exceptions=True)
    a.switch, sure = True, server.trains['coop'][7].pos
    a.vehicles[again.mine] = 0.6 * LENGTH
    await until(lambda: any(world.PLACE_LOST in s for s in SHOUT), 'on a switch it says the place is not saved')
    await asyncio.sleep(0.4)
    assert server.trains['coop'][7].pos == sure and sum(world.PLACE_LOST in s for s in SHOUT) == 1
    a.switch, a.reach = False, math.inf
    await until(lambda: any(world.PLACE_FOUND in s for s in SHOUT), 'and when it is saved again')
    a.vehicles[again.mine] = wherever
    await until(lambda: server.trains['coop'][7].ribbon == NEXT, 'and back on the other ribbon')
    await asyncio.sleep(0.4)
    across = Game()
    wx = join(across, 'across')
    await until(lambda: 7 in wx.local, 'who joins after that')
    assert abs(across.vehicles[wx.local[7]] - wherever) < 3, (across.vehicles[wx.local[7]], wherever)
    before = across.vehicles[wx.local[7]]
    wx.mine = wx.local[7]
    across.vehicles[wx.mine] = before + 30.0  # the same way along the line as before
    await asyncio.sleep(0.6)
    assert abs(metre(*[server.trains['coop'][7].ribbon, server.trains['coop'][7].pos])[0]
               - metre(NEXT, 1 - (100.0 + 10.0 + 30.0) / LENGTH)[0]) < 3, server.trains['coop'][7]
    print('ok   finds it facing the same way, and can carry it on from there')
    again.mine = None
    wx.mine = None

    a.level = 'FrontendLevel'
    await until(lambda: not again.local, 'leaving the level forgets the ids')
    a.vehicles, a.session = {'0' * 32: 0.99 * LENGTH}, 2
    a.level = world.LEVEL
    await until(lambda: a.spawned == 4 and len(again.local) == 2, 'the level restarted: placed again')

    c = Game()
    c.vehicles['1' * 32] = metre(server.trains['coop'][7].ribbon, server.trains['coop'][7].pos)[0] - 24  # something else near the first address_
    c.stuck = {'1' * 32}
    wc = join(c, 'c')
    await until(lambda: any('its place is taken' in s for s in SHOUT), 'a taken place is left alone')
    assert 7 not in wc.local

    fresh = Game()
    join(fresh, 'fresh')
    await until(lambda: fresh.spawned == 2, 'a new player gets the server trains')
    await asyncio.sleep(0.4)
    assert '0' * 32 not in fresh.vehicles and len(fresh.vehicles) == 2 and fresh.cleared == 1, fresh.vehicles
    print('ok   instead of the level ones, clearing once')

    def room(name):
        game = Game()
        made = world.World(address_, game, lambda s: SHOUT.append(f'{name}: {s}'), name)
        tasks.append(asyncio.create_task(made.run(period=0.05)))
        return game, made

    quiet, wq = room('empty')
    await asyncio.sleep(0.4)
    assert quiet.cleared == 0 and '0' * 32 in quiet.vehicles
    print('ok   a server with no trains leaves the level alone')
    (Path(quiet.run) / 'add.txt').write_text('class66\n')
    await until(lambda: quiet.cleared == 1 and len(wq.local) == 1, 'the first train added there')
    await asyncio.sleep(0.4)
    assert list(quiet.vehicles) == list(wq.local.values()) and quiet.spawned == 1, quiet.vehicles
    print('ok   stays, and the level ones go')

    marked, _ = room('marked')
    (Path(marked.run) / 'add.txt').write_text('clear\n')
    await until(lambda: marked.cleared == 1 and not marked.vehicles, 'train.cmd add clear still empties the yard')

    for net, pos in ((21, 0.5), (22, 0.5 + 10.0 / LENGTH)):  # parked 10 m apart
        assert await world.put(address_, P.Train(net, 'br146', RIBBON, pos, 0), 'sidings')
    side = Game()
    side.vehicles = {}
    ws = world.World(address_, side, lambda s: SHOUT.append(f'side: {s}'), 'sidings')
    tasks.append(asyncio.create_task(ws.run(period=0.05)))
    await until(lambda: any(s.startswith('side:') and 'is taken' in s for s in SHOUT), 'two trains side by side')
    assert len(ws.local) == 1 and side.spawned == 1, (ws.local, side.spawned)
    print('ok   are never taken for one')

    async def removal():
        for net, pos in ((31, 0.2), (32, 0.8)):
            assert await world.put(address_, P.Train(net, 'br146', RIBBON, pos, 0), 'remove')
        one, w1 = room('remove')
        two, w2 = room('remove')
        await until(lambda: len(w1.local) == 2 and len(w2.local) == 2, 'two players have two server trains')
        ask = lambda words: (Path(one.run) / 'add.txt').write_text(words + '\n')
        kept = server.trains['remove']

        one.player = 0.2 * LENGTH + 200
        ask('remove')
        await until(lambda: any('walk up to it' in s for s in SHOUT), 'nothing is removed from far away')
        assert all(t.formation == 'br146' for t in kept.values())

        two.seated = True
        one.player = 0.2 * LENGTH
        mine, theirs, other = w1.local[31], w2.local[31], w1.local[32]
        ask('remove')
        await until(lambda: kept[31].formation == world.GONE and mine not in one.vehicles,
                    'the one beside the player goes from the server and the track')
        assert other in one.vehicles and kept[32].formation == 'br146' and 31 not in w1.local
        await until(lambda: any('stand up first' in s for s in SHOUT), 'a seated friend keeps the copy for now')
        assert theirs in two.vehicles
        assert not await world.put(address_, P.Train(31, 'br146', RIBBON, 0.3, 0), 'remove') or kept[31].formation == world.GONE
        assert kept[31].formation == world.GONE
        print('ok   an old position update cannot bring it back')
        two.seated = False
        await until(lambda: theirs not in two.vehicles and 31 not in w2.local, 'and loses it on standing up', 8.0)

        late, w3 = room('remove')
        await until(lambda: len(w3.local) == 1 and late.spawned == 1, 'who joins later does not get it')

        ask('remove br146')
        await until(lambda: any('nothing or "all"' in s for s in SHOUT), 'a wrong word removes nothing')
        ask('remove all')
        await until(lambda: all(t.formation == world.GONE for t in kept.values()) and not w1.local and not w3.local,
                    'remove all empties the server and every track')
        assert not one.vehicles and not late.vehicles
        fresh_game, _ = room('remove')
        await asyncio.sleep(0.4)
        assert fresh_game.cleared == 0 and '0' * 32 in fresh_game.vehicles and fresh_game.spawned == 0
        print('ok   and then a new player gets the level as it is')

        assert await world.put(address_, P.Train(41, 'br146', RIBBON, 0.2, 0), 'menu')
        early = Game()
        early.level = 'FrontendLevel'
        waiting = world.World(address_, early, lambda s: SHOUT.append(f'menu: {s}'), 'menu')
        tasks.append(asyncio.create_task(waiting.run(period=0.05)))
        await until(lambda: 41 in waiting.trains, 'in the menus the list is known')
        (Path(early.run) / 'add.txt').write_text('remove all\n')
        await until(lambda: server.trains['menu'][41].formation == world.GONE, 'remove all works from the menus')
        early.level = world.LEVEL
        await asyncio.sleep(0.4)
        assert early.cleared == 0 and early.spawned == 0 and '0' * 32 in early.vehicles
        print('ok   so the level loads untouched')

    await removal()

    await following_a_server_train()

    for task in tasks:
        task.cancel()
    await asyncio.gather(*tasks, return_exceptions=True)
    transport.close()
    assert not any('trains from the server:' in s for s in SHOUT), SHOUT
    print('PASS')


if __name__ == '__main__':
    asyncio.run(main())
