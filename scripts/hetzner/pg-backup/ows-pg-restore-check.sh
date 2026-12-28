#!/usr/bin/env bash
# Restore rehearsal: load a dump into a throwaway Postgres (same image, no network) and compare
# every table's row count with the live database. Run it right after a backup for matching counts.
# Usage: ows-pg-restore-check.sh [dump]   (default: the newest dump in OWS_BACKUP_DIR)
# Usage: ows-pg-restore-check.sh --compare-container NAME   (fail on any difference)
# Default mode fails if the restore or a row count fails, or a live table is missing from the restore.
set -euo pipefail
export LC_ALL=C # sort and join must agree on order
# OWS_BACKUP_SETTINGS names another settings file: test-backup-checks.sh must not read a real host's settings.
settings="${OWS_BACKUP_SETTINGS:-/etc/default/ows-pg-backup}"
if [ -f "$settings" ]; then . "$settings"; fi

CONTAINER="${OWS_DB_CONTAINER:-ows-hetzner-dev-database-1}"
DB="${OWS_DB_NAME:-openworldserver}"
DIR="${OWS_BACKUP_DIR:-/var/backups/ows}"

count_sql="select string_agg(format('select %L, count(*) from %I.%I', table_schema || '.' || table_name, table_schema, table_name), ' union all ')
  from information_schema.tables where table_type = 'BASE TABLE' and table_schema not in ('pg_catalog', 'information_schema')"
counts() {
  local query
  query="$(docker exec "$1" psql -X -v ON_ERROR_STOP=1 -U postgres -d "$2" -Atc "$count_sql")"
  [ -n "$query" ] || { echo "No tables in $1/$2" >&2; exit 1; }
  docker exec "$1" psql -X -v ON_ERROR_STOP=1 -U postgres -d "$2" -At -F ' ' -c "$query" | sort
}

# A major upgrade restores with roles and ACLs in a separate container first.
# Capture both queries directly so a failed docker exec cannot look like an empty diff.
if [ "${1:-}" = --compare-container ]; then
  target="${2:?supply the restored database container}"
  source_id="$(docker inspect --type container -f '{{.Id}}' "$CONTAINER")"
  target_id="$(docker inspect --type container -f '{{.Id}}' "$target")"
  if [ "$source_id" = "$target_id" ]; then
    echo "Source and target must be different containers" >&2
    exit 1
  fi
  tmp="$(mktemp -d)"
  trap 'rm -rf "$tmp"' EXIT
  counts "$CONTAINER" "$DB" > "$tmp/live"
  counts "$target" "$DB" > "$tmp/restored"
  diff -u "$tmp/live" "$tmp/restored"
  echo "All table counts match"
  exit 0
fi

dump="${1:-$(ls -1t "$DIR"/openworldserver-*.dump 2>/dev/null | head -1)}"
[ -f "$dump" ] || { echo "No dump found (looked in $DIR)" >&2; exit 1; }

image="$(docker inspect -f '{{.Config.Image}}' "$CONTAINER")"
scratch="ows-restore-check-$$"
tmp="$(mktemp -d)"
trap 'docker rm -f "$scratch" >/dev/null 2>&1 || true; rm -rf "$tmp"' EXIT
docker run -d --rm --name "$scratch" --network none -e POSTGRES_PASSWORD=restorecheck "$image" >/dev/null

# The image runs setup.sql on a temporary server first; wait for the real one.
for _ in $(seq 1 120); do
  if docker logs "$scratch" 2>&1 | grep -q 'PostgreSQL init process complete' \
     && docker exec "$scratch" pg_isready -U postgres -q; then
    break
  fi
  sleep 1
done
docker exec "$scratch" pg_isready -U postgres -q

docker exec "$scratch" createdb -U postgres restorecheck
docker exec -i "$scratch" pg_restore -U postgres --no-owner --no-privileges --exit-on-error -d restorecheck < "$dump"

# Counts go to files first: set -e and pipefail don't see a failure inside <(...).
counts "$CONTAINER" "$DB" > "$tmp/live"
counts "$scratch" restorecheck > "$tmp/restored"

echo "dump: $dump"
printf '%-50s %10s %10s\n' table live restored
join -a 1 -a 2 -e MISSING -o 0,1.2,2.2 "$tmp/live" "$tmp/restored" \
  | awk '{ flag = ($2 != $3) ? "  <- differs" : ""; printf "%-50s %10s %10s%s\n", $1, $2, $3, flag; if ($3 == "MISSING") missing = 1 }
         END { exit missing }'
echo "restore check ok"
