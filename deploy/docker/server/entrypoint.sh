#!/bin/sh
# Starts a shared automation server on /data, making its configuration and its first admin the first time.
set -eu
folder=/data

if [ ! -f "$folder/server.json" ]; then
    # Its own desktop has nothing to test in a container, and its announcements would not leave the containers' network.
    cat >"$folder/server.json" <<EOF
{
  "port": 47950,
  "name": "$UNISON_NAME",
  "thisComputer": false,
  "announce": false,
  "computers": []
}
EOF
fi

if [ ! -f "$folder/users.json" ] && [ -n "${UNISON_ADMIN:-}" ]; then
    # The password comes from UNISON_PASSWORD; the server itself does not need it.
    dotnet /app/Unison.Server.dll user --folder "$folder" --name "$UNISON_ADMIN" --role admin
fi
unset UNISON_PASSWORD

# ssh refuses settings and keys that others may read, as a mounted folder may allow, so they are copied.
if [ -d /ssh ]; then
    mkdir -p "$HOME/.ssh"
    cp -R /ssh/. "$HOME/.ssh/"
    chmod 700 "$HOME/.ssh"
    find "$HOME/.ssh" -type f -exec chmod 600 {} +
fi

exec dotnet /app/Unison.Server.dll server --folder "$folder"
