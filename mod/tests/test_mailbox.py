"""Bridge regressions without a running game. Each test has its own mailbox."""
import asyncio
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import AsyncMock, patch

import paths  # noqa: F401  puts the bridge and the server on the path
import bridge


class MailboxTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.path = Path(folder.name)
        self.mod = bridge.Mod(self.path)

    async def test_two_writers_wait_for_their_own_answer(self):
        other = bridge.Mod(self.path)

        async def fake_game():
            last = None
            for _ in range(2):
                while True:
                    await asyncio.sleep(.01)
                    cmd = self.path / 'cmd.txt'
                    if cmd.exists() and cmd.read_text() != last:
                        break
                last = cmd.read_text()
                await asyncio.sleep(.08)
                self.assertEqual(cmd.read_text(), last)
                with self.mod.log.open('a') as log:
                    log.write(f'10:00:00 > {last}10:00:00 ok: {last.split()[1]}\n')

        a, b, _ = await asyncio.wait_for(asyncio.gather(
            self.mod.ask('level', 'ok: '), other.ask('count', 'ok: '), fake_game()), 2)
        self.assertEqual([a, b], ['10:00:00 ok: level', '10:00:00 ok: count'])
        self.assertFalse(list(self.path.glob('*.tmp')))

    async def test_wrong_echo_and_interrupted_command_are_not_answers(self):
        for text in ('10:00:00 > 1 count\n10:00:00 level: FrontendLevel\n',
                     '10:00:00 > 1 level\n10:00:00 > 2 other\n10:00:00 level: FrontendLevel\n'):
            with patch.object(self.mod, 'since', return_value=text):
                self.assertIsNone(await self.mod.ask('level', 'level: ', timeout=.1))
            (self.path / 'cmd.txt').unlink()

    async def test_lost_level_then_real_exit(self):
        world = SimpleNamespace(expected_level='WuppertalMap', mine='A',
                                reference=lambda seat: seat, tag=lambda seat: seat,
                                level=AsyncMock(side_effect=[None, 'WuppertalMap', 'FrontendLevel']))
        mod = SimpleNamespace(ask=AsyncMock(return_value='me: id=A class=RVM_X'))
        with patch.object(bridge.asyncio, 'sleep', new_callable=AsyncMock), patch.object(bridge, 'say'):
            await bridge.watch_seat(mod, 'A', world, 'A')
        self.assertEqual(world.level.await_count, 3)
        self.assertEqual(mod.ask.await_count, 2)

    async def test_temporary_file_disappears(self):
        def interrupted(src, dest):
            src.unlink()
            raise FileNotFoundError()
        with patch.object(bridge.os, 'replace', interrupted):
            self.assertIsNone(await self.mod.ask('me', 'me: '))


if __name__ == '__main__':
    unittest.main()
