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
set "python=%~dp0..\mod\python\python.exe"
if not exist "%python%" set "python=py"
"%python%" -B "%~dp0..\mod\bridge\replay.py" %mode% @active
pause
