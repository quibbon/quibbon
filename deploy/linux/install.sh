#!/bin/sh
# Installs Quibbon as systemd services, or updates it and keeps the settings. Run it as root from the unpacked package.
#   sh install.sh          asks which LLM to use
#   sh install.sh --yes    asks nothing and sets no LLM
#   sh install.sh --hub ID [--manage]    also trusts the hub with this ID, which may then look; with --manage it may also approve actions
#   sh install.sh --hub ID --owner LINE [--list NUMBER] [--act] [--link LINK]    as the approval page writes it, for a server that belongs to this owner; see quibbon help
# Exit code 3 means that Quibbon is installed and runs, and that its check at the end found something.
set -eu

source=$(cd "$(dirname "$0")" && pwd)
settings=/etc/quibbon/quibbon.json
fail() { echo "$1" >&2; exit 1; }

yes= hub= manage= owner= list= act= link=
while [ $# -gt 0 ]; do
    case "$1" in
        --yes) yes=--yes ;;
        --hub) [ -n "${2:-}" ] || fail "Give the ID that the hub's dashboard shows after --hub."; hub=$2; shift ;;
        --manage) manage=--manage ;;
        --owner|--list|--link)
            [ -n "${2:-}" ] || fail "There is nothing after $1."
            case $1 in --owner) owner=$2 ;; --list) list=$2 ;; --link) link=$2 ;; esac
            shift ;;
        --act) act=--act ;;
        *) fail "There is no option $1. Options: --yes, --hub ID, --manage, --owner LINE, --list NUMBER, --act, --link LINK." ;;
    esac
    shift
done
[ -z "$manage$owner" ] || [ -n "$hub" ] || fail "--manage and --owner only work together with --hub ID."
[ -z "$list$act$link" ] || [ -n "$owner" ] || fail "--list, --act and --link only work together with --owner LINE."
[ "$(id -u)" = 0 ] || fail "Run this as root: sudo sh $0"
[ -d /run/systemd/system ] || fail "Quibbon needs systemd."
[ -f "$source/quibbon" ] || fail "There is no Quibbon in $source. Run this from the unpacked package."
chmod 0755 "$source/quibbon"
version=$("$source/quibbon" --version) || fail "This package does not fit this server, which is a $(uname -m) with $(ldd --version 2>&1 | head -n 1)."

[ ! -f /etc/mysre/mysre.json ] || fail "This server has a mySRE, from before version 0.17.0. Install Guardkeep 0.45.0 first, then this."
former=
if [ -f /etc/guardkeep/guardkeep.json ]; then
    former=guardkeep
    . "$source/from-guardkeep.sh"
    take_over
fi

# The service gets an account of its own, without a password or a shell. The helper runs as root.
getent passwd quibbon >/dev/null || useradd --system --user-group --home-dir /var/lib/quibbon --shell /usr/sbin/nologin quibbon

# The settings define what the helper does as root, so only root may write here. The service may read them.
install -d -o root -g quibbon -m 0750 /etc/quibbon /etc/quibbon/kits
[ -f /etc/quibbon/quibbon.env ] || install -o root -g root -m 0600 /dev/null /etc/quibbon/quibbon.env

first=
if [ -f "$settings" ]; then
    # The new version has to understand the settings before the old one is touched.
    systemd-run --quiet --pipe --wait --collect --property=EnvironmentFile=/etc/quibbon/quibbon.env "$source/quibbon" "$settings" --check ||
        fail "Nothing was changed. Correct $settings, then run this again."
else
    first=1
    "$source/quibbon" "$settings" --setup --yes
fi
chown root:quibbon "$settings"
chmod 0640 "$settings"

install -d -o root -g root -m 0755 /opt/quibbon
install -o root -g root -m 0755 "$source/quibbon" /opt/quibbon/quibbon
install -o root -g root -m 0755 "$source/quibbon.sh" /usr/local/bin/quibbon
# For "quibbon update".
install -o root -g root -m 0755 "$source/get.sh" /opt/quibbon/get.sh
# For "quibbon restart", as here.
install -o root -g root -m 0644 "$source/client-port.sh" /opt/quibbon/client-port.sh
# For "quibbon back-to-guardkeep".
install -o root -g root -m 0644 "$source/from-guardkeep.sh" /opt/quibbon/from-guardkeep.sh
install -d -o root -g root -m 0755 /opt/quibbon/licenses
install -o root -g root -m 0644 "$source/LICENSE" "$source"/licenses/* /opt/quibbon/licenses/
for unit in quibbon.service quibbon-helper.service quibbon-helper.socket; do
    install -o root -g root -m 0644 "$source/$unit" "/etc/systemd/system/$unit"
done
systemctl daemon-reload
port=$(systemd-run --quiet --pipe --wait --collect --property=EnvironmentFile=/etc/quibbon/quibbon.env /opt/quibbon/quibbon "$settings" --client-port) || fail "The port for clients could not be read from $settings."
. "$source/client-port.sh"
set_client_port "$port"
systemctl enable --quiet quibbon.service quibbon-helper.socket
systemctl restart quibbon-helper.socket quibbon.service || fail "Quibbon did not start. Look at: journalctl -u quibbon -u quibbon-helper"
[ -z "$former" ] || finish

# A server that joins a hub uses the AI of the hub.
if [ -n "$first" ] && [ -z "$yes$hub" ] && [ -t 0 ]; then
    echo
    quibbon set-ai || echo "Quibbon runs without an AI for now."
fi

echo
echo "Quibbon $version is running. This is what works:"
found=0
quibbon check || found=3

joined=
if [ -n "$hub" ]; then
    echo
    if quibbon join-hub "$hub" $manage ${owner:+--owner "$owner"} ${list:+--list "$list"} $act ${link:+--link "$link"}; then joined=1; else found=3; echo "Quibbon is installed, but this server has not joined the hub. Try again: sudo quibbon join-hub ID, or with the command that you ran." >&2; fi
fi
# An update needs no explanations.
[ -n "$first" ] || exit $found
# Whoever ran the command of the approval page goes on there, and needs no dashboard on this server.
if [ -n "$link" ] && [ -n "$joined" ]; then
    echo
    echo "Go on in the browser. Quibbon has a dashboard on this server too, and its settings are here: sudo quibbon edit"
    exit $found
fi
cat <<EOF

Next:
  1. Open the dashboard from your computer: start the viewer there and follow what it shows. See install.md.
     Or, with the name you use for this server with ssh in place of YOUR-SERVER:
       ssh -L 5088:127.0.0.1:5088 YOUR-SERVER
     Keep it running and open http://127.0.0.1:5088
     If that shows another server, port 5088 of your computer is taken. Use 5090:127.0.0.1:5088 and http://127.0.0.1:5090
     The token: sudo quibbon token
  2. Look through the settings: sudo quibbon edit
  3. Choose another AI, or one if you have not yet: sudo quibbon set-ai
     Get the alerts in Telegram: sudo quibbon set-telegram
     On a server that joins a hub you need neither: it uses the AI of the hub, and the hub reports its problems.
  4. When what Quibbon proposes looks right, set "dryRun" to false there.
EOF
[ -n "$joined" ] || cat <<EOF

To add this server to your hub, the Quibbon whose dashboard shows all your servers:
  1. On the hub's dashboard, choose "Add a server". It shows the ID of the hub.
  2. Run this here, with that ID. The hub may then look at this server:
       sudo quibbon join-hub ID
     Or, if you also want to approve actions and choose what is watched from the hub:
       sudo quibbon join-hub ID --manage
  3. Let the hub in on TCP port 5089, here and in the firewall of your provider. With ufw:
       sudo ufw allow from ADDRESS-OF-THE-HUB to any port 5089 proto tcp
  4. The command from step 2 shows a line. Paste it into the hub's dashboard, and give the server a name.
Is this server behind a router? Set "acceptCalls": true for "hub" in the settings of the hub, and open port 5089 there instead. "Add a server"
then also shows a command with the address of the hub, for servers that call it.
EOF
exit $found
