# Before version 0.46.0, Quibbon was called Guardkeep. install.sh reads this file when it finds a Guardkeep on the server, and takes it over: its
# settings, keys, history and account. "quibbon back-to-guardkeep" reads it too, for the same way in the other direction.
# What runs now stays complete until the other one runs. If anything fails before that, it is put back.

# What the way back needs: the program, the settings and the services of Guardkeep. Only root can look into it, because of the tokens in the settings.
former_copy=/opt/quibbon/guardkeep

# $1 to $4: from which name to which name, both as in files and as people read them.
set_names() {
    from=$1 to=$2 From=$3 To=$4
    FROM=$(echo "$from" | tr a-z A-Z) TO=$(echo "$to" | tr a-z A-Z)
    marker=/etc/$to/.from-$from
}

units_of() { echo "$1.service $1-helper.socket $1-helper.service"; }

# Changes only what the installation itself has named, because the settings may use the word for something else, such as an address.
new_names() {
    sed -i \
        -e "s|/etc/$from/$from\\.|/etc/$to/$to.|g" \
        -e "s|/opt/$from/$from|/opt/$to/$to|g" \
        -e "s|/var/lib/$from-helper|/var/lib/$to-helper|g" \
        -e "s#/\\(etc\\|opt\\|run\\|var/lib\\)/$from\\([^A-Za-z0-9_.-]\\|\$\\)#/\\1/$to\\2#g" \
        -e "s#\\(-g \\|root:\\)$from\\([^A-Za-z0-9_.-]\\|\$\\)#\\1$to\\2#g" \
        -e "s|\\(\"runAs\"[[:space:]]*:[[:space:]]*\\)\"$from\"|\\1\"$to\"|g" \
        -e "s#\\([\"' =]\\)/$from/dump#\\1/$to/dump#g" \
        -e "s|sudo $from |sudo $to |g" \
        -e "s#\\(systemctl [^;\&|]* \\|service \\)$from\\(-helper\\)\\{0,1\\}\\([^A-Za-z0-9_-]\\|\$\\)#\\1$to\\2\\3#g" \
        -e "s|$from --setup|$to --setup|g" \
        -e "s|\\b${FROM}_\\([A-Z]\\)|${TO}_\\1|g" \
        -e "/^[[:space:]]*\\/\\//s#\\b\\($from\\|$From\\)\\b#$To#g" \
        "$@"
}

# $1 and $2: the old and the new name.
rename_account() {
    if getent passwd "$1" >/dev/null; then usermod --login "$2" --home "/var/lib/$2" "$1" || return 1; fi
    if getent group "$1" >/dev/null; then groupmod --new-name "$2" "$1" || return 1; fi
}

# $1 and $2: the old and the new name.
move_data() {
    for part in '' -helper; do
        [ ! -d "/var/lib/$1$part" ] || [ -e "/var/lib/$2$part" ] || mv -T "/var/lib/$1$part" "/var/lib/$2$part" || return 1
    done
}

# $1: the program that has to understand the settings.
understands() {
    systemd-run --quiet --pipe --wait --collect --property=EnvironmentFile="/etc/$to/$to.env" "$1" "/etc/$to/$to.json" --check
}

# A copy of the settings with the new names. $1: the folder with the settings.
copy_settings() {
    rm -rf "/etc/$to"
    install -d -o root -g root -m 0700 "/etc/$to"
    : >"$marker"
    cp -a "$1/." "/etc/$to/"
    for file in "$from.json" "$from.fleet.json" "$from.env"; do
        [ ! -f "/etc/$to/$file" ] || mv "/etc/$to/$file" "/etc/$to/$to.${file#"$from".}"
    done
    [ -f "/etc/$to/$to.env" ] || install -o root -g root -m 0600 /dev/null "/etc/$to/$to.env"
    find "/etc/$to" -type f \( -name '*.json' -o -name "$to.env" \) | while IFS= read -r file; do new_names "$file"; done
}

# Stops the one and gives its account and data to the other, whose services do not run yet.
switch() {
    was_running=$(systemctl is-active "$from.service" || true)
    trap put_back EXIT
    trap 'exit 1' HUP INT TERM
    for unit in $(units_of "$from"); do
        [ ! -f "/etc/systemd/system/$unit" ] || systemctl stop "$unit"
        # What an administrator added to the services.
        if [ -d "/etc/systemd/system/$unit.d" ]; then
            new="/etc/systemd/system/$to${unit#"$from"}.d"
            rm -rf "$new"
            cp -a "/etc/systemd/system/$unit.d" "$new"
            # Only Quibbon has an address for clients.
            rm -f "$new/client-port.conf"
            find "$new" -type f | while IFS= read -r file; do new_names "$file"; done
        fi
    done
    # The files belong to the number of the account, which stays.
    rename_account "$from" "$to" || fail "The account $from could not be renamed. Is somebody signed in with it?"
    move_data "$from" "$to" || fail "The data in /var/lib/$from could not be moved."
}

# Also after an interruption. It looks at what is there, not at how far it came.
put_back() {
    trap '' HUP INT TERM PIPE
    trap - EXIT
    set +e
    echo "$To could not take over. Putting $From back." >&2
    systemctl disable --quiet --now "$to.service" "$to-helper.socket" "$to-helper.service" 2>/dev/null
    for unit in $(units_of "$to"); do rm -rf "/etc/systemd/system/$unit" "/etc/systemd/system/$unit.d"; done
    rm -rf "/opt/$to"
    # On the way back, the command of Guardkeep still leads to that of Quibbon.
    [ "$to" = guardkeep ] && ln -sfn quibbon /usr/local/bin/guardkeep || rm -f "/usr/local/bin/$to"
    rename_account "$to" "$from"
    move_data "$to" "$from"
    rm -rf "/etc/$to"
    systemctl daemon-reload
    [ "$was_running" != active ] || systemctl start "$from-helper.socket" "$from.service"
    if [ "$was_running" = "$(systemctl is-active "$from.service")" ]; then echo "$From is as it was before." >&2; else echo "$From does not run. Look at: journalctl -u $from" >&2; fi
    exit 1
}

# The other one runs. What does not belong to the installation, but names it.
finish_names() {
    trap - EXIT HUP INT TERM
    # certbot copies a renewed certificate to where the settings say, for the group of the service, and restarts it.
    for file in /etc/letsencrypt/renewal/*.conf; do
        [ -f "$file" ] && grep -q "$from" "$file" || continue
        before=$(cksum <"$file")
        new_names "$file"
        [ "$before" = "$(cksum <"$file")" ] || echo "$file: certbot gives the renewed certificate to $To now."
    done
    for unit in $(units_of "$from"); do [ ! -f "/etc/systemd/system/$unit" ] || systemctl disable --quiet "$unit" 2>/dev/null || true; done
}

remove_units() {
    for unit in $(units_of "$from"); do rm -rf "/etc/systemd/system/$unit" "/etc/systemd/system/$unit.d"; done
    rm -f "/etc/systemd/system/$from-clients.socket"
    systemctl daemon-reload
    systemctl reset-failed $(units_of "$from") 2>/dev/null || true
}

tell_others() {
    others=$(grep -rlsE "/(etc|opt|var/lib)/$from([^a-z]|\$)|$from\\.service|(systemctl [^;&|]*|service) $from([^a-z]|\$)" /etc/letsencrypt/renewal /etc/letsencrypt/renewal-hooks /etc/cron* /var/spool/cron /etc/sudoers.d /etc/systemd/system /root/.acme.sh /root/*.sh /root/*.py 2>/dev/null || true)
    [ -z "$others" ] || printf 'These files still name %s. Change them to %s:\n%s\n' "$From" "$to" "$others"
}

# ---- From Guardkeep to Quibbon, called by install.sh ----

take_over() {
    set_names guardkeep quibbon Guardkeep Quibbon
    [ ! -e /etc/quibbon ] || [ -e "$marker" ] || fail "Both /etc/guardkeep and /etc/quibbon are here. Keep the one with your settings, move the other away, then run this again."
    if [ ! -e "$marker" ]; then
        for name in quibbon quibbon-helper; do [ ! -e "/var/lib/$name" ] || fail "/var/lib/$name is here already. Move it away, then run this again."; done
        [ ! -e /opt/quibbon ] || fail "/opt/quibbon is here already. Move it away, then run this again."
        ! getent passwd quibbon >/dev/null && ! getent group quibbon >/dev/null || fail "This server already has an account or a group named quibbon. Nothing was changed."
    fi
    echo "Guardkeep is called Quibbon now. This takes over its settings, keys and history."

    # The new version has to understand the copy before Guardkeep is touched.
    copy_settings /etc/guardkeep
    if ! understands "$source/quibbon"; then
        rm -rf /etc/quibbon
        fail "Nothing was changed. Correct /etc/guardkeep/guardkeep.json, then run this again."
    fi
    switch
}

# Quibbon runs.
finish() {
    finish_names
    rm -rf "$former_copy"
    install -d -o root -g root -m 0700 "$former_copy" "$former_copy/units"
    date +%s >"$former_copy/since"
    cp -a /usr/local/bin/guardkeep "$former_copy/command" || true
    for unit in $(units_of guardkeep); do
        for file in "/etc/systemd/system/$unit" "/etc/systemd/system/$unit.d"; do [ ! -e "$file" ] || cp -a "$file" "$former_copy/units/"; done
    done
    remove_units
    mv -T /opt/guardkeep "$former_copy/program"
    mv -T /etc/guardkeep "$former_copy/settings"
    rm -f "$marker"
    # So that commands from notes and old messages still work.
    ln -sfn quibbon /usr/local/bin/guardkeep
    [ ! -L /usr/local/bin/mysre ] || ln -sfn quibbon /usr/local/bin/mysre
    tell_others
    echo "Guardkeep is kept in $former_copy. To go back to it: sudo quibbon back-to-guardkeep"
}

# ---- From Quibbon to Guardkeep, called by the command ----

# $1: --anyway goes back although something cannot be undone afterwards.
go_back() {
    set_names quibbon guardkeep Quibbon Guardkeep
    [ -x "$former_copy/program/guardkeep" ] || fail "There is no Guardkeep to go back to in $former_copy."
    [ ! -e /etc/guardkeep ] || [ -e "$marker" ] || fail "/etc/guardkeep is here already. Move it away, then run this again."
    for name in guardkeep guardkeep-helper; do [ ! -e "/var/lib/$name" ] || [ -e "$marker" ] || fail "/var/lib/$name is here already. Move it away, then run this again."; done

    # Guardkeep does not know the marks of Quibbon in containers and key files.
    if ! lost=$(run root "--marked-since=$(cat "$former_copy/since")"); then
        [ "${1:-}" = --anyway ] || fail "What Quibbon changed on this server could not be read, so nothing was changed. To go back all the same: sudo quibbon back-to-guardkeep --anyway"
        lost=
    fi
    if [ -n "$lost" ] && [ "${1:-}" != --anyway ]; then
        printf 'Guardkeep cannot undo these changes, because Quibbon made them:\n%s\nUndo them on the dashboard first if you may want that, or go back all the same:\n  sudo quibbon back-to-guardkeep --anyway\n' "$lost" >&2
        exit 1
    fi

    # The settings of now, so that nothing that was changed since is lost.
    copy_settings /etc/quibbon
    if ! understands "$former_copy/program/guardkeep"; then
        echo "Guardkeep does not understand the settings of now, so it gets those from before. The ones of now are kept in /root/quibbon-settings."
        rm -rf /root/quibbon-settings
        install -d -o root -g root -m 0700 /root/quibbon-settings
        cp -a /etc/quibbon/. /root/quibbon-settings/
        rm -rf /etc/guardkeep
        cp -a "$former_copy/settings" /etc/guardkeep
        : >"$marker"
    fi
    switch
    chown root:guardkeep /etc/guardkeep && chmod 0750 /etc/guardkeep || fail "The access to /etc/guardkeep could not be set."
    cp -a "$former_copy/program" /opt/guardkeep || fail "The program could not be copied."
    for file in "$former_copy"/units/*; do [ -d "$file" ] || cp -a "$file" /etc/systemd/system/; done
    rm -f /usr/local/bin/guardkeep
    cp -a "$former_copy/command" /usr/local/bin/guardkeep
    systemctl daemon-reload
    systemctl enable --quiet guardkeep.service guardkeep-helper.socket
    systemctl start guardkeep-helper.socket guardkeep.service || fail "Guardkeep did not start. Look at: journalctl -u guardkeep -u guardkeep-helper"

    finish_names
    remove_units
    [ ! -L /usr/local/bin/mysre ] || ln -sfn guardkeep /usr/local/bin/mysre
    rm -f "$marker" /usr/local/bin/quibbon
    rm -rf /etc/quibbon /opt/quibbon
    tell_others
    echo "Guardkeep $(/opt/guardkeep/guardkeep --version) runs again, with everything that was recorded since. Sign in once more."
    exit 0
}
