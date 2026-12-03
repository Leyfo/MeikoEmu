@echo off
setlocal
cd /d "%~dp0"

echo === Compilando MeikoEmu Windows (Release) ===
dotnet build "MeikoEmu.Windows\MeikoEmu.Windows.csproj" -c Release
if errorlevel 1 (
    echo.
    echo Falha na compilacao. Verifique se o .NET 8 SDK esta instalado.
    pause
    exit /b 1
)
echo.
echo Build concluido.
pause
