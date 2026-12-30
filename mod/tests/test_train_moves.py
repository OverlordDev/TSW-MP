"""From the train files to fake trains: train_file.py writes the lists, the real train.lua moves the controls."""
import argparse
import subprocess
import tempfile

import paths
import train_file

parser = argparse.ArgumentParser()
parser.add_argument('--lua', required=True)
lua = parser.parse_args().lua
plans = [train_file.load(name) for name in ('br146', 'br422')]
with tempfile.TemporaryDirectory(prefix='tsw-mp-train-') as folder:
    for plan in plans:
        plan.write(folder)
    done = subprocess.run([lua, str(paths.MOD / 'tests' / 'train_moves.lua'), folder.replace('\\', '/') + '/',
                           *(plan.hash for plan in plans)], cwd=paths.LUA, capture_output=True, text=True, timeout=60)
print(done.stdout + done.stderr)
assert done.returncode == 0 and done.stdout.endswith('PASS\n')


def shown(car, what, part):
    """The value train_moves.lua gave this control."""
    total = car * 1000 + sum(part.encode())
    return str(total) if what != 'door' else '110' if total % 2 == 0 else '221'


answers = [line for line in done.stdout.splitlines() if line.startswith('READ ')]
assert len(answers) == len(plans)
for plan, line in zip(plans, answers):
    _, _, _, name, mark, *values = line.split(' ')
    assert (name, mark) == (plan.name, plan.hash)
    expected = [','.join(shown(*item) for item in plan.sections[section]) or '-' for section in train_file.SECTIONS]
    assert values == expected, (plan.name, values, expected)
    assert len(line) < 1500
print('PASS')
