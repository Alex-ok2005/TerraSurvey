#!/usr/bin/env sh
# Запуск TerraSurvey из исходников (нужен .NET 10 SDK)
dotnet run --project "$(dirname "$0")/src/TerraSurvey.App" -c Release -- "$@"
