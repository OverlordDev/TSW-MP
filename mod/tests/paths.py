"""Where the tested parts are. Importing this puts the bridge and the server on the path."""
import sys
from pathlib import Path

MOD = Path(__file__).resolve().parents[1]
BRIDGE, LUA, SERVER = MOD / 'bridge', MOD / 'lua', MOD.parent / 'server'
sys.path[:0] = [str(BRIDGE), str(SERVER)]
