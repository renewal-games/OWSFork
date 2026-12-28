#!/usr/bin/env bash
# Checks that ows-pg-backup rejects a dump cut off in its data, and that ows-pg-restore-check fails when a row count
# fails. Needs Docker: a throwaway Postgres stands in for the live database. CI runs it. Safe on a configured backup
# host: the scripts read an empty settings file instead of the installed one, and nothing is uploaded.
# Usage: test-backup-checks.sh [image]   (default: postgres:17)
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)/pg-backup"
image="${1:-postgres:17}"
root="$(mktemp -d)"
export LIVE="ows-backup-checks-$$" REAL_DOCKER="$(command -v docker)"
trap '"$REAL_DOCKER" rm -fv "$LIVE" >/dev/null 2>&1 || true; rm -rf "$root"' EXIT

export OWS_BACKUP_SETTINGS="$root/settings" OWS_DB_CONTAINER="$LIVE" OWS_DB_NAME=openworldserver OWS_BACKUP_REMOTE=none
: > "$OWS_BACKUP_SETTINGS"
unset OWS_BACKUP_DISCORD_WEBHOOK_URL
mkdir "$root/bin" "$root/tmp"
export TMPDIR="$root/tmp" # the restore check's temp folder, to see that it goes away

# The real docker, except that CUT_DUMP=1 keeps only the first half of a dump, and FAIL_QUERY fails one of the restore
# check's queries: <live|scratch>-<tables|counts>.
cat > "$root/bin/docker" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
if [ -n "${CUT_DUMP:-}" ] && [[ "$*" == *pg_dump* ]]; then
  "$REAL_DOCKER" "$@" > "$TMPDIR/whole"
  head -c "$(($(wc -c < "$TMPDIR/whole") / 2))" "$TMPDIR/whole"
  rm "$TMPDIR/whole"
  exit 0
fi
if [ -n "${FAIL_QUERY:-}" ] && [ "$1 ${3:-}" = 'exec psql' ]; then
  database=scratch
  if [ "$2" = "$LIVE" ]; then database=live; fi
  query=counts
  if [[ "$*" == *information_schema.tables* ]]; then query=tables; fi
  if [ "$FAIL_QUERY" = "$database-$query" ]; then echo "stub: $FAIL_QUERY failed" >&2; exit 1; fi
fi
exec "$REAL_DOCKER" "$@"
EOF
chmod +x "$root/bin/docker"
export PATH="$root/bin:$PATH"

failures=0
fail() { echo "FAILED: $1" >&2; failures=$((failures + 1)); }
sql() { docker exec "$LIVE" psql -X -q -v ON_ERROR_STOP=1 -U postgres -d "$OWS_DB_NAME" -c "$1"; }

# Runs the restore check on the good dump: restore_check NAME pass|fail
restore_check() {
  local name="$1" expected="$2" result=fail
  if bash "$here/ows-pg-restore-check.sh" "$good" > "$root/output" 2>&1; then result=pass; fi
  cat "$root/output"
  if [ "$result" != "$expected" ]; then fail "$name (expected $expected, got $result)"; return; fi
  if [ "$expected" = fail ] && grep -q 'restore check ok' "$root/output"; then fail "$name (printed ok)"; return; fi
  if [ -n "$(ls -A "$TMPDIR")" ]; then fail "$name (left files in the temp folder)"; return; fi
  if [ -n "$(docker ps -aq --filter name=ows-restore-check-)" ]; then fail "$name (left its container)"; return; fi
  echo "ok: $name"
}

# No --rm: the last check needs the stopped container to stay.
docker run -d --name "$LIVE" --network none -e POSTGRES_PASSWORD=test -e POSTGRES_DB="$OWS_DB_NAME" "$image" >/dev/null
for _ in $(seq 1 120); do
  if docker logs "$LIVE" 2>&1 | grep -q 'PostgreSQL init process complete' \
     && docker exec "$LIVE" pg_isready -U postgres -q; then
    break
  fi
  sleep 1
done
# Random text barely compresses, so nearly all of the dump is this table's data.
sql 'create table filler as select md5(random()::text) as value from generate_series(1, 50000)'
sql 'create table small as select 1 as id'

name='a good dump is kept'
export OWS_BACKUP_DIR="$root/good"
bash "$here/ows-pg-backup.sh" || true
good="$(find "$OWS_BACKUP_DIR" -name 'openworldserver-*.dump')"
if [ ! -s "$good" ]; then echo "FAILED: $name" >&2; exit 1; fi # every other check needs it
echo "ok: $name"

name='a dump cut off in its data is rejected'
export OWS_BACKUP_DIR="$root/cut"
if CUT_DUMP=1 bash "$here/ows-pg-backup.sh"; then
  fail "$name (exit 0)"
elif [ -n "$(find "$OWS_BACKUP_DIR" -name '*.dump')" ]; then
  fail "$name (it got its final name)"
else
  echo "ok: $name"
fi
# The cut has to be past the table of contents, or the check above proves nothing.
cut="$(find "$OWS_BACKUP_DIR" -type f)"
if ! docker exec -i "$LIVE" pg_restore --list < "$cut" > /dev/null; then fail "$name (cut in the table of contents)"; fi

restore_check 'a good dump passes the restore check' pass
for query in live-tables live-counts scratch-tables scratch-counts; do
  export FAIL_QUERY="$query"
  restore_check "the restore check fails when its $query query fails" fail
  if ! grep -q "stub: $query failed" "$root/output"; then fail "the $query query was never run"; fi
done
unset FAIL_QUERY

sql 'create table newer as select 1 as id'
restore_check 'the restore check fails when the restore lacks a live table' fail
sql 'drop table newer'

docker stop "$LIVE" >/dev/null
restore_check 'the restore check fails when the live container is stopped' fail

if [ "$failures" -gt 0 ]; then echo "$failures backup checks FAILED" >&2; exit 1; fi
echo 'All backup checks passed'
