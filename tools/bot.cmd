@echo off
rem A friend made of your own run. play.cmd must be running on the hosting PC.
rem tools\bot.cmd record   sit in a train from the server, stand, drive, stop
rem tools\bot.cmd play     stand up: the bot repeats the run
set "mode="
if /i "%~1"=="record" set "mode=record"
if /i "%~1"=="play" set "mode=play"
if not defined mode (
    echo Use: tools\bot.cmd record  or  tools\bot.cmd play
    pause
    exit /b 1
)
set "client="
for /f "usebackq delims=" %%I in (`powershell -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0..\mod\launcher\find-client.ps1"`) do set "client=%%I"
if not defined client (
    pause
    exit /b 1
)
"%client%" replay %mode% @active --run "%~dp0..\mod\run"
pause
