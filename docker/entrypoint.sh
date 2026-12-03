#!/bin/bash
set -e

# Auto-generate a secret if the user hasn't provided one
if grep -q '"secret": "GENERATE"' /app/config.json; then
  SECRET=$(openssl rand -hex 32)
  sed "s/\"secret\": \"GENERATE\"/\"secret\": \"$SECRET\"/" /app/config.json > /tmp/config.json
  cp /tmp/config.json /app/config.json
  rm /tmp/config.json
  echo "Generated random server secret."
fi

# Apply pending database migrations, and REFUSE TO START if one fails.
#
# db-init asks two questions on stdin: "Apply changes (y|n)?" and, only if a script errors,
# "Would you like to continue? (y|n)?". We answer yes to the first and no to the second, so the first
# failed migration aborts with a non-zero exit instead of being skipped. Starting the game server on a
# half-migrated schema is worse than not starting: it fails later, in ways that look like game bugs,
# with live player data in flight. The host takes a database backup before every image swap
# (openso-update.sh / openso-deploy.sh -> openso-backup.sh), so the way out is: fix or roll back the
# image, restore that backup if needed, start again.
echo "Running db-init..."
set -o pipefail
if ! printf 'y\nn\n' | dotnet FSO.Server.Core.dll db-init; then
  echo "FATAL: database migration failed; not starting the server. See the db-init output above." >&2
  # Sleep before exiting so `restart: unless-stopped` retries slowly instead of spinning.
  sleep 30
  exit 1
fi

echo "Starting server..."
exec dotnet FSO.Server.Core.dll run
