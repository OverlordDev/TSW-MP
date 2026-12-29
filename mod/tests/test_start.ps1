# Offline launcher regression: only stage runs the real install.ps1, with empty fixture files.
# Steam, process checks, install and restore never leave the test directory.
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:TEMP ('tsw-mp-launch-' + [guid]::NewGuid().ToString('N'))
$src = Join-Path $root 'launcher'
$lua = Join-Path $root 'lua'
$mod = Split-Path $PSScriptRoot -Parent
$run = Join-Path $root 'run'
$request = Join-Path $run 'autoenter.txt'
$launcher = Join-Path $src 'start.ps1'

function Get-ItemProperty($Path) {
    if ($Path -ne 'HKCU:\Software\Valve\Steam') { throw "Unexpected registry request: $Path" }
    [pscustomobject]@{SteamPath = 'X:/Mock Steam'}
}
function Get-Process($Name) {
    if ($Name -ne 'TrainSimWorld') { throw "Unexpected process: $Name" }
    if ($case.checks++ -eq 0) { 'running' }
}
function Start-Sleep($Seconds) {
    if ($case.checks -gt 12) { throw 'Launcher did not finish' }
}
function Start-Process($FilePath, $ArgumentList) {
    $case.starts++
    if ($FilePath -ne 'X:\Mock Steam\steam.exe') { throw "Unexpected path: $FilePath" }
    $expected = '-applaunch 4678800 -HTTPAPI'
    $auto = Get-Content -LiteralPath (Join-Path $run 'auto.txt') -TotalCount 1
    if ($auto -ne $case.auto) { throw "Expected auto=$($case.auto), got $auto" }
    if ($case.mode) {
        $expected += ' -NoSplash'
        $line = Get-Content -LiteralPath $request -TotalCount 1
        if ($line -cnotmatch '^(trainingcentre|osten) (\d+)$' -or $Matches[1] -cne $case.mode) {
            throw "Bad request: $line"
        }
        $ttl = [long]$Matches[2] - [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
        if ($ttl -lt 295 -or $ttl -gt 300) { throw "Bad TTL: $ttl" }
    } elseif (Test-Path -LiteralPath $request) { throw 'Stale request' }
    if (($ArgumentList -join ' ') -cne $expected) { throw "Invalid arguments: $ArgumentList" }
    if ($case.fail) { throw 'Steam offline' }
    if ($case.consume) { Remove-Item -LiteralPath $request }
}
function Check-Launch($Options, $Auto, $Mode, [switch]$Fail, [switch]$Consume) {
    $case = @{auto=$Auto; mode=$Mode; checks=0; starts=0; calls=@(); fail=$Fail; consume=$Consume}
    Set-Content -LiteralPath $request -Value 'stale' -Encoding Ascii
    try {
        & $launcher @Options | Out-Null
        if ($Fail) { throw 'Missing launch error' }
    } catch {
        if (!$Fail -or $_.Exception.Message -ne 'Steam offline') { throw }
    }
    if ($case.starts -ne 1 -or ($case.calls -join ',') -ne 'restore,stage,install,restore') { throw 'Wrong lifecycle' }
    if (Test-Path -LiteralPath $request) { throw 'Request survived cleanup' }
    if (@(Get-ChildItem -LiteralPath "$root\staging" -File -Recurse).Count -ne 7) { throw 'Unexpected stage' }
}
function Check-Invalid($Options, $Message) {
    $case = @{starts=0; calls=@()}
    $failed = $false
    try { & $launcher @Options | Out-Null } catch {
        if ($Message -and !$_.Exception.Message.Contains($Message)) { throw }
        $failed = $true
    }
    if (!$failed -or $case.calls.Count -or $case.starts) { throw 'Invalid parameters reached the installer' }
}
try {
    New-Item -ItemType Directory -Path $src, $lua, $run -Force | Out-Null
    Copy-Item -LiteralPath "$mod\launcher\start.ps1" -Destination $src
    foreach ($f in 'loader.lua','autoenter.lua') { Copy-Item -LiteralPath "$mod\lua\$f" -Destination $lua }
    Copy-Item -LiteralPath "$mod\launcher\install.ps1" -Destination "$src\stage-only.ps1"
    foreach ($file in 'dwmapi.dll','ue4ss\LICENSE','ue4ss\UE4SS.dll','ue4ss\UE4SS-settings.ini','ue4ss\UE4SS_SDK_Backends\UE4SS.json') {
        New-Item -ItemType File -Force -Path "$root\vendor\$file" | Out-Null
    }
    Set-Content -LiteralPath "$src\install.ps1" -Encoding Ascii -Value @'
param([string]$Action)
$case.calls += $Action
if ($Action -eq 'stage') { & "$PSScriptRoot\stage-only.ps1" -Action stage }
'@
    Check-Launch @{} '1'
    Check-Launch @{Coop=$true} '0'
    Check-Launch @{AutoEnter='TrainingCentre'} '0' 'trainingcentre' -Consume
    Check-Launch @{AutoEnter='Osten'} '0' 'osten'
    Check-Launch @{AutoEnter='osten'} '0' 'osten' -Fail
    Check-Launch @{Coop=$true; AutoEnter='TrainingCentre'} '0' 'trainingcentre' -Consume
    Check-Invalid @{AutoEnter='Other'}
    Remove-Item -LiteralPath "$lua\autoenter.lua"
    Check-Invalid @{AutoEnter='Osten'} 'Missing lua\autoenter.lua'
    Check-Launch @{Coop=$true} '0'
    'PASS: 9 launcher cases'
} finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
