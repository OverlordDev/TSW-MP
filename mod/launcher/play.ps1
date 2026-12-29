# One file to play together: the link in its own window, then the game with the co-op mod.
param(
    [ValidateSet('TrainingCentre','Osten')][string]$Route = 'TrainingCentre',
    [ValidateRange(1,8)][int]$MinSwitchPeers = 1,
    [switch]$Record   # keep a recording of the drive in run\osten\drives
)
$ErrorActionPreference = 'Stop'
$Route = if ($Route -eq 'Osten') { 'Osten' } else { 'TrainingCentre' }
$root = Split-Path $PSScriptRoot -Parent
$saved = Join-Path $root 'server.txt'
if (!(Test-Path -LiteralPath $saved)) {
    $answer = (Read-Host "IP address of your friend's PC (empty if this PC hosts)").Trim()
    if (!$answer) { $answer = 'host' }
    Set-Content -LiteralPath $saved -Value $answer -Encoding ascii
}
$server = (Get-Content -LiteralPath $saved -TotalCount 1).Trim()

$bridge = Join-Path $root 'bridge\bridge.py'
# A link left over from last time would hold the server port and drive the mod twice.
Get-CimInstance Win32_Process -Filter "Name like 'py%'" |
    Where-Object { $_.CommandLine -and $_.CommandLine.Contains($bridge) } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }

$python = Join-Path $root 'python\python.exe'
if (!(Test-Path -LiteralPath $python)) { $python = (Get-Command py -ErrorAction SilentlyContinue).Source }
if (!$python) { $python = 'python' }
$linkArgs = @('-B', "`"$bridge`"", '--route', $Route)
if ($server -eq 'host') {
    $linkArgs += '--serve', '--min-switch-peers', $MinSwitchPeers
} else {
    $linkArgs += '--server', $server
}
if ($Record) { $linkArgs += '--record' }
$link = Start-Process -FilePath $python -ArgumentList $linkArgs -PassThru

try {
    if (Get-Process TrainSimWorld -ErrorAction SilentlyContinue) {
        Write-Host 'The game is already running: only the link was started. Close the game to stop it.'
        while (Get-Process TrainSimWorld -ErrorAction SilentlyContinue) { Start-Sleep -Seconds 5 }
    } else {
        & (Join-Path $PSScriptRoot 'start.ps1') -Coop -AutoEnter $Route
    }
} finally {
    if (!$link.HasExited) { Stop-Process -Id $link.Id -Force -ErrorAction SilentlyContinue }
}
