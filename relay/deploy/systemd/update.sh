#!/bin/sh
# Builds the relay from the latest BoneCensor release when the relay changed
# in it. bonecensor-relay-update.service runs this as a throwaway user that
# can only write its own state and cache folders; the service's root step,
# install-built.sh, then installs what it built. Nothing logs in anywhere:
# the release is downloaded from the public repository.
#
# Needs cargo, curl, jq and python3.
set -eu

api=${RELEASES_API:-https://git.ishgard.net/api/v1/repos/julie/bone-censor}
state=${STATE_DIRECTORY:?run by bonecensor-relay-update.service}
cache=${CACHE_DIRECTORY:?run by bonecensor-relay-update.service}
export CARGO_HOME="$cache/cargo" CARGO_TARGET_DIR="$cache/target"

tag=$(curl -fsS --max-time 60 "$api/releases/latest" | jq -r .tag_name)
case "$tag" in
    build-*) ;;
    *) echo "no release found" >&2; exit 1 ;;
esac

if [ "$(cat "$state/tag" 2>/dev/null)" = "$tag" ]; then
    echo "already at $tag"
    exit 0
fi

src="$cache/src"
rm -rf "$src" "$cache/release.tar.gz"
curl -fsSL --max-time 300 "$api/archive/$tag.tar.gz" -o "$cache/release.tar.gz"

# Unpacked with Python, not tar: the sandbox's RestrictSUIDSGID (which a
# DynamicUser always gets) blocks the openat2 call GNU tar 1.35 extracts
# with, so it fails with "Function not implemented".
python3 - "$cache/release.tar.gz" "$src" <<'PY'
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
rm -f "$cache/release.tar.gz"
cd "$src/relay"

hash=$(find src Cargo.toml Cargo.lock -type f | LC_ALL=C sort | xargs sha256sum | sha256sum | cut -d' ' -f1)
if [ "$(cat "$state/hash" 2>/dev/null)" = "$hash" ]; then
    echo "$tag doesn't change the relay"
    echo "$tag" > "$state/tag"
    exit 0
fi

echo "building the relay from $tag"
cargo test --release --locked
cargo build --release --locked
cp "$CARGO_TARGET_DIR/release/bonecensor-relay" "$state/bonecensor-relay.new"
echo "$tag" > "$state/pending-tag"
echo "$hash" > "$state/pending-hash"
