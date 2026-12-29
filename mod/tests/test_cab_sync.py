"""Cab profile, actual UDP relay, late join, stale frames and target selection."""
import asyncio
import time
import unittest
from types import SimpleNamespace as NS
from unittest.mock import Mock, AsyncMock, patch

import paths  # noqa: F401  puts the bridge and the server on the path
import world
import cab_sync
from tswmp import cab, protocol as P
from tswmp.client import Client
from tswmp.server import TswServer

VALUES = (0, 10000, 5000, cab.MISSING) + (1234,) * 38
NET = 123
TRAIN = P.Train(NET, 'br146', 'AB' * 16, .4, 0)


class CabTests(unittest.IsolatedAsyncioTestCase):
    def test_profile(self):
        frame = cab.pack(10, NET, VALUES)
        self.assertEqual(cab.unpack(frame), (10, NET, VALUES))
        text = 'cabread: vehicle ' + ','.join(map(str, VALUES))
        self.assertEqual(cab_sync.parse(text, 'vehicle'), VALUES)
        for bad in (None, text + ',1', text.replace('5000', '60000'), text.replace('vehicle', 'other')):
            self.assertIsNone(cab_sync.parse(bad, 'vehicle'))
        for bad in (frame[:-1], frame + b'x', frame[:8] + b'\x02' + frame[9:], frame[:-2] + b'\x00\x80'):
            with self.assertRaises(ValueError):
                cab.unpack(bad)

    def test_copy_must_be_active_and_not_the_player(self):
        w = world.World(None, None, print, route='Osten')
        w.trains[NET], w.local[NET] = TRAIN, 'car'
        task = Mock()
        task.done.return_value = False
        fleet = NS(workers={'car':(3,task)}, mine=None, world=w)
        client = NS(cabs={3:(15., 10, NET, VALUES)}, changed={3:15.}, others={3:P.TrainState(seq=11)},
                    roster={3:('A',cab.formation(NET))})
        def get(at=15.2):
            return cab_sync.target(fleet,client,3,at)
        self.assertEqual(get(), ('car',task,VALUES))
        self.assertIsNone(get(16))
        w.mine = 'car'
        self.assertIsNone(get())
        w.mine = None
        client.roster[4] = ('dup',cab.formation(NET))
        self.assertIsNone(get())
        del client.roster[4]
        task.done.return_value = True
        self.assertIsNone(get())
        task.done.return_value = False
        client.others[3].seq = 9
        self.assertIsNone(get())
        client.others[3].seq = 60
        self.assertIsNone(get())

    async def test_resend_full_state_after_missed_read(self):
        w = world.World(None, None, print, route='Osten')
        w.trains[NET], w.local[NET] = TRAIN, 'car'
        w.ready, w.session, w.mine = True, 'session', 'car'
        client = NS(send_cab=Mock(), cabs={})
        link = NS(client=client, hello=NS(formation=cab.formation(NET)))
        line = 'cabread: car ' + ','.join(map(str, VALUES))
        mod = NS(ask=AsyncMock(side_effect=[line, None, line, line]))
        fleet = NS(link=link, mine='car', world=w, mod=mod)
        messages = []
        with patch.object(cab_sync.asyncio, 'sleep', AsyncMock(side_effect=[None]*4 + [asyncio.CancelledError()])):
            with self.assertRaises(asyncio.CancelledError):
                await cab_sync.run(fleet, messages.append)
        self.assertEqual(client.send_cab.call_count, 3)
        for call in client.send_cab.call_args_list:
            self.assertEqual(call.args, (NET, VALUES))
        self.assertEqual(len(messages), 3)
        self.assertIn('waiting', messages[1])
        self.assertIn('sending', messages[-1])

    async def test_network(self):
        s = TswServer()
        s.trains['room'] = {NET:TRAIN}
        tr, _ = await asyncio.get_running_loop().create_datagram_endpoint(lambda:s,local_addr=('127.0.0.1',0))
        self.addCleanup(tr.close)
        async def connect(node, form='spectator|none',room='room'):
            c = Client()
            await c.join(tr.get_extra_info('sockname'),P.Hello(str(node),room,'Osten',form,switch_peer=node))
            self.addCleanup(c.transport.close)
            return c
        a = await connect(1,cab.formation(NET))
        a.send_state(P.TrainState())
        a.send_cab(NET,VALUES)
        b, other = await connect(2), await connect(3,room='other')
        await asyncio.sleep(.16)
        a.send_state(P.TrainState())
        a.send_cab(NET,VALUES)
        await asyncio.sleep(.06)
        self.assertEqual(b.cabs[a.pid][1:], (a.seq, NET, VALUES))
        self.assertFalse(other.cabs or a.cabs)
        old = b.cabs[a.pid]
        for seq in (1,2):
            data=cab.SOURCE.pack(a.pid)+cab.pack(seq,NET,(0,)*42)
            b.datagram_received(P.build(P.PType.CAB_STATE,data,b.pid,b.token),None)
        self.assertEqual(b.cabs[a.pid],old)
        b.send_state(P.TrainState())
        b.send_cab(NET,VALUES)
        await asyncio.sleep(.15)
        self.assertFalse(a.cabs)
        a.send_state(P.TrainState())
        a.send_cab(NET+1,VALUES)
        await asyncio.sleep(.05)
        self.assertEqual(b.cabs[a.pid],old)
        duplicate = await connect(4,cab.formation(NET))
        a.send_state(P.TrainState())
        a.send_cab(NET,(0,)*42)
        await asyncio.sleep(.05)
        self.assertEqual(b.cabs[a.pid],old)
        duplicate.bye()
        await asyncio.sleep(.15)
        a.send_state(P.TrainState())
        a.send_cab(NET,(0,)*42)
        await asyncio.sleep(.06)
        self.assertEqual(b.cabs[a.pid][-1],(0,)*42)
        a.bye()
        await asyncio.sleep(.05)
        self.assertFalse(b.cabs)


if __name__ == '__main__':
    unittest.main()
