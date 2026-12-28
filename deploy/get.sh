#!/bin/sh
# Downloads the newest Guardkeep for this server, checks it, and installs it, or updates the one that is there.
#   curl -fsSL https://github.com/algiro/guardkeep/releases/latest/download/get.sh | sudo sh
# Options go behind "sudo sh -s --":
#   --yes            asks nothing and sets no LLM
#   --hub ID         also lets the hub with this id look at this server; its dashboard shows the id under "Add a server"
#   --manage         with --hub: the hub may also approve actions
# GUARDKEEP_TOKEN is a GitHub token that may read the repository. It is only needed while the repository is private.
# GUARDKEEP_FROM is another place that has the files of a release, such as a server of your own.
set -eu

# Everything is in a function, so that nothing runs when the download of this script breaks off.
main() {
    api=https://api.github.com/repos/algiro/guardkeep
    kept=/etc/guardkeep/download-token
    fail() { echo "$1" >&2; exit 1; }
    nothing="Nothing was changed."

    [ "$(uname -s)" = Linux ] || fail "This is for Linux. For Windows there is get.ps1, see docs/install.md."
    [ "$(id -u)" = 0 ] || fail "Run this as root, with sudo sh at the end instead of sh."
    [ -d /run/systemd/system ] || fail "Guardkeep needs systemd."
    case "$(uname -m)" in
        x86_64|amd64) kind=linux-x64 ;;
        aarch64|arm64) kind=linux-arm64 ;;
        *) fail "There is no package for $(uname -m)." ;;
    esac
    for tool in tar sha256sum mktemp awk sort; do command -v $tool >/dev/null || fail "This needs the program $tool."; done
    command -v curl >/dev/null || command -v wget >/dev/null || fail "This needs curl or wget."

    # Not in /tmp, where some servers let nothing run. Only root can look into it.
    mkdir -p /opt
    folder=$(mktemp -d /opt/guardkeep-download.XXXXXX)
    trap 'rm -rf "$folder"' EXIT
    trap 'stty echo 2>/dev/null </dev/tty || true; exit 1' HUP INT TERM

    if [ -n "${GUARDKEEP_FROM:-}" ]; then
        get "$GUARDKEEP_FROM/latest.txt" "$folder/latest" || fail "$GUARDKEEP_FROM/latest.txt could not be downloaded. $nothing"
        version=$(tr -d '\r\n ' <"$folder/latest")
    else
        token=${GUARDKEEP_TOKEN:-}
        if [ -z "$token" ] && [ -f "$kept" ]; then token=$(cat "$kept"); fi
        find_release
        version=$(tr ',{}' '\n\n\n' <"$folder/release" | sed -n 's/^ *"tag_name": *"v\([^"]*\)".*/\1/p' | head -n 1)
    fi
    # It becomes a part of file names.
    case "$version" in ''|*[!0-9.]*) fail "The newest version could not be read. $nothing" ;; esac

    installed=
    [ ! -x /opt/guardkeep/guardkeep ] || installed=$(/opt/guardkeep/guardkeep --version) || installed=
    # With an option there is something to do, also when the version stays.
    if [ -n "$installed" ] && [ "$(printf '%s\n%s\n' "$installed" "$version" | sort -V | tail -n 1)" = "$installed" ]; then
        [ "$installed" = "$version" ] || fail "This server has Guardkeep $installed, and the newest release is $version. $nothing"
        if [ $# -eq 0 ] && systemctl is-active --quiet guardkeep; then echo "This server already runs the newest version, $version."; exit 0; fi
    fi

    package=guardkeep-$version-$kind
    echo "Downloading $package"
    for file in "$package.tar.gz" "$package.tar.gz.sha256"; do get_file "$file" || fail "$file could not be downloaded. $nothing"; done
    # From the same place, so this finds a broken download. For the first installation, that the place is the right one is what https is for.
    (cd "$folder" && sha256sum -c "$package.tar.gz.sha256" >/dev/null) || fail "The download is damaged. $nothing"
    # An update has to be signed with a key that the installed program knows, so that nobody else can give one out, also not on GitHub.
    if [ -n "$installed" ]; then
        get_file "$package.tar.gz.sha256.sig" 2>/dev/null || rm -f "$folder/$package.tar.gz.sha256.sig"
        signed=0
        /opt/guardkeep/guardkeep --verify-release="$folder/$package.tar.gz" 2>"$folder/problem" || signed=$?
        case $signed in
            0) echo "The signature is right." ;;
            2|3) echo "The installed Guardkeep $installed has no key to check the signature with, so this update is not checked." ;;
            *) cat "$folder/problem" >&2; fail "$nothing Whoever made this release does not have the key. If it was announced that the key changed, install the package by hand." ;;
        esac
    fi
    tar -xzf "$folder/$package.tar.gz" -C "$folder"

    # The input of this script is the script itself, so the questions go to the terminal, if there is one.
    code=0
    if (: </dev/tty) 2>/dev/null; then sh "$folder/$package/install.sh" "$@" </dev/tty || code=$?
    else sh "$folder/$package/install.sh" --yes "$@" </dev/null || code=$?; fi

    # For the next update. The service cannot read it.
    if [ -n "${token:-}" ] && [ -d /etc/guardkeep ] && { [ "$code" = 0 ] || [ "$code" = 3 ]; }; then
        (umask 077; printf '%s\n' "$token" >"$kept")
        chown root:root "$kept"
        chmod 0600 "$kept"
    fi
    exit "$code"
}

# get URL FILE: without the token.
get() {
    if command -v curl >/dev/null; then curl -fsSL --retry 2 -o "$2" "$1"; else wget -q -O "$2" "$1"; fi
}

# ask_github URL TYPE FILE: with the token, if there is one. The token goes to GitHub's API only, and not to the place that it sends us to for a file.
ask_github() {
    if [ -z "$token" ]; then
        if command -v curl >/dev/null; then curl -fsSL --retry 2 -H "Accept: $2" -o "$3" "$1"; else wget -q --header="Accept: $2" -O "$3" "$1"; fi
        return
    fi
    command -v curl >/dev/null || fail "With a token, this needs curl. $nothing"
    # In a file, because every account can see the options of a running program.
    printf 'Authorization: Bearer %s\n' "$token" >"$folder/header"
    next=$(curl -fsS --retry 2 -H "@$folder/header" -H "Accept: $2" -o "$3" -w '%{redirect_url}' "$1") || return 1
    [ -z "$next" ] || get "$next" "$3"
}

find_release() {
    while ! ask_github "$api/releases/latest" application/vnd.github+json "$folder/release" 2>"$folder/problem"; do
        cat "$folder/problem" >&2
        # GitHub gives the same answer when the repository is private and when it has no release.
        if ! (: </dev/tty) 2>/dev/null; then fail "GitHub shows no release of Guardkeep. While the repository is private, set GUARDKEEP_TOKEN to a token that may read it. $nothing"; fi
        echo "GitHub shows no release of Guardkeep$([ -z "$token" ] || echo " with this token"). The repository may be private." >/dev/tty
        printf 'A GitHub token that may read it (it stays hidden; Enter to stop): ' >/dev/tty
        stty -echo </dev/tty
        token=
        IFS= read -r token </dev/tty || true
        stty echo </dev/tty
        echo >/dev/tty
        [ -n "$token" ] || fail "$nothing"
    done
}

# get_file NAME: one file of the release.
get_file() {
    if [ -n "${GUARDKEEP_FROM:-}" ]; then get "$GUARDKEEP_FROM/$1" "$folder/$1"; return; fi
    address=$(tr ',{}' '\n\n\n' <"$folder/release" | awk -v name="$1" -F '"' '
        $2 == "url" && $4 ~ /\/releases\/assets\/[0-9]+$/ { url = $4 }
        $2 == "name" && $4 == name && url != "" { print url; exit }')
    case "$address" in "$api"/releases/assets/*) ;; *) echo "The release $version has no $1." >&2; return 1 ;; esac
    ask_github "$address" application/octet-stream "$folder/$1"
}

main "$@"
