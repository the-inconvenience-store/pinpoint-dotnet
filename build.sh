#!/usr/bin/env bash
# Builds everything a traced process needs into one directory: artifacts/pinpoint.
set -euo pipefail
cd "$(dirname "$0")"
out="$PWD/artifacts/pinpoint"
# Without the variables the launcher sets, or it would try to weave itself.
unset CustomAfterMicrosoftCommonTargets DOTNET_STARTUP_HOOKS
rm -rf "$out"
for project in Weaver StartupHook; do
  dotnet publish "src/Pinpoint.$project" -c Release -o "$out" -v quiet --nologo
done
echo "$out"
