#!/usr/bin/env bash
# Builds or tests a tree of this repository in a copy of its own under .git, so that unstaged changes
# neither hide a problem nor cause one, and are not touched. The copy is kept: git rewrites only the
# files that differ from last time, and the build only what depends on them.
#   check.sh build <tree>   every analyzer and the formatting rules, which are all errors
#   check.sh test <tree>    the same, then the tests
set -euo pipefail
goal="$1" tree="$2"
command -v dotnet >/dev/null || { echo "Not checked: dotnet is not on the PATH." >&2; exit 1; }
copy="$(git rev-parse --path-format=absolute --git-dir)/pinpoint-check"
mkdir -p "$copy/tree"
# One at a time: two commits checked in the same copy would read each other's files.
until mkdir "$copy/lock" 2>/dev/null; do
  if ! kill -0 "$(cat "$copy/pid" 2>/dev/null || echo 0)" 2>/dev/null; then rm -rf "$copy/lock"; else sleep 0.2; fi
done
echo $$ >"$copy/pid"
trap 'rm -rf "$copy/lock"' EXIT
GIT_INDEX_FILE="$copy/index" git --work-tree="$copy/tree" read-tree --reset -u "$tree"
# Git sets these for a hook, and the launcher sets the others: the build must see neither.
unset GIT_DIR GIT_INDEX_FILE GIT_WORK_TREE GIT_PREFIX CustomAfterMicrosoftCommonTargets DOTNET_STARTUP_HOOKS
cd "$copy/tree"
run() {
  if ! "$@" >"$copy/log" 2>&1; then
    # Each finding is printed twice, the second time in the summary.
    { grep -E '(error|warning) [A-Z]+[0-9]+|\[FAIL\]|Failed!' "$copy/log" || tail -40 "$copy/log"; } | sed "s#$copy/tree/##g; s# \[[^]]*proj\]##" | sort -u >&2
    echo "Stopped by .githooks: $goal failed. Full output: $copy/log" >&2
    exit 1
  fi
}
run dotnet build Pinpoint.slnx --nologo -v quiet -p:RestoreLockedMode=true
if [ "$goal" = test ]; then run dotnet test Pinpoint.slnx --nologo --no-build -v quiet; fi
