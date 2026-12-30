@echo off
rem train.cmd add [class66 ^| br146 ^| br422 ^| br185x10]   put a train beside you, for everyone
rem train.cmd remove          take the server train beside you away
rem train.cmd remove all      take all of them away
setlocal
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

:usage
echo Use: train.cmd add [class66 ^| br146 ^| br422 ^| br185x10]
echo      train.cmd remove [all]
pause
exit /b 1
