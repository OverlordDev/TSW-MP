# Building

The repository holds sources only. To run the mod you need four parts that are not in it.

| Part | Where it goes | How to get it |
|---|---|---|
| UE4SS 4.0.0 | `mod/vendor/dwmapi.dll`, `mod/vendor/ue4ss/UE4SS.dll`, `mod/vendor/ue4ss/UE4SS_SDK_Backends/UE4SS.json` | [UE4SS project](https://github.com/UE4SS-RE/RE-UE4SS) |
| `tswkin4.dll` | `mod/native` | `mod\native\build.ps1`, needs Visual Studio with C++ for x64. Downloads the Lua 5.4.7 sources once and checks their hash |
| `TSWChat.exe` | `mod/native` | `mod\native\build-chat.ps1`, uses the .NET Framework 4 that comes with Windows |
| Python 3.10 or newer | installed, or unpacked into `mod/python` | [python.org](https://www.python.org/) |

Run a script like this:

```powershell
powershell -ExecutionPolicy RemoteSigned -File mod\native\build-chat.ps1
```

Keep the UE4SS settings and license that are already in `mod/vendor/ue4ss`.

## Package for players

```powershell
python tools\package.py
```

This writes `dist/TSW-MP.zip` with everything a player needs except Python. It stops if one of the parts above is missing. Every PC in a room needs the same package.

## Tests

None of the tests need the game.

```powershell
pip install pytest pytest-asyncio
python -m pytest -q server
python mod\tests\run.py --quick
powershell -ExecutionPolicy RemoteSigned -File core\check.ps1
```

`run.py` without `--quick` adds the simulated drives, which run in real time and take several minutes. With `--lua path\lua.exe` (Lua 5.4) it also tests the part that runs inside the game. The C# core needs the .NET 8 SDK.
