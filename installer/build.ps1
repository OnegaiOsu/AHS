<#
Builds the HSAssist installer: publishes the app and the plug-in host self-contained for win-x64 (no debug
symbols), then runs Inno Setup. Nothing is written inside the repository; the output goes to -Out.

  powershell -File installer\build.ps1 [-Out X:\dev\HSAssist-alpha] [-Version 0.1.0-alpha.3]

The version comes from HSAssist.Desktop.csproj unless -Version is given; tag the release v<version>, as the
app's updater compares the two.
#>
param(
    [string]$Out = (Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) 'HSAssist-alpha'),
    [string]$Version = ''
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$publish = Join-Path $Out 'publish'
if (-not $Version) { $Version = ([xml](Get-Content (Join-Path $repo 'src\HSAssist.Desktop\HSAssist.Desktop.csproj') -Raw)).SelectSingleNode('//Version').InnerText }
$timer = [Diagnostics.Stopwatch]::StartNew()

# The .NET 10 SDK unpacked under .deps when the machine has none of its own.
$local = Join-Path $repo '.deps\dotnet10'
if (Test-Path (Join-Path $local 'dotnet.exe')) { $env:DOTNET_ROOT = $local; $env:PATH = "$local;$env:PATH" }

$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 is not installed (winget install JRSoftware.InnoSetup).' }
foreach ($needed in 'LICENSE', 'THIRD-PARTY-NOTICES.md', 'models\htdemucs_ft_drums', 'models\beat_this', 'models\drumsep6\drumsep_mdx23c_6stem.onnx') {
    if (-not (Test-Path (Join-Path $repo $needed))) { throw "Missing $needed in the repository." }
}

if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
$common = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-p:DebugType=none', '-p:DebugSymbols=false', "-p:Version=$Version", '--nologo', '-v', 'q')
& dotnet publish (Join-Path $repo 'src\HSAssist.Desktop\HSAssist.Desktop.csproj') @common -o $publish
if ($LASTEXITCODE) { throw 'Publishing the app failed.' }
& dotnet publish (Join-Path $repo 'src\HSAssist.PluginHost\HSAssist.PluginHost.csproj') @common -o (Join-Path $publish 'pluginhost')
if ($LASTEXITCODE) { throw 'Publishing the plug-in host failed.' }

# The CUDA provider (195 MB) and the GPU libraries are a download (Settings > Components), not part of Setup.
Remove-Item (Join-Path $publish 'onnxruntime_providers_cuda.dll') -ErrorAction SilentlyContinue
Remove-Item (Join-Path $publish 'onnxruntime_providers_tensorrt.dll') -ErrorAction SilentlyContinue
Remove-Item (Join-Path $publish 'onnxruntime_providers_shared.lib'), (Join-Path $publish 'onnxruntime.lib') -ErrorAction SilentlyContinue

$setupOut = Join-Path $Out 'installer'
& $iscc "/DVersion=$Version" "/DPublish=$publish" "/DModels=$(Join-Path $repo 'models')" "/DOut=$setupOut" (Join-Path $PSScriptRoot 'HSAssist.iss')
if ($LASTEXITCODE) { throw 'Inno Setup failed.' }
$setup = Get-ChildItem $setupOut -Filter 'AHS-*-setup.exe' | Sort-Object LastWriteTime | Select-Object -Last 1
'{0}: {1:N0} MB, built in {2:N0} s' -f $setup.FullName, ($setup.Length / 1MB), $timer.Elapsed.TotalSeconds
