#!/usr/bin/env bash
# Run the drift check against a fake env file and Docker CLI only.
set -euo pipefail
check="$(cd "$(dirname "$0")" && pwd)/check-db-password-drift.sh"
root="$(mktemp -d)"
trap 'rm -rf "$root"' EXIT
export OWS_SRC_DIR="$root" OWS_ENV_FILE=.env.hetzner-dev
echo 'DATABASE_PASSWORD="current-test-pw"' > "$root/$OWS_ENV_FILE"

cat > "$root/docker" <<'EOF'
#!/usr/bin/env bash
set -eu
case "$1" in
  compose)
    [[ "$*" == *" ps -q "* ]] || exit 3
    service="${!#}"
    if [[ "$service" == owsmanagement && "$*" != *" --profile admin "* ]]; then exit 3; fi
    case "$scenario" in
      ps-error) echo 'current-test-pw' >&2; exit 1 ;;
      stopped) exit 0 ;;
      admin-*) [[ "$service" == owsmanagement ]] || exit 0 ;;
    esac
    echo "$service-id"
    ;;
  inspect)
    case "$scenario" in
      inspect-error) exit 1 ;;
      no-connection) echo 'OTHER=value'; exit 0 ;;
      no-password) echo 'OWSStorageConfig__OWSDBConnectionString=Host=db;'; exit 0 ;;
      stale|admin-stale) pw=expired-test-pw ;;
      *) pw=current-test-pw ;;
    esac
    echo "OWSStorageConfig__OWSDBConnectionString=Host=db;Password=$pw;"
    ;;
  *) exit 3 ;;
esac
EOF
chmod +x "$root/docker"
export PATH="$root:$PATH"

failed=0
expect() {
  local output status=0
  output="$(scenario="$1" bash "$check" 2>&1)" || status=$?
  if [[ "$output" == *-test-pw* ]]; then
    echo "FAIL $1: password printed" >&2
    failed=1
  elif [[ "$status" != "$2" || "$output" != *"$3"* ||
          ( "$status" != 0 && "$output" == *"match .env"* ) ]]; then
    echo "FAIL $1: expected exit $2 and '$3', got exit $status" >&2
    echo "$output" >&2
    failed=1
  else
    echo "ok: $1"
  fi
}

expect ps-error 2 'compose ps'
expect stopped 2 'No running'
expect no-connection 2 'read database password'
expect no-password 2 'read database password'
expect inspect-error 2 'read database password'
expect admin-stale 1 'STALE'
expect admin-match 0 'services checked: 1'
expect match 0 'services checked: 7'
expect stale 1 'STALE'
: > "$root/$OWS_ENV_FILE"
expect missing-env-password 2 'DATABASE_PASSWORD'
exit "$failed"
