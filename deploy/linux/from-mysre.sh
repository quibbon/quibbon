# Before version 0.17.0, Guardkeep was called mySRE. install.sh reads this file when it finds a mySRE on the server, and takes it over:
# its settings, keys, history and account. mySRE stays complete until Guardkeep runs. If anything fails before that, it is put back.

old_units='mysre.service mysre-helper.socket mysre-helper.service'
marker=/etc/guardkeep/.from-mysre

# Changes only what the installation itself has named, because the settings may use the word for something else.
new_names() {
    sed -i \
        -e 's|/etc/mysre/mysre\.|/etc/guardkeep/guardkeep.|g' \
        -e 's|/opt/mysre/mysre|/opt/guardkeep/guardkeep|g' \
        -e 's|/var/lib/mysre-helper|/var/lib/guardkeep-helper|g' \
        -e 's#/\(etc\|opt\|run\|var/lib\)/mysre\([^A-Za-z0-9_.-]\|$\)#/\1/guardkeep\2#g' \
        -e 's#\(-g \|root:\)mysre\([^A-Za-z0-9_.-]\|$\)#\1guardkeep\2#g' \
        -e 's|\("runAs"[[:space:]]*:[[:space:]]*\)"mysre"|\1"guardkeep"|g' \
        -e 's|sudo mysre |sudo guardkeep |g' \
        -e 's|mysre --setup|guardkeep --setup|g' \
        -e 's|\bMYSRE_\([A-Z]\)|GUARDKEEP_\1|g' \
        -e '/^[[:space:]]*\/\//s|\bmysre\b|Guardkeep|g' \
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

take_over() {
    [ ! -e /etc/guardkeep ] || [ -e "$marker" ] || fail "Both /etc/mysre and /etc/guardkeep are here. Keep the one with your settings, move the other away, then run this again."
    if [ ! -e "$marker" ]; then
        for name in guardkeep guardkeep-helper; do [ ! -e "/var/lib/$name" ] || fail "/var/lib/$name is here already. Move it away, then run this again."; done
        ! getent passwd guardkeep >/dev/null && ! getent group guardkeep >/dev/null || fail "This server already has an account or a group named guardkeep. Nothing was changed."
    fi
    echo "mySRE is called Guardkeep now. This takes over its settings, keys and history."

    # A copy, which the new version has to understand before mySRE is touched.
    rm -rf /etc/guardkeep
    install -d -o root -g root -m 0700 /etc/guardkeep
    : >"$marker"
    cp -a /etc/mysre/. /etc/guardkeep/
    for file in mysre.json mysre.fleet.json mysre.env; do
        [ ! -f "/etc/guardkeep/$file" ] || mv "/etc/guardkeep/$file" "/etc/guardkeep/guardkeep.${file#mysre.}"
    done
    [ -f /etc/guardkeep/guardkeep.env ] || install -o root -g root -m 0600 /dev/null /etc/guardkeep/guardkeep.env
    find /etc/guardkeep -type f \( -name '*.json' -o -name guardkeep.env \) | while IFS= read -r file; do new_names "$file"; done
    if ! systemd-run --quiet --pipe --wait --collect --property=EnvironmentFile=/etc/guardkeep/guardkeep.env "$source/guardkeep" "$settings" --check; then
        rm -rf /etc/guardkeep
        fail "Nothing was changed. Correct /etc/mysre/mysre.json, then run this again."
    fi

    was_running=$(systemctl is-active mysre.service || true)
    trap put_back EXIT
    trap 'exit 1' HUP INT TERM
    for unit in $old_units; do
        [ ! -f "/etc/systemd/system/$unit" ] || systemctl stop "$unit"
        # What an administrator added to the services.
        if [ -d "/etc/systemd/system/$unit.d" ]; then
            new="/etc/systemd/system/guardkeep${unit#mysre}.d"
            rm -rf "$new"
            cp -a "/etc/systemd/system/$unit.d" "$new"
            find "$new" -type f | while IFS= read -r file; do new_names "$file"; done
        fi
    done
    # The files belong to the number of the account, which stays.
    rename_account mysre guardkeep || fail "The account mysre could not be renamed. Is somebody signed in with it?"
    move_data mysre guardkeep || fail "The data in /var/lib/mysre could not be moved."
}

# Also after an interruption. It looks at what is there, not at how far it came.
put_back() {
    trap '' HUP INT TERM PIPE
    trap - EXIT
    set +e
    echo "Guardkeep could not take over. Putting mySRE back." >&2
    systemctl disable --quiet --now guardkeep.service guardkeep-helper.socket guardkeep-helper.service 2>/dev/null
    rm -rf /etc/systemd/system/guardkeep.service* /etc/systemd/system/guardkeep-helper.service* /etc/systemd/system/guardkeep-helper.socket* /opt/guardkeep
    rm -f /usr/local/bin/guardkeep
    rename_account guardkeep mysre
    move_data guardkeep mysre
    rm -rf /etc/guardkeep
    systemctl daemon-reload
    [ "$was_running" != active ] || systemctl start mysre-helper.socket mysre.service
    if [ "$was_running" = "$(systemctl is-active mysre.service)" ]; then echo "mySRE is as it was before." >&2; else echo "mySRE does not run. Look at: journalctl -u mysre" >&2; fi
    exit 1
}

# Guardkeep runs, so nothing of mySRE is needed any more.
finish() {
    trap - EXIT HUP INT TERM
    # certbot copies a renewed certificate to where the settings say, for the group of the service.
    for file in /etc/letsencrypt/renewal/*.conf; do
        if [ -f "$file" ] && grep -q '/etc/mysre/' "$file"; then
            new_names "$file"
            echo "$file: certbot copies the renewed certificate to /etc/guardkeep now."
        fi
    done
    for unit in $old_units; do
        [ ! -f "/etc/systemd/system/$unit" ] || systemctl disable --quiet "$unit" 2>/dev/null || true
        rm -rf "/etc/systemd/system/$unit" "/etc/systemd/system/$unit.d"
    done
    systemctl daemon-reload
    systemctl reset-failed $old_units 2>/dev/null || true
    rm -rf /etc/mysre /opt/mysre "$marker"
    # So that commands from notes and old messages still work.
    ln -sfn guardkeep /usr/local/bin/mysre
    others=$(grep -rlsE '/(etc|opt|var/lib)/mysre|mysre\.service' /etc/letsencrypt/renewal-hooks /etc/cron* /var/spool/cron /etc/sudoers.d /etc/systemd/system /root/.acme.sh 2>/dev/null || true)
    [ -z "$others" ] || printf 'These files still name mySRE. Change them to guardkeep:\n%s\n' "$others"
}
