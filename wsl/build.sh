#!/bin/bash
# Builds the AgenticsRunner WSL distro.
#   wsl/build.sh <pks linux-x64 binary> <version> <output folder>
# Writes agentics-runner_<version>_amd64.tar.gz and pks-cli_<version>_wsl.json (url, sha256, size),
# which https://agentics.dk/install/runner.ps1 reads.
set -euo pipefail
[ $# -eq 3 ] || { sed -n '2,5p' "$0" >&2; exit 2; }
pks=$1 version=$2 out=$3
[ -f "$pks" ] || { echo "no pks binary at $pks" >&2; exit 2; }
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] || { echo "bad version: $version" >&2; exit 2; }

here=$(cd "$(dirname "$0")" && pwd)
mkdir -p "$out"
out=$(cd "$out" && pwd)
asset=agentics-runner_${version}_amd64.tar.gz
image=agentics-runner-build:$$
container=
ctx=$(mktemp -d "$out/.ctx.XXXXXX")
cleanup() {
    rm -rf "$ctx"
    [ -z "$container" ] || docker rm -f "$container" >/dev/null
    docker image rm -f "$image" >/dev/null 2>&1 || true
}
trap cleanup EXIT

# Artifacts lose the executable bit, so set every mode here.
install -m 755 "$pks" "$ctx/pks"
install -m 755 "$here/devcontainer" "$here/start-dockerd" "$here/agentics-runner" "$ctx/"
install -m 644 "$here/Dockerfile" "$here/wsl.conf" "$here/daemon.json" "$ctx/"
(umask 022; echo "$version" > "$ctx/agentics-runner-release")

docker build --platform linux/amd64 --pull -t "$image" "$ctx"
container=$(docker create "$image" true)
docker export "$container" | gzip -9 -n > "$out/$asset"

sha256=$(sha256sum "$out/$asset" | cut -d' ' -f1)
size=$(stat -c %s "$out/$asset")
printf '{"version":"%s","url":"https://github.com/pksorensen/pks-cli/releases/download/v%s/%s","sha256":"%s","size":%s}\n' \
    "$version" "$version" "$asset" "$sha256" "$size" > "$out/pks-cli_${version}_wsl.json"
cat "$out/pks-cli_${version}_wsl.json"
