#!/bin/sh
# Sets up a systemd timer that runs update.sh every 15 minutes, as the user
# who owns this clone (they need to be able to run docker). Run with sudo
# from the relay's server: sudo relay/deploy/install.sh
set -eu

if [ "$(id -u)" -ne 0 ]; then
    echo "run this with sudo" >&2
    exit 1
fi

script=$(cd "$(dirname "$0")" && pwd)/update.sh
owner=$(stat -c %U "$script")

cat > /etc/systemd/system/bonecensor-relay-update.service <<UNIT
[Unit]
Description=Update the BoneCensor relay to the latest release
After=network-online.target docker.service
Wants=network-online.target

[Service]
Type=oneshot
User=$owner
ExecStart=$script
UNIT

cat > /etc/systemd/system/bonecensor-relay-update.timer <<UNIT
[Unit]
Description=Check for BoneCensor relay updates every 15 minutes

[Timer]
OnBootSec=5min
OnUnitActiveSec=15min
RandomizedDelaySec=60

[Install]
WantedBy=timers.target
UNIT

systemctl daemon-reload
systemctl enable --now bonecensor-relay-update.timer
echo "Installed. Runs as $owner; see its runs with: journalctl -u bonecensor-relay-update"
