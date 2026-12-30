# Offline build, local loopback tests and example.
param([switch]$RequireOsten)
$ErrorActionPreference = 'Stop'
$settings = @{
    DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    DOTNET_GENERATE_ASPNET_CERTIFICATE = '0'
    DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
    DOTNET_NOLOGO = '1'
}
$previous = @{}
Push-Location -LiteralPath $PSScriptRoot
try {
    foreach ($key in $settings.Keys) {
        $previous[$key] = [Environment]::GetEnvironmentVariable($key)
        [Environment]::SetEnvironmentVariable($key, $settings[$key])
    }
    $sdk = Get-Command -Name dotnet -CommandType Application -All |
        Where-Object { (& $_.Source --list-sdks) -match '^8\.' } |
        Select-Object -First 1
    if (-not $sdk) { throw 'The .NET 8 SDK is required on PATH.' }
    $dotnet = $sdk.Source
    # Do not replace DLLs loaded into a live game bridge.
    $artifacts = Join-Path $PSScriptRoot 'artifacts\check'
    & $dotnet build TswMp.sln -c Release --disable-build-servers --artifacts-path $artifacts
    if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
    $testArgs = @()
    if ($RequireOsten) { $testArgs += '--require-osten' }
    & $dotnet (Join-Path $artifacts 'bin\TswMp.Tests\release\TswMp.Tests.dll') @testArgs
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed' }
    & $dotnet (Join-Path $artifacts 'bin\OfflineHost\release\OfflineHost.dll')
    if ($LASTEXITCODE -ne 0) { throw 'Demo failed' }
} finally {
    foreach ($key in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($key, $previous[$key])
    }
    Pop-Location
}
