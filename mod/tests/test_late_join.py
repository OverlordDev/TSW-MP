"""Protocol and bridge checks. Run this file with --lua for the loopback + real Lua controller test."""
import argparse
import asyncio
import tempfile
import time
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch, AsyncMock

import paths  # noqa: F401  puts the bridge and the server on the path
import bridge as b
from bridge import P, worlds
import late_join as lj
from test_switch_sync import Game

A, B, ID = 'A'*32, 'B'*32, 'F'*32
TRAIN = P.Train(71, 'br146', A, .25, 0)
SRC = Path(__file__).resolve().parent


class LateTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.mod = SimpleNamespace(ask=AsyncMock(), run=Path(tmp.name))
        self.w = worlds.World(None, self.mod, print, route='Osten')
        self.w.trains[71] = TRAIN
        self.w.clock = lambda: 12100
        self.w.switches.until = time.monotonic()+5
        self.st = P.TrainState(seq=20, pos=(100.,51.,7.), speed=10.)
        self.report = P.LiveTrain(71, 3, 20, P.LiveStatus.MOVING, P.RailFix(TRAIN,19,95.))
        self.client = SimpleNamespace(roster={3:('driver','net:71|test')}, changed={3:time.monotonic()},
            stamps={3:12000}, others={3:self.st}, live_train=AsyncMock(return_value=self.report))
        self.w.link = SimpleNamespace(client=self.client)

    def test_time(self):
        self.assertAlmostEqual(lj.interpolate([(10,20.),(10.1,19.)],10.04),19.6)
        self.assertIsNone(lj.interpolate([(1,2),(2,3)],1.1))
        self.assertIsNotNone(lj.sample(self.client,self.report,self.w.clock))
        self.st.seq=19
        self.assertIsNone(lj.sample(self.client,self.report,self.w.clock))
        self.st.seq=20
        self.client.stamps[3] -= 600
        self.assertIsNone(lj.sample(self.client,self.report,self.w.clock))

    async def test_lookup_no_fallback(self):
        for value in [None, P.LiveTrain(71,0,0,P.LiveStatus.HOLD),
                      P.LiveTrain(71,0,0,P.LiveStatus.WAIT), P.LiveTrain(71,0,0,P.LiveStatus.CONFLICT)]:
            self.client.live_train.return_value = value
            await self.w.place(71,TRAIN)
        self.mod.ask.assert_not_called()

    async def test_alignment(self):
        self.w.local[71],self.w.base[71]=ID,-9.25
        self.mod.ask.return_value = 'rail: along=-4.250 off=0.010 v=0.000 ms=12100'
        async def align(gps=0):
            return await lj.align(self.w,self.client,71,3,ID,(51.,7.),lambda *a:gps)
        self.assertEqual(await align(),100.)
        self.assertIsNone(await align(4))
        self.mod.ask.return_value = 'rail: along=-4.250 off=3.100 v=0.000 ms=12100'
        self.assertIsNone(await align())
        self.mod.ask.return_value = 'error: different facing'
        self.assertIsNone(await align())
        self.w.switches.until=0
        self.assertIsNone(await align())

    async def test_restart_with_parked_copy(self):
        self.w.local[71], self.w.base[71] = ID, -9.23
        self.w.tickets[71] = ['a'*24, 'br146', A, .5, 0]
        self.st.speed = -.001
        self.client.live_train.return_value = P.LiveTrain(71,3,20,P.LiveStatus.PARKED)
        self.mod.ask.return_value = 'rail: along=-9.246 off=0.000 v=0.000 ms=12100'
        async def align(gap=.005):
            return await lj.align(self.w,self.client,71,3,ID,(51.,7.),lambda *a:gap)
        self.assertEqual(await align(), 100.)
        self.assertIsNone(await align(.5))
        self.mod.ask.return_value = 'rail: along=-6.246 off=0.000 v=0.000 ms=12100'
        self.assertIsNone(await align())
        self.mod.ask.return_value = 'rail: along=-9.246 off=0.000 v=0.000 ms=12100'
        self.st.speed = .5
        self.assertIsNone(await align())
        self.st.speed = 0.
        self.w.switches.until=0
        self.assertIsNone(await align())
        self.w.switches.until=time.monotonic()+5
        self.client.live_train.return_value = P.LiveTrain(71,4,20,P.LiveStatus.PARKED)
        self.assertIsNone(await align())
        self.client.live_train.return_value = P.LiveTrain(71,3,20,P.LiveStatus.PARKED)
        self.w.tickets.clear()
        self.assertIsNone(await align())

    async def test_receipt(self):
        self.mod.ask.side_effect=[f'shift: ribbon={B} pos=0.300000 flip=1',None]
        await self.w.place(71,TRAIN)
        self.assertIn(f'{5+10*(lj.LEAD+.1):.3f}',self.mod.ask.await_args_list[0].args[0])
        self.assertIn(' 1 moving ',self.mod.ask.await_args_list[1].args[0])
        self.assertIsNone(self.w.vehicle_of('net:71'))
        resumed=worlds.World(None,self.mod,print,route='Osten')
        resumed.trains[71]=TRAIN
        self.mod.ask.side_effect=[f'spawned: id={ID} cars={ID}', 'where: along=9.25']
        await resumed.place(71,TRAIN)
        self.assertEqual(resumed.vehicle_of('net:71'),ID)
        self.assertEqual(resumed.base[71],-9.25)
        self.assertEqual(sum(c.args[0].startswith('spawn ') for c in self.mod.ask.await_args_list),1)
        resumed.switches.until=time.monotonic()+5
        ticket=resumed.tickets[71][0]
        self.mod.ask.side_effect=['retired: incomplete',f'retired: {ticket} gone']
        await resumed.replace_distant(71,ID)
        self.assertEqual(resumed.local[71],ID)
        resumed.retry.clear()
        await resumed.replace_distant(71,ID)
        self.assertNotIn(71,resumed.local)
        self.assertNotIn(71,resumed.tickets)
        self.w.local[72]=ID
        await self.w.replace_distant(72,ID) # original, no receipt

    async def test_walking_observer_switches_session(self):
        self.w.level = AsyncMock(return_value='WuppertalMap')
        self.w.mine = None
        self.mod.ask.side_effect=['me: none',f'me: id={ID} class=train']
        with patch.object(b.asyncio,'sleep',AsyncMock()):
            await b.watch_seat(self.mod,None,self.w,None,True)
            self.w.mine=ID
            self.w.local[71]=ID
            self.mod.ask.side_effect=[None,'me: none']
            await b.watch_seat(self.mod,ID,self.w,'net:71')
        self.assertEqual(self.mod.ask.await_count,4)

    async def test_missing_ipc_cannot_duplicate_train(self):
        self.w.local[71]=ID
        self.w.seen[71]=0
        self.w.session,self.w.ready='test',True
        step=['level: WuppertalMap','count: vehicles=1 session=test',None]
        self.mod.ask.side_effect=step+step+[None]
        await self.w.step()
        await self.w.step()
        self.assertEqual(self.w.local[71],ID)
        self.client.live_train.assert_not_called()

    async def test_lost_measurement(self):
        self.mod.ask.side_effect=[f'spawned: id={ID}',None]
        await self.w.moving_copy(71,TRAIN)
        self.assertIsNone(self.w.vehicle_of('net:71'))
        self.w.session,self.w.ready='test',True
        self.mod.ask.side_effect=['level: WuppertalMap','count: vehicles=1 session=test','where: along=-9.25']
        await self.w.step()
        self.assertEqual(self.w.vehicle_of('net:71'),ID)


def geo(d):
    return 51.25, 7.2 + d / b.distance((51.25,7.2),(51.25,7.201)) * .001


async def simulate(lua, run, index, speed):
    # The simulated track crosses a ribbon boundary. Supply only geometry,
    # vehicle enumeration, spawn delay and HTTP telemetry. The game-loop
    # controller, file IPC, follower, switch handshake and UDP are unchanged.
    proc=await asyncio.create_subprocess_exec(str(lua), str(SRC/'test_kin.lua'),str(paths.LUA/'loader.lua'),
        str(run)+'/',str(paths.LUA/'tswmp.lua'),'pipe','station',stdin=asyncio.subprocess.PIPE,
        stdout=asyncio.subprocess.PIPE)
    jobs, peers, sockets=[],[],[]
    async def line():
        data=await asyncio.wait_for(proc.stdout.readline(),3)
        assert data
        return data.decode().split()
    def frame():
        proc.stdin.write(f'{b.game_clock()/1000:.7f}\n'.encode())
    try:
        frame()
        cars=[await line() for _ in range(4)]
        vid,kind=cars[index]
        alias,count=[('br422',4),('br185x10',11),('br146',1)][index]
        t=P.Train(71,alias,A,.5,0)
        server=b.TswServer()
        server.trains['coop-osten']={71:t}
        sock,_=await asyncio.get_running_loop().create_datagram_endpoint(lambda:server,local_addr=('127.0.0.1',0))
        sockets.append(sock)
        addr=sock.get_extra_info('sockname')
        jobs.append(asyncio.create_task(server.tick_loop()))
        driver,viewer=b.Peer(),b.Peer()
        peers.extend([driver,viewer])
        sim=SimpleNamespace(s=0.,v=0.,start=None,placed=None,spawns=0,armed=None,errors=[])
        async def pump():
            while True:
                frame()
                vals=await line()
                sim.s,sim.v=map(float,vals[2*index:2*index+2])
                if abs(sim.v)>abs(speed)*.7:
                    now=time.perf_counter()
                    if not sim.armed:sim.armed=now
                    sim.errors.append(abs(sim.placed+sim.s-speed*(now-sim.start)))
                await asyncio.sleep(.012)
        jobs.append(asyncio.create_task(pump()))
        class Mod(b.Mod):
            async def ask(self,command,expect,timeout=3.):
                op,*args=command.split()
                if op=='shift':
                    assert args[0]==A
                    return f'shift: ribbon={B} pos={.5-float(args[2])/5000:.9f} flip=1'
                if op=='spawn':
                    assert args[1]==B and args[3:5]==['1','moving']
                    sim.spawns+=1
                    sim.placed=(.5-float(args[2]))*5000
                    await asyncio.sleep(.38)
                    ids=[vid]+[f'{i+400:032X}' for i in range(count-1)]
                    return f"spawned: id={vid} cars={','.join(ids)}"
                if op=='where':
                    return 'where: along=9.57 off=0.00'
                if op=='rail':
                    assert args[0]=='align' and args[2]==A
                    return (f'rail: along={sim.placed+sim.s-9.57:.4f} off=0.002 '
                            f'v={sim.v:.3f} ms={b.game_clock():.2f}')
                return await super().ask(command,expect,timeout)
        mod=Mod(run)
        async def setup():
            w=worlds.World(addr,mod,print,route='Osten')
            w.switches.mod=Game(run)
            w.session,w.ready,w.clock='PC@1',True,b.game_clock
            await w.open()
            sockets.append(w.transport)
            await w.poll_switches()
            await w.poll_switches()
            return w
        first=await setup()
        async def poll(w):
            while True:
                await asyncio.sleep(.38)
                await w.poll_switches()
        jobs.append(asyncio.create_task(poll(first)))
        await driver.join(addr,P.Hello('leader',first.room,'Osten',f'net:71|{kind}',switch_peer=0))
        driver.send_state(P.TrainState(pos=(0.,*geo(0.))))
        assert (await driver.check_switches()).ready
        sim.start=time.perf_counter()-4  # already moving before the observer connects
        async def drive():
            while True:
                now=time.perf_counter()
                d=(now-sim.start)*speed
                driver.send_state(P.TrainState(pos=(d,*geo(d)),speed=speed),now)
                await asyncio.sleep(.075)
        jobs.append(asyncio.create_task(drive()))
        await asyncio.sleep(.22)
        assert server.by_id[driver.pid].has_moved
        start=time.perf_counter()
        w=await setup()
        await viewer.join(addr,P.Hello('arriving',w.room,'Osten','spectator|none',switch_peer=w.switches.node))
        jobs.append(asyncio.create_task(poll(w)))
        w.link=SimpleNamespace(client=viewer)
        w.ask_server()
        cfg=SimpleNamespace(kinematic=None,max_speed=41,max_distance=100000)
        fleet=b.Fleet(w.link,mod,None,cfg,w)
        with patch.object(b,'position',lambda uid:geo(sim.placed+sim.s)),patch.object(b,'velocity',lambda uid:sim.v):
            worker=asyncio.create_task(fleet.run())
            jobs.append(worker)
            while time.perf_counter()-start<6 and not sim.armed:
                if 71 in w.trains and 71 not in w.local:await w.place(71,w.trains[71])
                await asyncio.sleep(.055)
            await asyncio.sleep(2)
            worker.cancel()
            await asyncio.gather(worker,return_exceptions=True)
            assert sim.armed and len(sim.errors)>40, (sim,(run/'mod.log').read_text()[-800:])
            assert sim.spawns==1 and len(w.members.get(71,(vid,)))==count
            print(f'{alias} {speed*3.6:+.0f} km/h, joined after {sim.armed-start:.2f}s, '
                  f'worst {max(sim.errors):.3f}m, final {sim.errors[-1]:.3f}m')
            assert max(sim.errors)<8 and sim.errors[-1]<3
            assert not list(run.glob('target-*.txt'))
    finally:
        for j in jobs:j.cancel()
        await asyncio.gather(*jobs,return_exceptions=True)
        for p in peers:
            if p.transport:p.transport.close()
        for sock in sockets:sock.close()
        if proc.returncode is None:proc.kill()
        await proc.wait()


if __name__=='__main__':
    parser=argparse.ArgumentParser()
    parser.add_argument('--lua',type=Path,required=True)
    args=parser.parse_args()
    for idx,v in [(0,140/3.6),(1,-100/3.6),(2,18/3.6)]:
        with tempfile.TemporaryDirectory() as d:
            asyncio.run(simulate(args.lua,Path(d),idx,v))
