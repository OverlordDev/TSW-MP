@echo off
rem train.cmd add [class66 ^| br146 ^| br422 ^| br185x10]   put a train beside you, for everyone
rem train.cmd remove          take the server train beside you away
rem train.cmd remove all      take all of them away
rem train.cmd learn br146     write down the doors, lights and handles of the train you sit in
setlocal
if /i "%~1"=="learn" goto learn
set "what="
if /i "%~1"=="add" set "what=%~2"
if /i "%~1"=="add" if "%~2"=="" set "what=class66"
if /i "%~1"=="remove" set "what=remove %~2"
set "queue=%~dp0mod\run"
if not defined what goto usage
if not exist "%queue%\route.txt" (
    echo Start play.cmd first.
    pause
    exit /b 1
)
findstr /b /c:"Osten" "%queue%\route.txt" >nul && set "queue=%queue%\osten"
> "%queue%\add.txt" echo %what%
echo Asked. Look at the play window.
pause
exit /b 0

:learn
if "%~2"=="" goto usage
set "again="
if /i "%~3"=="replace" set "again=--replace"
if not "%~3"=="" if not defined again goto usage
set "python=%~dp0mod\python\python.exe"
if not exist "%python%" set "python=py"
if "%python%"=="py" where py >nul 2>nul || set "python=python"
"%python%" -B "%~dp0mod\bridge\learn.py" "%~2" %again%
set "result=%errorlevel%"
pause
exit /b %result%

:usage
echo Use: train.cmd add [class66 ^| br146 ^| br422 ^| br185x10]
echo      train.cmd remove [all]
echo      train.cmd learn NAME [replace]
pause
exit /b 1
