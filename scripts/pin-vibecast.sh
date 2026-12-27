#!/usr/bin/env bash
# Sets the vibecast version that threads run with, and the list of models that comes with it.
#
#   scripts/pin-vibecast.sh 0.1.42
#
# The version must be released. VIBECAST_BINARY=/path skips the download, to try an unreleased one.
set -euo pipefail

version=${1:-}
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "usage: $0 X.Y.Z" >&2; exit 1; }

threads="$(cd "$(dirname "$0")/.." && pwd)/src/Infrastructure/Services/Runner/Threads"
binary=${VIBECAST_BINARY:-}
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

if [ -z "$binary" ]; then
  npm install --prefix "$work" --no-audit --no-fund --loglevel error "vibecast@$version"
  binary=$(ls "$work"/node_modules/@agentics-live/*/bin/vibecast | head -n 1)
fi

# Fails for a version without the command, before anything is changed.
"$binary" agents choices --json >"$work/choices.json"
node -e '
  const { agents } = JSON.parse(require("fs").readFileSync(process.argv[1], "utf8"));
  if (!Array.isArray(agents)) throw new Error("vibecast answered in an unknown format");
  console.log(JSON.stringify({ vibecast: process.argv[2], agents }, null, 2));
' "$work/choices.json" "$version" >"$work/pinned.json"

sed -i "s/\(const string VibecastVersion = \)\"[^\"]*\"/\1\"$version\"/" "$threads/ThreadContainerWorkers.cs"
grep -q "VibecastVersion = \"$version\"" "$threads/ThreadContainerWorkers.cs"
cp "$work/pinned.json" "$threads/vibecast-choices.json"
echo "threads now run with vibecast $version"
