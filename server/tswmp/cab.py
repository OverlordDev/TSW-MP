"""Cab profile 1. Never accept a component name or a command from the network."""
import struct

MODEL = 'RVM_TTC_BR146_C'
FIELDS = tuple(f'{name}_{side}' for name in ('CabDoor', 'Window', 'Blind')
               for side in ('FL', 'FR', 'BL', 'BR')) + tuple(
    f'{name}_{end}' for name in ('HeadlightBrightness', 'SignalLights', 'HighBeamLight', 'CabLights',
                                'InstrumentLights', 'ConsoleLights', 'ConsoleLightsDimmer', 'PassengerLights',
                                'WiperSwitch', 'Reverser', 'Throttle', 'TrainBrake', 'DynamicBrake',
                                'DirectBrake', 'AFB_Speed') for end in ('F', 'B'))
MISSING = 65535
FRAME = struct.Struct('<IIB42H')  # motion sequence, net, profile, normalized values in 1/10000
SOURCE = struct.Struct('<I')
TTL = .85
assert len(FIELDS) == 42

# Doors, windows, blinds, lights and wipers: anybody near the train may change them, the last one wins.
# The driving controls after them only ever come from the driver.
DOORS, LOOSE = 4, 30
assert FIELDS[LOOSE] == 'Reverser_F'
TOUCH = struct.Struct('<IIB')     # net, this player's number for this train, how many changes (0: only ask)
CHANGE = struct.Struct('<BH')
SHARED = struct.Struct(f'<III{LOOSE}H')  # net, revision, last number taken from you, values


def valid(values):
    return (len(values) == len(FIELDS) and any(v != MISSING for v in values)
            and all(type(v) is int and (0 <= v <= 10000 or v == MISSING) for v in values))


def pack(seq, net, values):
    if not net or not valid(values):
        raise ValueError('invalid cab state')
    return FRAME.pack(seq, net, 1, *values)


def unpack(data):
    if len(data) != FRAME.size:
        raise ValueError('wrong cab size')
    seq, net, profile, *values = FRAME.unpack(data)
    if not net or profile != 1 or not valid(values):
        raise ValueError('invalid cab state')
    return seq, net, tuple(values)


def pack_touch(net, number, changes):
    if not net or len(changes) > LOOSE or any(not 0 <= i < LOOSE or not 0 <= v <= 10000 for i, v in changes.items()):
        raise ValueError('invalid touch')
    return TOUCH.pack(net, number, len(changes)) + b''.join(CHANGE.pack(i, v) for i, v in changes.items())


def unpack_touch(data):
    net, number, count = TOUCH.unpack_from(data)
    if len(data) != TOUCH.size + count * CHANGE.size:
        raise ValueError('wrong touch size')
    changes = dict(CHANGE.iter_unpack(data[TOUCH.size:]))
    if (not net or len(changes) != count
            or any(i >= LOOSE or v > 10000 for i, v in changes.items())):
        raise ValueError('invalid touch')
    return net, number, changes


def unpack_shared(data):
    if len(data) != SHARED.size:
        raise ValueError('wrong shared cab size')
    net, revision, taken, *values = SHARED.unpack(data)
    if not net or any(v > 10000 and v != MISSING for v in values):
        raise ValueError('invalid shared cab')
    return net, revision, taken, tuple(values)


def formation(net):
    return f'net:{net}|{MODEL}'
