"""Where the tested parts are. Importing this puts the Python tools of the mod on the path."""
import re
import sys
from pathlib import Path

MOD = Path(__file__).resolve().parents[1]
BRIDGE, LUA = MOD / 'bridge', MOD / 'lua'
sys.path[:0] = [str(BRIDGE)]

# The first fields of the BR 146 cab are doors, from CAB_LOOSE on only the driver may move them.
CAB_DOORS, CAB_LOOSE = 4, 30


def cab_fields():
    """The fields of the BR 146 cab in the order of the protocol, read from the C# API."""
    source = (MOD.parent / 'core' / 'src' / 'TswMp.Api' / 'Br146.cs').read_text('utf-8-sig')
    body = source.split('enum Br146Control', 1)[1].split('}', 1)[0]
    names = tuple(name for name, _ in sorted(re.findall(r'(\w+) = (\d+)', body), key=lambda item: int(item[1])))
    assert len(names) == 42 and names[CAB_LOOSE] == 'Reverser_F'
    return names
