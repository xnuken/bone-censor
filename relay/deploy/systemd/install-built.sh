#!/bin/sh
# The update service's root step: installs the relay update.sh built, if it
# built one, restarts it, and puts the old one back if the new one doesn't
# answer.
set -eu

state=${STATE:-/var/lib/bonecensor-relay-update}
bin=${BIN:-/usr/local/bin/bonecensor-relay}
service=${SERVICE:-bonecensor-relay.service}
health=${HEALTH:-http://127.0.0.1:8080/v1/health}

[ -f "$state/bonecensor-relay.new" ] || exit 0

answers() {
    for _ in 1 2 3 4 5 6 7 8 9 10; do
        sleep 1
        curl -fsS --max-time 2 "$health" >/dev/null 2>&1 && return 0
    done
    return 1
}

relabel() {
    if command -v restorecon >/dev/null; then restorecon "$bin"; fi
}

cp -p "$bin" "$bin.old"
install -m 0755 -o root -g root "$state/bonecensor-relay.new" "$bin.next"
mv -f "$bin.next" "$bin"
relabel
systemctl restart "$service"

if ! answers; then
    echo "the new relay doesn't answer; putting the old one back" >&2
    mv -f "$bin.old" "$bin"
    relabel
    systemctl restart "$service"
    rm -f "$state/bonecensor-relay.new"
    exit 1
fi

rm -f "$bin.old" "$state/bonecensor-relay.new"
mv -f "$state/pending-hash" "$state/hash"
mv -f "$state/pending-tag" "$state/tag"
echo "installed the relay from $(cat "$state/tag")"
