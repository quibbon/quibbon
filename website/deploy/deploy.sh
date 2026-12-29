#!/bin/bash
# Copies the website to a server with nginx:
#   website/deploy/deploy.sh root@SERVER              the pages. They count at once
#   website/deploy/deploy.sh root@SERVER --nginx      only the files for nginx. They are tested before they count. It stops when somebody
#                                                     changed them on the server
#   website/deploy/deploy.sh root@SERVER --prepare    the pages, also with gaps, as long as the site is not enabled there
#   website/deploy/deploy.sh root@SERVER --back       the pages of the version before. Nothing else
# The server keeps the last five versions in /var/www/quibbon.com/versions.
set -euo pipefail
host=${1:?Give the server, for example root@server.example.com} what=${2:-}
case $what in ''|--nginx|--prepare|--back) ;; *) echo "Unknown: $what" >&2; exit 2 ;; esac
[[ $host != -* ]] || { echo "The server comes first." >&2; exit 2; }
cd "$(dirname "$0")/.."

if [ "$what" = --back ]; then
    ssh "$host" 'set -eu; cd /var/www/quibbon.com
        now=$(basename "$(readlink current)"); before=$(ls versions | sort | awk -v now="$now" "\$0 < now" | tail -n 1)
        [ -n "$before" ] || { echo "There is no version before $now." >&2; exit 1; }
        if [ -e /etc/nginx/sites-enabled/quibbon.com ] && grep -qE "<mark[ >]" versions/"$before"/*.html; then echo "Version $before has gaps." >&2; exit 1; fi
        ln -sfn "versions/$before" next && mv -T next current && echo "The website is back at $before."'
    exit
fi

if [ "$what" = --nginx ]; then
    tar -c --owner=0 --group=0 --mode='u=rw,go=r' -C deploy/nginx quibbon-http quibbon.com logrotate | ssh "$host" 'set -eu; umask 022
        new=$(mktemp -d) old=$(mktemp -d); trap "rm -r $new $old" EXIT
        tar -x --no-same-owner -C "$new"
        # What this script installed the last time.
        last=/var/lib/quibbon-website/nginx
        place() { if [ "$1" = logrotate ]; then echo /etc/logrotate.d/quibbon.com; else echo "/etc/nginx/sites-available/$1"; fi; }
        # Comments and empty lines do not count.
        rules() { grep -vE "^[[:space:]]*(#|$)" "$1" || true; }
        same() { [ -e "$1" ] && [ -e "$2" ] && [ "$(rules "$1")" = "$(rules "$2")" ]; }
        remember() { mkdir -p "$last"; cp "$new"/* "$last"/; }

        changed= foreign=
        for f in quibbon-http quibbon.com logrotate; do
            there=$(place $f)
            if same "$there" "$new/$f"; then continue; fi
            changed=1
            if [ -e "$there" ] && ! same "$there" "$last/$f"; then
                foreign=1; echo "$there is not as this script left it. On the server (-) and here (+):" >&2
                diff -U1 "$there" "$new/$f" >&2 || true
            fi
        done
        if [ -n "$foreign" ]; then echo "Nothing was changed. Bring website/deploy/nginx in line with the server first." >&2; exit 1; fi
        if [ -z "$changed" ]; then remember; echo "The server has these files already. Nothing was changed."; exit; fi
        if [ -e /etc/nginx/sites-enabled/quibbon.com ] && ! grep -qE "^[[:space:]]*ssl_preread[[:space:]]+on;" /etc/nginx/nginx.conf; then
            echo "Nothing was changed. Port 443 is not sorted by name in /etc/nginx/nginx.conf, so the website would not answer. See names.example." >&2; exit 1
        fi

        install -d -m 0755 /var/www/acme; install -d -m 0755 -o root -g adm /var/log/nginx/quibbon.com
        for f in quibbon-http quibbon.com logrotate; do
            there=$(place $f); [ ! -e "$there" ] || cp -p "$there" "$old/$f"; install -m 0644 "$new/$f" "$there"
        done
        if nginx -t; then
            remember
            if systemctl is-active -q nginx; then systemctl reload nginx && echo "nginx uses the new files."; else echo "The files are there. nginx does not run."; fi
        else
            for f in quibbon-http quibbon.com logrotate; do there=$(place $f); if [ -e "$old/$f" ]; then cp -p "$old/$f" "$there"; else rm "$there"; fi; done
            echo "The files for nginx are as before." >&2; exit 1
        fi'
    exit
fi

if grep -nE '<mark[ >]' ./*.html; then
    [ "$what" = --prepare ] || { echo "These gaps must be filled in first." >&2; exit 1; }
fi

version=$(date -u +%Y%m%d-%H%M%S)
tar -c --owner=0 --group=0 --mode='u=rwX,go=rX' index.html legal.html privacy.html style.css img fonts | ssh "$host" "set -eu; what='$what' version='$version'"'
    if [ "$what" = --prepare ] && [ -e /etc/nginx/sites-enabled/quibbon.com ]; then echo "The site is enabled there, so pages with gaps would be public." >&2; exit 1; fi
    umask 022; mkdir -p "/var/www/quibbon.com/versions/$version"; cd /var/www/quibbon.com
    tar -x --no-same-owner -C "versions/$version"
    [ -s "versions/$version/index.html" ]
    ln -sfn "versions/$version" next && mv -T next current
    ls versions | sort | head -n -5 | while read -r old; do rm -r "versions/$old"; done
    echo "The website is version $version."'
