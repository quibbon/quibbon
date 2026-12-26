#!/bin/sh
# Installs Guardkeep as systemd services, or updates it and keeps the settings. Run it as root from the unpacked package.
#   sh install.sh          asks which LLM to use
#   sh install.sh --yes    asks nothing and sets no LLM
# Exit code 3 means that Guardkeep is installed and runs, and that its check at the end found something.
set -eu

source=$(cd "$(dirname "$0")" && pwd)
settings=/etc/guardkeep/guardkeep.json
fail() { echo "$1" >&2; exit 1; }

case "${1:-}" in ''|--yes) ;; *) fail "There is no option $1. Options: --yes." ;; esac
[ "$(id -u)" = 0 ] || fail "Run this as root: sudo sh $0"
[ -d /run/systemd/system ] || fail "Guardkeep needs systemd."
[ -f "$source/guardkeep" ] || fail "There is no Guardkeep in $source. Run this from the unpacked package."
chmod 0755 "$source/guardkeep"
version=$("$source/guardkeep" --version) || fail "This package does not fit this server, which is a $(uname -m) with $(ldd --version 2>&1 | head -n 1)."

former=
if [ -f /etc/mysre/mysre.json ]; then
    former=mysre
    . "$source/from-mysre.sh"
    take_over
fi

# The service gets an account of its own, without a password or a shell. The helper runs as root.
getent passwd guardkeep >/dev/null || useradd --system --user-group --home-dir /var/lib/guardkeep --shell /usr/sbin/nologin guardkeep

# The settings define what the helper does as root, so only root may write here. The service may read them.
install -d -o root -g guardkeep -m 0750 /etc/guardkeep /etc/guardkeep/kits
[ -f /etc/guardkeep/guardkeep.env ] || install -o root -g root -m 0600 /dev/null /etc/guardkeep/guardkeep.env

if [ -f "$settings" ]; then
    # The new version has to understand the settings before the old one is touched.
    systemd-run --quiet --pipe --wait --collect --property=EnvironmentFile=/etc/guardkeep/guardkeep.env "$source/guardkeep" "$settings" --check ||
        fail "Nothing was changed. Correct $settings, then run this again."
else
    "$source/guardkeep" "$settings" --setup "$@"
fi
chown root:guardkeep "$settings"
chmod 0640 "$settings"

install -d -o root -g root -m 0755 /opt/guardkeep
install -o root -g root -m 0755 "$source/guardkeep" /opt/guardkeep/guardkeep
install -o root -g root -m 0755 "$source/guardkeep.sh" /usr/local/bin/guardkeep
install -d -o root -g root -m 0755 /opt/guardkeep/licenses
install -o root -g root -m 0644 "$source/LICENSE" "$source"/licenses/* /opt/guardkeep/licenses/
for unit in guardkeep.service guardkeep-helper.service guardkeep-helper.socket; do
    install -o root -g root -m 0644 "$source/$unit" "/etc/systemd/system/$unit"
done
systemctl daemon-reload
systemctl enable --quiet guardkeep.service guardkeep-helper.socket
systemctl restart guardkeep-helper.socket guardkeep.service || fail "Guardkeep did not start. Look at: journalctl -u guardkeep -u guardkeep-helper"
[ -z "$former" ] || finish

echo
echo "Guardkeep $version is running. This is what works:"
found=0
guardkeep check || found=3
cat <<EOF

Next:
  1. Open the dashboard from your computer: start the viewer there and follow what it shows. See install.md.
     Or, with the name you use for this server with ssh in place of YOUR-SERVER:
       ssh -L 5088:127.0.0.1:5088 YOUR-SERVER
     Keep it running and open http://127.0.0.1:5088
     If that shows another server, port 5088 of your computer is taken. Use 5090:127.0.0.1:5088 and http://127.0.0.1:5090
     The token: sudo guardkeep token
  2. Look through the settings: sudo guardkeep edit
  3. When what Guardkeep proposes looks right, set "dryRun" to false there.
EOF
exit $found
