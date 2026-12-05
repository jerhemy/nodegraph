#!/bin/sh
# Makes sure the plugins and files folders exist (a bind mount may point at one that doesn't), then starts Nodecraft.
# Plugins are installed from the Plugins page's Browse tab.
set -e

mkdir -p "${Nodecraft__PluginsPath:-/plugins}"
if [ -n "$Nodecraft__FilesPath" ]; then
    mkdir -p "$Nodecraft__FilesPath"
fi

exec "$@"
