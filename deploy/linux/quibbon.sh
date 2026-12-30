#!/bin/sh
# The Quibbon command for administrators. The program itself is /opt/quibbon/quibbon.
set -eu

settings=/etc/quibbon/quibbon.json
fleet=/etc/quibbon/quibbon.fleet.json
fail() { echo "$1" >&2; exit 1; }
. /opt/quibbon/client-port.sh

usage() {
    cat <<EOF
quibbon check                tries the settings: services, websites, logs, helper, LLM, Telegram
quibbon edit                 opens the settings, checks them and restarts Quibbon
quibbon kits                 lists the kits, checks those in /etc/quibbon/kits, and proposes those that fit
quibbon set-ai               chooses the AI that looks for the cause of problems: Claude, Codex, a local model, another address, or the hub's
quibbon set-claude           the same for Claude only: asks for your token or API key
quibbon set-telegram         asks for the token of a Telegram bot, and finds your chat
quibbon restart              checks the settings and restarts Quibbon
quibbon status               shows whether Quibbon runs
quibbon logs                 follows the log
quibbon token                shows the token for the dashboard
quibbon id                   shows the line for the dashboard of a hub or for the viewer
quibbon join-hub ID [--manage | --owner LINE... [--approver LINE...] [--list NUMBER] [--act] [--link LINK]]
                         trusts the hub with this ID, which may then look; with --manage it may also approve actions;
                         with --owner it may pass on what the person with this passkey signed, and LINE is what the approval page shows;
                         somebody with --approver may only approve and decline fixes; the approval page writes the rest into its command:
                         --list is the oldest list of people that counts, --act really does what an owner approves, and --link adds the server
quibbon leave-hub            trusts no hub any more
quibbon add-device NAME ID   lets the viewer on the PC with this ID open the dashboard
quibbon add-phone NAME [--for ACCOUNT]
                         shows a QR code, with which a phone may open the dashboard; with --for, the role of that account counts
quibbon remove-device NAME   takes that back, from a PC or a phone
quibbon backup FILE          writes the settings and all data into this new file, or with - to the output; Quibbon stops for some seconds
quibbon restore FILE         puts them back, also on another server, which then takes the place of the first one
quibbon update               downloads and installs the newest version, if this is not it
quibbon back-to-guardkeep    goes back to Guardkeep, as it was called before 0.46.0, and keeps settings and data
quibbon uninstall [--purge]  removes Quibbon; --purge also removes its settings and data
EOF
}

# With the environment of the service, and for the check also its account, so that the result is true for the service.
unit=
run() {
    account=$1
    shift
    systemd-run --quiet --pipe --wait --collect ${unit:+--unit="$unit"} --uid="$account" --property=EnvironmentFile=-/etc/quibbon/quibbon.env \
        --setenv=DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/lib/quibbon/bundle /opt/quibbon/quibbon "$settings" "$@"
}

# What a kit names runs with full rights, so only root may write it. The service may read it.
own_kits() {
    install -d -o root -g quibbon -m 0750 /etc/quibbon/kits
    find /etc/quibbon/kits -maxdepth 1 -type f -name '*.json' -exec chown root:quibbon {} + -exec chmod 0640 {} +
}

restart() {
    own_kits
    run root --check || fail "Quibbon was not restarted. Correct $settings first."
    port=$(run root --client-port) || fail "Quibbon was not restarted, because the port for clients could not be read."
    set_client_port "$port"
    systemctl restart quibbon-helper.socket quibbon.service || fail "Quibbon did not start. Look at: quibbon logs"
}

# $1: what asks for a token and writes it down. If the service cannot run with that, or the AI gives no answer, everything is as before.
put_back() {
    stty echo 2>/dev/null || true
    [ -z "$unit" ] || systemctl stop "$unit" 2>/dev/null || true
    # The folder belongs to the service, so root writes nothing there itself.
    if [ -n "$works" ]; then runuser -u quibbon -- rm -f "$codex.before"
    else
        cp -p "$kept/quibbon.json" "$settings"
        cp -p "$kept/quibbon.env" "$env"
        runuser -u quibbon -- mv -f "$codex.before" "$codex" 2>/dev/null || true
    fi
    rm -rf "$kept"
}

set_up() {
    [ -t 0 ] || fail "This asks for a token, so it needs a terminal. With ssh, add -t."
    umask 077
    env=/etc/quibbon/quibbon.env
    kept=$(mktemp -d /etc/quibbon/.before.XXXXXX)
    works=
    codex=/var/lib/quibbon/.codex/auth.json
    [ -f "$env" ] || : >"$env"
    cp -p "$settings" "$env" "$kept/"
    runuser -u quibbon -- cp -p "$codex" "$codex.before" 2>/dev/null || true
    trap put_back EXIT
    trap 'exit 1' HUP INT TERM
    # Not with systemd, because it asks in this terminal.
    /opt/quibbon/quibbon "$settings" "$1" || exit 1
    chown root:root "$env" && chmod 0600 "$env" && chown root:quibbon "$settings" && chmod 0640 "$settings"
    problem=
    if ! run root --check; then problem="The settings do not fit together"
    elif [ "$1" != --set-telegram ]; then
        # Ctrl+C does not reach a service. While this waits, the trap runs at once, and put_back stops the service.
        unit=quibbon-ask-$$
        run quibbon --test-ai &
        wait $! || problem="The AI does not answer"
        unit=
    fi
    [ -z "$problem" ] || fail "$problem, so the settings are as they were before."
    works=1
    restart
    if [ "$1" = --set-telegram ]; then
        echo "Quibbon runs with it. Trying everything, which can take a minute:"
        run quibbon --use-helper --test
    else
        echo "Quibbon runs with it."
    fi
}

# One moment for all files, because some of them belong together.
back_up() {
    file=$1
    if [ "$file" = - ]; then [ ! -t 1 ] || fail "This would write the backup into your terminal. Send it to another program or name a file."
    else [ ! -e "$file" ] || fail "There is already a file $file."; fi
    umask 077
    # Beside the data, where there is room for it, and closed for everybody else.
    kept=$(mktemp -d /var/lib/.quibbon-backup.XXXXXX)
    stopped=
    trap 'rm -rf "$kept"; [ -z "$stopped" ] || systemctl start quibbon.service' EXIT
    trap 'exit 1' HUP INT TERM
    /opt/quibbon/quibbon --version >"$kept/quibbon-version"
    if systemctl is-active --quiet quibbon.service; then stopped=1; systemctl stop quibbon.service; fi
    tar -czf "$kept/all" -C "$kept" quibbon-version -C / --exclude=var/lib/quibbon/bundle etc/quibbon var/lib/quibbon || fail "The backup failed."
    if [ -n "$stopped" ]; then stopped=; systemctl start quibbon.service || fail "The backup failed, because Quibbon did not start again. Look at: quibbon logs"; fi
    if [ "$file" = - ]; then cat "$kept/all"; else mv "$kept/all" "$file"; fi
    echo "The backup is written. Whoever has it can be this Quibbon: the key of a hub, and keys for the AI and for messages, are in there. Encrypt it before it leaves this server." >&2
}

# What was here is kept, and comes back when Quibbon does not run with the restored files.
undo_restore() {
    if [ -n "$moved" ]; then
        systemctl stop quibbon.service quibbon-helper.socket quibbon-helper.service 2>/dev/null || true
        if [ -d "$before/settings" ]; then rm -rf /etc/quibbon; mv "$before/settings" /etc/quibbon; fi
        if [ -d "$before/data" ]; then rm -rf /var/lib/quibbon; mv "$before/data" /var/lib/quibbon; fi
        rmdir "$before"
        (restart) || true
        echo "Nothing was restored. Everything is as it was before." >&2
    fi
    rm -rf "$kept"
}

restore_from() {
    [ -f "$1" ] || fail "There is no file $1."
    before=/var/lib/quibbon-before-restore
    [ ! -e "$before" ] || fail "What an earlier restore replaced is still in $before. Look whether you need it, and move or remove it first."
    umask 077
    moved=
    kept=$(mktemp -d /var/lib/.quibbon-restore.XXXXXX)
    trap undo_restore EXIT
    trap 'exit 1' HUP INT TERM
    tar -xzf "$1" -C "$kept" quibbon-version etc/quibbon var/lib/quibbon 2>/dev/null && [ -f "$kept/etc/quibbon/quibbon.json" ] && [ -f "$kept/var/lib/quibbon/identity.pem" ] || fail "This is no whole backup of Quibbon, so nothing was changed."
    its=$(head -c 40 "$kept/quibbon-version")
    mine=$(/opt/quibbon/quibbon --version)
    [ "$(printf '%s\n%s\n' "$its" "$mine" | sort -V | tail -n 1)" = "$mine" ] || fail "The backup is from Quibbon $its, and this is $mine, which may not understand it. Run first: quibbon update"
    # The service wrote the data, so nothing in there may lead root somewhere else.
    find "$kept/var" "$kept/etc" ! -type f ! -type d -exec rm -f {} +
    # Whoever was signed in signs in again. Somebody could have been removed since the backup.
    find "$kept/var" -type f -name '*sign-ins.json' -exec rm -f {} +
    find "$kept/var" -type f -name 'key-*.xml' -exec rm -f {} +
    chown -R quibbon:quibbon "$kept/var/lib/quibbon"
    chmod -R u=rwX,go= "$kept/var/lib/quibbon"
    chown -R root:quibbon "$kept/etc/quibbon"
    chmod -R u=rwX,g=rX,o= "$kept/etc/quibbon"
    if [ -f "$kept/etc/quibbon/quibbon.env" ]; then chown root:root "$kept/etc/quibbon/quibbon.env"; chmod 0600 "$kept/etc/quibbon/quibbon.env"; fi

    systemctl stop quibbon.service quibbon-helper.socket quibbon-helper.service
    mkdir "$before"
    moved=1
    mv /etc/quibbon "$before/settings"
    mv /var/lib/quibbon "$before/data"
    mv "$kept/etc/quibbon" /etc/quibbon
    mv "$kept/var/lib/quibbon" /var/lib/quibbon
    restart
    # It starts and may end a moment later, for example with data that it cannot read.
    sleep 5
    systemctl is-active --quiet quibbon.service || fail "Quibbon does not run with the restored files. Look at: quibbon logs"
    moved=
    cat <<END
Quibbon runs with the files of the backup. Now:
  1. If the Quibbon of the backup still runs elsewhere, switch it off there. Two with the same key take the servers away from each other.
  2. If this is another machine, let its name lead here, open the same ports, and copy what is outside of /etc/quibbon, such as certificates.
  3. Everybody signs in again. Look through the people: whoever was removed after the backup is back.
  4. Try everything: sudo quibbon check
What was here before is in $before, with its keys. Remove it when you do not need it any more.
END
}

# Only root may say whom this server trusts. The service may read it.
prepare_fleet() {
    [ -f "$fleet" ] || { echo '{}' >"$fleet"; chown root:quibbon "$fleet"; chmod 0640 "$fleet"; }
}

command=${1:-help}
case $command in
    help|-h|--help) usage; exit 0 ;;
    check|edit|kits|set-ai|set-claude|set-telegram|restart|status|logs|token|id|join-hub|leave-hub|add-device|add-phone|remove-device|backup|restore|update|back-to-guardkeep|uninstall) ;;
    *) usage >&2; exit 2 ;;
esac
[ "$(id -u)" = 0 ] || fail "Run this as root: sudo quibbon $command"

case $command in
    check) run quibbon --use-helper --test ;;
    edit)
        if [ -z "${EDITOR:-}" ]; then
            if command -v nano >/dev/null; then EDITOR=nano; else EDITOR=vi; fi
        fi
        $EDITOR "$settings"
        restart
        echo "Quibbon runs with the new settings."
        ;;
    # As root, because it looks into Docker for applications that need a kit.
    kits) own_kits; run root --kits ;;
    set-ai|set-claude|set-telegram) set_up "--$command" ;;
    restart) restart; echo "Quibbon is running." ;;
    status) systemctl --no-pager --lines=0 status quibbon.service quibbon-helper.service ;;
    logs) exec journalctl -u quibbon -u quibbon-helper -n 100 -f ;;
    token) cat /var/lib/quibbon/dashboard-token; echo ;;
    id) run quibbon --id ;;
    join-hub)
        [ $# -ge 2 ] || { usage >&2; exit 2; }
        hub=$2
        shift 2
        # The options are put together again as the program wants them, each still one word.
        left=$#
        link=
        while [ "$left" -gt 0 ]; do
            case $1 in
                --manage|--act) set -- "$@" "$1"; shift; left=$((left - 1)) ;;
                --link) [ "$left" -ge 2 ] || { usage >&2; exit 2; }; link=$2; shift 2; left=$((left - 2)) ;;
                --owner|--approver|--list) [ "$left" -ge 2 ] || { usage >&2; exit 2; }; set -- "$@" "$1=$2"; shift 2; left=$((left - 2)) ;;
                *) usage >&2; exit 2 ;;
            esac
        done
        prepare_fleet
        run root "--join-hub=$hub" "$@"
        restart
        echo
        if [ -n "$link" ]; then run quibbon --id "--link=$link"; else run quibbon --id; fi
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
        run quibbon --id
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
    backup) [ $# = 2 ] || { usage >&2; exit 2; }; back_up "$2" ;;
    restore) [ $# = 2 ] || { usage >&2; exit 2; }; restore_from "$2" ;;
    update) exec sh /opt/quibbon/get.sh ;;
    back-to-guardkeep)
        case "${2:-}" in ''|--anyway) ;; *) usage >&2; exit 2 ;; esac
        . /opt/quibbon/from-guardkeep.sh
        go_back "${2:-}"
        ;;
    uninstall)
        case "${2:-}" in ''|--purge) ;; *) usage >&2; exit 2 ;; esac
        # Without Quibbon nothing would end the blocks, so they are removed while it still runs.
        run root --unblock-all || fail "Quibbon stays installed, because its firewall blocks could not be removed. See: quibbon status"
        systemctl disable --quiet --now quibbon.service quibbon-helper.socket
        systemctl stop quibbon-helper.service
        close_client_port
        rm -f /etc/systemd/system/quibbon.service /etc/systemd/system/quibbon-helper.service /etc/systemd/system/quibbon-helper.socket
        systemctl daemon-reload
        rm -rf /opt/quibbon/quibbon /opt/quibbon/get.sh /opt/quibbon/from-guardkeep.sh /opt/quibbon/client-port.sh /opt/quibbon/licenses /opt/quibbon/guardkeep
        rmdir /opt/quibbon 2>/dev/null || true
        if [ "${2:-}" = --purge ]; then
            rm -rf /etc/quibbon /var/lib/quibbon /var/lib/quibbon-helper
            userdel quibbon
            echo "Quibbon, its settings and its data are gone."
        else
            echo "Quibbon is gone. Its settings are still in /etc/quibbon, and its data in /var/lib/quibbon and /var/lib/quibbon-helper."
        fi
        # The command had other names before.
        for name in guardkeep mysre; do [ ! -L "/usr/local/bin/$name" ] || rm -f "/usr/local/bin/$name"; done
        rm -f /usr/local/bin/quibbon
        ;;
esac
