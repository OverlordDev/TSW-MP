# One file to play together: the link in its own window, then the game with the co-op mod.
param(
    [ValidateSet('TrainingCentre','Osten')][string]$Route = 'TrainingCentre',
    [ValidateRange(1,8)][int]$MinSwitchPeers = 1,
    [switch]$PassengerDoors,  # BR 422: the driver's passenger doors move in the other games too
    [switch]$ServerSignals,   # the hosting PC sets the signals on Osten, needs data in mod\data
    [switch]$Record           # keep a recording of the drive in run\osten\drives
)
$ErrorActionPreference = 'Stop'
$Route = if ($Route -eq 'Osten') { 'Osten' } else { 'TrainingCentre' }
$root = Split-Path $PSScriptRoot -Parent
$run = Join-Path $root 'run'
$saved = Join-Path $root 'server.txt'
if (!(Test-Path -LiteralPath $saved)) {
    $answer = (Read-Host "IP address of your friend's PC (empty if this PC hosts)").Trim()
    if (!$answer) { $answer = 'host' }
    Set-Content -LiteralPath $saved -Value $answer -Encoding ascii
}
$server = (Get-Content -LiteralPath $saved -TotalCount 1).Trim()

$client = & (Join-Path $PSScriptRoot 'find-client.ps1')
# A link left over from last time would hold the server port and drive the mod twice.
Get-CimInstance Win32_Process -Filter "Name = 'TswMp.Client.exe'" |
    Where-Object { $_.CommandLine -and $_.CommandLine.Contains($run) } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }

$linkArgs = @('--route', $Route, '--run', "`"$run`"")
if ($server -eq 'host') {
    $linkArgs += '--serve', '--strict-auth', '--min-switch-peers', $MinSwitchPeers
    if ($ServerSignals -and $Route -eq 'Osten') { $linkArgs += '--server-signals' }
} else {
    $linkArgs += '--server', $server
}
if ($Record) { $linkArgs += '--record' }
if ($PassengerDoors -and $Route -eq 'Osten') { $linkArgs += '--passenger-doors' }
$link = Start-Process -FilePath $client -ArgumentList $linkArgs -PassThru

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
