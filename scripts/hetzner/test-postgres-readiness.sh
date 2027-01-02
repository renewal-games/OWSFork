#!/usr/bin/env bash
# Run with Bash and Docker Compose v2. The first healthcheck fires after 10s,
# while the temporary, socket-only server is still running this init script.
set -euo pipefail
cd "$(dirname "$0")/../../src"

export COMPOSE_PROJECT_NAME="ows-readiness-$$-$RANDOM"
export DATABASE_PASSWORD=readiness
export DATABASE_CONNECTION_STRING='Host=database;Database=openworldserver;Username=postgres;Password=readiness'
export OWS_MIGRATIONS_BASELINE=false
# Compose needs these to read the file; the broker isn't started.
export RABBITMQ_DEFAULT_USER=readiness RABBITMQ_DEFAULT_PASS=readiness

compose() {
  docker compose --env-file .env.hetzner-dev.example -f docker-compose.hetzner-dev.yml -f - "$@" <<'YAML'
services:
  database:
    ports: !reset []
    configs:
      - source: slow-init
        target: /docker-entrypoint-initdb.d/00-slow-init.sql
  migrations:
    image: !reset null
configs:
  slow-init:
    content: "SELECT pg_sleep(30);"
YAML
}

trap 'compose down --volumes --rmi local' EXIT
compose up --build --exit-code-from migrations migrations
