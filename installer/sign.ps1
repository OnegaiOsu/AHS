<#
The key that updates are signed with, and the signatures.

  powershell -ExecutionPolicy Bypass -File installer\sign.ps1 new-key E:\ahs-key
  powershell -ExecutionPolicy Bypass -File installer\sign.ps1 sign E:\ahs-key\ahs-update-key.pem X:\dev\HSAssist-alpha\installer\AHS-0.2.4-alpha-setup.exe
  powershell -ExecutionPolicy Bypass -File installer\sign.ps1 check X:\dev\HSAssist-alpha\installer\AHS-0.2.4-alpha-setup.exe

new-key makes a key with a password in a folder outside the repository and the build, and adds its public part to
src\HSAssist.Core\Updates\UpdateKeys.cs: a copy of AHS built with that list installs only updates signed with one of its keys.
sign writes <installer>.sig beside each installer; both files go into the release. build.ps1 -Key does it after building.
#>
$ErrorActionPreference = 'Stop'

# The .NET 10 SDK unpacked under .deps when the machine has none of its own.
$local = Join-Path (& (Join-Path $PSScriptRoot 'checkout.ps1')) '.deps\dotnet10'
if (Test-Path (Join-Path $local 'dotnet.exe')) { $env:DOTNET_ROOT = $local; $env:PATH = "$local;$env:PATH" }

# Built first and apart, and it says something only when that fails.
$project = Join-Path $PSScriptRoot 'HSAssist.Sign\HSAssist.Sign.csproj'
$built = & dotnet build $project -c Release --nologo -v q
if ($LASTEXITCODE) { $built | Out-Host; throw 'Building the signing tool failed.' }
# "X:\my keys\" comes with its last quote, and would go on with it: no path has one.
$given = @($args | ForEach-Object { $one = "$_".Trim('"'); if ($one -match '\s') { $one.TrimEnd('\') } else { $one } })
& dotnet run --project $project -c Release --no-build -- @given
exit $LASTEXITCODE
