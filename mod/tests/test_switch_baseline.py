"""Actual localhost UDP, simulated TSW mailbox. No live server or game is touched."""
import asyncio
import tempfile
import time
import unittest

import paths  # noqa: F401  puts the bridge and the server on the path
import world
from test_switch_sync import A, B, Game, IDS
from tswmp import protocol as P
from tswmp.client import Client
from tswmp.server import TswServer


class BaselineGame(Game):
    busy = ignore = False

    async def ask(self, command, expect):
        name, session, *args = command.split()
        assert session == self.session
        if name not in ('jids', 'jalign') and not (name == 'jstates' and args):
            return await super().ask(command, expect)
        self.calls.append(command)
        if name == 'jids':
            return 'jids: ' + ','.join(self.states)
        if name == 'jstates':
            self.token, = args
            return 'jstates: ' + ''.join(self.states.values()) + (' busy' if self.busy else ' stopped')
        token, *pairs = args
        assert token == self.token and not self.busy
        self.token = None
        plan = dict(zip(pairs[::2], pairs[1::2]))
        if self.blocked.intersection(plan):
            return 'error: locked'
        if not self.ignore:
            self.states.update(plan)
        return 'jalign: requested'

    @property
    def writes(self):
        return [c.split()[3:] for c in self.calls if c.startswith('jalign ')]


class BaselineTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.folder, self.log = tmp.name, []
        self.srv = TswServer()
        tr, _ = await asyncio.get_running_loop().create_datagram_endpoint(
            lambda: self.srv, local_addr=('127.0.0.1', 0))
        self.addCleanup(tr.close)
        self.addr = tr.get_extra_info('sockname')
        self.host, self.guest = await self.game(), await self.game()
        self.room = self.host.room
        self.guest.mod.states[A] = self.guest.mod.states[B] = '1'
        self.srv.bind_switch_host(self.room, self.host.switches.node, lambda: self.host.switches.ids)

    async def game(self):
        mod = BaselineGame(self.folder)
        w = world.World(self.addr, mod, self.log.append, route='Osten')
        await w.open()
        self.addCleanup(w.transport.close)
        return w

    async def poll(self, count, *games):
        for _ in range(count):
            for w in games or (self.host, self.guest):
                await w.switches.poll(w.transport, w.mod.session)

    @property
    def status(self):
        return self.srv.switch_status(self.room)

    async def test_early_guest_does_not_win_and_ready_needs_readback(self):
        h, g = self.host, self.guest
        await self.poll(3, g)
        self.assertFalse(self.status.ready)
        for _ in range(8):
            await self.poll(1)
            if g.mod.writes:
                break
        self.assertEqual(g.mod.writes, [[A, '0', B, '0']])
        self.assertFalse(h.mod.writes)
        self.assertFalse(g.switches.ready or self.status.ready)
        await self.poll(2, g)
        self.assertFalse(self.status.ready)  # host has not read again after the plan
        self.assertFalse(self.srv.switches)
        await self.poll(2)
        self.assertTrue(self.status.ready and h.switches.ready and g.switches.ready)
        self.assertFalse(self.srv.switches)
        g.mod.states[A] = '1'  # ordinary local throws still work after join
        await self.poll(3)
        self.assertEqual(self.srv.switches[self.room], {A: (1, 1)})

    async def test_existing_revision_and_three_clients(self):
        self.srv.switches[self.room] = {A: (1, 7)}
        other = await self.game()
        await self.poll(9, self.host, self.guest, other)
        self.assertTrue(self.status.ready)
        self.assertEqual(self.status.confirmed, 3)
        self.assertEqual(self.guest.mod.writes, [[B, '0']])
        self.assertFalse(other.mod.writes)
        self.assertEqual(self.srv.switches[self.room], {A: (1, 7)})

    async def test_moving_game_unstable_stale_or_unidentified_host(self):
        h, g = self.host, self.guest
        board = self.srv.boards[self.room]
        board.host = None
        await self.poll(6)
        self.assertFalse(g.mod.writes)
        board.bind_host(h.switches.node, lambda: h.switches.ids)
        board.nodes[h.switches.node].pair_until = 0
        await self.poll(2, g)
        self.assertFalse(g.mod.writes)
        h.mod.busy = True
        await self.poll(4)
        self.assertFalse(g.mod.writes)
        h.mod.busy = False
        await self.poll(1)  # only one stopped reading
        self.assertFalse(g.mod.writes)
        g.mod.states[A] = 'x'
        await self.poll(4)
        self.assertFalse(self.status.ready or g.mod.writes)
        g.mod.states[A] = '1'
        await self.poll(6)
        self.assertTrue(self.status.ready)

    async def test_different_guid_set_even_at_same_size_blocks_correction(self):
        g = self.guest
        del g.mod.states[IDS[-1]]
        g.mod.states['F' * 32] = '0'
        await self.poll(7)
        self.assertFalse(g.mod.writes or self.srv.switches)
        self.assertEqual(self.status.result, P.SwitchResult.MISMATCH)

    async def test_blocked_and_accepted_but_not_applied(self):
        g = self.guest
        g.mod.blocked.add(B)
        await self.poll(7)
        self.assertTrue(g.mod.writes)
        self.assertFalse(self.status.ready or self.srv.switches)
        g.mod.blocked.clear()
        g.mod.ignore = True
        await self.poll(3)
        self.assertFalse(self.status.ready or self.srv.switches)
        g.mod.ignore = False
        await self.poll(8)
        self.assertTrue(self.status.ready)

    async def test_lost_plan_and_intervening_revision(self):
        g = self.guest
        send, saved = self.srv._send, []
        def lose(addr, packet):
            if P.parse(packet).ptype == P.PType.SWITCH_PLAN:
                saved.append(packet)
                return
            send(addr, packet)
        self.srv._send = lose
        for _ in range(9):
            await self.poll(1)
            if saved:
                break
        self.assertTrue(saved)
        self.assertFalse(g.mod.writes or self.status.ready)
        self.srv._send = send
        self.srv.datagram_received(P.switch_request(self.room, 8, {A: (1, 0)}), self.addr)
        g.datagram_received(saved[0], self.addr)
        await self.poll(9)
        self.assertTrue(self.status.ready)
        self.assertEqual(g.mod.writes, [[B, '0']])
        self.assertEqual(self.srv.switches[self.room], {A: (1, 1)})

    async def test_plan_needs_all_snapshot_parts_and_new_poll_after_reconnect(self):
        g = self.guest
        self.srv.switches[self.room] = dict.fromkeys(IDS[4:100], (0, 1))
        send, dropped = self.srv._send, set()
        def lose(addr, packet):
            p = P.parse(packet)
            if p.ptype == P.PType.SWITCH_PLAN:
                dropped.add(P.unpack_plan(p.payload)[0])
            if p.ptype == P.PType.SWITCHES:
                query, index, _, _ = P.unpack_switches(p.payload)
                if index == 1 and query in dropped:
                    return
            send(addr, packet)
        self.srv._send = lose
        for _ in range(9):
            await self.poll(1)
            if dropped:
                break
        self.assertTrue(dropped)
        self.assertFalse(g.mod.writes or self.status.ready)
        self.srv._send = send
        g.forget()
        await self.poll(10)
        self.assertTrue(self.status.ready)
        self.assertEqual(g.mod.writes, [[A, '0', B, '0']])

    async def test_multiple_batches_no_local_echo(self):
        for guid in IDS[:7]:
            self.guest.mod.states[guid] = '1'
        await self.poll(22)
        self.assertEqual([len(w) // 2 for w in self.guest.mod.writes], [3, 3, 1])
        self.assertTrue(self.status.ready)
        self.assertFalse(self.srv.switches)

    async def test_server_driver_motion_stale_and_stopped(self):
        peer = Client()
        await peer.join(self.addr, P.Hello('driver', self.room, 'Osten', 'net:1|loco',
                                          switch_peer=self.host.switches.node))
        self.addCleanup(peer.transport.close)
        await self.poll(6)
        self.assertFalse(self.guest.mod.writes)
        peer.send_state(P.TrainState(speed=-30))
        await asyncio.sleep(.03)
        await self.poll(2)
        self.assertFalse(self.guest.mod.writes)
        driver = self.srv.by_id[peer.pid]
        driver.state.speed = 0
        await self.poll(1)
        self.assertFalse(self.guest.mod.writes)
        driver.motion_at -= 5
        driver.state_at -= 5
        await self.poll(1)
        self.assertFalse(self.guest.mod.writes)
        driver.state_at = time.monotonic()
        await self.poll(4)
        self.assertTrue(self.status.ready)


if __name__ == '__main__':
    unittest.main()
