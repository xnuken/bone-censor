#!/bin/sh
# Installs the update service and timer for a relay run by systemd as
# bonecensor-relay.service, from /usr/local/bin/bonecensor-relay. Run with
# sudo from this folder's copy on the server: sudo sh install.sh
set -eu

if [ "$(id -u)" -ne 0 ]; then
    echo "run this with sudo" >&2
    exit 1
fi

here=$(cd "$(dirname "$0")" && pwd)
install -m 0755 "$here/update.sh" /usr/local/sbin/bonecensor-relay-update
install -m 0755 "$here/install-built.sh" /usr/local/sbin/bonecensor-relay-install-update
install -m 0644 "$here/bonecensor-relay-update.service" "$here/bonecensor-relay-update.timer" /etc/systemd/system/
if command -v restorecon >/dev/null; then
    restorecon /usr/local/sbin/bonecensor-relay-update /usr/local/sbin/bonecensor-relay-install-update \
        /etc/systemd/system/bonecensor-relay-update.service /etc/systemd/system/bonecensor-relay-update.timer
fi

# Where an earlier version of this installed them.
rm -rf /usr/local/libexec/bonecensor-relay-update

systemctl daemon-reload
systemctl enable --now bonecensor-relay-update.timer
systemctl start --no-block bonecensor-relay-update.service
echo "Installed, and checking for an update now."
echo "Follow it with: journalctl -fu bonecensor-relay-update"
