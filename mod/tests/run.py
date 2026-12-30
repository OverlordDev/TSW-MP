"""Tests of the part inside the game, the launcher and the train files. The game is not needed and is
never touched. The bridge and the server are tested by core/check.ps1.

  python mod/tests/run.py                      launcher and train file tests
  python mod/tests/run.py --lua path/lua.exe   the Lua side too, needs Lua 5.4
  python mod/tests/run.py kin cab              only tests with these words in their names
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
NEEDS_LUA = ('test_train_moves',)


def jobs(lua):
    for path in HERE.glob('test_*.py'):
        command = [sys.executable, '-B', str(path)]
        if path.stem in NEEDS_LUA:
            if not lua:
                continue
            command += ['--lua', lua]
        yield path.stem, command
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
    args = parser.parse_args()
    lua = args.lua and str(Path(args.lua).resolve())
    chosen = sorted((name, command) for name, command in jobs(lua)
                    if not args.words or any(word in name for word in args.words))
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
