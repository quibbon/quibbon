# install.sh and the quibbon command read this file. The service may not open a port below 1024. When the address for clients needs one, such as 443,
# systemd opens this one port and hands it over, so the service gets no right for it.
client_socket=/etc/systemd/system/quibbon-clients.socket
client_part=/etc/systemd/system/quibbon.service.d/client-port.conf

close_client_port() {
    [ -e "$client_socket" ] || [ -e "$client_part" ] || return 0
    systemctl stop quibbon-clients.socket 2>/dev/null || true
    rm -f "$client_socket" "$client_part"
    rmdir "${client_part%/*}" 2>/dev/null || true
    systemctl daemon-reload
}

# $1: the port, or nothing when Quibbon needs none from systemd. It counts from the next restart of the service.
set_client_port() {
    [ -n "$1" ] || { close_client_port; return; }
    install -d -o root -g root -m 0755 "${client_part%/*}"
    # PartOf: when Quibbon stops, the port closes, and a caller does not start it again.
    cat >"$client_socket" <<END
[Unit]
Description=quibbon address for clients
PartOf=quibbon.service

[Socket]
ListenStream=$1
BindIPv6Only=both
Service=quibbon.service
END
    cat >"$client_part" <<END
# Made by Quibbon, for clientAccess in its settings. "quibbon restart" writes it again.
[Unit]
Wants=quibbon-clients.socket
After=quibbon-clients.socket

[Service]
Sockets=quibbon-clients.socket
END
    chmod 0644 "$client_socket" "$client_part"
    systemctl daemon-reload
}
