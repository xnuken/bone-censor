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
dir=/usr/local/libexec/bonecensor-relay-update
install -d -m 0755 "$dir"
install -m 0755 "$here/update.sh" "$here/install-built.sh" "$dir/"
install -m 0644 "$here/bonecensor-relay-update.service" "$here/bonecensor-relay-update.timer" /etc/systemd/system/
if command -v restorecon >/dev/null; then
    restorecon -R "$dir" /etc/systemd/system/bonecensor-relay-update.service /etc/systemd/system/bonecensor-relay-update.timer
fi

systemctl daemon-reload
systemctl enable --now bonecensor-relay-update.timer
systemctl start --no-block bonecensor-relay-update.service
echo "Installed, and checking for an update now."
echo "Follow it with: journalctl -fu bonecensor-relay-update"
