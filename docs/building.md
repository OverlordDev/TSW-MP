# Building

The repository holds sources only. To run the mod you need parts that are not in it.

| Part | Where it goes | How to get it |
|---|---|---|
| UE4SS 4.0.0 | `mod/vendor/dwmapi.dll`, `mod/vendor/ue4ss/UE4SS.dll`, `mod/vendor/ue4ss/UE4SS_SDK_Backends/UE4SS.json` | [UE4SS project](https://github.com/UE4SS-RE/RE-UE4SS) |
| `tswkin4.dll` | `mod/native` | `mod\native\build.ps1`, needs Visual Studio with C++ for x64. Downloads the Lua 5.4.7 sources once and checks their hash |
| `TSWChat.exe` | `mod/native` | `mod\native\build-chat.ps1`, uses the .NET Framework 4 that comes with Windows |
| .NET 8 SDK | installed on the PC | [.NET 8](https://dotnet.microsoft.com/download/dotnet/8.0) |

Run a script like this:

```powershell
powershell -ExecutionPolicy RemoteSigned -File mod\native\build-chat.ps1
```

Keep the UE4SS settings and license that are already in `mod/vendor/ue4ss`.

Started from the sources, `play.cmd` builds the bridge program into `core/artifacts/play` the first time and again after a change.

## Package for players

```powershell
powershell -ExecutionPolicy RemoteSigned -File tools\package.ps1
```

This writes `dist/TSW-MP.zip` with what a player needs except the .NET 8 Runtime, and Python for `train.cmd learn`. It stops if one of the parts above is missing. Every PC in a room needs the same package.

## Tests

None of the tests need the game.

```powershell
powershell -ExecutionPolicy RemoteSigned -File core\check.ps1
```

This builds the C# solution and runs its tests and a sample. Some tests of the Osten route need data taken out of the game, in `mod/data`; it is not in the repository, so they are skipped.

```powershell
python -B mod\tests\run.py
```

This tests the launcher and the train files and needs Python 3.10 or newer. With `--lua path\lua.exe` (Lua 5.4) it also tests the part that runs inside the game.
