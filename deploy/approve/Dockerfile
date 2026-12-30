# The approval page, for a machine to which the hub has no access. It writes nothing and needs no rights:
#   docker build -t quibbon-approve -f deploy/approve/Dockerfile .
#   docker run -d --name quibbon-approve --restart unless-stopped --read-only --tmpfs /tmp --cap-drop ALL --security-opt no-new-privileges -p 127.0.0.1:8080:8080 quibbon-approve
# The web server in front of it brings https and must pass the headers on as they are.
FROM nginx:alpine
COPY deploy/approve/nginx.conf /etc/nginx/nginx.conf
COPY approve/index.html approve/approve.css approve/approve.js approve/settings.js /page/
RUN chmod -R a=rX /page
USER nginx
EXPOSE 8080
ENTRYPOINT ["nginx", "-g", "daemon off;"]
