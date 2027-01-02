# Upgrade the Hetzner game database from Postgres 14 to 17

Postgres 17 keeps `/var/lib/postgresql/data`, but cannot read a 14 cluster.
Never rebuild the live database on the old volume or use `down -v`. Keep the
old image, Compose file, environment and volume for rollback. The normal
`ows-pg-restore-check` uses the running image and skips ownership and grants.
Use the separate project below to test the new image with the real ACLs.

## Rehearse first

Work as root in Bash on the database host. Check the actual versions, volume,
database size and free space for the source, rehearsal and final clusters,
dumps and index builds. Confirm that `openworldserver` is the only application
database and port 25432 is free. Stop and plan separate restores for any others.
Pause deployments before pulling any changes. Save the current Compose file and
environment for rollback, record the running image **ID** and tag it locally. Verify that
`.env.hetzner-dev` uses `Host=database;Port=5432;Database=openworldserver`
and that its password matches `DATABASE_PASSWORD`. An external host or
published port could send the rehearsal migrator to the live database.

```bash
set -euo pipefail
cd /opt/owsfork/src
live=ows-hetzner-dev-database-1
dc() { docker compose --env-file .env.hetzner-dev -f docker-compose.hetzner-dev.yml "$@"; }
docker inspect -f '{{.Image}} {{json .Mounts}}' "$live"
docker image tag "$(docker inspect -f '{{.Image}}' "$live")" ows-postgres:before-17
docker exec "$live" postgres -V
docker exec "$live" cat /etc/alpine-release
docker exec "$live" psql -U postgres -d openworldserver -c '\l+' -c '\du'
```

The new Compose file also requires RabbitMQ settings that an older `.env.hetzner-dev` lacks.
Before pulling, [add them](rabbitmq.md#before-updating-a-hetzner-checkout):
`RABBITMQ_NODE_HOSTNAME` is the running broker's hostname, and `RABBITMQ_DEFAULT_USER` and
`RABBITMQ_DEFAULT_PASS` stay at its current account. Change them only in the broker's own
cutover. If that is already done, they are set; leave them as they are.

Once the rollback tag and these settings exist, pull the Postgres 17 Dockerfile and Compose changes.

```bash
git pull --ff-only origin main
dc --profile admin config --quiet
broker=$(docker ps -q --filter label=com.docker.compose.project=ows-hetzner-dev --filter label=com.docker.compose.service=messaging)
test "$(dc config --format json | jq -r '.services.messaging.hostname')" = "$(docker inspect -f '{{.Config.Hostname}}' "$broker")"
```

**Stop here if either check fails.** Every later command uses this Compose file, so fix the
settings while the services are still running, before freezing writers.

**Do not run a full `dc up --build` until `POSTGRES_DATA_VOLUME` points to the
restored 17 volume and the cutover is verified.** This applies even if you resume
service on 14 between rehearsal and cutover. The updated checkout would start
17 on the incompatible 14 volume. For compatible app changes during that interval,
use `dc up -d --no-deps --build <service>`. The checkout also moves the broker to
RabbitMQ 4.4. Until the [RabbitMQ cutover](hetzner-dev.md#rabbitmq-39-to-44) is done,
name the services and pass `--no-deps` when restarting them after the database cutover.
Otherwise Compose recreates the broker without draining it.

Drain game traffic and stop all writers including the
admin console, external jobs and PIE purge timer. Record which services and
timers to resume. Wait for running jobs to finish. Leave the source database
running, freeze writes through the comparison and time the procedure.
Prevent scheduled backups from racing the manual backup. Confirm the backup
completed and the off-host copy is available. Use the exact file it reports.

```bash
ows-pg-backup
read -r -p 'Absolute path of this dump: ' dump
test -s "$dump"
project="ows-pg17-$(date -u +%Y%m%d%H%M%S)"
volume="$project-postgres-data"
candidate() {
  COMPOSE_PROJECT_NAME="$project" POSTGRES_DATA_VOLUME="$volume" POSTGRES_HOST_PORT=25432 \
    OWS_MIGRATIONS_BASELINE=false TAG="$project" dc -p "$project" "$@"
}
if docker volume inspect "$volume" >/dev/null 2>&1; then
  echo "Choose a fresh project and volume" >&2
  exit 1
fi
candidate build database migrations
candidate up -d --no-deps --wait database
target=$(candidate ps -q database)
test -n "$target"
test "$(docker inspect -f '{{.Name}}' "$target")" = "/$project-database-1"
test "$(docker inspect -f '{{range .Mounts}}{{if eq .Destination "/var/lib/postgresql/data"}}{{.Name}}{{end}}{{end}}' "$target")" = "$volume"
docker exec "$target" postgres -V | grep -F 'PostgreSQL) 17.'
docker exec "$target" grep -E '^3\.24\.' /etc/alpine-release
```

A single database archive omits cluster roles. Recreate any additional
roles, memberships and tablespaces from the source inventory first.
Set the monitor password interactively to the existing Alloy secret.
The image seeded a new `openworldserver`, so replace it from the maintenance
database. Keep ownership and privileges enabled.

```bash
docker exec "$target" psql -X -v ON_ERROR_STOP=1 -U postgres -d postgres \
  -c 'CREATE ROLE alloy_monitor LOGIN; GRANT pg_monitor TO alloy_monitor'
docker exec -it "$target" psql -U postgres -d postgres -c '\password alloy_monitor'
docker exec -i "$target" pg_restore -U postgres --exit-on-error --clean --if-exists \
  --create -d postgres < "$dump"
bash ../scripts/hetzner/pg-backup/ows-pg-restore-check.sh --compare-container "$target"
docker exec -i "$target" psql -X -v ON_ERROR_STOP=1 -U postgres -d openworldserver <<'SQL'
ANALYZE;
SELECT gen_salt('bf', 12);
SELECT calls, total_exec_time FROM pg_stat_statements WHERE calls > 0 LIMIT 1;
SET ROLE alloy_monitor;
SELECT pg_has_role(current_user, 'pg_monitor', 'MEMBER');
SELECT * FROM mapinstances LIMIT 0;
SELECT mapid, customerguid, zonename FROM maps LIMIT 0;
SELECT worldserverid, customerguid, serverregion FROM worldservers LIMIT 0;
SELECT mapinstanceid FROM charonmapinstance LIMIT 0;
SQL
candidate run --rm --no-deps migrations
candidate run --rm --no-deps migrations
```

The first migrations run names and applies each script the dump lacks, then prints
`Applied N script(s).` Expect only scripts added to the end of
`Databases/Postgres/migration-manifest.txt` since the last deployment. For a stack last
deployed on 2026-12-23 those include `MapReservationAge_2026-12-27.sql` and
`AddSamsaraCharacterSessionExpiry_2026-12-25.sql`. If the dump lacks none, the first
run already prints `Database is up to date.`

Require equal counts, a bcrypt salt, a statistics row, true membership,
successful reads and the second run reporting `Database is up to date.` Stop on any
failure or on an applied script you did not expect. Never baseline to silence a failure.
Resolve schema differences separately and rehearse again. Record the elapsed
time and target volume. Stop the rehearsal with `candidate down`, keep its
volume separate and resume the old services and timers if leaving maintenance.

## Cut over and roll back

1. Repeat the freeze, backup, restore and checks above with a **fresh** project
   and dump. Keep traffic and writers paused. Run `candidate down` without
   deleting the volume. Do not run two servers on the same volume.
2. Stop the old database with `dc stop database`. Set `POSTGRES_DATA_VOLUME`
   in the live `.env.hetzner-dev` to the exact verified value of `$volume`.
   Check the resolved volume name below before starting.
   Compose may warn that the volume was created by the candidate project.
   Do not accept a request to recreate it.

   ```bash
   test "$(dc config --format json | jq -r '.volumes["hetzner-postgres-data"].name')" = "$volume"
   docker volume inspect "$volume" >/dev/null
   dc up -d --build --no-deps --wait database
   docker inspect -f '{{json .Mounts}}' "$live"
   docker exec "$live" postgres -V
   docker exec "$live" psql -U postgres -d openworldserver -c 'SELECT count(*) FROM characters'
   ```

3. Verify the mounted volume, version, table counts and Alloy connection.
   Run `dc run --rm --no-deps --build migrations` with baseline off, then restart
   services behind the maintenance gate with `dc up -d --no-deps --build <service>`,
   Instance Management before any updated launcher. Register and log in, save and reload
   a character, spin up and join a zone and verify the stress report's
   `pg_stat_statements` query returns rows. Run `ows-pg-backup && ows-pg-restore-check`
   on 17 before reopening traffic and resuming timers.
4. If checks fail before accepting writes, stop the new services and database,
   restore the previous Compose file and environment with the original volume,
   set `image: ows-postgres:before-17` on `database` in the rollback file and run
   `dc up -d --no-build --no-deps --wait database`. Services rebuilt in step 3 need
   the new schema on this volume too, so run the migrations command from step 3 again. Verify the
   volume and login before resuming services. Once real writes resume on 17, switching back
   would lose them. Freeze traffic and reconcile those writes before rollback.
