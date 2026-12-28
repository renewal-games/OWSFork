#!/usr/bin/env bash
# Checks what ows-pg-backup and ows-log-archive leave on the off-box copy. Needs bash and rsync: a local folder stands
# in for the Storage Box and docker is a stub. CI runs it. Safe on a configured backup host: the scripts read an empty
# settings file instead of the installed one, and the stubs refuse any dump folder or remote outside the test's own.
set -euo pipefail
export LC_ALL=C # ls and sort must agree on order
here="$(cd "$(dirname "$0")" && pwd)/pg-backup"
root="$(mktemp -d)"
trap 'rm -rf "$root"' EXIT

export TEST_ROOT="$root" REAL_RSYNC="$(command -v rsync)"
export OWS_BACKUP_SETTINGS="$root/settings"
: > "$OWS_BACKUP_SETTINGS"
unset OWS_BACKUP_DISCORD_WEBHOOK_URL

mkdir "$root/bin"
# OWS_BACKUP_DIR is exported, so the stub sees the folder the script uses, even one its settings changed.
cat > "$root/bin/docker" <<'EOF'
#!/usr/bin/env bash
if [[ "$OWS_BACKUP_DIR" != "$TEST_ROOT"/* ]]; then echo "refused: dump into $OWS_BACKUP_DIR" >&2; exit 1; fi
case "$*" in
  *pg_dump*) echo dump ;;
  *pg_restore*) cat > /dev/null ;;
  *) echo "unexpected docker call: $*" >&2; exit 1 ;;
esac
EOF
# The remote is the last argument of every rsync call the scripts make.
cat > "$root/bin/rsync" <<'EOF'
#!/usr/bin/env bash
if [[ "${!#}" != "$TEST_ROOT"/* ]]; then echo "refused: rsync to ${!#}" >&2; exit 1; fi
exec "$REAL_RSYNC" "$@"
EOF
cat > "$root/bin/curl" <<'EOF'
#!/usr/bin/env bash
echo "refused: curl" >&2
exit 1
EOF
chmod +x "$root/bin/docker" "$root/bin/rsync" "$root/bin/curl"
export PATH="$root/bin:$PATH"

# Each check starts with an empty host and an empty remote.
start() {
  test_name="$1"
  rm -rf "$root/local" "$root/remote"
  mkdir "$root/remote"
  export OWS_BACKUP_DIR="$root/local" OWS_BACKUP_REMOTE="$root/remote"
  export OWS_LOG_ARCHIVE_DIR="$root/local" OWS_LOG_ARCHIVE_REMOTE="$root/remote"
  unset OWS_BACKUP_KEEP_DAYS OWS_BACKUP_REMOTE_KEEP_MIN OWS_LOG_ARCHIVE_KEEP_DAYS OWS_LOG_ARCHIVE_REMOTE_KEEP_MIN
}
now="$(date -u '+%F %T UTC')" # fixed, so the same age always gives the same name
dump() { echo "openworldserver-$(date -u -d "$now $1" +%Y%m%dT%H%M%SZ).dump"; }
zip() { echo "$1/zone-logs-$1-$(date -u -d "$now $2" +%Y%m%d).zip"; }
seed() {
  local base="$1" file
  shift
  for file in "$@"; do
    mkdir -p "$(dirname "$base/$file")"
    echo old > "$base/$file"
  done
}
# The remote holds exactly these files.
expect() {
  if ! diff -u <(printf '%s\n' "$@" | sort) <(cd "$root/remote" && find . -type f -printf '%P\n' | sort); then
    echo "FAILED: $test_name (- expected, + on the remote)" >&2
    exit 1
  fi
  echo "ok: $test_name"
}
new_dump() { (cd "$root/local" && ls openworldserver-*.dump | tail -1); }

start 'the first backup on an empty host keeps the older dumps'
old=("$(dump '-20 days')" "$(dump '-2 days')")
seed "$root/remote" "${old[@]}" notes.txt
bash "$here/ows-pg-backup.sh"
expect "${old[@]}" notes.txt "$(new_dump)"

start 'expiry removes only dumps past the limit'
export OWS_BACKUP_REMOTE_KEEP_MIN=2
recent=("$(dump '-13 days')" "$(dump '-2 days')")
other=(notes.txt openworldserver-before-upgrade.dump "$(dump '-30 days').partial" "other/$(dump '-30 days')")
seed "$root/remote" "$(dump '-15 days')" "$(dump '-30 days')" "${recent[@]}" "${other[@]}"
bash "$here/ows-pg-backup.sh"
expect "${recent[@]}" "${other[@]}" "$(new_dump)"

start 'expiry never goes below the minimum'
export OWS_BACKUP_REMOTE_KEEP_MIN=3
kept=("$(dump '-40 days')" "$(dump '-50 days')")
seed "$root/remote" "${kept[@]}" "$(dump '-60 days')" "$(dump '-70 days')"
bash "$here/ows-pg-backup.sh"
expect "${kept[@]}" "$(new_dump)"

start 'the default minimum is KEEP_DAYS of hourly dumps'
export OWS_BACKUP_KEEP_DAYS=1
kept=()
for hour in $(seq 1 23); do kept+=("$(dump "-10 days -$hour hours")"); done
seed "$root/remote" "${kept[@]}" "$(dump '-12 days')"
bash "$here/ows-pg-backup.sh"
expect "${kept[@]}" "$(new_dump)"

start 'a dump the host still has stays on the remote'
export OWS_BACKUP_REMOTE_KEEP_MIN=1
fetched="$(dump '-30 days')"
seed "$root/local" "$fetched"
bash "$here/ows-pg-backup.sh"
expect "$fetched" "$(new_dump)"

start 'a bad minimum fails and deletes nothing'
export OWS_BACKUP_REMOTE_KEEP_MIN=none
seed "$root/remote" "$(dump '-30 days')"
if bash "$here/ows-pg-backup.sh"; then echo "FAILED: $test_name (exit 0)" >&2; exit 1; fi
expect "$(dump '-30 days')" "$(new_dump)"

start 'the first log archive on an empty host keeps the older logs'
old=("$(zip host-a '-100 days')" "$(zip host-a '-2 days')" "$(zip host-b '-3 days')")
seed "$root/remote" "${old[@]}" host-a/notes.txt
seed "$root/local" "$(zip host-a '-1 day')"
bash "$here/ows-log-archive.sh"
expect "${old[@]}" host-a/notes.txt "$(zip host-a '-1 day')"

start 'expiry removes only logs past the limit, down to the minimum'
export OWS_LOG_ARCHIVE_REMOTE_KEEP_MIN=3
kept=("$(zip host-a '-89 days')" "$(zip host-b '-95 days')")
other=(host-a/notes.txt host-c/notes.txt)
seed "$root/remote" "${kept[@]}" "${other[@]}" \
  "$(zip host-a '-100 days')" "$(zip host-b '-101 days')" "$(zip host-c '-102 days')"
seed "$root/local" "$(zip host-a '-1 day')" "$(zip host-a '-120 days')"
bash "$here/ows-log-archive.sh"
expect "${kept[@]}" "${other[@]}" "$(zip host-a '-1 day')"

echo 'All off-box checks passed'
