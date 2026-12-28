#!/bin/sh
# The Guardkeep command for administrators. The program itself is /opt/guardkeep/guardkeep.
set -eu

settings=/etc/guardkeep/guardkeep.json
fleet=/etc/guardkeep/guardkeep.fleet.json
fail() { echo "$1" >&2; exit 1; }

usage() {
    cat <<EOF
guardkeep check                tries the settings: services, websites, logs, helper, LLM, Telegram
guardkeep edit                 opens the settings, checks them and restarts Guardkeep
guardkeep kits                 lists the kits, checks those in /etc/guardkeep/kits, and proposes those that fit
guardkeep restart              checks the settings and restarts Guardkeep
guardkeep status               shows whether Guardkeep runs
guardkeep logs                 follows the log
guardkeep token                shows the token for the dashboard
guardkeep id                   shows the line for the dashboard of a hub or for the viewer
guardkeep join-hub ID [--manage]
                           trusts the hub with this ID, which may then look; with --manage it may also approve actions
guardkeep leave-hub            trusts no hub any more
guardkeep add-device NAME ID   lets the viewer on the PC with this ID open the dashboard
guardkeep add-phone NAME [--for ACCOUNT]
                           shows a QR code, with which a phone may open the dashboard; with --for, the role of that account counts
guardkeep remove-device NAME   takes that back, from a PC or a phone
guardkeep update               downloads and installs the newest version, if this is not it
guardkeep uninstall [--purge]  removes Guardkeep; --purge also removes its settings and data
EOF
}

# With the environment of the service, and for the check also its account, so that the result is true for the service.
run() {
    account=$1
    shift
    systemd-run --quiet --pipe --wait --collect --uid="$account" --property=EnvironmentFile=-/etc/guardkeep/guardkeep.env \
        --setenv=DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/lib/guardkeep/bundle /opt/guardkeep/guardkeep "$settings" "$@"
}

# What a kit names runs with full rights, so only root may write it. The service may read it.
own_kits() {
    install -d -o root -g guardkeep -m 0750 /etc/guardkeep/kits
    find /etc/guardkeep/kits -maxdepth 1 -type f -name '*.json' -exec chown root:guardkeep {} + -exec chmod 0640 {} +
}

restart() {
    own_kits
    run root --check || fail "Guardkeep was not restarted. Correct $settings first."
    systemctl restart guardkeep-helper.socket guardkeep.service || fail "Guardkeep did not start. Look at: guardkeep logs"
}

# Only root may say whom this server trusts. The service may read it.
prepare_fleet() {
    [ -f "$fleet" ] || { echo '{}' >"$fleet"; chown root:guardkeep "$fleet"; chmod 0640 "$fleet"; }
}

command=${1:-help}
case $command in
    help|-h|--help) usage; exit 0 ;;
    check|edit|kits|restart|status|logs|token|id|join-hub|leave-hub|add-device|add-phone|remove-device|update|uninstall) ;;
    *) usage >&2; exit 2 ;;
esac
[ "$(id -u)" = 0 ] || fail "Run this as root: sudo guardkeep $command"

case $command in
    check) run guardkeep --use-helper --test ;;
    edit)
        if [ -z "${EDITOR:-}" ]; then
            if command -v nano >/dev/null; then EDITOR=nano; else EDITOR=vi; fi
        fi
        $EDITOR "$settings"
        restart
        echo "Guardkeep runs with the new settings."
        ;;
    # As root, because it looks into Docker for applications that need a kit.
    kits) own_kits; run root --kits ;;
    restart) restart; echo "Guardkeep is running." ;;
    status) systemctl --no-pager --lines=0 status guardkeep.service guardkeep-helper.service ;;
    logs) exec journalctl -u guardkeep -u guardkeep-helper -n 100 -f ;;
    token) cat /var/lib/guardkeep/dashboard-token; echo ;;
    id) run guardkeep --id ;;
    join-hub)
        [ $# -ge 2 ] || { usage >&2; exit 2; }
        case "${3:-}" in ''|--manage) ;; *) usage >&2; exit 2 ;; esac
        prepare_fleet
        run root "--join-hub=$2" ${3:+"$3"}
        restart
        echo
        run guardkeep --id
        ;;
    leave-hub)
        if [ -f "$fleet" ]; then run root --leave-hub; fi
        restart
        ;;
    add-device)
        [ $# = 3 ] || { usage >&2; exit 2; }
        prepare_fleet
        run root "--add-device=$2=$3"
        restart
        echo
        run guardkeep --id
        ;;
    add-phone)
        case "$#:${3:-}" in
            2:) set -- "--add-phone=$2" ;;
            4:--for) set -- "--add-phone=$2" "--for=$4" ;;
            *) usage >&2; exit 2 ;;
        esac
        prepare_fleet
        run root "$@"
        restart
        ;;
    remove-device)
        [ $# = 2 ] || { usage >&2; exit 2; }
        # The restart also ends its open connections.
        run root "--remove-device=$2"
        restart
        ;;
    update) exec sh /opt/guardkeep/get.sh ;;
    uninstall)
        case "${2:-}" in ''|--purge) ;; *) usage >&2; exit 2 ;; esac
        # Without Guardkeep nothing would end the blocks, so they are removed while it still runs.
        run root --unblock-all || fail "Guardkeep stays installed, because its firewall blocks could not be removed. See: guardkeep status"
        systemctl disable --quiet --now guardkeep.service guardkeep-helper.socket
        systemctl stop guardkeep-helper.service
        rm -f /etc/systemd/system/guardkeep.service /etc/systemd/system/guardkeep-helper.service /etc/systemd/system/guardkeep-helper.socket
        systemctl daemon-reload
        rm -rf /opt/guardkeep/guardkeep /opt/guardkeep/get.sh /opt/guardkeep/licenses
        rmdir /opt/guardkeep 2>/dev/null || true
        if [ "${2:-}" = --purge ]; then
            rm -rf /etc/guardkeep /var/lib/guardkeep /var/lib/guardkeep-helper
            userdel guardkeep
            echo "Guardkeep, its settings and its data are gone."
        else
            echo "Guardkeep is gone. Its settings are still in /etc/guardkeep, and its data in /var/lib/guardkeep and /var/lib/guardkeep-helper."
        fi
        # The command had another name before version 0.17.0.
        [ ! -L /usr/local/bin/mysre ] || rm -f /usr/local/bin/mysre
        rm -f /usr/local/bin/guardkeep
        ;;
esac
