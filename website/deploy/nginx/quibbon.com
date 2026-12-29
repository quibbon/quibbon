# The website. Enable it only when the certificate is there and no page has a marked gap.
# Port 443 belongs to the stream block of names.example, which passes the connections on to 127.0.0.1:8443 with the address of the visitor.

map $uri $quibbon_cache {
    default "public, max-age=300";
    # Their names stay the same when they change.
    ~^/(img|fonts)/ "public, max-age=86400";
}

server {
    listen 127.0.0.1:8443 ssl proxy_protocol;
    set_real_ip_from 127.0.0.1;
    real_ip_header proxy_protocol;
    port_in_redirect off;
    http2 on;
    server_name www.quibbon.com;
    server_tokens off;
    access_log /var/log/nginx/quibbon.com/access.log;
    error_log /var/log/nginx/quibbon.com/error.log;
    ssl_certificate /etc/letsencrypt/live/quibbon.com/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/quibbon.com/privkey.pem;
    add_header Strict-Transport-Security "max-age=2592000" always;
    return 301 https://quibbon.com$request_uri;
}

server {
    listen 127.0.0.1:8443 ssl proxy_protocol;
    set_real_ip_from 127.0.0.1;
    real_ip_header proxy_protocol;
    port_in_redirect off;
    http2 on;
    server_name quibbon.com;
    server_tokens off;
    access_log /var/log/nginx/quibbon.com/access.log;
    error_log /var/log/nginx/quibbon.com/error.log;
    ssl_certificate /etc/letsencrypt/live/quibbon.com/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/quibbon.com/privkey.pem;

    root /var/www/quibbon.com/current;
    index index.html;
    charset utf-8;
    gzip on;
    gzip_vary on;
    gzip_min_length 500;
    gzip_types text/css image/svg+xml text/plain;

    # An add_header inside a location would switch all of these off there, so they are only here.
    add_header Cache-Control $quibbon_cache;
    add_header Strict-Transport-Security "max-age=2592000" always;
    add_header Content-Security-Policy "default-src 'none'; style-src 'self'; img-src 'self'; font-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'" always;
    add_header X-Content-Type-Options nosniff always;
    add_header Referrer-Policy strict-origin-when-cross-origin always;

    location / {
        try_files $uri $uri/ =404;
    }
    location ~ /\. {
        return 404;
    }
}
