#!/bin/sh
# Sets up bonecensor-relay-update once; after that it keeps itself current.
# For a relay run by systemd as bonecensor-relay.service from
# /usr/local/bin/bonecensor-relay. Run with sudo from this folder's copy on
# the server: sudo sh install.sh
set -eu

if [ "$(id -u)" -ne 0 ]; then
    echo "run this with sudo" >&2
    exit 1
fi

here=$(cd "$(dirname "$0")" && pwd)

getent passwd relay-update >/dev/null ||
    useradd --system --home-dir /data/relay-update --no-create-home --shell /sbin/nologin relay-update
install -d -o relay-update -g relay-update -m 755 /data/relay-update
install -d -m 755 /opt/bonecensor-relay/bin
install -m 755 "$here/update.sh" /opt/bonecensor-relay/bin/bonecensor-relay-update
install -m 644 "$here/bonecensor-relay-update.service" "$here/bonecensor-relay-update.timer" /etc/systemd/system/
if command -v restorecon >/dev/null; then
    restorecon -R /opt/bonecensor-relay /etc/systemd/system/bonecensor-relay-update.service \
        /etc/systemd/system/bonecensor-relay-update.timer
fi

# What earlier versions of this set up (a DynamicUser service, whose cache
# systemd mounts noexec, so cargo couldn't run its build scripts).
systemctl stop bonecensor-relay-update.service 2>/dev/null || true
rm -f /usr/local/bin/bonecensor-relay-update /usr/local/bin/bonecensor-relay-install-update
rm -rf /usr/local/libexec/bonecensor-relay-update \
    /var/lib/bonecensor-relay-update /var/lib/private/bonecensor-relay-update \
    /var/cache/bonecensor-relay-update /var/cache/private/bonecensor-relay-update

systemctl daemon-reload
systemctl enable bonecensor-relay-update.timer
systemctl restart bonecensor-relay-update.timer
systemctl start --no-block bonecensor-relay-update.service
echo "Installed, and checking for a release now. Follow it with:"
echo "  journalctl -fu bonecensor-relay-update"
