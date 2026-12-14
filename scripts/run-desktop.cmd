@echo off
rem Builds the native HSAssist app (Avalonia) with the plug-in host, then opens it.
setlocal
set ROOT=%~dp0..
rem Use the .NET 10 SDK unpacked in .deps when the machine has no .NET 10 of its own.
if not exist "%ROOT%\.deps\dotnet10\dotnet.exe" goto sdk_ready
set "DOTNET_ROOT=%ROOT%\.deps\dotnet10"
set "PATH=%ROOT%\.deps\dotnet10;%PATH%"
:sdk_ready
dotnet build "%ROOT%\src\HSAssist.Desktop\HSAssist.Desktop.csproj" -c Release --nologo -v quiet || exit /b 1
start "" "%ROOT%\src\HSAssist.Desktop\bin\Release\net10.0-windows\win-x64\HSAssist.exe"
