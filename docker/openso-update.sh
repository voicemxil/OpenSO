#!/usr/bin/env bash
# OpenSO server image auto-update.
#
# Pulls the latest `:release` server image and recreates the server ONLY if the image actually changed.
# The WARNED nightly restart itself is handled in-server by FreeSO's `shutdown` task (config.json tasks
# schedule, 0 9 * * * UTC) — it broadcasts a 15-minute countdown to players and saves all lots before the
# server exits, and `restart: unless-stopped` brings it back. This script (nightly systemd timer, ~09:30
# UTC, just after that restart) only swaps in a NEW release image. The box tracks `:release`, which moves
# ONLY when a release tag (semver `vX.Y.Z`, the current scheme, or a legacy dev-#/alpha-#/beta-# tag) is
# cut (release.yml) — main-branch (`:edge`) builds never reach production. On a normal night `up -d` is a
# no-op (no restart); on a release night it's a brief swap on an already-emptied server. See
# docker/DEPLOY.md "Updates".
#
# When the image DID change, the swap is done in a safe order: stop the old server (it saves every open
# lot on SIGTERM), take a backup of the now-quiet database and lot files, and only then start the new
# image, whose entrypoint applies any database migrations. If the backup fails the old server is started
# again and the swap is abandoned, so a new version never touches data that was not backed up first.
# openso-deploy.sh (the admin-triggered path) runs this same script.
set -euo pipefail

# Where docker-compose.yml lives. Override with OPENSO_DIR if you cloned elsewhere.
COMPOSE_DIR="${OPENSO_DIR:-/root/OpenSO/docker}"
# Compose service name of the game server. Override with OPENSO_SERVICE only if you renamed it in an
# override; the tracked docker-compose.yml calls it openso-server.
SERVICE="${OPENSO_SERVICE:-openso-server}"
cd "$COMPOSE_DIR"

echo "[openso-update] $(date -u +%FT%TZ) pulling the server image …"
docker compose pull "$SERVICE"

# Compare the image the running container was created from with the one the compose file now resolves to.
# (`docker compose config --images SERVICE` also lists the images of the service's dependencies, in no
# useful order, so read this one service's image out of the resolved config instead.)
IMAGE_REF="$(docker compose config --format json | python3 -c \
  'import json, sys; print(json.load(sys.stdin)["services"][sys.argv[1]]["image"])' "$SERVICE")"
PULLED_ID="$(docker image inspect --format '{{.Id}}' "$IMAGE_REF")"
CONTAINER_ID="$(docker compose ps -a -q "$SERVICE" | head -n 1)"
RUNNING_ID=""
if [ -n "$CONTAINER_ID" ]; then
  RUNNING_ID="$(docker inspect --format '{{.Image}}' "$CONTAINER_ID")"
fi

if [ -n "$CONTAINER_ID" ] && [ "$RUNNING_ID" != "$PULLED_ID" ]; then
  echo "[openso-update] new image for $SERVICE: stopping the old server, backing up, then swapping."
  # Graceful stop: SIGTERM, the server saves all lots, up to stop_grace_period (docker-compose.yml).
  docker compose stop "$SERVICE"
  if ! "$COMPOSE_DIR/openso-backup.sh"; then
    echo "[openso-update] BACKUP FAILED - not swapping. Starting the previous server again." >&2
    docker compose start "$SERVICE"
    exit 1
  fi
fi

# `up -d` recreates the server only if the pulled image differs from the one its container was created
# from; mariadb and caddy are pinned images and are left untouched. So on a night with no new release
# this is a no-op (no restart). On a first install it simply creates everything.
docker compose up -d

# Reclaim space from the now-dangling previous image.
docker image prune -f >/dev/null 2>&1 || true

echo "[openso-update] done."
