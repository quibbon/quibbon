#!/bin/sh
# Gives the server something to look after, and some problems. Then it installs Guardkeep.
set -eu
cd /root
systemd-run --quiet --unit=stand-in-llm python3 /root/llm.py

# A website whose certificate comes from a stand-in for certbot, so nothing leaves this machine.
mkdir -p /etc/letsencrypt/live/shop.test
cat >/usr/local/bin/certbot <<'EOF'
#!/bin/sh
cd /etc/letsencrypt/live/shop.test
openssl req -x509 -newkey rsa:2048 -nodes -days "${DAYS:-90}" -subj /CN=shop.test -addext subjectAltName=DNS:shop.test -keyout privkey.pem -out cert.pem 2>/dev/null
cp cert.pem /usr/local/share/ca-certificates/shop.crt
update-ca-certificates >/dev/null 2>&1
EOF
chmod 755 /usr/local/bin/certbot
DAYS=4 certbot
echo '127.0.0.1 shop.test' >>/etc/hosts
cat >/etc/nginx/conf.d/shop.conf <<'EOF'
server {
    listen 443 ssl;
    server_name shop.test;
    ssl_certificate /etc/letsencrypt/live/shop.test/cert.pem;
    ssl_certificate_key /etc/letsencrypt/live/shop.test/privkey.pem;
    location / { return 200 "welcome to the shop"; }
    location /broken { return 500; }
}
server {
    listen 127.0.0.1:8081;
    location /status { stub_status; }
}
EOF
systemctl restart nginx

# The administrator comes with a key.
mkdir -p /root/.ssh
ssh-keygen -q -t ed25519 -N '' -C admin -f /root/.ssh/id_ed25519
cp /root/.ssh/id_ed25519.pub /root/.ssh/authorized_keys
chmod 600 /root/.ssh/authorized_keys
systemctl enable --now ssh

# A backup in a closed home folder, which was not made for two days.
su shop -c 'mkdir -p ~/bin ~/backups && chmod 700 ~/backups'
cat >/home/shop/bin/backup.sh <<'EOF'
#!/bin/sh
echo dump >"$HOME/backups/db-$(date +%s).dump"
echo users >"$HOME/backups/users-$(date +%s).sql"
EOF
chown shop:shop /home/shop/bin/backup.sh
chmod 755 /home/shop/bin/backup.sh
su shop -c '~/bin/backup.sh && touch -d "2 days ago" ~/backups/*'

# Two apps that PM2 runs for the shop. One of them cannot start. The other has a secret in its environment.
echo 'console.log("the web app listens"); setInterval(() => {}, 1000);' >/home/shop/web.js
echo 'console.error("no mail server"); process.exit(1);' >/home/shop/mailer.js
# Without the time, PM2 would restart it forever when this computer is busy.
echo '{ "apps": [{ "name": "mailer", "script": "/home/shop/mailer.js", "min_uptime": 60000 }] }' >/home/shop/mailer.json
nodes=/home/shop/.nvm/node/bin
su shop -c "PATH=$nodes:\$PATH; cd ~; DB_PASSWORD=secret-of-the-app pm2 start web.js --name web -i 2; pm2 start mailer.json
    # Between two restarts the app counts as stopped. Saved like that, it would stay stopped and nothing would be wrong.
    timeout 60 sh -c 'until pm2 jlist | grep -q \\\"status\\\":\\\"errored\\\"; do sleep 1; done'; pm2 save; pm2 kill" >/dev/null
env PATH=$nodes:$PATH pm2 startup systemd -u shop --hp /home/shop >/dev/null
systemctl start pm2-shop

printf '[Service]\nType=oneshot\nExecStart=/usr/bin/test -f /home/shop/ready\n' >/etc/systemd/system/broken.service
systemctl daemon-reload
systemctl start broken.service 2>/dev/null || true
touch -d '3 days ago' /var/run/reboot-required

# A registry does not always answer the first time.
for image in postgres:17-alpine redis:8-alpine; do
    for wait in 5 15 30 0; do docker pull --quiet $image && break; sleep $wait; done
done
docker run --quiet --detach --name shop-db --restart unless-stopped --memory 300m -e POSTGRES_USER=shop -e POSTGRES_PASSWORD=only-for-this-test postgres:17-alpine
docker run --quiet --detach --name shop-cache --restart unless-stopped -e REDIS_PASSWORD=only-for-this-test redis:8-alpine redis-server --requirepass only-for-this-test
timeout 60 sh -c 'until docker exec shop-db psql -h 127.0.0.1 -U shop -d postgres -c "select 1" >/dev/null 2>&1; do sleep 1; done'

sh /root/guardkeep/install.sh --yes

# The certificate for phones, which only the service may read besides root.
openssl req -x509 -newkey rsa:2048 -nodes -days 30 -subj /CN=sre.shop.test -addext subjectAltName=DNS:sre.shop.test -keyout /etc/guardkeep/phone.key -out /etc/guardkeep/phone.crt 2>/dev/null
chown root:guardkeep /etc/guardkeep/phone.key /etc/guardkeep/phone.crt
chmod 0640 /etc/guardkeep/phone.key /etc/guardkeep/phone.crt
echo '127.0.0.1 sre.shop.test' >>/etc/hosts

cat >/etc/guardkeep/kits/ready.json <<'EOF'
{
  "name": "ready", "title": "A kit of the administrator",
  "options": [{ "name": "file", "default": "/home/shop/ready", "allowed": "/[a-z/]+" }],
  "monitors": [{ "name": "there", "title": "Flag", "exitCode": true, "run": ["/usr/bin/test", "-f", "{file}"], "everyMinutes": 0.25 }],
  "actions": [{ "name": "make", "description": "Creates the flag file", "risk": "low", "run": ["/usr/bin/touch", "{file}"], "verify": "there" }]
}
EOF
python3 - <<'EOF'
import re
path = '/etc/guardkeep/guardkeep.json'
text = open(path).read()
for old, new in [
    ('"backups": []', '"backups": [{ "name": "shop", "path": "/home/shop/backups", "files": ["db-*.dump", "users-*.sql"], "run": ["/home/shop/bin/backup.sh"], "runAs": "shop" }], "values": [{ "name": "nginx connections", "url": "http://127.0.0.1:8081/status", "find": "Active connections:", "above": 500 }]'),
    ('"kits": [', '"kits": [{ "kit": "ready", "name": "flag" },'),
    ('"llm": {}', '"llm": { "provider": "openai", "baseUrl": "http://127.0.0.1:9999/v1", "model": "stand-in" }'),
    ('"dryRun": true', '"dryRun": false, "anyCommand": { "enabled": true }'),
    ('"harness": {', '"terminal": { "enabled": true, "account": "shop" }, "webhooks": [{ "name": "receiver", "url": "http://127.0.0.1:9999/hook" }], "hub": { "enabled": true }, "phone": { "url": "https://sre.shop.test:5443", "certificate": "/etc/guardkeep/phone.crt", "key": "/etc/guardkeep/phone.key", "public": true }, "harness": {'),
    ('"intervalSeconds": 15', '"intervalSeconds": 5'),
]:
    assert text.count(old) == 1, old
    text = text.replace(old, new)
# Guardkeep asks the container for the user, as with settings written by hand.
text, count = re.subn(r',\s*"options": \{\s*"user": "shop"\s*\}', '', text)
assert count == 1
open(path, 'w').write(text)
EOF
guardkeep restart
