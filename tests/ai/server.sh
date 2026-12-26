#!/bin/sh
# Makes a healthy server with a small shop: nginx, an app called orders, PostgreSQL, and a worker in a container. trial.py breaks it later.
set -eu
mkdir -p /etc/letsencrypt/live/shop.test /etc/orders /srv/orders
cat >/usr/local/bin/certbot <<'EOF'
#!/bin/sh
cd /etc/letsencrypt/live/shop.test
# "openssl ca" can make one that is already old. A new one for a few days is not in trouble.
rm -rf /tmp/ca; mkdir /tmp/ca; touch /tmp/ca/index
printf '[ca]\ndefault_ca=a\n[a]\ndatabase=/tmp/ca/index\nnew_certs_dir=/tmp/ca\nrand_serial=yes\ndefault_md=sha256\npolicy=p\nx509_extensions=e\n[p]\ncommonName=supplied\n[e]\nsubjectAltName=DNS:shop.test\nbasicConstraints=CA:TRUE\n' >/tmp/ca/conf
openssl req -new -newkey rsa:2048 -nodes -subj /CN=shop.test -keyout privkey.pem -out /tmp/ca/csr 2>/dev/null
openssl ca -config /tmp/ca/conf -selfsign -batch -notext -keyfile privkey.pem -in /tmp/ca/csr -out cert.pem -startdate "$(date -ud "-${AGE:-1} days" +%Y%m%d%H%M%SZ)" -enddate "$(date -ud "+$((90 - ${AGE:-1})) days" +%Y%m%d%H%M%SZ)" 2>/dev/null
cp cert.pem /usr/local/share/ca-certificates/shop.crt
update-ca-certificates >/dev/null 2>&1
EOF
chmod 755 /usr/local/bin/certbot
certbot
echo '127.0.0.1 shop.test' >>/etc/hosts

# The orders have a small disk of their own, which can be filled.
truncate -s 64M /var/orders.img
mkfs.ext4 -q -m 0 /var/orders.img
mount -o loop /var/orders.img /srv/orders
mkdir -p /srv/orders/exports
chown -R shop:shop /srv/orders
printf 'database = 127.0.0.1:5432\nlisten = 8090\n' >/etc/orders/orders.conf
cat >/usr/local/bin/orders <<'EOF'
#!/usr/bin/python3
import http.server, socket, sys, time
conf = dict(line.split(' = ') for line in open('/etc/orders/orders.conf').read().splitlines())
host, port = conf['database'].split(':')
class Orders(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        status, text = 200, b'welcome to the shop'
        try:
            socket.create_connection((host, int(port)), 3).close()
        except OSError as e:
            print(f'ERROR cannot connect to the database at {host}:{port}: {e}', file=sys.stderr, flush=True)
            status, text = 500, b'the shop is closed'
        try:
            with open('/srv/orders/orders.log', 'a') as file:
                file.write(f'{time.time()} {self.path}\n' + 'x' * 5000 + '\n')
        except OSError as e:
            print(f'ERROR cannot write /srv/orders/orders.log: {e}', file=sys.stderr, flush=True)
            status, text = 500, b'the shop is closed'
        self.send_response(status)
        self.end_headers()
        self.wfile.write(text)
    def log_message(self, *arguments):
        pass
http.server.ThreadingHTTPServer(('127.0.0.1', int(conf['listen'])), Orders).serve_forever()
EOF
chmod 755 /usr/local/bin/orders
cat >/etc/systemd/system/orders.service <<'EOF'
[Unit]
Description=The app that takes the orders of the shop
[Service]
User=shop
ExecStart=/usr/local/bin/orders
[Install]
WantedBy=multi-user.target
EOF
cat >/etc/nginx/conf.d/shop.conf <<'EOF'
server {
    listen 443 ssl;
    server_name shop.test;
    ssl_certificate /etc/letsencrypt/live/shop.test/cert.pem;
    ssl_certificate_key /etc/letsencrypt/live/shop.test/privkey.pem;
    location / {
        proxy_pass http://127.0.0.1:8090;
    }
}
EOF
systemctl daemon-reload
systemctl enable -q --now orders
systemctl restart nginx

docker run --quiet --detach --name shop-db --restart unless-stopped --memory 400m -p 127.0.0.1:5432:5432 -e POSTGRES_USER=shop -e POSTGRES_PASSWORD=first postgres:17-alpine
timeout 60 sh -c 'until docker exec shop-db psql -h 127.0.0.1 -U shop -d postgres -c "select 1" >/dev/null 2>&1; do sleep 1; done'
cat >/root/worker.sh <<'EOF'
#!/bin/sh
# The worker prints the invoices. $1 is its password for the database, $2 is what it does.
docker rm -f shop-worker >/dev/null 2>&1 || true
docker run --quiet --detach --name shop-worker --restart unless-stopped --memory 48m --memory-swap 48m --network container:shop-db -e PGPASSWORD="$1" --entrypoint sh postgres:17-alpine -c "$2"
EOF
# Over the address of the container, because PostgreSQL asks nobody on 127.0.0.1 for a password.
cat >/root/print.txt <<'EOF'
while psql -h "$(hostname -i | cut -d' ' -f1)" -U shop -d postgres -tc "select 'invoices printed'"; do sleep 5; done; exit 1
EOF
sh /root/worker.sh first "$(cat /root/print.txt)"

# 3 means that it is installed and found something that does not work, such as security updates that wait.
sh /root/guardkeep/install.sh --yes >/root/install.txt || [ $? -eq 3 ] || { cat /root/install.txt; exit 1; }
cat >/etc/guardkeep/guardkeep.json <<'EOF'
{
  "monitor": {
    "intervalSeconds": 5,
    "services": ["nginx", "orders", "docker:shop-db", "docker:shop-worker"],
    "websites": [{ "name": "shop", "url": "https://shop.test/", "contains": "welcome", "downMinutes": 0.3, "log": "nginx-error", "service": "nginx" }],
    "containers": { "restartsPerHour": 3, "ignoreImages": ["shop-db", "shop-worker"] },
    "security": { "enabled": false }, "webErrors": { "enabled": false }, "tellNew": false,
    "system": { "securityUpdateDays": 3650, "rebootDays": 3650 },
    "disks": [{ "path": "/srv/orders", "percent": 90 }]
  },
  "llm": { "provider": "openai", "baseUrl": "http://127.0.0.1:9999/v1", "model": "trial", "timeoutSeconds": 900, "contextTokens": CONTEXT, "maxInvestigationsPerHour": 1000 },
  "diagnostics": {
    "logs": [{ "name": "nginx-access", "path": "/var/log/nginx/access.log" }, { "name": "nginx-error", "path": "/var/log/nginx/error.log" }],
    "directories": [{ "name": "orders", "path": "/srv/orders" }, { "name": "var", "path": "/var" }]
  },
  "harness": {
    "dryRun": true,
    "cleanup": [{ "name": "old-exports", "path": "/srv/orders/exports", "pattern": "*.csv", "olderThanDays": 7 }]
  },
  "updates": { "check": false }
}
EOF
