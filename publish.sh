#!/usr/bin/env sh
# Self-contained single-file builds (no .NET needed on the target machine). Requires .NET 10 SDK + nuget.org.
set -e
cd "$(dirname "$0")"
for rid in ${@:-win-x64 linux-x64}; do
  dotnet publish src/TerraSurvey.App -c Release -r "$rid" -o "publish/$rid"
  cp docs/README-user.txt "publish/$rid/README.txt"
  cp LICENSE NOTICE.md "publish/$rid/"
done
ls -la publish/*
