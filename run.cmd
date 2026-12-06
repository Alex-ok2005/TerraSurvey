@echo off
rem Запуск TerraSurvey из исходников (нужен .NET 10 SDK)
dotnet run --project "%~dp0src\TerraSurvey.App" -c Release -- %*
