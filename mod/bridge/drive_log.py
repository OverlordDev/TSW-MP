"""Opt-in recording of a drive (bridge.py --record): one JSON line per event, for compare_drives.py.

Every line is [kind, clock ms, ...]. The clock is this PC's performance counter, the same one the
state time stamps and tswkin4.dll use. Nothing here may disturb the link: the first error ends
the recording and is reported once.
"""
import hashlib
import json
import struct
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PARTS = ('bridge/*.py', 'lua/*.lua', 'launcher/*.ps1', 'native/tswkin4.dll', '../server/tswmp/*.py')
STAMP = struct.Struct('<d')

_out = None


def clock():
    return time.perf_counter() * 1000


def build():
    """Hashes of what is running, so a different build on the other PC shows up by itself."""
    return {p.name if 'server' not in pattern else 'tswmp/' + p.name:
            hashlib.sha256(p.read_bytes()).hexdigest()[:16]
            for pattern in PARTS for p in sorted(ROOT.glob(pattern)) if not p.name.startswith('test_')}


def start(folder, say, **head):
    """Open a new file. Returns its path, or None if recording is not possible."""
    global _out
    try:
        folder = Path(folder)
        folder.mkdir(parents=True, exist_ok=True)
        path = folder / f"drive-{time.strftime('%Y%m%d-%H%M%S')}-{head.get('role', 'pc')}.jsonl"
        # Line buffered: play.ps1 ends the bridge with Stop-Process, a larger buffer would be lost.
        _out = open(path, 'w', encoding='utf-8', buffering=1)
        note('head', {'format': 1, 'wall': time.time(), 'local': time.strftime('%Y-%m-%d %H:%M:%S'),
                      'build': build(), **head})
        return path
    except (OSError, ValueError, TypeError) as why:
        _out = None
        say(f'drive recording is off: {why}')


def stop():
    global _out
    out, _out = _out, None
    if out:
        try:
            out.close()
        except OSError:
            pass


def note(kind, *values, at=None):
    """at: ms on clock() when it was true, if that was before now."""
    if _out is None:
        return
    try:
        _out.write(json.dumps([kind, round(clock() if at is None else at, 2), *values],
                              ensure_ascii=False, separators=(',', ':')) + '\n')
    except Exception:  # a full disk must not stop the trains
        stop()


def ping():
    """The server echoes the first 8 bytes of a PING, so they carry the time it was sent."""
    return STAMP.pack(clock())


def pong(payload, arrived):
    if _out is not None and len(payload) == STAMP.size:
        sent, = STAMP.unpack(payload)
        if 0 <= arrived - sent < 60000:  # not NaN, not somebody else's payload
            note('rtt', round(arrived - sent, 3), at=arrived)
