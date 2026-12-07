#!/bin/sh
# Brings this relay up to the latest BoneCensor release. Run on the relay's
# server from a clone of the repository; the systemd timer install.sh sets
# up runs it every 15 minutes. It only pulls (the repository is public), so
# nothing needs to log in to the server or to Forgejo.
#
# It follows releases (build-* tags), not every commit, so the relay changes
# when the plugin players get does: the two have to speak the same live
# control protocol. Release tags are only made once the build and tests
# pass. The relay is rebuilt only when relay/ changed.
#
# Keep local settings (TRUST_PROXY, ports) in relay/docker-compose.override.yml,
# which Docker Compose reads by itself; a changed docker-compose.yml would
# stop the update.
#
#   update.sh           update if there's a newer release
#   update.sh --build   also rebuild and restart the relay even if unchanged
set -eu

cd "$(dirname "$0")"
cd "$(git rev-parse --show-toplevel)"

force=false
[ "${1:-}" = "--build" ] && force=true

git fetch --quiet --force --tags origin
latest=$(git tag --list 'build-*' --sort=-creatordate | head -n 1)
if [ -z "$latest" ]; then
    echo "no release tags yet"
    exit 0
fi

current=$(git rev-parse HEAD)
target=$(git rev-parse "$latest^{commit}")

changed=""
if [ "$current" != "$target" ]; then
    changed=$(git diff --name-only "$current" "$target" -- relay)
    git checkout --quiet --detach "$target"
    echo "checked out $latest"
fi

if [ -z "$changed" ] && [ "$force" = false ]; then
    echo "relay unchanged at $latest"
    exit 0
fi

cd relay
RELAY_BUILD=$latest docker compose up -d --build
docker image prune -f >/dev/null
echo "relay running $latest"
