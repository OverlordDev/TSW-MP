# Install / remove the temporary TSWMP mod. Only ever touches our own, hash-checked files.
param(
    [Parameter(Mandatory)][ValidateSet('stage','install','restore','check')][string]$Action,
    [string]$Bin
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$staging = Join-Path $root 'staging'
$results = Join-Path $root 'results'
$exeHash = '7B70D79B0F323D2F60CEA6DC31AEB48353FFAE6BB181E6A83109212BDDD55065'

function Find-GameBin {
    $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam').SteamPath -replace '/', '\'
    $libraries = @($steam)
    $list = Join-Path $steam 'steamapps\libraryfolders.vdf'
    if (Test-Path -LiteralPath $list) {
        $libraries += [regex]::Matches((Get-Content -LiteralPath $list -Raw -Encoding UTF8), '"path"\s+"([^"]+)"') |
            ForEach-Object { $_.Groups[1].Value -replace '\\\\', '\' }
    }
    foreach ($library in $libraries) {
        $manifest = Join-Path $library 'steamapps\appmanifest_4678800.acf'
        if (!(Test-Path -LiteralPath $manifest)) { continue }
        $dir = [regex]::Match((Get-Content -LiteralPath $manifest -Raw -Encoding UTF8), '"installdir"\s+"([^"]+)"').Groups[1].Value
        return Join-Path $library "steamapps\common\$dir\WindowsNoEditor\TS2Prototype\Binaries\Win64"
    }
    throw 'Train Sim World 7 not found in the Steam libraries. Pass -Bin <...\Binaries\Win64>.'
}
if (!$Bin -and $Action -ne 'stage') { $Bin = Find-GameBin }

function Get-StagedFiles {
    $files = @(Get-ChildItem -LiteralPath $staging -File -Recurse | ForEach-Object { $_.FullName.Substring($staging.Length + 1) })
    if ($files.Count -ne 7) { throw "Staging must hold 7 files, found $($files.Count)" }
    $files
}
function Assert-GameClosed {
    if (Get-Process -Name TrainSimWorld -ErrorAction SilentlyContinue) { throw 'Close the game first' }
}
function Assert-OnlyOurs {
    $allowed = @(Get-StagedFiles)
    foreach ($rel in $allowed) {
        $target = Join-Path $Bin $rel
        if (!(Test-Path -LiteralPath $target -PathType Leaf)) { throw "Missing file: $rel" }
        if ((Get-FileHash -LiteralPath $target).Hash -ne (Get-FileHash -LiteralPath (Join-Path $staging $rel)).Hash) { throw "Modified file: $rel" }
    }
    foreach ($item in Get-ChildItem -LiteralPath (Join-Path $Bin 'ue4ss') -Force -Recurse) {
        # Not Substring($Bin.Length): a short 8.3 -Bin path differs in length from the enumerated one.
        $rel = $item.FullName -replace '^.*?\\(?=ue4ss\\)', ''
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Link: $rel" }
        if ($item.PSIsContainer) {
            if (!(Test-Path -LiteralPath (Join-Path $staging $rel) -PathType Container)) { throw "New directory: $rel" }
        } elseif ($allowed -notcontains $rel -and $rel -notmatch '^ue4ss\\UE4SS\.log(\.\d+)?$') { throw "Foreign file: $rel" }
    }
}

switch ($Action) {
    'stage' {
        # The mod's Lua opens these paths with the ANSI file API.
        if ($root -match '[^\x20-\x7E]|\]\]') { throw "Move the folder to a path with English letters only: $root" }
        $dist = Join-Path $root 'vendor'
        foreach ($rel in 'dwmapi.dll','ue4ss\LICENSE','ue4ss\UE4SS.dll','ue4ss\UE4SS-settings.ini','ue4ss\UE4SS_SDK_Backends\UE4SS.json') {
            $to = Join-Path $staging $rel
            New-Item -ItemType Directory -Force -Path (Split-Path $to) | Out-Null
            Copy-Item -LiteralPath (Join-Path $dist $rel) -Destination $to
        }
        New-Item -ItemType Directory -Force -Path "$staging\ue4ss\Mods\TSWMP\Scripts", "$root\run", $results | Out-Null
        Set-Content -LiteralPath "$staging\ue4ss\Mods\mods.txt" -Value 'TSWMP : 1' -Encoding ascii
        # The installed loader is told where this folder is on this PC.
        $loader = @("TSWMP_SOURCE = [[$root\lua\tswmp.lua]]", "TSWMP_RUN_DIR = [[$root\run\]]") + (Get-Content -LiteralPath "$root\lua\loader.lua" -Encoding UTF8)
        Set-Content -LiteralPath "$staging\ue4ss\Mods\TSWMP\Scripts\main.lua" -Value $loader -Encoding ascii
        "Staged $((Get-StagedFiles).Count) files"
    }
    'install' {
        Assert-GameClosed
        if ((Get-FileHash -LiteralPath (Join-Path $Bin 'TrainSimWorld.exe')).Hash -ne $exeHash) { throw 'Different game build' }
        foreach ($name in 'dwmapi.dll','ue4ss','.tswmp-local-test') {
            if (Test-Path -LiteralPath (Join-Path $Bin $name)) { throw "Something is already installed: $name" }
        }
        foreach ($rel in Get-StagedFiles) {
            $to = Join-Path $Bin $rel
            New-Item -ItemType Directory -Force -Path (Split-Path $to) | Out-Null
            Copy-Item -LiteralPath (Join-Path $staging $rel) -Destination $to
        }
        Assert-OnlyOurs
        'Installed'
    }
    'check' { Assert-OnlyOurs; 'OK, only our files' }
    'restore' {
        Assert-GameClosed
        if (!(Test-Path -LiteralPath "$Bin\dwmapi.dll") -and !(Test-Path -LiteralPath "$Bin\ue4ss")) { 'Already clean'; return }
        Assert-OnlyOurs
        $dest = Join-Path $results ('retired-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
        New-Item -ItemType Directory -Path $dest | Out-Null
        Move-Item -LiteralPath "$Bin\dwmapi.dll" -Destination $dest
        Move-Item -LiteralPath "$Bin\ue4ss" -Destination $dest
        "Restored. Files moved to $dest"
    }
}
