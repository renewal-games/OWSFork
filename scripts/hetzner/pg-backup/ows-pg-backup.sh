#!/usr/bin/env bash
# Dump the OWS database, keep 14 days of dumps on this host, and copy them to off-box storage.
# The copy expires on its own (ows-remote-expire.sh), so an empty or rebuilt host doesn't remove older dumps there.
# Run by ows-pg-backup.timer (hourly); run it by hand before and after a test session.
# Settings: /etc/default/ows-pg-backup (see install-pg-backup.sh).
set -euo pipefail
# OWS_BACKUP_SETTINGS names another settings file: test-offbox-expiry.sh must not pick up a real host's remote.
settings="${OWS_BACKUP_SETTINGS:-/etc/default/ows-pg-backup}"
if [ -f "$settings" ]; then . "$settings"; fi

CONTAINER="${OWS_DB_CONTAINER:-ows-hetzner-dev-database-1}"
DB="${OWS_DB_NAME:-openworldserver}"
DIR="${OWS_BACKUP_DIR:-/var/backups/ows}"
KEEP_DAYS="${OWS_BACKUP_KEEP_DAYS:-14}"
# The newest dumps the remote keeps whatever their age. The default is KEEP_DAYS of hourly runs, so after a long
# outage the older dumps stay for that long again.
REMOTE_KEEP_MIN="${OWS_BACKUP_REMOTE_KEEP_MIN:-$((KEEP_DAYS * 24))}"
REMOTE="${OWS_BACKUP_REMOTE:-}"
SSH_KEY="${OWS_BACKUP_SSH_KEY:-/root/.ssh/ows_backup_ed25519}"
SSH_PORT="${OWS_BACKUP_SSH_PORT:-23}"
WEBHOOK="${OWS_BACKUP_DISCORD_WEBHOOK_URL:-}"

notify_failure() {
  local line="$1"
  echo "backup FAILED at line $line" >&2
  if [ -n "$WEBHOOK" ]; then
    curl -fsS -m 10 -H 'Content-Type: application/json' \
      -d "{\"content\":\"OWS database backup failed on $(hostname) (line $line). Check: journalctl -u ows-pg-backup\"}" \
      "$WEBHOOK" >/dev/null || true
  fi
}
trap 'notify_failure $LINENO' ERR

if [ -z "$REMOTE" ]; then
  echo "Set OWS_BACKUP_REMOTE in /etc/default/ows-pg-backup (user@host:path, or 'none' for local only)" >&2
  false
fi

mkdir -p "$DIR"
chmod 700 "$DIR"
out="$DIR/openworldserver-$(date -u +%Y%m%dT%H%M%SZ).dump"

# A dump only gets its final name once pg_restore has read all of it. --list isn't enough: it reads only the table of
# contents at the front, so it accepts a dump cut off in its data. Whether it restores is ows-pg-restore-check's job.
docker exec "$CONTAINER" pg_dump -U postgres -Fc "$DB" > "$out.partial"
docker exec -i "$CONTAINER" pg_restore --file=/dev/null < "$out.partial"
mv "$out.partial" "$out"

find "$DIR" -name 'openworldserver-*.dump' -mtime +"$KEEP_DAYS" -delete
find "$DIR" -name '*.partial' -mmin +60 -delete

if [ "$REMOTE" != none ]; then
  export RSYNC_RSH="ssh -p $SSH_PORT -i $SSH_KEY -o BatchMode=yes -o StrictHostKeyChecking=accept-new"
  dumps=(--include='openworldserver-*.dump' --exclude='*')
  rsync -a "${dumps[@]}" "$DIR/" "$REMOTE/"
  bash "$(dirname "$0")/ows-remote-expire.sh" "$REMOTE" "$DIR" \
    "$(date -u -d "-$KEEP_DAYS days" +%Y%m%dT%H%M%SZ)" "$REMOTE_KEEP_MIN" \
    '^openworldserver-[0-9]{8}T[0-9]{6}Z\.dump$' "${dumps[@]}"
fi

echo "backup ok: $out ($(du -h "$out" | cut -f1)), remote: $REMOTE"
