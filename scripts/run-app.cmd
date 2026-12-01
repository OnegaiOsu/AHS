@echo off
rem Builds the UI, the server and the desktop window, then opens HSAssist.
setlocal
set ROOT=%~dp0..
pushd "%ROOT%\src\HSAssist.Ui" || exit /b 1
if not exist node_modules call npm install || exit /b 1
call npm run build || exit /b 1
popd
dotnet build "%ROOT%\src\HSAssist.Server\HSAssist.Server.csproj" -c Release --nologo -v quiet || exit /b 1
dotnet build "%ROOT%\src\HSAssist.App\HSAssist.App.csproj" -c Release --nologo -v quiet || exit /b 1
start "" "%ROOT%\src\HSAssist.App\bin\Release\net8.0-windows\win-x64\HSAssist.App.exe"
