<#
Builds the two HSAssist installers of a version: publishes the app and the plug-in host self-contained for win-x64
(no debug symbols), then runs Inno Setup. Nothing is written inside the repository; the output goes to -Out.

  AHS-<version>-setup.exe            the whole one, for a new install and for copies from before there was a small one
  AHS-<version>-update-<models>.exe  without the models that ship, for a copy that has the very same ones

A release gets both, under these names: the updater of a copy looks for the small one with the mark of its own models
(ModelMark.cs) and takes the whole one when there is none.

With -Key both are signed (sign.ps1): <installer>.sig beside each, for the same release. It asks for the key's password.

  powershell -ExecutionPolicy Bypass -File installer\build.ps1 [-Out X:\dev\HSAssist-alpha] [-Version 0.1.0-alpha.3] [-Key E:\ahs-key\ahs-update-key.pem]

The version comes from HSAssist.Desktop.csproj unless -Version is given; tag the release v<version>, as the
app's updater compares the two.
#>
param(
    [string]$Out = (Join-Path (Split-Path (& (Join-Path $PSScriptRoot 'checkout.ps1')) -Parent) 'HSAssist-alpha'),
    [string]$Version = '',
    [string]$Key = ''
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
# Before anything is built or cleared: the key is there, and neither in the repository nor in what this makes.
if ($Key) {
    if (-not (Test-Path $Key -PathType Leaf)) { throw "The key file is missing: $Key" }
    $Key = (Resolve-Path $Key).ProviderPath
    foreach ($folder in $repo, $Out) {
        $inside = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($folder).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
        if ($Key.StartsWith($inside, [StringComparison]::OrdinalIgnoreCase)) { throw "The key is inside $folder. Keep it outside of the repository and the build." }
    }
}
$publish = Join-Path $Out 'publish'
if (-not $Version) { $Version = ([xml](Get-Content (Join-Path $repo 'src\HSAssist.Desktop\HSAssist.Desktop.csproj') -Raw)).SelectSingleNode('//Version').InnerText }
$timer = [Diagnostics.Stopwatch]::StartNew()

# The .NET 10 SDK unpacked under .deps when the machine has none of its own.
$local = Join-Path (& (Join-Path $PSScriptRoot 'checkout.ps1')) '.deps\dotnet10'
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

# The models that ship, each with its size, and their mark: as ModelMark.cs works it out from an installed copy.
$models = Join-Path $repo 'models'
$shipped = @(Get-ChildItem (Join-Path $models 'htdemucs_ft_drums') -File) + @(Get-ChildItem (Join-Path $models 'beat_this') -File) + @(Get-Item (Join-Path $models 'drumsep6\drumsep_mdx23c_6stem.onnx'))
$modelFiles = $shipped | ForEach-Object { '{0}|{1}' -f $_.FullName.Substring($models.Length + 1), $_.Length }
$lines = [string[]]($modelFiles | ForEach-Object { $_.Replace('\', '/').ToLowerInvariant() })
[Array]::Sort($lines, [StringComparer]::Ordinal)
$hash = [Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($lines -join "`n"))
$mark = -join ($hash[0..3] | ForEach-Object { $_.ToString('x2') })

# Both at once: each packs on a core or two of its own.
$setupOut = Join-Path $Out 'installer'
New-Item -ItemType Directory -Force $setupOut | Out-Null
function Start-Setup([string]$log, [string[]]$more) {
    $given = @("/DVersion=$Version", "/DPublish=$publish", "/DModels=$models", "/DOut=$setupOut") + $more + (Join-Path $PSScriptRoot 'HSAssist.iss')
    $process = Start-Process $iscc -ArgumentList ($given | ForEach-Object { '"' + $_ + '"' }) -NoNewWindow -PassThru -RedirectStandardOutput (Join-Path $Out $log)
    $null = $process.Handle          # without it the exit code is lost
    $process
}
$runs = @((Start-Setup 'setup.log' @()), (Start-Setup 'update.log' @("/DSmall=$mark", "/DModelFiles=$($modelFiles -join ';')")))
$runs | ForEach-Object { $_.WaitForExit() }
if ($runs | Where-Object { $_.ExitCode }) { throw "Inno Setup failed: see setup.log and update.log in $Out." }
$setups = "AHS-$Version-setup.exe", "AHS-$Version-update-$mark.exe" | ForEach-Object { Join-Path $setupOut $_ }
foreach ($path in $setups) {
    $setup = Get-Item $path
    '{0}: {1:N0} MB' -f $setup.FullName, ($setup.Length / 1MB)
    # Of an earlier build with this version: it fits no more.
    Remove-Item "$path.sig" -ErrorAction SilentlyContinue
}
'Built in {0:N0} s' -f $timer.Elapsed.TotalSeconds

if ($Key) {
    & (Join-Path $PSScriptRoot 'sign.ps1') sign $Key @setups
    if ($LASTEXITCODE) { throw 'Not signed. The installers are finished: installer\sign.ps1 sign makes their signatures.' }
}
else { 'NOT SIGNED: no -Key was given. A copy of AHS that has a key in its list refuses these as an update.' }
