@echo off
rem Сборка самодостаточного TerraSurvey.exe (на целевом ПК .NET не нужен). Требуется .NET 10 SDK и доступ к nuget.org.
cd /d "%~dp0"
dotnet publish src\TerraSurvey.App -c Release -r win-x64 -o publish\win-x64 || exit /b 1
copy /y docs\README-user.txt publish\win-x64\README.txt >nul
copy /y LICENSE publish\win-x64\ >nul
copy /y NOTICE.md publish\win-x64\ >nul
echo.
echo Готово: publish\win-x64\TerraSurvey.exe
