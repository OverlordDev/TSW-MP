# Where the bridge program is. The package for players has it in mod\bin, a clone of the repository
# builds it from core\ when it is missing or the sources are newer. Prints the path and nothing else.
$ErrorActionPreference = 'Stop'
$mod = Split-Path $PSScriptRoot -Parent

$bundled = Join-Path $mod 'bin\TswMp.Client.exe'
if (Test-Path -LiteralPath $bundled -PathType Leaf) { return $bundled }

$core = Join-Path (Split-Path $mod -Parent) 'core'
$project = Join-Path $core 'src\TswMp.Client\TswMp.Client.csproj'
if (!(Test-Path -LiteralPath $project -PathType Leaf)) { throw "TswMp.Client.exe is missing in $mod\bin" }

# Its own folder, apart from tests and packaging, so those can run while the game does.
$artifacts = Join-Path $core 'artifacts\play'
$output = Join-Path $artifacts 'bin\TswMp.Client\release'
$exe = Join-Path $output 'TswMp.Client.exe'
$library = Join-Path $output 'TswMp.Client.dll'
$build = !(Test-Path -LiteralPath $exe -PathType Leaf) -or !(Test-Path -LiteralPath $library -PathType Leaf)
if (!$build) {
    $builtAt = (Get-Item -LiteralPath $library).LastWriteTimeUtc
    $sources = Get-ChildItem -Path "$core\src\*\*.cs", "$core\src\*\*.csproj", "$core\Directory.Build.props" -File
    $build = [bool]($sources | Where-Object { $_.LastWriteTimeUtc -gt $builtAt } | Select-Object -First 1)
}
if ($build) {
    $dotnet = Get-Command -Name dotnet -CommandType Application -All -ErrorAction SilentlyContinue |
        Where-Object { (& $_.Source --list-sdks) -match '^8\.' } |
        Select-Object -First 1
    if (!$dotnet) { throw 'The .NET 8 SDK is needed to build TswMp.Client.exe' }
    $log = & $dotnet.Source build $project -c Release --disable-build-servers --artifacts-path $artifacts
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $exe -PathType Leaf)) {
        throw ('Could not build TswMp.Client' + [Environment]::NewLine + ($log -join [Environment]::NewLine))
    }
}

return $exe
