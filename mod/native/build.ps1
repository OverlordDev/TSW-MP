# Build tswkin4.dll from kin.cpp and the Lua 5.4.7 sources (needs MSVC x64). The sources are downloaded once.
# The game must be closed: it keeps the loaded DLL locked.
$ErrorActionPreference = 'Stop'
$tgz = Join-Path $PSScriptRoot 'lua-5.4.7.tar.gz'
if (!(Test-Path -LiteralPath $tgz)) { Invoke-WebRequest https://www.lua.org/ftp/lua-5.4.7.tar.gz -OutFile $tgz -UseBasicParsing }
if ((Get-FileHash -LiteralPath $tgz).Hash -ne '9fbf5e28ef86c69858f6d3d34eccc32e911c1a28b4120ff3e84aaa70cfbf1e30') { throw 'Lua source hash' }
$work = Join-Path $env:TEMP 'tswkin-build'
New-Item -ItemType Directory -Force -Path "$work\obj" | Out-Null
tar -xzf $tgz -C $work
if ($LASTEXITCODE) { throw 'tar failed' }
$vc = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vc) { throw 'MSVC x64 missing' }
$src = "$work\lua-5.4.7\src"
$files = (Get-ChildItem "$src\*.c" | Where-Object Name -NotIn 'lua.c', 'luac.c' | ForEach-Object { '"' + $_.FullName + '"' }) -join ' '
$build = @"
@echo off
call "$vc\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
cd /d "$work\obj" || exit /b 1
cl /nologo /MP4 /O2 /MT /c $files || exit /b 1
lib /nologo /out:lua547.lib l*.obj || exit /b 1
cl /nologo /std:c++17 /EHsc /utf-8 /W4 /O2 /MT /LD /I"$src" "$PSScriptRoot\kin.cpp" lua547.lib /link /OUT:"$PSScriptRoot\tswkin4.dll" /IMPLIB:tswkin.lib /OPT:REF || exit /b 1
"@
Set-Content -LiteralPath "$work\compile.cmd" -Value $build -Encoding oem
$ErrorActionPreference = 'Continue'  # vcvars writes a harmless note to stderr
& "$work\compile.cmd"
if ($LASTEXITCODE) { throw 'Compilation failed' }
Get-FileHash -LiteralPath "$PSScriptRoot\tswkin4.dll" | ForEach-Object { "tswkin4.dll $($_.Hash)" }
