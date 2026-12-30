@echo off
rem play.cmd            Rhein-Ruhr Osten with a friend, start it on both PCs
rem play.cmd solo       Rhein-Ruhr Osten on one PC, for bots and trying things out
rem play.cmd training   the Training Centre
set "how="
if "%~1"=="" set "how=-Route Osten -MinSwitchPeers 2 -Record -PassengerDoors"
if /i "%~1"=="solo" set "how=-Route Osten"
if /i "%~1"=="training" set "how=-Route TrainingCentre"
if not defined how (
    echo Unknown option "%~1". Use: play.cmd [solo ^| training]
    pause
    exit /b 1
)
powershell -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0mod\launcher\play.ps1" %how%
pause
