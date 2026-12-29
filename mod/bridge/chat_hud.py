"""Chat on the active game connection. The HUD speaks lines on private pipes only."""
import asyncio
import base64
import os
import re
from pathlib import Path
import subprocess

from tswmp import chat

HERE = Path(__file__).resolve().parents[1]
HUD = HERE / 'native' / 'TSWChat.exe'


def encode(s):
    return base64.b64encode(s.encode('utf8')).decode('ascii')


def nickname(path):
    if not path.exists():
        return 'player'
    return chat.display_name(path.read_text(encoding='utf-8-sig').strip()) or 'player'


ROUTES = {'Osten': 'Rhein-Ruhr Osten', 'TrainingCentre': 'Training Centre'}


def train_label(formation):
    """Only display a model from the player's connection, never from their chat text."""
    tag, _, model = formation.partition('|')
    if tag == 'spectator':
        return ''
    m = re.search(r'(?:^|_)(BR|Class|SD)[ _-]?(\d{2,3})(?:[-.](\d))?(?:_|$)', model, re.I)
    if not m:
        return ''
    prefix, digits, version = m.groups()
    label = {'br': 'BR ', 'class': 'Class ', 'sd': 'SD'}[prefix.lower()] + digits
    return label + (('-' if prefix.lower() == 'sd' else '.') + version if version else '')


class Conversation:
    """Keep the view across cab changes. Never submit a draft under a different login."""
    def __init__(self, world, write, name):
        self.world, self.write = world, write
        self.queue = asyncio.Queue(5)
        self.state = None
        self.name = chat.display_name(name)
        self.last_switches = None
        self.online_client = None

    def peer(self):
        return self.world.link and self.world.link.client

    def notice(self, msg, style='info'):
        self.write('N', style, encode(msg))

    def status(self, online=0, capacity=0, pid=0):
        state = (online, capacity, pid)
        if state != self.state:
            self.state = state
            route = ROUTES.get(self.world.route, self.world.route)
            self.write('S', online, capacity, pid, encode(route), encode(self.name))

    def switch_notices(self):
        # Read only the existing confirmation. Don't announce unconfirmed targets.
        sync = getattr(self.world, 'switches', None)
        if not sync or not sync.ready or not (sync.display or '').startswith('READY '):
            return
        if self.last_switches == sync.server:
            return
        previous, self.last_switches = self.last_switches, sync.server.copy()
        if previous is None:
            return
        updates = [(guid, pos) for guid, (pos, _) in sync.server.items()
                   if guid not in previous or previous[guid][0] != pos]
        if len(updates) == 1:
            guid, position = updates[0]
            self.notice(f'стрелка #{guid[:6]} → {position} ({sync.display})')
        elif updates:
            self.notice(f'Переведено стрелок: {len(updates)} ({sync.display})')

    def submit(self, s):
        try:
            text = chat.clean(s)
        except ValueError:
            self.notice('Нужна одна строка до 180 символов', 'warn')
            return
        if text in ('/r', '/me'):
            self.notice('Добавьте текст после ' + text, 'warn')
            return
        peer = self.peer()
        if not peer or peer is not self.online_client:
            self.notice('Нет связи с чатом. Сообщение не отправлено', 'warn')
        elif self.queue.full():
            self.notice('Очередь заполнена. Попробуйте ещё раз', 'warn')
        else:
            self.queue.put_nowait((peer, text))

    def display(self, p, page):
        self.status(page.online, page.capacity, p.pid)
        if page.kind == chat.TEXT:
            args = (page.sender, encode(page.name))
            if page.text.startswith('/me '):
                self.write('A', *args, encode(page.text[4:].lstrip()))
            elif page.text.startswith('/r '):
                if page.sender == p.pid:
                    formation = getattr(getattr(self.world.link, 'hello', None), 'formation', '')
                else:
                    formation = p.roster.get(page.sender, ('', ''))[1]
                self.write('R', *args, encode(page.text[3:].lstrip()), encode(train_label(formation)))
            else:
                self.write('M', *args, encode(page.text))
        elif page.kind and page.sender != p.pid:
            self.write('J', page.sender, encode(page.name), int(page.kind == chat.JOIN))
        self.switch_notices()

    async def run(self):
        peer, pending, last, number = None, None, 0, 0
        failed = 0
        while True:
            current = self.peer()
            if peer is not current:
                if pending or not self.queue.empty():
                    self.notice('Связь изменилась. Проверьте доставку в чате', 'warn')
                while not self.queue.empty():
                    self.queue.get_nowait()
                peer, pending, last, number, failed = current, None, 0, 0, 0
                self.online_client = None
            if not peer:
                self.status()
                await asyncio.sleep(.3)
                continue
            if not pending and not self.queue.empty():
                sender, text = self.queue.get_nowait()
                if sender is peer:
                    number += 1
                    pending = (number, text)
            try:
                page = await peer.chat_sync(last, *(pending or ()))
            except (asyncio.TimeoutError, OSError):
                failed += 1
                if failed >= 4:
                    self.online_client = None
                    self.status()
                    if pending:
                        self.notice('Доставка не подтверждена', 'warn')
                        pending = None
                    if failed == 4:
                        self.notice('Сервер не отвечает на запросы чата', 'warn')
                    await asyncio.sleep(1)
                continue
            if peer is not self.peer():
                continue
            failed = 0
            self.online_client = peer
            if last and page.event > last+1:
                self.notice('Часть истории уже недоступна', 'warn')
            if page.limited:
                self.notice('Слишком часто. Сообщение не отправлено', 'warn')
            last, pending = page.event, None
            self.display(peer, page)
            await asyncio.sleep(.04 if page.kind else .32)


async def run(world, name, say, exe=HUD):
    """A broken view or an older server cannot take down movement."""
    proc = task = None
    try:
        proc = await asyncio.create_subprocess_exec(
            str(exe), stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE,
            creationflags=subprocess.CREATE_NO_WINDOW if os.name == 'nt' else 0)
        def write(*parts):
            proc.stdin.write(('\t'.join(map(str, parts))+'\n').encode('ascii'))
        conversation = Conversation(world, write, name)
        async def reader():
            while raw := await proc.stdout.readline():
                if raw.startswith(b'send\t'):
                    try:
                        conversation.submit(base64.b64decode(raw[5:].strip(), validate=True).decode('utf8'))
                    except ValueError:
                        conversation.notice('Ошибка ввода', 'warn')
                elif raw.startswith(b'hud '):
                    say('chat: '+raw[4:120].decode('ascii', 'replace').strip())
        task = asyncio.create_task(reader())
        pump = asyncio.create_task(conversation.run())
        try:
            done, _ = await asyncio.wait([task, pump], return_when=asyncio.FIRST_COMPLETED)
            for item in done:
                item.result()
        finally:
            task.cancel()
            pump.cancel()
            await asyncio.gather(task, pump, return_exceptions=True)
    except Exception as error:
        say(f'chat overlay unavailable: {error!r}')
    finally:
        if proc:
            proc.stdin.close()
            try:
                await asyncio.wait_for(proc.wait(), 1.5)
            except asyncio.TimeoutError:
                if proc.returncode is None:
                    proc.terminate()
                    await proc.wait()
