#!/bin/sh
set -eu
cd "$(dirname "$0")/.."
plugin=Jellyfin.Plugin.JellySeeNotifications
for server in 10.11.0 10.11.6 10.11.8 10.11.9 10.11.11 12.0.0 12.4.0; do
    case "$server" in
        10.*) framework=net9.0 ;;
        12.*) framework=net10.0 ;;
    esac
    echo "Testing $framework against Jellyfin $server"
    dotnet build scripts/Compatibility -c Release -p:PluginFramework="$framework" -p:ServerVersion="$server" -warnaserror
    dotnet "scripts/Compatibility/bin/Release/$framework/Compatibility.dll" \
        "$plugin/bin/Release/$framework/$plugin.dll" "$server"
done
