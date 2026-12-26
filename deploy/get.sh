#!/bin/sh
# Downloads Guardkeep @VERSION@ for this server, compares it with its checksum, and starts its installer.
#   curl -fsSL https://github.com/algiro/guardkeep/releases/latest/download/get.sh | sudo sh
# With "sudo sh -s -- --yes" at the end it asks nothing and sets no LLM.
# GUARDKEEP_FROM is another place that has the files of the release, such as a server of your own.
set -eu

# Everything is in a function, so that nothing runs when the download of this script breaks off.
main() {
    from=${GUARDKEEP_FROM:-https://github.com/algiro/guardkeep/releases/download/v@VERSION@}
    fail() { echo "$1" >&2; exit 1; }

    [ "$(uname -s)" = Linux ] || fail "This is for Linux. For Windows, see docs/install.md."
    [ "$(id -u)" = 0 ] || fail "Run this as root, with sudo sh at the end instead of sh."
    [ -d /run/systemd/system ] || fail "Guardkeep needs systemd."
    case "$(uname -m)" in
        x86_64|amd64) kind=linux-x64 ;;
        aarch64|arm64) kind=linux-arm64 ;;
        *) fail "There is no package for $(uname -m)." ;;
    esac
    for tool in tar sha256sum mktemp; do command -v $tool >/dev/null || fail "This needs the program $tool."; done
    if command -v curl >/dev/null; then get() { curl -fsSL --retry 2 -o "$2" "$1"; }
    elif command -v wget >/dev/null; then get() { wget -q -O "$2" "$1"; }
    else fail "This needs curl or wget."; fi

    # Not in /tmp, where some servers let nothing run.
    mkdir -p /opt
    folder=$(mktemp -d /opt/guardkeep-download.XXXXXX)
    trap 'rm -rf "$folder"' EXIT
    trap 'exit 1' HUP INT TERM
    package=guardkeep-@VERSION@-$kind
    echo "Downloading $package"
    for file in "$package.tar.gz" "$package.tar.gz.sha256"; do get "$from/$file" "$folder/$file" || fail "$from/$file could not be downloaded. Nothing was installed."; done
    # From the same place, so this finds a broken download. That the place is the right one is what https is for.
    (cd "$folder" && sha256sum -c "$package.tar.gz.sha256" >/dev/null) || fail "The download is damaged. Nothing was installed."
    tar -xzf "$folder/$package.tar.gz" -C "$folder"

    # The input of this script is the script itself, so the questions go to the terminal, if there is one.
    code=0
    if [ $# -eq 0 ] && (: </dev/tty) 2>/dev/null; then sh "$folder/$package/install.sh" </dev/tty || code=$?
    elif [ $# -eq 0 ]; then sh "$folder/$package/install.sh" --yes </dev/null || code=$?
    else sh "$folder/$package/install.sh" "$@" </dev/null || code=$?; fi
    exit "$code"
}

main "$@"
