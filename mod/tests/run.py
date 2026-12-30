"""Every offline test of the mod. The game is not needed and is never touched.

  python mod/tests/run.py                      Python and launcher tests
  python mod/tests/run.py --lua path/lua.exe   the Lua side too, needs Lua 5.4
  python mod/tests/run.py --quick              without the drives that run in real time (minutes)
  python mod/tests/run.py doors cab            only tests with these words in their names
"""
import argparse
import os
import subprocess
import sys
import tempfile
import time
from concurrent.futures import ThreadPoolExecutor, as_completed
from pathlib import Path

HERE = Path(__file__).resolve().parent
LUA = HERE.parent / 'lua'
# Real-time drives, the longest first so that they do not end up waiting for each other.
SLOW = ('test_bot', 'test_bridge --kinematic', 'test_bridge', 'test_doors', 'test_multi_bot --station',
        'test_multi_bot', 'test_follower')
NEEDS_LUA = ('test_late_join', 'test_multi_bot', 'test_train_moves')


def jobs(lua):
    for path in HERE.glob('test_*.py'):
        command = [sys.executable, '-B', str(path)]
        if path.stem in NEEDS_LUA:
            if not lua:
                continue
            command += ['--lua', lua]
        yield path.stem, command
        for option in {'test_bridge': ['--kinematic'], 'test_multi_bot': ['--station']}.get(path.stem, ()):
            yield f'{path.stem} {option}', command + [option]
    if os.name == 'nt':
        yield 'test_start.ps1', ['powershell', '-NoProfile', '-ExecutionPolicy', 'RemoteSigned',
                                 '-File', str(HERE / 'test_start.ps1')]
    if lua:
        for path in HERE.glob('test_*.lua'):
            yield path.name, [lua, str(path)]


def run(name, command):
    began = time.monotonic()
    with tempfile.TemporaryDirectory(prefix='tsw-mp-test-') as folder:
        folder = folder.replace('\\', '/')
        command = command + {
            'test_kin.lua': ['loader.lua', folder + '/', 'tswmp.lua'],
            'test_mock.lua': ['loader.lua', folder + '/', 'tswmp.lua'],
            'test_autoenter.lua': [folder], 'test_people.lua': [folder]}.get(name, [])
        try:
            done = subprocess.run(command, cwd=LUA, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                  stderr=subprocess.STDOUT, timeout=600, env={**os.environ, 'PYTHONUTF8': '1'})
            code, output = done.returncode, done.stdout
        except subprocess.TimeoutExpired as error:
            code, output = 'timeout', error.stdout or b''
    return name, code, time.monotonic() - began, output.decode('utf-8', 'replace')


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('words', nargs='*')
    parser.add_argument('--lua')
    parser.add_argument('--quick', action='store_true')
    args = parser.parse_args()
    lua = args.lua and str(Path(args.lua).resolve())
    chosen = [(name, command) for name, command in jobs(lua)
              if not (args.quick and name in SLOW) and (not args.words or any(word in name for word in args.words))]
    chosen.sort(key=lambda job: (SLOW.index(job[0]) if job[0] in SLOW else len(SLOW), job[0]))
    failed = []
    with ThreadPoolExecutor(min(8, os.cpu_count() or 1)) as pool:
        for future in as_completed([pool.submit(run, *job) for job in chosen]):
            name, code, seconds, output = future.result()
            print(f"{'ok  ' if code == 0 else 'FAIL'} {seconds:6.1f} s  {name}", flush=True)
            if code != 0:
                failed.append(name)
                print(output[-2000:], flush=True)
    if not lua:
        print('Lua tests skipped: give --lua path/lua.exe')
    print(f'{len(chosen) - len(failed)} passed, {len(failed)} failed')
    return bool(failed)


if __name__ == '__main__':
    sys.exit(main())
