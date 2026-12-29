"""Offline checks for shared signals and mapping any cab to a consist."""
import asyncio
import json
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import AsyncMock, patch

import paths  # noqa: F401  puts the bridge and the server on the path
import bridge
from bridge import P, worlds

RIBBON = 'AB'*16
CARS = tuple(f'{n:032X}' for n in range(1,12))


class Station(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.mod = SimpleNamespace(run=Path(tmp.name), ask=AsyncMock())
        self.log = []
        self.w = self.make()

    def make(self):
        return worlds.World(('127.0.0.1', 0), self.mod, self.log.append, route='Osten')

    async def test_members_and_rear_cab(self):
        for name, n in [('br422',4), ('br185x10',11)]:
            ids = CARS[:n]
            self.mod.ask.return_value = f"spawned: id={ids[0]} at=0,0,0 off_spot=9.0m cars={','.join(ids)}"
            got = await self.w.spawn(name, RIBBON, .5, 0)
            self.assertEqual(got,ids)
            self.w.bind(5,got)
            self.w.save()
            saved = self.make()
            saved.trains[5] = P.Train(5,name,RIBBON,.5,0)
            self.assertEqual(saved.members[5],ids)
            for uid in ids:
                self.assertEqual(saved.reference(uid),ids[0])
                self.assertEqual(saved.tag(uid),'net:5')
                self.assertEqual(saved.vehicle_of(saved.tag(uid)),ids[0])
            saved.forget()
            self.assertEqual(saved.reference(ids[-1]),ids[-1])
            self.assertFalse(saved.members)

    async def test_rear_driver_publishes_front_not_rear(self):
        self.w.bind(5,CARS[:4])
        self.w.ready = True
        self.w.level = AsyncMock(return_value=self.w.expected_level)
        self.mod.ask.return_value = f'kinfo: id={CARS[0]} class=RVM_Front_C'
        self.w.session='game1'
        driver = AsyncMock(return_value=(CARS[3],'RVM_Rear_C'))
        watch,send = AsyncMock(),AsyncMock()
        async def wait():
            await asyncio.Future()
        args = SimpleNamespace(spectate=False, drive='me', name='A',route='Osten')
        with patch.object(bridge,'own_loco',driver), patch.object(bridge,'watch_seat',watch), \
             patch.object(bridge,'Link') as link, patch.object(bridge,'Fleet') as fleet, \
             patch.object(bridge,'send',send):
            link.return_value.keep = wait
            fleet.return_value.run = wait
            await bridge.session(args,self.mod,('127.0.0.1',0),self.w)
        self.assertEqual(link.call_args.args[1].formation,'net:5|RVM_Front_C')
        self.assertEqual(send.call_args.args[1],CARS[0])
        self.assertEqual(watch.call_args.args[1],CARS[3])
        self.assertIsNone(self.w.mine)

    async def test_ignore_incomplete_or_duplicate_sets(self):
        for ids in [CARS[:1], CARS[:3], CARS[:3]+(CARS[1],), CARS[1:5], CARS[:3]+('0'*32,)]:
            self.mod.ask.return_value = f"spawned: id={CARS[0]} cars={','.join(ids)}"
            self.assertIsNone(await self.w.spawn('br422',RIBBON,.5,0))
        self.mod.ask.return_value = f'spawned: id={CARS[0]}'
        self.assertEqual(await self.w.spawn('br146',RIBBON,.5,0),CARS[:1])
        self.w.bind(1,CARS[:4])
        state=json.loads(self.w.state())
        state['members']['1'][3] = CARS[1]
        self.w.table.parent.mkdir(exist_ok=True)
        self.w.table.write_text(json.dumps(state))
        self.assertFalse(self.make().members)

    async def test_remove_from_tail(self):
        self.w.bind(1,CARS)
        self.w.trains[1]=P.Train(1,'br185x10',RIBBON,.5,0)
        self.mod.ask.side_effect=[f'trains: {uid} from_player={130-12*i}m' for i,uid in enumerate(CARS)]
        await self.w.remove(False)
        self.assertEqual(self.w.trains[1].formation,P.GONE)
        self.mod.ask.side_effect=None
        self.mod.ask.return_value=f'removed: {CARS[0]} is gone'
        await self.w.take(1,CARS[0])
        self.assertFalse(self.w.members or self.w.local)

    async def test_cab_swap_keeps_the_train_until_a_different_set(self):
        self.w.bind(5, CARS[:4])
        self.w.bind(6, CARS[4:])
        self.w.mine = CARS[0]
        self.w.level = AsyncMock(return_value=self.w.expected_level)
        self.mod.ask.side_effect = ['me: none'] + [f'me: id={uid} class=RVM_Cab_C'
                                                   for uid in (CARS[3], CARS[3], CARS[0], CARS[4])]
        with patch.object(bridge.asyncio, 'sleep', new_callable=AsyncMock), patch.object(bridge, 'say') as say:
            await bridge.watch_seat(self.mod, CARS[0], self.w, 'net:5')
        self.assertEqual(self.mod.ask.await_count, 5)
        self.assertEqual(sum('changed cab' in call.args[0] for call in say.call_args_list), 2)
        self.w.forget()
        self.mod.ask.side_effect = ['me: none', 'me: none', f'me: id={CARS[3]} class=RVM_Cab_C']
        with patch.object(bridge.asyncio, 'sleep', new_callable=AsyncMock), patch.object(bridge, 'say'):
            await bridge.watch_seat(self.mod, CARS[3], self.w, 'net:5')
        self.assertEqual(self.mod.ask.await_count, 8)

    def test_signal_monitor_loss_changes_and_recovery(self):
        green = P.Signal(RIBBON, CARS[0], 'Asp_Hp1_C', 0, 0, 0)
        red = P.Signal(*green.key, 'Asp_Hp0_C', 1, 2, 11)
        other = P.Signal(RIBBON, CARS[1], 'Asp_Hp0_C', -1, -1, -1)
        monitor = bridge.SignalComparison()
        rows = {1: {green.key: green, other.key: other}, 2: {red.key: red, other.key: other}}
        client = SimpleNamespace(pid=1, recent_signals=lambda *, current: rows.copy() if current else {})
        def update():
            with patch.object(bridge, 'say', self.log.append):
                self.log.clear()
                monitor.update(client, {green.key: '134'})
                return ' '.join(self.log)
        text = update()
        self.assertIn('shared=2 different=1', text)
        self.assertIn('signal 134', text)
        self.assertIn('aspect=Asp_Hp1_C/Asp_Hp0_C route=0/1 occupation=0/2 count=0/11', text)
        self.assertEqual(update(), '')
        rows[2][red.key] = P.Signal(*red.key, red.aspect, 1, 2, 10)
        self.assertIn('count=0/10', update())
        del rows[2][red.key]
        text = update()
        self.assertIn('unknown (no longer shared)', text)
        self.assertNotIn('matched again', text)
        rows[2][red.key] = red
        update()
        rows[2][red.key] = green
        self.assertIn('matched again', update())
        del rows[1]
        self.assertIn('unknown (no fresh shared signals)', update())
        self.assertEqual(update(), '')

    def test_signal_differences(self):
        text=f'{RIBBON}/{CARS[0]}/Asp_Hp1_C/0/0/0/134'
        rows,names=bridge.parse_signals(f'signals: {text} {text}')
        self.assertEqual(len(rows),1)
        k=rows[0].key
        self.assertEqual(names[k],'134')
        ours={k:rows[0]}
        self.assertEqual(bridge.signal_difference(ours,ours),(1,[]))
        self.assertEqual(bridge.signal_difference(ours,{}),(0,[]))
        self.assertEqual(bridge.signal_difference(ours,{k:P.Signal(*k,'Asp_Hp0_C',0,2,1)}),(1,[k]))
        self.assertEqual(bridge.parse_signals('signals: -'),([],{}))


if __name__ == '__main__':
    unittest.main()
