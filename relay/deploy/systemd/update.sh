#!/bin/sh
# Keeps the BoneCensor relay on its latest release, the same way wowf-watch's
# deploy/update.sh keeps its VM current. Run as the relay-update user by
# bonecensor-relay-update.service, from its copy in RELAY_BIN (systemd can
# only run programs labeled bin_t, so not from /data).
#
# It follows releases (build-* tags), not every push: the relay and the
# plugin players have must speak the same live control protocol. When a new
# release changed the relay, it's tested and built here under RELAY_DIR;
# then `update.sh install`, as root (the service's ExecStopPost), installs
# it, restarts the relay, and puts the old one back if the new one doesn't
# answer. That step also refreshes this script's copy and the unit and timer
# from the release, after every run, whether or not it succeeded, so a fix
# to them needs no hand-copying.
#
# The relay-update user is its own, not the relay's: the relay faces the
# internet, and root trusts what's in RELAY_DIR.
#
# Needs cargo, curl, jq and python3. Nothing logs in anywhere: the release
# is downloaded from the public repository.
set -eu

RELAY_DIR=${RELAY_DIR:-/data/relay-update}
RELAY_BIN=${RELAY_BIN:-/opt/bonecensor-relay/bin}
# What bonecensor-relay.service runs, and how to tell it's up.
RELAY_INSTALL=${RELAY_INSTALL:-/usr/local/bin/bonecensor-relay}
RELAY_SERVICE=${RELAY_SERVICE:-bonecensor-relay}
HEALTH=${HEALTH:-http://127.0.0.1:8080/v2/health}
API=${RELEASES_API:-https://git.ishgard.net/api/v1/repos/julie/bone-censor}

STAMPS=$RELAY_DIR/.deployed
INSTALL=$RELAY_DIR/.install-relay
SRC=$RELAY_DIR/src

relabel() {
    if command -v restorecon >/dev/null; then restorecon "$@"; fi
}

answers() {
    for _ in 1 2 3 4 5 6 7 8 9 10; do
        sleep 1
        curl -fsS --max-time 2 "$HEALTH" >/dev/null 2>&1 && return 0
    done
    return 1
}

if [ "${1:-}" = install ]; then
    deploy=$SRC/relay/deploy/systemd
    if [ -f "$deploy/update.sh" ] && ! cmp -s "$deploy/update.sh" "$RELAY_BIN/bonecensor-relay-update"; then
        install -m 755 "$deploy/update.sh" "$RELAY_BIN/bonecensor-relay-update"
        echo "installed bonecensor-relay-update from $(cat "$STAMPS/relay" 2>/dev/null)"
    fi
    units=false
    for unit in bonecensor-relay-update.service bonecensor-relay-update.timer; do
        if [ -f "$deploy/$unit" ] && ! cmp -s "$deploy/$unit" "/etc/systemd/system/$unit"; then
            install -m 644 "$deploy/$unit" "/etc/systemd/system/$unit"
            echo "installed $unit"
            units=true
        fi
    done
    if $units; then
        relabel /etc/systemd/system/bonecensor-relay-update.*
        systemctl daemon-reload
    fi
    relabel -R "$RELAY_BIN"

    [ -e "$INSTALL" ] || exit 0
    rm "$INSTALL"
    cp -p "$RELAY_INSTALL" "$RELAY_INSTALL.old"
    install -m 755 "$RELAY_DIR/target/release/bonecensor-relay" "$RELAY_INSTALL.next"
    mv -f "$RELAY_INSTALL.next" "$RELAY_INSTALL"
    relabel "$RELAY_INSTALL"
    systemctl restart "$RELAY_SERVICE"
    if answers; then
        rm -f "$RELAY_INSTALL.old"
        echo "installed and restarted the relay from $(cat "$STAMPS/relay")"
        exit 0
    fi
    # Not retried: a relay that doesn't start would otherwise go down every
    # run. The next release tries again.
    echo "the relay from $(cat "$STAMPS/relay") doesn't answer; put the old one back" >&2
    mv -f "$RELAY_INSTALL.old" "$RELAY_INSTALL"
    relabel "$RELAY_INSTALL"
    systemctl restart "$RELAY_SERVICE"
    exit 1
fi

mkdir -p "$STAMPS"
export CARGO_HOME="$RELAY_DIR/.cargo" CARGO_TARGET_DIR="$RELAY_DIR/target"
command -v cargo >/dev/null || { echo "no cargo on PATH ($PATH)" >&2; exit 1; }

tag=$(curl -fsS --max-time 60 "$API/releases/latest" | jq -r .tag_name)
case "$tag" in
    build-*) ;;
    *) echo "no release found" >&2; exit 1 ;;
esac
[ "$tag" = "$(cat "$STAMPS/relay" 2>/dev/null)" ] && exit 0

rm -rf "$SRC"
curl -fsSL --max-time 300 "$API/archive/$tag.tar.gz" -o "$RELAY_DIR/release.tar.gz"
python3 - "$RELAY_DIR/release.tar.gz" "$SRC" <<'PY'
import sys, tarfile
with tarfile.open(sys.argv[1]) as archive:
    members = []
    for m in archive.getmembers():
        top, _, rest = m.name.partition("/")
        if rest:
            m.name = rest
            members.append(m)
    archive.extractall(sys.argv[2], members=members, filter="data")
PY
rm -f "$RELAY_DIR/release.tar.gz"

cd "$SRC/relay"
hash=$(find src Cargo.toml Cargo.lock -type f | LC_ALL=C sort | xargs sha256sum | sha256sum | cut -d' ' -f1)
if [ "$hash" = "$(cat "$STAMPS/relay-hash" 2>/dev/null)" ]; then
    echo "$tag doesn't change the relay"
    echo "$tag" > "$STAMPS/relay"
    exit 0
fi

echo "building the relay from $tag"
# The relay's health answer names the release it was built from.
export RELAY_BUILD="$tag"
cargo test --release --locked --quiet
cargo build --release --locked --quiet
echo "$hash" > "$STAMPS/relay-hash"
echo "$tag" > "$STAMPS/relay"
touch "$INSTALL"
