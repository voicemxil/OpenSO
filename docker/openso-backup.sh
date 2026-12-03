#!/usr/bin/env bash
# OpenSO backup: MariaDB dump + lot/object save files + box-local config, with rotation.
#
# Two callers:
#   - openso-backup.timer, nightly at 09:22 UTC: just after the in-server `shutdown` task has saved every
#     lot and restarted (09:00-09:15), and before the image-update timer (09:30).
#   - openso-update.sh, right before it swaps the server onto a new image (so there is always a backup
#     from the moment before a new version, and its migrations, first touch the data).
#
# The three files of one run share a UTC stamp and are published together only if every step succeeded,
# so there are never half-written backups. Always restore a db dump and an nfs archive from the SAME
# stamp. Restore steps: docker/DEPLOY.md "Backups".
#
# The backups stay on this box. Copy them somewhere else as well if losing the box must not lose the game.
set -euo pipefail
umask 077

# Where docker-compose.yml lives. Override with OPENSO_DIR if you cloned elsewhere.
COMPOSE_DIR="${OPENSO_DIR:-/root/OpenSO/docker}"
DEST="${OPENSO_BACKUP_DIR:-/root/backups/openso}"
KEEP_DAYS="${OPENSO_BACKUP_KEEP_DAYS:-14}"
STAMP="$(date -u +%Y%m%d-%H%M%S)"
TMP="$DEST/.tmp-$STAMP"

cd "$COMPOSE_DIR"
mkdir -p "$DEST" "$TMP"
chmod 700 "$DEST"
trap 'rm -rf "$TMP"' EXIT

# 1. Database. --single-transaction takes a consistent snapshot without locking a running server. The
#    credentials are the ones the mariadb container was created with, so nothing is duplicated here.
docker compose exec -T mariadb sh -c \
  'exec mariadb-dump -u"$MARIADB_USER" -p"$MARIADB_PASSWORD" --single-transaction --quick --routines --triggers --no-tablespaces --databases "$MARIADB_DATABASE"' \
  | gzip > "$TMP/db.sql.gz"
gzip -t "$TMP/db.sql.gz"
# mariadb-dump writes this trailer only when the dump ran to the end.
zcat "$TMP/db.sql.gz" | tail -n 1 | grep -q 'Dump completed' \
  || { echo "[openso-backup] database dump is incomplete" >&2; exit 1; }

# 2. Lot and object save files.
tar -czf "$TMP/nfs.tar.gz" nfs
tar -tzf "$TMP/nfs.tar.gz" >/dev/null

# 3. Box-local config. These files hold secrets and exist nowhere else; $DEST is root-only.
CONFIG_FILES=()
for f in config.json .env docker-compose.override.yml; do
  [ -e "$f" ] && CONFIG_FILES+=("$f")
done
tar -czf "$TMP/config.tar.gz" "${CONFIG_FILES[@]}"

mv "$TMP/db.sql.gz"     "$DEST/openso-$STAMP-db.sql.gz"
mv "$TMP/nfs.tar.gz"    "$DEST/openso-$STAMP-nfs.tar.gz"
mv "$TMP/config.tar.gz" "$DEST/openso-$STAMP-config.tar.gz"

find "$DEST" -maxdepth 1 -name 'openso-*' -type f -mtime +"$KEEP_DAYS" -delete
echo "[openso-backup] $STAMP ok: $(du -ch "$DEST"/openso-"$STAMP"-* | tail -n 1 | cut -f1) in $DEST"
