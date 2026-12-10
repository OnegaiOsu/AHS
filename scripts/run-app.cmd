@echo off
rem Builds the UI, the server and the desktop window, then opens HSAssist.
setlocal
set ROOT=%~dp0..
rem Use the .NET 10 SDK unpacked in .deps when the machine has no .NET 10 of its own.
if not exist "%ROOT%\.deps\dotnet10\dotnet.exe" goto sdk_ready
set "DOTNET_ROOT=%ROOT%\.deps\dotnet10"
set "PATH=%ROOT%\.deps\dotnet10;%PATH%"
:sdk_ready
pushd "%ROOT%\src\HSAssist.Ui" || exit /b 1
if not exist node_modules call npm install || exit /b 1
call npm run build || exit /b 1
popd
dotnet build "%ROOT%\src\HSAssist.Server\HSAssist.Server.csproj" -c Release --nologo -v quiet || exit /b 1
dotnet build "%ROOT%\src\HSAssist.App\HSAssist.App.csproj" -c Release --nologo -v quiet || exit /b 1
start "" "%ROOT%\src\HSAssist.App\bin\Release\net10.0-windows\win-x64\HSAssist.App.exe"
