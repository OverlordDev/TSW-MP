"""Builds dist/TSW-MP.zip for the players: no tests, logs, recordings or settings of this PC.

Needs the parts that are not in the repository, see docs/building.md.
"""
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
BUILT = ('mod/native/tswkin4.dll', 'mod/native/TSWChat.exe', 'mod/vendor/dwmapi.dll',
         'mod/vendor/ue4ss/UE4SS.dll', 'mod/vendor/ue4ss/UE4SS_SDK_Backends/UE4SS.json')
FILES = ('play.cmd', 'train.cmd', 'tools/bot.cmd', 'LICENSE', 'docs/playing.md', 'docs/playing_RU.md',
         'mod/lua/*.lua', 'mod/bridge/*.py', 'mod/trains/*.json', 'mod/launcher/*.ps1', 'mod/native/LUA-LICENSE.txt',
         'mod/vendor/ue4ss/LICENSE', 'mod/vendor/ue4ss/UE4SS-settings.ini', 'server/tswmp/*.py') + BUILT


def main():
    missing = [name for name in BUILT if not (ROOT / name).is_file()]
    if missing:
        raise SystemExit('Build these first, see docs/building.md:\n  ' + '\n  '.join(missing))
    files = []
    for pattern in FILES:
        found = sorted(ROOT.glob(pattern))
        if not found:
            raise SystemExit(f'Nothing matches {pattern}')
        files += found
    target = ROOT / 'dist' / 'TSW-MP.zip'
    target.parent.mkdir(exist_ok=True)
    with zipfile.ZipFile(target, 'w', zipfile.ZIP_DEFLATED) as out:
        for path in files:
            out.write(path, 'TSW-MP/' + path.relative_to(ROOT).as_posix())
    print(f'{target}: {len(files)} files')


if __name__ == '__main__':
    main()
