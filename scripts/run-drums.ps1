<#
.SYNOPSIS
  Builds HSAssist and runs the drum pipeline with the live progress view.
.EXAMPLE
  .\scripts\run-drums.ps1                         # every song in scripts\test-songs.txt
.EXAMPLE
  .\scripts\run-drums.ps1 "D:\Games\osu!\Songs\52335 Avicii - Levels\Levels Original Mix.mp3"
.EXAMPLE
  .\scripts\run-drums.ps1 -Extra '--shifts','2'   # pass extra CLI options
#>
param(
    [string[]] $Songs,
    [string[]] $Extra = @()
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (-not $Songs) {
    $Songs = Get-Content (Join-Path $PSScriptRoot 'test-songs.txt') | Where-Object { $_ -and -not $_.StartsWith('#') }
}
dotnet build (Join-Path $repo 'src\HSAssist.Cli') -c Release --nologo -v quiet
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& (Join-Path $repo 'src\HSAssist.Cli\bin\Release\net8.0-windows\win-x64\HSAssist.Cli.exe') drums @Songs @Extra
