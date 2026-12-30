# A shared automation server on Linux: the server program published beforehand on the build's computer (build.ps1), with
# the host it copies to lab computers over SSH.
#   podman build --build-context publish=artifacts/docker/publish/server -t unison-server deploy/docker/server
FROM mcr.microsoft.com/dotnet/runtime:10.0

RUN apt-get update \
    && apt-get install -y --no-install-recommends openssh-client \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir /data \
    && chown app:app /data

COPY --from=publish . /app
COPY --chmod=755 entrypoint.sh /usr/local/bin/unison-server

USER app
ENV HOME=/home/app \
    UNISON_NAME="Automation server"
VOLUME /data
EXPOSE 47950

# The port takes TLS only; a connection that opens is enough to say the server is up.
HEALTHCHECK --interval=30s --timeout=3s --start-period=10s CMD bash -c 'exec 3<>/dev/tcp/127.0.0.1/47950' || exit 1
ENTRYPOINT ["unison-server"]
