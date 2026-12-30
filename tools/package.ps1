# Builds dist\TSW-MP.zip for the players: the mod, the bridge program and the files that start them.
# No tests, logs, recordings, settings or game data of this PC. Needs the parts that are not in the
# repository, see docs\building.md, and the .NET 8 SDK.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

$built = 'mod\native\tswkin4.dll', 'mod\native\TSWChat.exe', 'mod\vendor\dwmapi.dll',
    'mod\vendor\ue4ss\UE4SS.dll', 'mod\vendor\ue4ss\UE4SS_SDK_Backends\UE4SS.json'
$missing = @($built | Where-Object { !(Test-Path -LiteralPath (Join-Path $root $_) -PathType Leaf) })
if ($missing) { throw ("Build these first, see docs\building.md:`n  " + ($missing -join "`n  ")) }

$wanted = @('play.cmd', 'train.cmd', 'tools\bot.cmd', 'LICENSE', 'docs\playing.md', 'docs\playing_RU.md',
    'mod\lua\*.lua', 'mod\launcher\*.ps1', 'mod\native\LUA-LICENSE.txt',
    'mod\vendor\ue4ss\LICENSE', 'mod\vendor\ue4ss\UE4SS-settings.ini') + $built

$dotnet = Get-Command -Name dotnet -CommandType Application -All -ErrorAction SilentlyContinue |
    Where-Object { (& $_.Source --list-sdks) -match '^8\.' } |
    Select-Object -First 1
if (!$dotnet) { throw 'The .NET 8 SDK is needed to build the package' }

$dist = Join-Path $root 'dist'
$stage = Join-Path $dist 'stage'
$folder = Join-Path $stage 'TSW-MP'
if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $folder | Out-Null

foreach ($pattern in $wanted) {
    # train.lua belongs to the unfinished train builder, which is not in the repository.
    $found = @(Get-ChildItem -Path (Join-Path $root $pattern) -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -ne 'train.lua' })
    if (!$found) { throw "Nothing matches $pattern" }
    foreach ($file in $found) {
        $target = Join-Path $folder $file.FullName.Substring($root.Length + 1)
        New-Item -ItemType Directory -Force -Path (Split-Path $target -Parent) | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $target
    }
}

# The bridge program, for the .NET 8 runtime of the player's PC.
$project = Join-Path $root 'core\src\TswMp.Client\TswMp.Client.csproj'
$log = & $dotnet.Source publish $project -c Release -o (Join-Path $folder 'mod\bin') --disable-build-servers `
    --artifacts-path (Join-Path $root 'core\artifacts\package') -p:DebugType=none -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw ('Could not build the bridge' + [Environment]::NewLine + ($log -join [Environment]::NewLine)) }

Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$zip = Join-Path $dist 'TSW-MP.zip'
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
$files = @(Get-ChildItem -LiteralPath $stage -Recurse -File)
$archive = [IO.Compression.ZipFile]::Open($zip, 'Create')
try {
    foreach ($file in $files) {
        $name = $file.FullName.Substring($stage.Length + 1).Replace('\', '/')
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $name, 'Optimal') | Out-Null
    }
} finally {
    $archive.Dispose()
}
Remove-Item -LiteralPath $stage -Recurse -Force
Write-Host "${zip}: $($files.Count) files"
