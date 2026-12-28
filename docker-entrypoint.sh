#!/bin/sh
# Makes sure the plugins and files folders exist (a bind mount may point at one that doesn't), then starts NodeGraph.
# Plugins are installed from the Plugins page's Browse tab.
set -e

mkdir -p "${NodeGraph__PluginsPath:-/plugins}"
if [ -n "$NodeGraph__FilesPath" ]; then
    mkdir -p "$NodeGraph__FilesPath"
fi

exec "$@"
