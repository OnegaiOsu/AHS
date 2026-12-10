<#
.SYNOPSIS
  Builds HSAssist and runs the drum pipeline with the live progress view.
  Arguments are passed through: audio files, then any options (--out, --shifts, ...).
  With no audio files, every song in scripts\test-songs.txt is used.
.EXAMPLE
  .\scripts\run-drums.cmd
.EXAMPLE
  .\scripts\run-drums.cmd "D:\Music\song.flac" --out out\v2
#>
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot

# Split the arguments into audio files and options (an option starting with -- takes the next value).
$songs = @()
$options = @()
for ($i = 0; $i -lt $args.Count; $i++) {
    if ("$($args[$i])".StartsWith('--')) {
        $options += $args[$i]
        if ($i + 1 -lt $args.Count) { $options += $args[++$i] }
    } else {
        $songs += $args[$i]
    }
}
if ($songs.Count -eq 0) {
    $songs = Get-Content (Join-Path $PSScriptRoot 'test-songs.txt') | Where-Object { $_ -and -not $_.StartsWith('#') }
}

# Use the .NET 10 SDK unpacked in .deps when the machine has no .NET 10 of its own.
$localDotnet = Join-Path $repo '.deps\dotnet10'
if (Test-Path (Join-Path $localDotnet 'dotnet.exe')) {
    $env:DOTNET_ROOT = $localDotnet
    $env:PATH = "$localDotnet;$env:PATH"
}

dotnet build (Join-Path $repo 'src\HSAssist.Cli') -c Release --nologo -v quiet
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& (Join-Path $repo 'src\HSAssist.Cli\bin\Release\net10.0-windows\win-x64\HSAssist.Cli.exe') drums @songs @options
exit $LASTEXITCODE
