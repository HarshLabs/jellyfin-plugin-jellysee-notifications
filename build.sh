#!/bin/sh
set -eu
cd "$(dirname "$0")"
dotnet restore --locked-mode -warnaserror
dotnet build -c Release --no-restore -warnaserror
dotnet test -c Release --no-build --no-restore -p:TestTfmsInParallel=true -- RunConfiguration.DotNetHostPath="$(command -v dotnet)"
sh scripts/check-compatibility.sh
python3 -m unittest discover -s scripts -p 'test_*.py'
