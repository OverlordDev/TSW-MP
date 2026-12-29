"""Two real World clients on localhost. Only the Lua side of each game is simulated."""
import asyncio
import tempfile
import unittest
from pathlib import Path

import paths  # noqa: F401  puts the bridge and the server on the path
import world
from tswmp import protocol as P
from tswmp.server import TswServer


IDS = [f'{i:032X}' for i in range(1, 495)]
A, B = IDS[:2]


class Game:
    def __init__(self, folder):
        self.run = Path(folder)
        self.session, self.level = 'PC@1', 'WuppertalMap'
        self.states = dict.fromkeys(IDS, '0')
        self.blocked, self.calls = set(), []
        self.lose = False

    async def ask(self, command, expect):
        self.calls.append(command)
        name, *args = command.split()
        if name == 'level':
            return 'level: ' + self.level
        if name == 'count':
            return 'count: vehicles=0 session=' + self.session
        assert args[0] == self.session
        if name == 'jids':
            return 'jids: ' + ','.join(IDS)
        if name == 'jstates':
            if self.lose:
                self.lose = False
                return None
            return 'jstates: ' + ''.join(self.states.values())
        assert name == 'jset', command
        _, guid, state = args
        if guid in self.blocked:
            return '12:00:00 error: occupied'
        self.states[guid] = state
        return 'jset: lever ' + guid


class SwitchTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.srv, self.lines = TswServer(), []
        tr, _ = await asyncio.get_running_loop().create_datagram_endpoint(
            lambda: self.srv, local_addr=('127.0.0.1', 0))
        self.addCleanup(tr.close)
        self.addr = tr.get_extra_info('sockname')

    async def join(self, initial='0'):
        game = Game(self.tmp.name)
        game.states[A] = initial
        w = world.World(self.addr, game, self.lines.append, route='Osten')
        await w.open()
        self.addCleanup(w.transport.close)
        await w.step()
        await w.step()
        return w

    async def test_id_survives_map_and_process_restart(self):
        game = Game(self.tmp.name)
        a = world.World(self.addr, game, self.lines.append, route='Osten')
        a.remember_peer()
        original = a.switches.node
        a.forget()
        self.assertEqual(a.switches.node, original)
        b = world.World(self.addr, game, self.lines.append, route='Osten')
        b.remember_peer()
        self.assertEqual(b.switches.node, original)
        self.assertTrue((game.run / 'osten' / 'switch-peer.txt').exists())
        self.assertFalse((game.run / 'switch-peer.txt').exists())

    async def test_walkers_change_both_ways_and_late_join(self):
        a, b = await self.join(), await self.join()
        self.assertEqual(self.srv.switches, {})  # no upload of 494 defaults
        a.mod.states[A], a.mod.states[B] = 'x', '1'
        await a.step()
        self.assertEqual(self.srv.switches[a.room], {B: (1, 1)})
        a.mod.states[A], a.mod.lose = '1', True
        await a.step()
        self.assertNotIn(A, self.srv.switches[a.room])
        await a.step()
        await b.step()
        self.assertEqual((b.mod.states[A], b.mod.states[B]), ('1', '1'))
        await b.step()  # observed successful application
        b.mod.states[A] = '0'
        await b.step()
        await a.step()
        self.assertEqual(a.mod.states[A], '0')
        self.assertEqual(self.srv.switches[a.room], {A: (0, 2), B: (1, 1)})
        c = await self.join('1')
        self.assertEqual((c.mod.states[A], c.mod.states[B]), ('0', '1'))
        self.assertEqual(a.mod.calls.count('jids PC@1'), 1)
        self.assertFalse(a.trains)
        self.assertFalse(any('cannot sync' in s for s in self.lines), self.lines)

    async def test_busy_switch_retries_without_echo_and_resets_on_reload(self):
        a, b = await self.join(), await self.join()
        b.mod.blocked.add(A)
        a.mod.states[A] = '1'
        await a.step()
        await b.step()
        await b.step()
        self.assertEqual(b.mod.states[A], '0')
        self.assertEqual(sum('deferred' in s for s in self.lines), 1)
        self.assertEqual(self.srv.switches[a.room][A], (1, 1))
        b.mod.blocked.clear()
        await b.step()
        self.assertEqual(b.mod.states[A], '1')
        b.mod.level = 'FrontendLevel'
        await b.step()
        self.assertIsNone(b.switches.ids)
        b.mod.session, b.mod.level, b.mod.states[A] = 'PC@2', 'WuppertalMap', '0'
        await b.step()
        await b.step()
        self.assertEqual(b.mod.states[A], '1')
        self.assertEqual(self.srv.switches[a.room][A], (1, 1))

    async def test_lost_ack_and_delayed_duplicate_do_not_reverse_another_player(self):
        a, b = await self.join(), await self.join()
        a.mod.states[A] = '1'
        send = self.srv._send
        lost = []
        self.srv._send = lambda addr, data: lost.append(data)
        await a.step()
        self.srv._send = send
        self.assertIn(A, a.switches.pending)
        await b.step()
        await b.step()
        b.mod.states[A] = '0'
        await b.step()
        a.datagram_received(lost[0], self.addr)
        await a.step()
        self.assertEqual(a.mod.states[A], '0')
        self.assertEqual(self.srv.switches[a.room][A], (0, 2))

    async def test_physical_readback_departure_and_stale_peer(self):
        from tswmp.client import Client
        a,b = await self.join(), await self.join()
        peer = Client()
        await peer.join(self.addr,P.Hello('replay',a.room,'Osten','net:7|test',switch_peer=0))
        self.addCleanup(peer.transport.close)
        self.assertFalse((await peer.check_switches()).ready)
        await a.step()
        await b.step()
        self.assertTrue((await peer.check_switches()).ready)
        a.mod.states[A] = '1'
        await a.step()
        peer.send_state(P.TrainState(speed=2))
        self.assertFalse((await peer.check_switches()).ready)
        self.assertEqual(self.srv.by_id[peer.pid].last_seq,-1)
        b.mod.blocked.add(A)
        await b.step()
        await a.step()
        await b.step()
        self.assertEqual((await peer.check_switches()).result,P.SwitchResult.BLOCKED)
        b.mod.blocked.clear()
        await b.step()
        self.assertFalse((await peer.check_switches()).ready)
        b.mod.states[A] = '0'  # game accepted jset but never reached its target
        await b.step()
        self.assertFalse((await peer.check_switches()).ready)
        await b.step()
        self.assertTrue((await peer.check_switches()).ready)
        board=self.srv.boards[a.room]
        board.nodes[b.switches.node].until = 0
        self.assertEqual((await peer.check_switches()).result,P.SwitchResult.STALE)
        await b.step()
        self.assertTrue((await peer.check_switches()).ready)
        peer.send_state(P.TrainState(speed=2))
        await asyncio.sleep(.03)
        self.assertTrue(self.srv.by_id[peer.pid].replay_started)

    async def test_baseline_disagreement_and_unknown(self):
        a,b = await self.join(),await self.join('1')
        await a.step()
        await b.step()
        self.assertEqual(self.srv.switch_status(a.room).result,P.SwitchResult.MISMATCH)
        b.mod.states[A]='x'
        await b.step()
        self.assertEqual(self.srv.switch_status(a.room).result,P.SwitchResult.UNKNOWN)
        b.mod.states[A]='0'
        await b.step()
        await a.step()
        await b.step()
        # A has received the new revision but has not read the game again.
        waiting = self.srv.switch_status(a.room)
        self.assertEqual((waiting.result, waiting.confirmed), (P.SwitchResult.WAIT, 1))
        await a.step()
        self.assertTrue(self.srv.switch_status(a.room).ready)
        b.mod.lose=True
        await b.step()
        self.assertFalse(self.srv.switch_status(a.room).ready)

    async def test_local_throw_in_transition_and_new_remote_revision(self):
        a, b = await self.join(), await self.join()
        a.mod.states[A] = '1'
        await a.step()
        await b.step()
        await b.step()
        await a.step()
        self.assertTrue(self.srv.switch_status(a.room).ready)
        # A local transition of a previously confirmed lever must not be undone.
        b.mod.states[A] = 'x'
        await b.step()
        self.assertNotIn(A, b.switches.applying)
        b.mod.states[A] = '0'
        await b.step()
        self.assertEqual(self.srv.switches[a.room][A], (0, 2))
        # A new server revision arriving during an unreadable sample wins.
        a.mod.states[A] = 'x'
        await a.step()
        self.assertIn(A, a.switches.applying)
        a.mod.states[A] = '1'
        await a.step()
        self.assertEqual(a.mod.states[A], '0')
        self.assertEqual(self.srv.switches[a.room][A], (0, 2))
        await a.step()
        await b.step()
        self.assertTrue(self.srv.switch_status(a.room).ready)

    async def test_missing_status_and_late_answer(self):
        a, b = await self.join(), await self.join()
        await a.step()
        await b.step()
        await a.step()
        self.assertTrue(a.switches.ready)
        b.mod.states[A] = '1'
        await b.step()
        send, held = self.srv._send, []
        def no_status(addr, data):
            if P.parse(data).ptype == P.PType.SWITCH_STATUS:
                held.append(data)
            else:
                send(addr, data)
        self.srv._send = no_status
        await a.step()
        self.srv._send = send
        self.assertEqual(len(held), 1)
        self.assertFalse(a.switches.ready)
        self.assertEqual(a.mod.states[A], '0')
        a.datagram_received(held[0], self.addr)
        self.assertFalse(self.srv.switch_status(a.room).ready)
        await a.step()
        self.assertEqual(a.mod.states[A], '1')
        await b.step()
        self.assertFalse(self.srv.switch_status(a.room).ready)
        await a.step()
        self.assertTrue(self.srv.switch_status(a.room).ready)

    async def test_lost_outbound_watch_retries_after_transition(self):
        a = await self.join()
        await a.step()
        handle = self.srv._on_switches
        self.srv._on_switches = lambda *args: None
        a.mod.states[A] = '1'
        await a.step()
        self.srv._on_switches = handle
        self.assertIn(A, a.switches.pending)
        self.assertFalse(a.switches.ready)
        a.mod.states[A] = 'x'
        await a.step()
        self.assertNotIn(a.room, self.srv.switches)
        a.mod.states[A] = '1'
        await a.step()
        self.assertEqual(self.srv.switches[a.room][A], (1, 1))
        self.assertFalse(a.switches.ready)
        await a.step()
        self.assertTrue(a.switches.ready)

    async def test_two_required_gate_loss_legacy_and_revision_race(self):
        import replay
        from tswmp.client import Client
        self.srv.min_switch_peers = 2
        a = await self.join()
        await a.step()
        bots = [Client(), Client()]
        for i, peer in enumerate(bots):
            await peer.join(self.addr, P.Hello('replay', a.room, 'Osten', f'net:{i}|test', switch_peer=0))
            self.addCleanup(peer.transport.close)
        with self.assertRaisesRegex(ValueError, 'MISSING 1/2'):
            await replay.require_switches('Osten', bots)
        b = await self.join()
        await b.step()
        await a.step()
        await replay.require_switches('Osten', bots)
        old = Client()
        await old.join(self.addr, P.Hello('v1', a.room, 'Osten', 'net:10|old'))
        self.addCleanup(old.transport.close)
        with self.assertRaisesRegex(ValueError, 'LEGACY'):
            await replay.require_switches('Osten', bots)
        old.bye()
        await asyncio.sleep(.03)
        send, lost = self.srv._send, []
        def no_verdict(addr, data):
            if P.parse(data).ptype == P.PType.SWITCH_VERDICT:
                lost.append(data)
            else:
                send(addr, data)
        self.srv._send = no_verdict
        with self.assertRaisesRegex(ValueError, 'UNKNOWN'):
            await replay.require_switches('Osten', bots)
        self.assertEqual(len(lost), 2)
        self.srv._send = send
        for packet in lost:
            for peer in bots:
                peer.datagram_received(packet, self.addr)
        for peer in bots:
            # Even an early moving sample after a lost verdict has no permit.
            self.assertFalse(peer.switch_permit)
            peer.send_state(P.TrainState(speed=3.))
        await asyncio.sleep(.04)
        for peer in bots:
            self.assertEqual(self.srv.by_id[peer.pid].last_seq, -1)
            self.assertEqual(peer.errors.pop()[0], P.ErrCode.SWITCH_HOLD)
        await replay.require_switches('Osten', bots)
        # Even if both PCs agree again before departure, the prior dispatch
        # request was for a different revision.
        a.mod.states[A] = '1'
        await a.step()
        for w in [b, a, b]:
            await w.step()
        self.assertTrue(self.srv.switch_status(a.room).ready)
        for peer in bots:
            peer.send_state(P.TrainState(speed=3.))
        await asyncio.sleep(.04)
        for peer in bots:
            self.assertEqual(self.srv.by_id[peer.pid].last_seq, -1)
            self.assertEqual(peer.errors[-1][0], P.ErrCode.SWITCH_HOLD)
        await replay.require_switches('Osten', bots)
        for peer in bots:
            peer.send_state(P.TrainState(speed=3.))
        await asyncio.sleep(.04)
        self.assertTrue(all(self.srv.by_id[p.pid].replay_started for p in bots))

    async def test_partial_snapshot_is_never_applied(self):
        a = await self.join()
        snapshot = dict.fromkeys(IDS, (0, 1))
        snapshot[A] = (1, 1)
        self.srv.switches[a.room] = snapshot
        self.srv.boards[a.room].changed()
        send = self.srv._send
        def partial(addr, data):
            packet = P.parse(data)
            if packet.ptype != P.PType.SWITCHES or P.unpack_switches(packet.payload)[1] == 0:
                send(addr, data)
        self.srv._send = partial
        await a.step()
        self.assertEqual(a.mod.states[A], '0')
        self.srv._send = send
        await a.step()
        self.assertEqual(a.mod.states[A], '1')
        self.assertEqual(a.switches.server, snapshot)
        self.assertFalse(a.switches.ready)
        await a.step()
        self.assertTrue(a.switches.ready)


if __name__ == '__main__':
    unittest.main()
