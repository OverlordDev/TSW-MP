"""Optional v2 room chat. A cursor is only advanced by the reader, never by a send."""
from collections import deque
from dataclasses import dataclass
import struct
import unicodedata

from . import protocol as P

TEXT, JOIN, LEAVE = 1, 2, 3
LIMIT = 180
MAX_BYTES = LIMIT * 4
ASK = struct.Struct('<QQI')        # fresh query, cursor, message number (0 for poll)
PAGE = struct.Struct('<QIBBBQIB')  # query, message number, limited, online, max, event, sender, kind


def clean(text):
    if (not text.strip() or len(text) > LIMIT or len(text.encode('utf-8')) > MAX_BYTES or
            any(unicodedata.category(ch) in ('Cc', 'Cf', 'Zl', 'Zp', 'Cs') for ch in text)):
        raise ValueError('invalid chat text')
    return text.strip()


def display_name(name):
    result = ''.join(c for c in name if c.isprintable()).strip()[:24]
    return result.encode('utf-8')[:P.MAX_STR].decode('utf-8', 'ignore') or 'Player'


def request(query, cursor, number=0, text=''):
    if bool(text) != bool(number):
        raise ValueError('invalid chat number')
    return ASK.pack(query, cursor, number) + (clean(text).encode('utf-8') if number else b'')


@dataclass(frozen=True)
class Page:
    query: int
    number: int
    limited: bool
    online: int
    capacity: int
    event: int
    sender: int
    kind: int
    name: str = ''
    text: str = ''

    def pack(self):
        head = PAGE.pack(self.query, self.number, self.limited, self.online, self.capacity,
                         self.event, self.sender, self.kind)
        return head + (P.pack_str(self.name) + self.text.encode('utf-8') if self.kind else b'')

    @classmethod
    def unpack(cls, data):
        q, n, limited, online, cap, event, sender, kind = PAGE.unpack_from(data)
        if limited > 1 or not 0 < online <= cap or kind not in (0, TEXT, JOIN, LEAVE):
            raise ValueError('invalid chat header')
        if not kind:
            if sender or len(data) != PAGE.size:
                raise ValueError('bad empty page')
            return cls(q, n, bool(limited), online, cap, event, 0, 0)
        name, off = P.unpack_str(data, PAGE.size)
        tail = bytes(data[off:]).decode('utf-8')
        if not sender or not event or not name or (kind != TEXT and tail):
            raise ValueError('bad chat event')
        return cls(q, n, bool(limited), online, cap, event, sender, kind,
                   display_name(name), clean(tail) if kind == TEXT else '')


@dataclass
class Reader:
    start: int = 0
    number: int = 0
    limited: bool = False
    next_send: float = 0.


class Room:
    """No disk history. Late joiners start at their own join event."""
    def __init__(self):
        self.events = deque(maxlen=64)
        self.serial = 0

    def add(self, player, kind, text=''):
        self.serial += 1
        self.events.append((self.serial, player.pid, kind, display_name(player.name), text))

    def join(self, player):
        player.chat.start = self.serial
        self.add(player, JOIN)

    def reply(self, player, data, now):
        q, cursor, n = ASK.unpack_from(data)
        text = bytes(data[ASK.size:]).decode('utf-8')
        if cursor > self.serial or bool(n) != bool(text):
            raise ValueError('invalid chat poll')
        reader = player.chat
        if n:
            text = clean(text)
            if n < reader.number:
                return None
            if n > reader.number:
                reader.number = n
                reader.limited = now < reader.next_send
                if not reader.limited:
                    reader.next_send = now + .65
                    self.add(player, TEXT, text)
        cursor = max(reader.start, cursor)
        event = next((row for row in self.events if row[0] > cursor), (cursor, 0, 0, '', ''))
        return Page(q, n, bool(n and reader.limited), len(player.session.players),
                    player.session.max_players, *event).pack()
