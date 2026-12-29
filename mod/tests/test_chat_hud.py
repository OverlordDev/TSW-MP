"""Two chat views on a private UDP server. Does not open TSW, the HUD or a live room."""
import asyncio
import base64
from types import SimpleNamespace
import unittest

import paths  # noqa: F401  puts the bridge and the server on the path
import bridge as b
from chat_hud import Conversation, train_label


def decoded(s):
    return base64.b64decode(s, validate=True).decode('utf-8')


class ChatHudTest(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.server = b.TswServer()
        udp, _ = await asyncio.get_running_loop().create_datagram_endpoint(
            lambda: self.server, local_addr=('127.0.0.1', 0))
        self.addCleanup(udp.close)
        self.address = udp.get_extra_info('sockname')

    async def client(self, name, formation='spectator|none'):
        peer = b.Client()
        self.addCleanup(lambda: peer.transport and peer.transport.close())
        await peer.join(self.address, b.P.Hello(name, 'private', 'Osten', formation))
        return peer

    async def view(self, name, formation='spectator|none'):
        peer = await self.client(name, formation)
        link = SimpleNamespace(client=peer, hello=SimpleNamespace(formation=formation))
        world = SimpleNamespace(route='Osten', link=link)
        lines = []
        hud = Conversation(world, lambda *parts: lines.append(parts), name)
        task = asyncio.create_task(hud.run())

        async def stop():
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)

        self.addAsyncCleanup(stop)
        await self.until(lambda: hud.online_client is peer)
        return hud, lines

    async def until(self, condition):
        async def wait():
            while not condition():
                await asyncio.sleep(.01)
        await asyncio.wait_for(wait(), 3)

    async def test_two_way_cyrillic(self):
        a, left = await self.view('Ира')
        b_view, right = await self.view('Артём')
        await self.until(lambda: a.state[0] == b_view.state[0] == 2)
        self.assertEqual(len(self.server.by_id), 2)
        self.assertTrue(any(r[0] == 'J' and decoded(r[2]) == 'Артём' and r[3] for r in left))

        def messages(lines):
            return [(decoded(r[2]), decoded(r[3])) for r in lines if r[0] == 'M']

        a.submit('На втором пути')
        await self.until(lambda: messages(right))
        b_view.submit('Вижу тебя!')
        await self.until(lambda: len(messages(left)) >= 2 and len(messages(right)) >= 2)
        for lines in left, right:
            self.assertEqual(messages(lines), [('Ира', 'На втором пути'), ('Артём', 'Вижу тебя!')])
        b_view.peer().bye()
        b_view.world.link = None
        await self.until(lambda: a.state[0] == 1)
        self.assertTrue(any(r[0] == 'J' and decoded(r[2]) == 'Артём' and not r[3] for r in left))

    async def test_action_and_radio(self):
        a, left = await self.view('Ира', 'net:17|RVM_WPH_DB_BR422_Cab_Base_C')
        other, right = await self.view('Артём')
        await self.until(lambda: a.state[0] == other.state[0] == 2)
        a.submit('/r Выехала со станции')
        other.submit('/me открыл дверь')
        def rows(lines):
            return sorted((r[0], *(decoded(s) for s in r[2:])) for r in lines if r[0] in ('A', 'R'))
        await self.until(lambda: len(rows(left)) >= 2 and len(rows(right)) >= 2)
        for lines in left, right:
            self.assertEqual(rows(lines), [('A', 'Артём', 'открыл дверь'),
                ('R', 'Ира', 'Выехала со станции', 'BR 422')])
            self.assertTrue(any(r[0] == 'S' and decoded(r[4]) == 'Rhein-Ruhr Osten' for r in lines))
        other.submit('/r  ')
        self.assertTrue(other.queue.empty())
        self.assertEqual(right[-1][:2], ('N', 'warn'))

    def test_train_labels(self):
        for form, name in [('spectator|none', ''), ('net:22|RVM_TTC_BR146_C', 'BR 146'),
                           ('id|RVM_WPH_MRCE_BR185-5_C', 'BR 185.5'),
                           ('id|RVM_TTC_SD40-2_C','SD40-2'), ('id|RVM_TTC_Class323_DMS_A_C','Class 323'),
                           ('id|RVM_SEH_EWS_Class66_C', 'Class 66'), ('net:1|unknown', '')]:
            self.assertEqual(train_label(form), name)

    def test_switch_message_only_after_ready(self):
        out = []
        sync = SimpleNamespace(ready=True, display='READY 2/2', server={'3A6BE9AB': (1, 21)})
        view = Conversation(SimpleNamespace(switches=sync), lambda *r: out.append(r), 'Ира')
        view.switch_notices()
        sync.ready = False
        sync.server['3A6BE9AB'] = (0, 22)
        view.switch_notices()
        self.assertFalse(out)
        sync.ready = True
        view.switch_notices()
        view.switch_notices()
        self.assertEqual([decoded(row[2]) for row in out], ['стрелка #3A6BE9 → 0 (READY 2/2)'])

    async def test_queued_text_cannot_follow_login_change(self):
        hud, lines = await self.view('Ира')
        second = await self.client('Лена')
        hud.submit('Не отправлять после смены подключения')
        hud.world.link.client = second
        await self.until(lambda: hud.online_client is second)
        self.assertTrue(hud.queue.empty())
        self.assertTrue(any(r[:2] == ('N', 'warn') for r in lines))
        hud.submit('Новый сеанс')
        await self.until(lambda: any(r[0] == 'M' for r in lines))
        self.assertEqual([(decoded(r[2]), decoded(r[3])) for r in lines if r[0] == 'M'],
                         [('Лена', 'Новый сеанс')])
