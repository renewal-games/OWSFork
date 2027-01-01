#!/usr/bin/env bash
# Detect OWS services running with a stale Postgres password.
#
# Long-running containers keep working on their old pooled DB credentials even after
# .env.hetzner-dev is rotated; the mismatch only surfaces when a reconnect is forced
# (e.g. the database container is recreated), showing up as
#   Npgsql 28P01: password authentication failed for user "postgres"
# and, for owspublicapi, as "login service unavailable".
#
# This compares each running container's DB-connection-string password to the value
# currently in .env.hetzner-dev. Exit 1 for drift, 2 if the check could not be completed.
#
# Usage (from the repo `src/` dir on the dev server):
#   ./scripts/hetzner/check-db-password-drift.sh
set -euo pipefail

SRC_DIR="${OWS_SRC_DIR:-/opt/owsfork/src}"
ENV_FILE="${OWS_ENV_FILE:-.env.hetzner-dev}"
COMPOSE_FILE="${OWS_COMPOSE_FILE:-docker-compose.hetzner-dev.yml}"
SERVICES=(owspublicapi owscharacterpersistence owsinstancemanagement owsglobaldata owschat owsparty owsmanagement)

cd "$SRC_DIR" || exit 2
DC=(docker compose --env-file "$ENV_FILE" -f "$COMPOSE_FILE" --profile admin)

if [ ! -f "$ENV_FILE" ]; then echo "!! $ENV_FILE not found in $SRC_DIR" >&2; exit 2; fi

if ! FILEPW="$(grep -m1 '^DATABASE_PASSWORD=' "$ENV_FILE" | cut -d= -f2- | tr -d '"')" || [ -z "$FILEPW" ]; then
  echo "!! DATABASE_PASSWORD missing or unreadable in $ENV_FILE" >&2
  exit 2
fi

drift=0
checked=0
for svc in "${SERVICES[@]}"; do
  if ! cid="$("${DC[@]}" ps -q "$svc" 2>/dev/null)"; then
    echo "!! docker compose ps failed for $svc" >&2
    exit 2
  fi
  if [ -z "$cid" ]; then printf '%-26s %s\n' "$svc" "not running"; continue; fi
  if ! cpw="$(docker inspect "$cid" --format '{{range .Config.Env}}{{println .}}{{end}}' 2>/dev/null \
        | grep -i 'OWSDBConnectionString=' \
        | sed -n 's/.*[Pp]assword=\([^;"]*\).*/\1/p')" || [ -z "$cpw" ]; then
    echo "!! Cannot read database password for $svc" >&2
    exit 2
  fi
  checked=$((checked + 1))
  if [ "$cpw" = "$FILEPW" ]; then
    printf '%-26s %s\n' "$svc" "OK"
  else
    printf '%-26s %s\n' "$svc" "STALE"
    drift=1
  fi
done

if [ "$checked" -eq 0 ]; then
  echo "!! No running services found. No database passwords checked." >&2
  exit 2
fi
if [ "$drift" -ne 0 ]; then
  echo
  echo "Drift found. Recreate the stale service(s) with the current env (DB left alone):"
  echo "  ${DC[*]} up -d --no-deps --force-recreate <service>"
  exit 1
fi
echo
echo "All checked passwords match $ENV_FILE (services checked: $checked)."
