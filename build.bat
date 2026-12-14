@echo off
setlocal
cd /d "%~dp0PC_Hardware_Monitor"
dotnet publish "PC_Hardware_Monitor.csproj" -c Release -r win-x64 --self-contained true
if errorlevel 1 (
  echo.
  echo Build fehlgeschlagen. Bitte Screenshot der Fehlermeldung senden.
  pause
  exit /b 1
)
echo.
echo Fertig. Neue EXE:
echo %CD%\bin\Release\net8.0-windows\win-x64\publish\PC-Hardware-Monitor.exe
pause
