# The web Studio, published beforehand on the build's computer (build.ps1), served by Caddy.
#   podman build --build-context publish=artifacts/docker/publish/studio-web -t unison-studio-web deploy/docker/studio-web
FROM docker.io/library/caddy:2.11-alpine

COPY Caddyfile /etc/caddy/Caddyfile
COPY --from=publish wwwroot /srv

ENV UNISON_SERVER=server:47950 \
    UNISON_STUDIO_SERVER=same-origin \
    UNISON_STUDIO_HTTPS_PORT=8443

EXPOSE 8080 8443
HEALTHCHECK --interval=30s --timeout=3s --start-period=5s CMD wget -q -O /dev/null http://127.0.0.1:8080/health || exit 1
