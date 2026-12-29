# Start TSW7 with the temporary mod and remove the mod after the game exits.
# -Coop: physics stays as the game has it, so the mod can move your friend's loco.
# -AutoEnter: walk the menus to that level once. With -Coop it is what play.cmd does.
[CmdletBinding()]
param(
    [switch]$Coop,
    [ValidateSet('TrainingCentre','Osten')][string]$AutoEnter
)
$ErrorActionPreference = 'Stop'
$mod = Join-Path $PSScriptRoot 'install.ps1'
$run = Join-Path (Split-Path $PSScriptRoot -Parent) 'run'
$request = Join-Path $run 'autoenter.txt'
if ($AutoEnter -and !(Test-Path -LiteralPath (Join-Path (Split-Path $PSScriptRoot -Parent) 'lua\autoenter.lua') -PathType Leaf)) {
    throw 'Missing lua\autoenter.lua'
}

& $mod -Action restore   # leftovers from an interrupted run; refuses while the game is running
& $mod -Action stage
if (Test-Path -LiteralPath $request -PathType Leaf) { Remove-Item -LiteralPath $request }
Set-Content -LiteralPath (Join-Path $run 'auto.txt') -Value $(if ($Coop -or $AutoEnter) { '0' } else { '1' }) -Encoding ascii
& $mod -Action install
try {
    $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam').SteamPath -replace '/', '\'
    $steamArgs = @('-applaunch', '4678800', '-HTTPAPI')
    if ($AutoEnter) {
        $expires = [DateTimeOffset]::UtcNow.AddMinutes(5).ToUnixTimeSeconds()
        Set-Content -LiteralPath $request -Value "$($AutoEnter.ToLowerInvariant()) $expires" -Encoding ascii
        $steamArgs += '-NoSplash'
        Write-Host "Auto-enter: $AutoEnter. Handle any profile or sign-in prompts yourself. Log: $run\mod.log"
    }
    Start-Process -FilePath "$steam\steam.exe" -ArgumentList $steamArgs
    Write-Host 'Game is starting. Keep this window open: it removes the mod after you quit.'
    $deadline = (Get-Date).AddMinutes(5)
    while (-not (Get-Process TrainSimWorld -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 3 }
    $misses = 0
    while ($misses -lt 6) {
        if (Get-Process TrainSimWorld -ErrorAction SilentlyContinue) { $misses = 0 } else { $misses++ }
        Start-Sleep -Seconds 5
    }
} finally {
    try {
        if ($AutoEnter -and (Test-Path -LiteralPath $request -PathType Leaf)) { Remove-Item -LiteralPath $request }
    } finally {
        & $mod -Action restore
    }
}
