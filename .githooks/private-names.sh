#!/usr/bin/env bash
# Keeps names that must stay private out of commits. They are listed one regular expression to a line
# in .git/info/private-names, which git never publishes. Without that file there is nothing to check.
#   private-names.sh staged        what is being added, and the paths of the files
#   private-names.sh file <path>   a commit message
set -euo pipefail
names="$(git rev-parse --path-format=absolute --git-common-dir)/info/private-names"
[ -s "$names" ] || exit 0
if [ "$1" = staged ]; then
  text="$(git diff --cached --no-color --no-ext-diff --text -U0 | grep -E '^(\+|rename to )' || true)"
else
  text="$(cat "$2")"
fi
if found="$(grep -niE -f "$names" <<<"$text")"; then
  echo "Not committed: this holds names listed in .git/info/private-names:" >&2
  cut -c1-200 <<<"$found" | head -20 >&2
  exit 1
fi
