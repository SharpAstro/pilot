#!/usr/bin/env bash
# The version of the beta build of HEAD: <major.minor>.<patch>-beta.<run>.
# Usage: beta-version.sh <major.minor> <run number>
#
# The patch is one past the highest plain release tag v<major.minor>.<n> among the tags merged into HEAD^ (the commits
# BEFORE the one built), or 0 when there is none or HEAD has no parent.
#
# Why HEAD^ (pilot #1814): v2.2.0 was tagged on its version PR's commit, and main's run for that very commit built
# 2.2.1-beta.4100, above the release, so beta nodes never took v2.2.0. Counting only tags on earlier commits makes the
# beta of a release's own commit 2.2.0-beta.4100, below the release. HEAD^ also leaves out a tag pushed onto a newer
# commit while an older run is still building.
set -euo pipefail

if [ "$#" -ne 2 ]; then
  echo "usage: beta-version.sh <major.minor> <run number>" >&2
  exit 2
fi
MM="$1"
RUN="$2"
if ! [[ "$MM" =~ ^[0-9]+\.[0-9]+$ ]]; then
  echo "beta-version.sh: major.minor must look like 2.2, got '$MM'" >&2
  exit 2
fi
if ! [[ "$RUN" =~ ^[0-9]+$ ]]; then
  echo "beta-version.sh: run number must be digits, got '$RUN'" >&2
  exit 2
fi

patch=0
if git rev-parse -q --verify 'HEAD^' >/dev/null 2>&1; then
  # grep finds no tag the first time a major.minor is built and exits 1, which pipefail would make the script's.
  latest="$(git tag --merged 'HEAD^' --list "v$MM.*" --sort=-v:refname | { grep -E '^v[0-9]+\.[0-9]+\.[0-9]+$' || true; } | head -1)"
  if [ -n "$latest" ]; then
    patch=$(( ${latest##*.} + 1 ))
  fi
fi
echo "$MM.$patch-beta.$RUN"
