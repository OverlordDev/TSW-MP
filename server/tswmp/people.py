"""Where a player stands and what they look like. Only names of known kinds of parts, never a path."""
import math
import re
import struct

BODY = struct.Struct('<IIB3dfBB')  # number, net of the train they are in (0: the ground), its car, cm, yaw, pose, gender
SOURCE = struct.Struct('<I')      # which person: stays the same when they sit down and join again
STAND, SIT = 0, 1
NAME = re.compile(r'[A-Za-z0-9_]{0,48}\Z')
LIMIT = 1e9    # cm
IN_TRAIN = 1e4  # cm from the middle of a vehicle
CARS = 64


class Person:
    __slots__ = ('seq', 'net', 'pos', 'yaw', 'pose', 'gender', 'head', 'hair', 'car', 'name')

    def __init__(self, seq, net, pos, yaw, pose, gender, head='', hair='', car=0):
        self.seq, self.net, self.pos, self.yaw = seq, net, tuple(pos), yaw
        self.pose, self.gender, self.head, self.hair = pose, gender, head, hair
        self.car = car  # counted from the end every game calls the front
        self.name = ''  # told by the server, never by the player's own packets

    def valid(self):
        return (0 <= self.seq < 2**32 and 0 <= self.net < 2**32 and len(self.pos) == 3
                and 0 <= self.car < (CARS if self.net else 1)
                and all(math.isfinite(v) and abs(v) <= (IN_TRAIN if self.net else LIMIT) for v in self.pos)
                and math.isfinite(self.yaw) and abs(self.yaw) <= 720
                and self.pose in (STAND, SIT) and self.gender in (0, 1)
                and bool(NAME.match(self.head)) and bool(NAME.match(self.hair)))

    def pack(self):
        if not self.valid():
            raise ValueError('invalid person')
        out = BODY.pack(self.seq, self.net, self.car, *self.pos, self.yaw, self.pose, self.gender)
        for name in (self.head, self.hair):
            raw = name.encode('ascii')
            out += bytes((len(raw),)) + raw
        return out

    @classmethod
    def unpack(cls, data):
        data = bytes(data)
        if len(data) < BODY.size + 2:
            raise ValueError('short person')
        seq, net, car, x, y, z, yaw, pose, gender = BODY.unpack_from(data)
        at, names = BODY.size, []
        for _ in range(2):
            size = data[at]
            raw = data[at + 1:at + 1 + size]
            if len(raw) != size or at + 1 + size > len(data):
                raise ValueError('short name')
            names.append(raw.decode('ascii'))
            at += 1 + size
            if at >= len(data) and len(names) < 2:
                raise ValueError('short person')
        person = cls(seq, net, (x, y, z), yaw, pose, gender, *names, car=car)
        if at != len(data) or not person.valid():
            raise ValueError('invalid person')
        return person


def pack_told(who, name, body):
    raw = name.encode('utf-8')
    return SOURCE.pack(who) + bytes((len(raw),)) + raw + bytes(body)


def unpack_told(data):
    data = bytes(data)
    if len(data) <= SOURCE.size:
        raise ValueError('short person')
    who, = SOURCE.unpack_from(data)
    at = SOURCE.size + 1
    size = data[at - 1]
    person = Person.unpack(data[at + size:])
    person.name = data[at:at + size].decode('utf-8')
    return who, person


def newer(seq, old):
    return 0 < ((seq - old) & 0xffffffff) < 0x80000000
