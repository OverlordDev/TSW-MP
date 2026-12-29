param([string]$OutputPath = "$PSScriptRoot\TSWChat.exe")
$ErrorActionPreference='Stop'
$framework=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler=Join-Path $framework 'csc.exe'
& $compiler /nologo /codepage:65001 /target:winexe /optimize+ /platform:x64 /lib:"$framework\WPF" /r:System.Xaml.dll /r:WindowsBase.dll /r:PresentationCore.dll /r:PresentationFramework.dll /out:"$OutputPath" "$PSScriptRoot\ChatHud.cs"
if ($LASTEXITCODE -ne 0) {throw 'Chat build failed'}
