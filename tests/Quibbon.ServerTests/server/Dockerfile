# A server as Quibbon finds it: systemd, a web server, Docker, and an old release of Ubuntu that misses security updates.
FROM ubuntu:noble-20240423
RUN apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq systemd systemd-sysv curl python3 iproute2 iptables ca-certificates nginx libnginx-mod-stream python3-cryptography openssl needrestart docker.io smartmontools openssh-server libpam-systemd dbus
RUN useradd -m shop && echo shop:only-for-this-test | chpasswd && rm -f /etc/nginx/sites-enabled/default
# Node.js for one account only, as nvm installs it.
COPY --from=node:24-bookworm-slim /usr/local/bin/node /home/shop/.nvm/node/bin/node
COPY --from=node:24-bookworm-slim /usr/local/lib/node_modules/npm /home/shop/.nvm/node/lib/node_modules/npm
RUN PATH=/home/shop/.nvm/node/bin:$PATH node /home/shop/.nvm/node/lib/node_modules/npm/bin/npm-cli.js install --silent --global --prefix /home/shop/.nvm/node pm2 && chown -R shop:shop /home/shop/.nvm
COPY prepare.sh llm.py drive.py terminal.py passkey.py /root/
CMD ["/sbin/init"]
