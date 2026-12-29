"""Telemetry and lever input over the game's local HTTP API.

  python watch.py list                      vehicle ids
  python watch.py watch <id> [seconds]      position, speed, effort, simulation flag
  python watch.py levers <id>               lever names and input values
  python watch.py set <id> <lever> <value>  move one lever of one vehicle
  python watch.py drive <id> <F|B> [sec]    BR 185: release, notches 1-2, then always brake again
"""
import http.client
import json
import math
import os
import sys
import time
from pathlib import Path
from urllib.parse import quote

PORT = int(os.environ.get('TSWMP_API_PORT', 31270))
_key = os.environ.get('TSWMP_API_KEY')


def documents():
    """The real Documents folder: OneDrive may have moved it."""
    try:
        import winreg
        path = r'Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders'
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, path) as folders:
            return Path(os.path.expandvars(winreg.QueryValueEx(folders, 'Personal')[0]))
    except (ImportError, OSError):
        return Path.home() / 'Documents'


def key():
    """Read on first use: the game writes the file the first time it runs with -HTTPAPI."""
    global _key
    if not _key:
        _key = (documents() / 'My Games/TrainSimWorld7/Saved/Config/CommAPIKey.txt').read_text('utf-8-sig').strip()
    return _key


def call(method, path, tries=4):
    # The game drops connections now and then; every request here is safe to repeat.
    for _ in range(tries):
        conn = http.client.HTTPConnection('127.0.0.1', PORT, timeout=2)
        try:
            conn.request(method, '/' + path, headers={'DTGCommKey': key()})
            reply = conn.getresponse()
            body = reply.read()
            return json.loads(body) if reply.status == 200 else {'Result': f'HTTP {reply.status}'}
        except (OSError, ValueError, http.client.HTTPException) as err:
            last = str(err)
            time.sleep(0.05)
        finally:
            conn.close()
    return {'Result': last}


def value(path, key):
    return call('GET', 'get/' + path).get('Values', {}).get(key)


def lever(base, name):
    got = value(f'{base}/{name}.InputValue', 'InputValue')
    if got is None:
        raise RuntimeError('cannot read ' + name)
    return got


def move(base, name, target):
    reply = call('PATCH', f'set/{base}/{name}.InputValue?Value={target}')
    if reply.get('Result') != 'Success':
        raise RuntimeError(f'cannot set {name}: {reply}')


def sample(base):
    physics = base + '/RailVehiclePhysicsComponent0.Function.'
    return {
        'geo': call('GET', f'get/{base}.LatLon').get('Values'),
        'hud': value(base + '.Function.HUD_GetSpeed', 'Speed (ms)'),
        'vel': value(physics + 'GetForwardsVelocity', 'ReturnValue'),
        'effort': call('GET', f'get/{base}.Function.HUD_GetTractiveEffort').get('Values'),
        'sim': value(physics + 'SimulationComponentsEnabled', 'ReturnValue'),
    }


def metres(a, b):
    north = math.radians(b['Lat'] - a['Lat']) * 6371000
    east = math.radians(b['Lon'] - a['Lon']) * 6371000 * math.cos(math.radians(a['Lat']))
    return math.hypot(north, east)


def drive(base, cab, seconds):
    names = [f'{n}_{cab}' for n in ('Throttle', 'TrainBrake', 'DynamicBrake')]
    throttle, brake, dynamic = names
    before = {n: lever(base, n) for n in names}  # abort before touching anything
    origin = sample(base)['geo']
    if not origin:
        raise RuntimeError('cannot read position')
    print('before', before, flush=True)
    start = time.monotonic()
    steps = [(0, brake, 0.1), (0, dynamic, 0.1), (1.5, throttle, 0.10), (3, throttle, 0.19), (5, throttle, 0.28)]
    try:
        while (elapsed := time.monotonic() - start) < seconds:
            while steps and elapsed >= steps[0][0]:
                _, name, target = steps.pop(0)
                move(base, name, target)
            row = sample(base)
            print(json.dumps({'t': round(elapsed, 1), **row}), flush=True)
            if not row['geo'] or row['hud'] is None:
                print('stopping: telemetry lost')
                break
            # HUD speed stays 0 on a vehicle in simple physics, so look at the component's velocity too.
            if max(abs(row['hud']), abs(row.get('vel') or 0)) > 1.5 or metres(origin, row['geo']) > 8:
                print('stopping: speed or distance limit')
                break
            time.sleep(0.3)
    finally:
        restore = {throttle: before[throttle], brake: max(before[brake], 0.8), dynamic: max(before[dynamic], 0.8)}
        for name, target in restore.items():
            for _ in range(3):
                try:
                    move(base, name, target)
                    break
                except RuntimeError as err:
                    print('STOP FAILED, brake by hand:', err)
        for _ in range(8):
            print(json.dumps(sample(base)), flush=True)
            time.sleep(0.5)


def main():
    command, args = sys.argv[1], sys.argv[2:]
    if command == 'list':
        print(json.dumps(call('GET', 'list/Timetable'), ensure_ascii=False))
        return
    base = 'Timetable/' + quote(args[0])
    if command == 'levers':
        for node in call('GET', 'list/' + base).get('Nodes', []):
            name = node['Name']
            if name.startswith(('Throttle', 'Reverser', 'TrainBrake', 'DynamicBrake', 'IndependentBrake', 'AutomaticBrake')):
                print(name, value(f'{base}/{name}.InputValue', 'InputValue'))
    elif command == 'set':
        print(call('PATCH', f'set/{base}/{quote(args[1])}.InputValue?Value={float(args[2])}'))
    elif command == 'drive':
        if args[1] not in ('F', 'B'):
            sys.exit('cab must be F or B')
        drive(base, args[1], min(float(args[2]) if len(args) > 2 else 12, 20))
    elif command == 'watch':
        end = time.monotonic() + float(args[1] if len(args) > 1 else 15)
        while time.monotonic() < end:
            print(json.dumps(sample(base)), flush=True)
            time.sleep(0.5)
    else:
        sys.exit('unknown command')


if __name__ == '__main__':
    main()
