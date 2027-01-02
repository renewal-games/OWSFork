# Hetzner Dev Hosting

This profile hosts a lean OWS backend for dev/testing while Unreal Engine runs locally.
It is an add-on deployment configuration only; it does not change the base OWS API code.

## What Runs

- OWSPublicAPI
- OWSCharacterPersistence
- OWSInstanceManagement
- OWSGlobalData
- OWSChat
- OWSParty
- Postgres
- RabbitMQ

- OWSManagement (admin console) — **opt-in**, see below

The profile intentionally omits ELK, OWSGuild, OWSActionHouse, and UE dedicated servers.

## Recommended Host

Use a 4 GB Hetzner cloud server for the first pass. Add a 2 GB swapfile on small hosts:

```bash
sudo fallocate -l 2G /swapfile
sudo chmod 600 /swapfile
sudo mkswap /swapfile
sudo swapon /swapfile
echo '/swapfile none swap sw 0 0' | sudo tee -a /etc/fstab
```

## Current Dev Server

SSH from Windows:

```powershell
ssh -F NUL -i $env:USERPROFILE\.ssh\id_ed25519_codex_20260509 root@87.99.150.89
```

The repo is checked out at:

```bash
cd /opt/owsfork/src
```

Check the running stack:

```bash
docker compose --env-file .env.hetzner-dev -f docker-compose.hetzner-dev.yml ps
```

## Deploy

From `src/`:

```bash
cp .env.hetzner-dev.example .env.hetzner-dev
```

Edit `.env.hetzner-dev` and set a unique Postgres password. Keep
`DATABASE_CONNECTION_STRING` in sync with `DATABASE_PASSWORD`.

Set `RABBITMQ_DEFAULT_USER` and a unique `RABBITMQ_DEFAULT_PASS` in `.env.hetzner-dev`;
Compose refuses to start without both. The application account has no management tags
and can access only launcher exchanges and queues. Broker ports are loopback-only
(Docker Engine 28.0.0 or newer; older engines need a host firewall rule).

Also set `RABBITMQ_NODE_HOSTNAME`, which fixes the broker's node name and so its data
directory in the volume. Use `ows-rabbitmq` on a new volume.

- **Existing 3.9 broker:** [drain launcher commands before updating](#rabbitmq-39-to-44).
  4.4 starts on a new volume.
- **Existing 4.4 broker (`-v4` volume) with the `dev` account:**
  [drain it and replace the account](rabbitmq.md#existing-volumes).

On an existing stack, do [this check](rabbitmq.md#before-updating-a-hetzner-checkout) before
pulling. Without `RABBITMQ_NODE_HOSTNAME` every Compose command fails.

Additional env vars for production hardening (set in `.env.hetzner-dev`):

- `OWS_SAMSARA_SERVICE_KEY` — server-to-server key for every CharacterPersistence `/api`
  route except `System/Status`, and the InstanceManagement endpoints that spin up, shut down
  and reap zone instances. **Required outside Development**: the API fails closed (401) when
  unset. Set the same value in the environment of the machine running the instance launcher
  and the UE dedicated servers (both read the same variable and send it as
  `X-Samsara-Service-Key`). A UE editor or local zone server pointed at this backend through
  the tunnel needs it too, or its character loads and saves get 401s.
- `OWS_REQUIRE_SERVICE_KEY` — when not `false`, every InstanceManagement `/api` route needs
  `X-Samsara-Service-Key`; `X-CustomerGUID` only names the tenant. The code default is
  required outside Development; this profile ships `false` until the UE zone server sends the
  key on its InstanceManagement calls. A wrong key is rejected in both modes. The endpoints
  that spin up, shut down and reap zone instances (and `Zones/AddZone`) need the key even when
  this is `false`. CharacterPersistence doesn't read this setting.
- `OWS_PUBLIC_API_DOMAIN` / `OWS_GLOBAL_DATA_DOMAIN` — hostnames for the built-in
  Caddy TLS proxy (e.g. `api.example.com`). Point A records at this host before
  first start; Caddy provisions Let's Encrypt certificates automatically. When
  unset, the proxy boots with `.localhost` placeholders and internal certs.
- `OWS_MIGRATIONS_BASELINE` — see Database Migrations below.
- `OWS_DB_MAX_POOL_SIZE` / `OWS_DB_MIN_POOL_SIZE` — per-service Npgsql pool bounds. Six
  services share one Postgres (`max_connections=40`), so the default cap is 5 (6×5=30).
  Raise once Postgres has more connections or PgBouncer is in front.
- `UserSessionCacheValkeyPassword` / `OWS_SESSION_CACHE_ENABLED` — the Valkey session cache
  (loopback-bound `usersessioncache` service). OWSPublicAPI reads sessions through it with a
  short TTL and DB fallback; a Valkey outage degrades to Postgres via a circuit breaker, so
  auth never depends on the cache. Set `OWS_SESSION_CACHE_ENABLED=false` to bypass it.
- `OWS_GRPC_MAX_CONNECTIONS` / `OWS_GRPC_MSGS_PER_WINDOW` / `OWS_GRPC_RATE_WINDOW_SECONDS` —
  Chat/Party connection cap and per-connection message rate limit (always enforced).
- `OWS_GRPC_REQUIRE_SESSION_AUTH` — gRPC session validation, on unless set to `false`. With it off,
  a caller can chat or act in parties as any character, and Chat and Party log
  `grpc_session_auth_disabled` at startup outside Development. Set `false` only to roll back a
  client build that sends no `customerguid`/`usersessionguid` gRPC metadata. See
  `docs/hosting/scaling-roadmap.md` (4.1).

**Existing Postgres 14 volume?** Follow the [Postgres 17 upgrade](postgres-17.md) before
rebuilding or recreating the database. A major upgrade requires a dump and restore.

Start the lean stack:

```bash
docker compose --env-file .env.hetzner-dev -f docker-compose.hetzner-dev.yml up --build -d
```

Check status and logs:

```bash
docker compose --env-file .env.hetzner-dev -f docker-compose.hetzner-dev.yml ps
docker compose --env-file .env.hetzner-dev -f docker-compose.hetzner-dev.yml logs -f owspublicapi
```

## Admin Console (Samsara Management)

`owsmanagement` serves Samsara Management, the staff console: a REST API plus a Vue SPA. Pages:

| Page | What it shows and does |
| --- | --- |
| Overview | Players online, zones up, today's logins and new characters, 24 h signals (failed saves, rejected requests, large juri changes, zone crashes, duplicate items), each zone server's heartbeat load and build; maintenance, rate event, player cap, players in line, open reports |
| Players | Search accounts and characters; account page (sanctions, notes, logins, role); character page (items with refine and cards, ledger of game events, chat, quests, trades and trade partners, reports, zone commands, stats, a Sentry search link, restore from backup) |
| Moderation | Player reports (with the chat around them), active bans and mutes, in-game staff commands, chat search |
| Economy | Juri held and its flows by source, item census, possible duplicates, player shop health, trade pairs and one-way trades, drop rates against the configured chance |
| Insight | New players by signup day (level 5 and 10, day 1 and day 7 return), where new characters stopped, quest funnel, outliers |
| World | Broadcast to every zone, message of the day, logins open or closed, scheduled maintenance, rate event, player cap, live map, region status, instances, zone config |
| Audit, System | `AuditLog` with filters; service health, newest backup, migrations |

**Sign-in.** Staff sign in through Steam (OpenID 2.0, checked with Steam's `check_authentication`). The Steam ID must
match `Users.SteamId` of an account whose `Users.Role` is Moderator, GameMaster or Admin; the role is re-read every
60 s. Actions follow the in-game command roles: Moderator reads everything, kicks, warns, mutes and adds notes;
GameMaster also gives items and juri, unsticks and broadcasts; Admin also bans, sets roles, closes logins, stops
instances and edits zones. Every write needs the `X-Samsara-Console` header and writes an `admin_change` audit row
with the staff member's name and Steam ID.

**Bans and mutes** live in `AccountSanctions`, on the account. PublicAPI refuses a banned login (Steam and
password) and `GetServerToConnectTo`; OWSChat drops a muted sender's messages, refuses a banned account's stream and
closes an open one within about 30 s of the ban (all need `OWS_GRPC_REQUIRE_SESSION_AUTH`).
The in-game `/ban`, `/mute` and `/warn` write the same table through CharacterPersistence `api/Sanctions`.

**Zone commands.** Kick, mute, warn, announce, unstuck and gifts go into `ZoneCommands`. Each zone server picks up
its own, and those for characters online on it, every 5 s through CharacterPersistence `api/ZoneSync` (service key),
which also takes the zone's game events into `GameEvents` and returns the message of the day. A gift is delivered at
most once: if its zone stops before reporting, the console marks it unconfirmed, and staff check the ledger before
giving it again.

**Switches** (`ConsoleSettings`): `motd`, `logins_open` (`false` refuses logins below Moderator, and registration) and
`region_status:<Region>`, which overrides that region's status on the login screen's server list.

**Reports.** Any player types `/report <name> <reason>` (or clicks a name in chat). The zone posts it to
CharacterPersistence `api/Reports/Add` with both positions; the backend copies the last 10 minutes of both players'
chat into `PlayerReports`. One report a minute and five an hour per player in game, 20 a day on the backend.

**Live operations** (`ConsoleSettings`, returned by every `ZoneSync`):
- `maintenance` `{StartsAt, Message}`: zones warn at 15, 5 and 1 minutes and kick players below Moderator at the
  start; from then `LoginGate` refuses logins and first entries below Moderator. "End maintenance" deletes it.
- `rate_event` `{Name, Exp, Drop, StartsAt, EndsAt}`: zones scale kill EXP and drop chances (1 to 5, drops capped at
  100%) and announce the start and end.
- `player_cap`: above 0, a first entry below Moderator waits in `LoginQueue` while the players in the world plus the
  live entries ahead reach the cap. The game asks again every 5 s; an entry not asked about for 30 s drops out; a
  character that left in the last 90 s skips the line. Zone changes are never held.

Zones also send their players' positions (`LivePositions`, the World page's map) and, every 5 minutes, loot roll
counts per mob (`loot_stats` events, the Economy page's drop check). Map images are the minimap bakes, exported from
the editor into `src/OWSManagement/wwwroot/public/maps/` with `maps.json`; a map without one shows a grid.

**Staff alerts.** CharacterPersistence checks every 60 s and posts to `OWS_STAFF_DISCORD_WEBHOOK_URL` (unset = off):
new reports, bans and unbans, large juri gifts and any item gift, new duplicate items, unexpected zone exits, more
than 5 failed saves in 10 minutes, and maintenance and rate events starting and ending. One message per check;
cursors in `ConsoleSettings` (`alerts_cursor:<kind>`) keep a restart from posting again. The box uses the ops webhook
of the backup scripts; copy it without printing it, then recreate `owscharacterpersistence`:

```bash
. /etc/default/ows-pg-backup && grep -q '^OWS_STAFF_DISCORD_WEBHOOK_URL=' src/.env.hetzner-dev \
  || printf '\nOWS_STAFF_DISCORD_WEBHOOK_URL=%s\n' "$OWS_BACKUP_DISCORD_WEBHOOK_URL" >> src/.env.hetzner-dev
```

**Restore a character** (Admin, character page). The console writes `/var/lib/ows-staging/request.json`;
`ows-staging.path` runs `ows-stage-backup`, which loads that hourly dump into the container `ows-staging-db`
(compose network, no published port, 384 MB) and removes it after 2 hours. The console then shows what differs and,
with the character offline and its name typed, copies its rows from staging in one transaction. Install once:
`scripts/hetzner/install-staging.sh`, then `admin-console.sh rebuild`.

**Retention**: `PurgeSamsaraLogs()` (run by `ows-pie-purge.timer`) keeps game events 180 days, chat 30 days and
finished zone commands 30 days, and clears login queue entries and live positions older than a day.

It sits behind the `admin` compose profile, so a plain `up -d` never starts it: the other services already reserve
3328 MB of a 4 GB host. It binds `127.0.0.1`; staff reach it through the SSH tunnel, or over HTTPS at
`https://87-99-150-89.sslip.io` while the Caddy proxy runs (`OWS_CONSOLE_DOMAIN=87-99-150-89.sslip.io` in
`.env.hetzner-dev`, then `$C --profile tls up -d --no-deps proxy`). Caddy gets a Let's Encrypt certificate for the
name and passes `X-Forwarded-Proto`, so the Steam return URL is the HTTPS one. Optional `.env.hetzner-dev` keys: `OWS_CUSTOMER_GUID` (else the only `Customers` row),
`OWS_GRAFANA_URL` and `OWS_SENTRY_URL` (links on the System page).

The System page shows the commit that `admin-console.sh` recorded in the console image at build time
(`OWS_GIT_COMMIT`), or `unknown` if the image has no revision. After a pull, `admin-console.sh up` reuses
the existing image. Run `admin-console.sh rebuild` to build and start the new version.

From your Windows PC — starts it, tunnels, opens the browser, and stops it again on Ctrl+C.
Double-click one of these in `scripts/hetzner/`:

```text
Update-AdminConsole.cmd     first run, and after pushing any console change
Start-AdminConsole.cmd      every time after that
```

Both wrap `Start-AdminConsole.ps1` and pass extra arguments through
(`-KeepRunning`, `-Port`, `-Server`, `-User`, `-KeyPath`, `-NoBrowser`).

Or drive it from the box directly:

```bash
./scripts/hetzner/admin-console.sh up       # start (never touches the database container)
./scripts/hetzner/admin-console.sh rebuild  # rebuild from current source, then start
./scripts/hetzner/admin-console.sh status
./scripts/hetzner/admin-console.sh down
```

Then tunnel by hand if you are not using the PowerShell helper:

```bash
ssh -L 44410:127.0.0.1:44410 root@SERVER_IP
# open http://localhost:44410 and sign in through Steam
```

Optional `.env.hetzner-dev` keys: `OWS_MANAGEMENT_HOST_PORT` (default 44410) and
`OWS_MANAGEMENT_MEM_LIMIT` (default 256m).

## Database Migrations

Schema scripts are applied automatically by the `migrations` service (DbUp) before the
API services start. It runs the scripts listed in `Databases/Postgres/migration-manifest.txt`
top to bottom, journaling each in the `schemaversions` table so every script runs exactly
once. Append new scripts to the bottom of the manifest; never reorder applied entries.

**One-time adoption on a database that already has the schema** (i.e. the current dev
server): the migrator refuses to run against an existing schema with no journal. Baseline
it once, marking every manifest script as applied without executing anything:

```bash
OWS_MIGRATIONS_BASELINE=true docker compose --env-file .env.hetzner-dev \
  -f docker-compose.hetzner-dev.yml run --rm migrations
```

After that, plain `up` runs pending migrations automatically. To apply migrations
manually without starting anything else:

```bash
docker compose --env-file .env.hetzner-dev -f docker-compose.hetzner-dev.yml run --rm migrations
```

## RabbitMQ 3.9 to 4.4

Do this once **before the first Compose update** on an existing stack. Both stacks
start 4.4 with an empty volume. Never point it at 3.9 data or run `down -v`.
A confirmed command can still be waiting for a launcher to acknowledge it.
The ten-minute queue expiry does not guarantee delivery.

The same checkout also moves the database to Postgres 17. On a Postgres 14 volume,
tag the running database image as the [Postgres 17 upgrade](postgres-17.md) describes
before updating the checkout. The two cutovers can run in either order. If Postgres goes
first, its runbook pulls this checkout while 3.9 is still running, so the
[broker settings](rabbitmq.md#before-updating-a-hetzner-checkout) must be in place before
that pull. Until both are done, name the services and pass `--no-deps` on every `up`.
Otherwise Compose can recreate the database or broker before its own cutover.

From `src/`, use the current deployment's Compose files and environment. For
local development substitute your usual Compose command for `dc` below.

```bash
dc() { docker compose --env-file .env.hetzner-dev -f docker-compose.hetzner-dev.yml "$@"; }
dc exec messaging rabbitmqctl version
```

1. Block new joins and administrative commands. Wait for in-flight joins and
   active zones to finish. Stopping a launcher stops its tracked zone servers.
2. Stop the command sources with `dc --profile admin stop owspublicapi owsmanagement`.
   **Keep Instance Management, the broker and the launchers running.** Launchers
   need Instance Management to validate a spin-up and to finish a shutdown. Without it,
   spin-ups requeue forever, and shutdowns are acknowledged with their cleanup undone. Run
   `dc exec messaging rabbitmqctl list_queues name consumers messages_ready messages_unacknowledged`.
   **Abort if either message count stays nonzero** or an expected consumer is missing.
   Resolve pending work on 3.9 before proceeding.
3. Stop the launchers gracefully (Ctrl+C or a normal service stop, not a kill) while
   Instance Management is still reachable. Each one clears its World Server's state on
   exit. Empty queues and a clean launcher log do not prove that worked, so check the database:

   ```bash
   dc exec database psql -U postgres -d openworldserver \
     -c 'SELECT worldserverid, serverstatus FROM worldservers' \
     -c 'SELECT mapinstanceid, worldserverid, status FROM mapinstances'
   ```

   Every stopped launcher's World Server must have `serverstatus` 0 and no map instances.
   If not, start that launcher again and repeat from step 2.
4. Stop Instance Management with `dc stop owsinstancemanagement` and recheck both
   message counts promptly, before the unused queues expire. If either is nonzero, start
   Instance Management and the launchers again and repeat from step 2. Otherwise stop
   `messaging`. Keep the old revision and volume for rollback. Update the checkout. The new
   volume adds `-v4` to `<project>-rabbitmq-data` (local development uses
   `ows2-messaging-v4`). Check that it is unused before starting the new broker.
   Set the [broker credentials](rabbitmq.md#credentials) the new Compose files require:
   a new `RABBITMQ_DEFAULT_USER` (not `dev`) and `RABBITMQ_DEFAULT_PASS`, and on Hetzner
   `RABBITMQ_NODE_HOSTNAME=ows-rabbitmq`. Replace any values kept for the 3.9 broker. The new
   volume creates that account on first start.
5. Run `dc up -d --no-deps messaging`. Check `dc logs messaging` for startup
   errors and verify `dc exec messaging rabbitmq-diagnostics -q server_version`
   reports 4.4.2. Then apply the new checkout's migrations, which `--no-deps` skips on
   `up`. They run against whichever database is live, Postgres 14 included if that
   cutover has not happened yet:

   ```bash
   OWS_MIGRATIONS_BASELINE=false dc run --rm --no-deps --build migrations
   ```

   Require exit code zero with `Applied N script(s).` or `Database is up to date.` before
   starting any service. Every script up to `AddCharacterSaveOrders_2027-01-01.sql`
   runs on 14; check any later one first. The local development Compose file has no
   `migrations` service, so run the `OWSDatabaseMigrations` project against that database.

   Now rebuild the app services. Without `--build`, Compose starts the images built from
   the old checkout. Update Instance Management before the launchers: a newer launcher
   calls endpoints an older one lacks, then drops the spin-up and the zone never starts.

   ```bash
   dc up -d --no-deps --build owsinstancemanagement
   dc up -d --no-deps --build owscharacterpersistence owsglobaldata owschat owsparty
   ```

   Update the launchers to the same revision, give them the
   [new broker credentials](rabbitmq.md#host-launchers-and-apis) and start them. Verify
   `dc exec messaging rabbitmqctl list_queues name consumers` shows exactly one
   consumer per World Server on both `ows.serverspinup.<id>.launcher` and
   `ows.servershutdown.<id>.launcher`. Run
   `dc exec messaging rabbitmq-diagnostics check_if_any_deprecated_features_are_used`
   and require exit code zero.
6. Start Public API with `dc up -d --no-deps --build owspublicapi` and traffic still
   restricted. Use `GetServerToConnectTo` to start a new zone, verify status 2
   within 90 seconds and confirm its idle shutdown completes before reopening joins.
   If you use the admin console, start it with
   `dc --profile admin up -d --no-deps --build owsmanagement`.

For rollback, drain 4.4 with steps 1 to 4 in the same order: Instance Management stops
only after the launchers have. Instead of updating the checkout, restore only the previous
`messaging` image and RabbitMQ volume name in the Compose files. Restoring the whole
older file could point the database back at its Postgres 14 volume. Then follow steps 5
and 6, expecting version 3.9.0 on its original volume. Skip the deprecated features
check, which 3.9 does not have. The app services and launchers stay on the new revision,
so leave the applied migrations in place.

They also keep the new broker credentials. On Hetzner the new node hostname gives 3.9 an
empty database on its original volume, and it creates that account there. In local
development the hostname is unchanged and the volume only has the `dev` account, so
[add the new one](rabbitmq.md#existing-volumes) (its step 5) before starting the services.

## Updating The Server

The server should usually follow `origin/main`.

> **Still using a Postgres 14 volume? Stop before the commands below.**
> Follow the [Postgres 17 upgrade](postgres-17.md) to tag the running image before pulling.
> A full `up --build` would start Postgres 17 on the incompatible 14 volume and take the backend offline.
> Until the cutover is verified, including between rehearsal and cutover, deploy only compatible
> app changes with `up -d --no-deps --build <service>` using the same Compose file and environment.
>
> **Still using a RabbitMQ 3.9 broker?** Complete the [RabbitMQ cutover](#rabbitmq-39-to-44) first.
> A full `up` would replace the broker without draining launcher commands.
>
> **Broker on 4.4 still using the `dev` account?** Follow [Existing volumes](rabbitmq.md#existing-volumes)
> instead of the commands below. Until `RABBITMQ_NODE_HOSTNAME` and both credentials are set, every
> Compose command on the new checkout stops with an error, including the ones
> `scripts/hetzner/admin-console.sh` runs.

```bash
cd /opt/owsfork/src
git fetch origin
git pull --ff-only origin main
docker compose --env-file .env.hetzner-dev -f docker-compose.hetzner-dev.yml up --build -d
```

Keep `.env.hetzner-dev` local to the server. Do not commit it.

Region routing (`Users.PreferredServerRegion` / `WorldServers.ServerRegion`) touches OWSData SQL
and adds two columns, so it deploys as schema-first, then only the two services that execute the
changed code:

```bash
docker compose --env-file .env.hetzner-dev -f docker-compose.hetzner-dev.yml run --rm migrations
docker compose --env-file .env.hetzner-dev -f docker-compose.hetzner-dev.yml up -d --no-deps --build owspublicapi owsinstancemanagement
```

Zone server load (`AddMapInstanceServerStats`: five nullable `mapinstances` columns that
`UpdateNumberOfPlayersSQL` writes) deploys the same way, with the console rebuilt if it is in use:
migrations, then `up -d --no-deps --build owspublicapi owsinstancemanagement`, then
`./scripts/hetzner/admin-console.sh rebuild`. Zone servers from before it send no stats (the columns
stay NULL), and a launcher from before it never reports exits.

The `WorldServers.ServerRegion` column default covers the window between the two commands, in
which an `owsinstancemanagement` image predating the change can still register a launcher. The
`OWS_SERVER_SEA_*` keys below control the second entry of the login screen's server list; editing
them needs `up -d --no-deps --force-recreate owspublicapi` (no rebuild). See
`docs/hosting/thailand-demo.md`.

> **CAUTION — a full `up --build` also recreates the `database` container.**
> During the [Postgres 17 upgrade](postgres-17.md), avoid a full `up --build` until
> `POSTGRES_DATA_VOLUME` points to the restored volume and the cutover is verified.
> Use `up -d --no-deps --build <service>` for compatible app changes in the meantime.
>
> The `database` service has a `build:` context, so a full rebuild **recreates** it, which
> severs every service's live Postgres connection pool. On reconnect, any service still
> holding a **stale DB password** (e.g. `.env.hetzner-dev` was rotated but that container
> was never recreated) fails with `Npgsql 28P01: password authentication failed for user
> "postgres"` — which surfaces to players as **"login service unavailable"** from
> `owspublicapi`. This is a latent trap: a long-running container keeps working on its old
> pooled credentials until something forces a reconnect.
>
> Safer patterns:
> - **App-code change only (no DB image change):** rebuild just that service and don't touch
>   the DB — `... up -d --no-deps --build <service>`.
> - **After any DB restart/recreate:** force every app service to reconnect with the current
>   env — `... up -d --no-deps --force-recreate owspublicapi owscharacterpersistence owsinstancemanagement owsglobaldata owschat owsparty`.
>   If the admin console was running, also run `... --profile admin up -d --no-deps --force-recreate owsmanagement`.
> - **Verify no drift first:** run `scripts/hetzner/check-db-password-drift.sh`. It compares running
>   services (including `owsmanagement`) against `.env.hetzner-dev` and skips stopped services.
>   Exit 0 reports how many matched. Exit 1 means drift. Exit 2 means the check failed or
>   no services were running. A green `docker compose exec
>   database psql -U postgres` does NOT prove network creds are valid — that path uses local
>   trust auth and never checks the password.

## Troubleshooting

### "Login service unavailable" / `owspublicapi` returns HTTP 500

Check its logs for a Postgres auth error:

```bash
docker compose --env-file .env.hetzner-dev -f docker-compose.hetzner-dev.yml logs --tail=40 owspublicapi | grep -i 28P01
```

If present, a container is on a stale DB password (see the CAUTION above). Fix by recreating
it with the current env (DB left alone):

```bash
docker compose --env-file .env.hetzner-dev -f docker-compose.hetzner-dev.yml up -d --no-deps --force-recreate owspublicapi
```

Then confirm: a request to `/api/Users/GetServerToConnectTo` returns 400 (business error), not
500 (DB error), and the logs show a clean start with no `28P01`.

### Idle zone servers never shut down / port 7778 reused

Zone (dedicated) server processes run on the **dev PC**, not this box; the launcher decides to
shut them down from the `mapinstances` rows in this DB. Symptoms of a leak: `mapinstances` is
empty (or has stale rows) while `SamsaraSagaServer.exe` processes keep running, and every new
instance is assigned the base port (`StartingInstancePort`, 7778) because the port is derived
from existing rows — so fresh servers collide on 7778 with a lingering one and die.

Inspect from this box:

```bash
docker compose --env-file .env.hetzner-dev -f docker-compose.hetzner-dev.yml exec -T database \
  psql -U postgres -d openworldserver -c \
  "SELECT mapinstanceid, mapid, port, status, numberofreportedplayers, lastserveremptydate, lastupdatefromserver FROM mapinstances ORDER BY mapinstanceid;"
```

On the dev PC, list/kill orphaned processes (verify no player connections first — an idle
server's only established connection is outbound to the Party gRPC service on `:44364`):

```powershell
Get-CimInstance Win32_Process -Filter "Name='SamsaraSagaServer.exe'" | Select ProcessId, CommandLine
# after confirming zero inbound player connections:
Stop-Process -Id <pid> -Force
```

## Public Endpoints

There are two exposure modes, controlled by `OWS_API_BIND` and the `tls` compose profile.

**Current mode — direct IP access (no TLS).** `OWS_API_BIND=0.0.0.0`, deployed without the
`tls` profile (Caddy does not start). The client-facing APIs are served directly:

- Public API: `http://SERVER_IP:44302` (still rate-limited per client IP; `/api/Users` tighter)

The Public API keys its rate limit on the socket peer. It honours `X-Forwarded-For` only from the Caddy proxy's
fixed address on the `proxy` compose network (`OWS_PROXY_IP`, default `10.253.253.2`), so a direct client cannot
pick a fresh rate-limit bucket by sending the header. Password logins also back off per account: after 5 wrong
passwords for one email within an hour, that email is refused for 30 seconds, doubling with each further failure
up to 15 minutes (`LoginFailures` table; a successful login clears it).
- Global Data API: `http://SERVER_IP:44325`
- Party REST/gRPC: `http://SERVER_IP:44306` / `SERVER_IP:44364`
- Chat gRPC: `SERVER_IP:50051`

Character Persistence and Instance Management stay bound to `127.0.0.1` (SSH-tunnel only), as
before. Postgres, RabbitMQ, and Valkey are loopback-only.

Those four, plus SSH, are the allow list, plus 80 and 443 while the Caddy proxy serves the console. After a compose
or host change, this must print exactly `22 44302 44306 44325 44364 50051` (`22 80 443 ...` with the proxy):

```bash
ss -tlnH | awk '$4 !~ /^(127\.|\[::1\])/ {sub(/.*:/, "", $4); print $4}' | sort -un | tr '\n' ' '
```

Chat and Party gRPC read the caller's session from call metadata (`customerguid`, `usersessionguid`).
Session auth is on by default: a stream must name a live session and speaks as that session's selected
character; a game client that sends no session loses chat. When rolling it out on a box whose
`.env.hetzner-dev` still says `OWS_GRPC_REQUIRE_SESSION_AUTH=false`, set it to `true` (or delete the line)
once the live Steam build sends the session (the client keeps it on the game instance from login), watch
the `grpc_session_rejected` alert, then rebuild and recreate both services:

```bash
cd /opt/owsfork/src
docker compose --env-file .env.hetzner-dev -f docker-compose.hetzner-dev.yml up -d --no-deps --build owschat owsparty
```

> **TODO — move to HTTPS via domains.** This box currently serves plaintext over IP because no
> domains/DNS are set up. To switch: set `OWS_PUBLIC_API_DOMAIN`/`OWS_GLOBAL_DATA_DOMAIN`, point
> their A-records at this host, set `OWS_API_BIND=127.0.0.1`, and deploy with `--profile tls`.
> Caddy (`src/.docker/caddy/Caddyfile`) then terminates Let's Encrypt TLS in front of the APIs
> and the UE client/launcher config moves from `http://SERVER_IP:port` to the `https://` domains.
> Chat gRPC (`:50051`) is direct in both modes; fronting it with TLS is a further follow-up.

## Logging

This profile does not run ELK. The OWS API services write one JSON object per line to stdout
(Serilog `RenderedCompactJsonFormatter`): `@t` is the time, `@m` the message, `@l` the level, and
`Application` names the service. `@l` is absent on Information events, so treat a missing `@l` as
Information. Only the one-shot `migrations` job still writes plain text. Docker rotates
each container's log at 10 MB and keeps 5 files (`x-logging` in the compose file).

Event lines to filter on (the first word of `@m`; the named values are also top-level JSON fields):

- `owspublicapi`: `user_login` (`Method` steam or password, `Result` ok / refused / steam_rejected / banned /
  unavailable, `SteamId`, `PersonaName`, `UserSessionGuid`; no email), `user_logout` (`UserSessionGuid`), and
  `zone_join` (`CharacterName`, `ZoneName`, `MapInstanceId`, `Port`) for every successful
  `GetServerToConnectTo`, so a login and each later zone travel. In Grafana:
  `{service="owspublicapi"} |= "user_login" | json`.
- `owsinstancemanagement`: `zone_process_exited` (`ZoneInstanceId`, `MapName`, `Port`, `ExitCode`, `Expected`),
  reported by the launcher when a zone server process it started exits. `Expected` is true when the
  instance's row was already shutting down (status 3) or gone, as every deliberate stop does first; an
  unexpected exit (a crash, or a kill by hand) logs at Warning.

Use Docker logs for hosted dev:

```bash
docker compose --env-file .env.hetzner-dev -f docker-compose.hetzner-dev.yml logs -f
```

Zone server logs: the launcher replaces `{zoneinstanceid}` and `{port}` in
`OWSInstanceLauncherOptions.OtherCustomFlags`, so `-AbsLog=<dir>/UEServer-{zoneinstanceid}-{port}.log`
gives each zone instance its own file. Alloy on the zone host ships part of each file (Zone hosts, below).

### Audit log

`AuditLog` in the game database is the permanent record of who did what; Loki keeps logs about 14 days. The
services only add rows. Columns: `CreateDate`, `Source`, `Actor`, `Action`, `Target`, `Detail` (a JSON object
whose shape depends on `Action`), and `ClientIP`, which only the admin console fills: no player IP is stored.

| Source | Action | Actor | Target | Detail |
| --- | --- | --- | --- | --- |
| `publicapi` | `user_login` | Steam persona name (else Steam id), or the email for a password login | `steam:<id>` or `password` | `method`, `result` (as the `user_login` log line), `userSessionGuid` |
| `publicapi` | `user_logout` | the account's first name | the selected character | `userSessionGuid` |
| `publicapi` | `zone_join` | character | zone | `mapInstanceId`, `port` |
| `management` | `console_login` | `Name (steam:<id>)`, or `steam:<id>` when refused | `ok` or `refused` | `role`, or `reason` (`no_account`, `not_staff`) |
| `management` | `admin_change` | `Name (steam:<id>)` of the signed-in staff member | `METHOD /api/path` | the call's arguments without any password field, and `outcome` |
| `instancemanagement` | `zone_exit` | `launcher` | map name | `zoneInstanceId`, `port`, `exitCode`. Unexpected exits only (a crash, not a shutdown the launcher asked for) |
| `zone` | `staff_action` | staff character | action id | `role`, `source`, `scope`, `result`, `detail`, `raw` (the typed command), `userSession`. Staff callers only; a player's attempt stays in the zone log |
| `zone` | `trade_completed` | the trade's first player | the second player | `actorGave` / `targetGave` (item tag, quantity, refine, instanceId) and `actorJuri` / `targetJuri` |

Zone servers write through `OWSCharacterPersistence` `POST api/Audit/Add` with the service key. A write that fails
is logged as `audit_write_failed` (zone log, or the service's log) and is not retried. For a `publicapi` row the
service's line leaves the actor out: it names a player, and the logs leave the box. Read the audit log on the
console's Audit Log page, or in SQL:

```sql
SELECT CreateDate, Source, Actor, Action, Target, Detail FROM AuditLog ORDER BY AuditLogID DESC LIMIT 50;
```

## Monitoring (Grafana Cloud)

Grafana Alloy runs on the host as a systemd service (not in compose) and ships every container's
logs to Loki (labels `host`, `service`, and `level` on OWS services) plus host, container (cAdvisor)
and Postgres metrics. The config is `scripts/hetzner/alloy/api-box.alloy`. Install or update, as root:

```bash
bash /opt/owsfork/scripts/hetzner/install-alloy.sh api-box.alloy
```

The script installs Alloy from `apt.grafana.com` and refuses to start until `/etc/default/alloy` sets
every `sys.env(...)` name the config reads: `GRAFANA_CLOUD_TOKEN` (an access policy token with
logs:write and metrics:write), `GRAFANA_CLOUD_LOKI_URL`/`_USER`, `GRAFANA_CLOUD_PROM_URL`/`_USER`,
`ALLOY_INSTANCE`, and `POSTGRES_MONITOR_DSN`. The DSN uses a `pg_monitor` role, created once:

```sql
CREATE ROLE alloy_monitor LOGIN PASSWORD '<random>'; GRANT pg_monitor TO alloy_monitor;
```

Health: `curl -s localhost:12345/api/v0/web/components` lists each component's state, and
`journalctl -u alloy` shows push errors. The metric job names match the Grafana Cloud Linux Server,
Docker and PostgreSQL integrations, so their prebuilt dashboards work without edits.

SSH logins and sudo use come from the systemd journal as `{job="auth"}`, labelled `identifier` (`sshd` or `sudo`).
Of sshd's lines only accepted logins (with the key fingerprint and source IP) and session opens and closes are kept;
the scanners' failed attempts are dropped. In Grafana: `{job="auth"} |= "Accepted"`.

### Zone hosts

A machine that runs zone servers through the instance launcher runs Alloy too: `scripts/hetzner/alloy/zone-logs.alloy`
ships the zone server logs as `{job="zone_server"}` (labels `host`, `zone_instance`, `level`), keeping only game
events (`SSEVENT`), `StaffActionAudit` lines, warnings, errors and fatals, at most 20 lines/s per host. The host config
adds the machine's CPU, memory, disk and network, and per-process CPU and memory of the zone servers
(`SamsaraSagaServer*`):

- Windows (Julian's PC, today): `zone-host-windows.alloy`, job `integrations/windows_exporter`, per-process
  `windows_process_*`. From an elevated PowerShell in the repo:
  `powershell -ExecutionPolicy Bypass -File scripts\hetzner\Install-ZoneHostAlloy.ps1` (`-LogDir`, default
  `C:/OWS/Logs`; `-Instance`, default the computer name). It installs Alloy if needed, copies the Grafana Cloud
  settings from this box's `/etc/default/alloy` over SSH into the service environment without showing them, installs
  both files and restarts the `Alloy` service. Run it again after a config change. The token is then in
  `HKLM\SOFTWARE\GrafanaLabs\Alloy` (`Environment`), which every local user can read.
- Linux (a regional zone server): `zone-host-linux.alloy`, job `integrations/node_exporter`, per-process
  `namedprocess_namegroup_*{groupname="zone_server"}`. As root: `bash scripts/hetzner/install-alloy.sh
  zone-host-linux.alloy`, after `/etc/default/alloy` sets the `GRAFANA_CLOUD_*` values, `ALLOY_INSTANCE` and
  `OWS_ZONE_LOG_DIR`. `install-alloy.sh` also installs the modules a config imports from `/etc/alloy`. The `alloy`
  user must be able to read the log folder (or run Alloy as root, as on this box).

Grafana alerts in folder `OWS zone servers`, rule group `zone-servers` (every 60 s), post to Discord
`#dev-observation` through the same contact point as the service health alert. They live only in Grafana and are
editable there:

| Alert | Fires when | Source |
| --- | --- | --- |
| Zone server CPU high | a zone server process stays above 80 % of one core for 5 minutes | `windows_process_cpu_time_total` (Windows zone hosts) |
| Zone server memory high | a zone server process's private working set stays above 3 GB for 5 minutes | `windows_process_working_set_private_bytes` |
| Zone frame time over budget | a zone's average world tick stays above 33 ms for 5 minutes | `ows_zone_frame_ms_avg` (heartbeat) |
| Zone server exited unexpectedly | the launcher reports an exit that was not a deliberate stop | `zone_process_exited` at Warning in `owsinstancemanagement` |

The CPU and memory alerts read Windows metrics only. On a Linux zone host the process exporter groups every zone
server into one `zone_server` series, so extend them (per-process grouping or the heartbeat's `ows_zone_cpu_pct` and
`ows_zone_memory_mb`) when that host gets Alloy.

None of these fires when a whole zone host dies: its CPU, memory and frame time series stop, its `MapInstances` rows are
deleted after 2 minutes, and no launcher is left to report an exit. The next rule covers that.

#### Rule: Zone host launcher silent

Each launcher's health cycle (every 30 s) stamps `WorldServers.LastHeartbeat`. A graceful stop sets `ServerStatus` to 0;
a crash, a power cut or a lost network leaves it at 1. `ows_launcher_heartbeat_age_seconds` and
`ows_launcher_heartbeat_missing` (1 when there is no heartbeat at all; labels `world_server`, the `WorldServerID`, and
`region`) cover only the `ServerStatus = 1` rows, so a host stopped on purpose has no series and stays quiet.

Like the other rules, this one is not provisioned from this repo: create it in Grafana (folder `OWS zone servers`,
group `zone-servers`, contact point `discord-dev-observation`), in this order.

1. Run the grants under [Load dashboard](#load-dashboard) again (`serverstatus` and `lastheartbeat` are new), then
   `install-alloy.sh api-box.alloy` on the API box. Without the grants, `journalctl -u alloy` shows
   `permission denied for table worldservers` and there is no `ows_launcher_*` series; the zone metrics keep working.
2. With a launcher running, check in Explore that `ows_launcher_heartbeat_age_seconds` has a series that stays below
   about a minute. The rule treats no series as healthy, so a missing grant would otherwise go unnoticed.
3. Query A, Prometheus, type **Instant**:

   ```promql
   ows_launcher_heartbeat_age_seconds > 120 or ows_launcher_heartbeat_missing > 0
   ```

   Expression B (the alert condition): Threshold, A is above 0. Pending period 1 minute.
4. Set *Alert state if no data* to **Normal**: no launcher running, or every launcher healthy, returns no series. Leave
   *Alert state if execution error* on **Error**. `OWS service unhealthy` (below) covers Alloy or the API box being down.

Verify: kill a test launcher's process (no graceful stop); the alert must reach Discord within about 5 minutes and
resolve after the launcher starts again. Then stop it gracefully (Ctrl+C in its console, or `systemctl stop`); the
alert must stay quiet.

The alert also fires when the launcher runs but cannot reach InstanceManagement. It keeps firing until that launcher
checks in again, so for a host that is not coming back, or a launcher that registered again under a new `LauncherGuid`,
clear the old row as `postgres` in `openworldserver`, with the `world_server` value from the alert:

```sql
UPDATE WorldServers SET ServerStatus = 0, ActiveStartTime = NULL
WHERE WorldServerID = <world_server> AND ServerStatus = 1
  AND (LastHeartbeat IS NULL OR LastHeartbeat < NOW() - INTERVAL '2 minutes');
```

### Service health

Every app service answers `GET /health` with `Healthy` (200) or `Unhealthy` (503). The check logs in to
Postgres fresh with the service's own connection string, so a stale password fails even while pooled
connections still work; InstanceManagement also opens a RabbitMQ connection. An empty connection string is
`Unhealthy` too, and so is CharacterPersistence outside Development without `OWS_SAMSARA_SERVICE_KEY`, since it
rejects every protected call. The service's log names the missing setting. Results are cached for 10 s,
so the public `/health` cannot flood the database. `docker ps` shows each container `(healthy)` or
`(unhealthy)`. Chat serves `/health` on loopback port `44351`, because cleartext 50051 is HTTP/2 only.

Alloy probes each `/health` every 15 s (`probe_success{service="..."}`). The Grafana alert
`OWS service unhealthy` fires when a service's `probe_success` stays 0 for 1 minute, or when the probes
stop arriving (the box or Alloy is down), and posts to Discord `#dev-observation`. It lives only in Grafana: folder
`OWS API box`, rule group `ows-health` (evaluated every 30 s), contact point `discord-dev-observation` (group wait
10 s). Tested 2026-10-21: a wrong DB password in `owsmanagement` alerted after 89 s and reached Discord at 120 s
(before the group wait went from 30 s to 10 s).

### Refused logins and API box host alerts

Health checks stay green while chat or party refuses every stream, as in the 2026-10-18 chat outage. With
session auth on (the default), each refused stream logs
`grpc_session_rejected {Service} {Reason} {Method} {Cause} {Session}` at Warning: `no_credentials` means the client
sent no session (a client bug); `invalid_session` means the session is unknown, expired, or bound to another
character, or (chat) its account is banned. `Method` is the gRPC method (for example `/party.PartyApp/SendPartyMsg`). `Cause` is the check that refused
the call: `no_credentials`, `customer_mismatch` (party: the body's customer GUID is not the session's),
`session_missing_or_expired`, `character_mismatch` (the session has another character selected; for chat, also a
character switch while the stream is open), `no_actor` (party: the body names no acting character, such as a leader
action with no `party_leader`), `no_selected_character` (chat: the session is live but has no character selected), or
`banned` (chat: the session is live but its account is banned, at connect or while the stream is open).
Guild logs `unclassified`. `Session` is the first 8 hex characters of the SHA-256 of the `usersessionguid` metadata,
or `none` when the call carried no usable one: the same session always gets the same tag, and the GUID itself (a
bearer credential) and the IP are not logged.

One zone holding a replaced, logged-out or expired session retries party registration every few seconds with the
same GUID, so a single stale client can pass 10 refusals in a minute. To see how many sessions drove a firing, group
the lines by tag in Explore:

```logql
sum by (Service, Reason, Cause, Session) (
  count_over_time({service=~"owschat|owsparty"} |= "grpc_session_rejected"
    | json Service="Service", Reason="Reason", Cause="Cause", Session="Session" [10m])
)
```

#### Rule: Chat or party refusing logins

The rule counts sessions for `invalid_session` and refusals for `no_credentials`. A stale session refused 30 times is
one session, but a client with no session has no tag (`none`), so the raw count is the only signal there. Edit the
existing rule in Grafana (folder `OWS API box`, group `ows-health`, contact point `discord-dev-observation`); it is not
provisioned from this repo.

**Rollout order is required.** Change the rule only after `owschat` and `owsparty` both run a build that logs
`{Session}`. On older lines `Session` extracts as empty, so every `invalid_session` refusal collapses into one tag and
that branch can never fire. Until the rule is changed, the old raw count still fires on one zone retrying one stale
session.

1. Query A, Loki, type **Instant**:

   ```logql
   (
     count by (Service, Reason) (
       sum by (Service, Reason, Session) (
         count_over_time({service=~"owschat|owsparty"} |= "grpc_session_rejected"
           | json Service="Service", Reason="Reason", Session="Session" | Reason="invalid_session" [10m])
       )
     ) > 3
   )
   or
   (
     sum by (Service, Reason) (
       count_over_time({service=~"owschat|owsparty"} |= "grpc_session_rejected"
         | json Service="Service", Reason="Reason" | Reason="no_credentials" [10m])
     ) > 10
   )
   ```

   The thresholds are inside the query because the two branches differ: more than 3 distinct sessions, or more than
   10 refusals with no session, for one service in 10 minutes. A series below its threshold is dropped, so the value
   in the notification is the session count (`invalid_session`) or the refusal count (`no_credentials`).
2. Expression B: Reduce, Last, input A. Expression C (the alert condition): Threshold, B is above 0.
3. Keep the group's 30 s evaluation and the rule's current pending period and labels, so routing to Discord is
   unchanged.
4. **No data and error handling:** set *Alert state if no data* to **Normal** (shown as OK in newer Grafana).
   A quiet window, or one below both thresholds, returns no series; with the default (No Data) the rule would sit in
   a NoData state, notify, and never resolve to Normal. Leave *Alert state if execution error* on **Error**, so a Loki
   outage still shows up.

Verify on the box after both the deploy and the rule change, from `/opt/owsfork/src/OWSData/Protos`. You need
[grpcurl](https://github.com/fullstorydev/grpcurl/releases) (not installed by these docs). Each call should print
`Code: Unauthenticated`. Each step posts to `#dev-observation`, so warn the channel first. Watch the rule's state in
Grafana, Alerting, Alert rules.

```bash
party() { grpcurl -plaintext -import-path . -proto Party.proto "$@" 127.0.0.1:44364 Party.PartyApp/SendPartyMsg; }
C=$(cat /proc/sys/kernel/random/uuid)
BODY="{\"customer_guid\":\"$C\",\"party_action\":\"MESSAGE_TYPE_LEAVE\",\"party_members\":[{\"char_name\":\"AlertTest\"}]}"

# 1. One stale session, 30 refusals: one tag. The rule must stay Normal (the old rule fired on this).
S=$(cat /proc/sys/kernel/random/uuid)
for i in $(seq 30); do party -H "customerguid: $C" -H "usersessionguid: $S" -d "$BODY"; sleep 1; done

# 2. Five more sessions (six tags with step 1): the rule must fire for Service=party, Reason=invalid_session.
for i in $(seq 5); do party -H "customerguid: $C" -H "usersessionguid: $(cat /proc/sys/kernel/random/uuid)" -d "$BODY"; done

# 3. Eleven calls with no session: the rule must fire for Service=party, Reason=no_credentials.
for i in $(seq 11); do party -d "$BODY"; done

# 4. Send nothing for 10 minutes: both instances must resolve and post a resolved message.
```

In Explore, the by-tag query above should show one tag with 30 refusals (step 1), five tags with one each (step 2),
and `none` with 11 (step 3), all with `Cause=session_missing_or_expired` or `no_credentials`.

More alerts in folder `OWS API box`, same contact point. They live only in Grafana:

| Alert | Fires when | Source |
| --- | --- | --- |
| Chat or party refusing logins | more than 3 distinct sessions refused as `invalid_session`, or more than 10 refusals with `no_credentials`, for one service in 10 minutes (group `ows-health`; see the rule above) | `grpc_session_rejected` in `owschat` / `owsparty` |
| API box CPU high | CPU stays above 85 % for 10 minutes (group `api-box-host`) | `node_cpu_seconds_total` |
| API box memory low | memory stays above 90 % used for 5 minutes | `node_memory_MemAvailable_bytes` |
| API box disk filling | the root disk stays above 85 % full for 10 minutes | `node_filesystem_avail_bytes` |

A refused game client stops retrying (game CL 1468); an older client retries every second, so one player of an old
build fires the refusal alert. Tested 2026-10-25: 12 unauthenticated chat streams from the box fired it. The disk was
72 % full that day, mostly docker build cache (`docker system df`: about 40 GB reclaimable with `docker builder prune`).

### Load dashboard

`scripts/hetzner/grafana/ows-load.json` is the "OWS load" dashboard for load tests and alpha sessions. Import it
once in Grafana (Dashboards, New, Import, upload the file; pick the stack's Prometheus and Loki data sources). It
shows players and logins, each zone server's heartbeat load and CPU, every host's CPU, zone log warnings and errors,
the box's CPU, memory and swap, per-service container CPU and memory, Postgres connections (the server allows 40) and
transactions, errors and warnings per service, and health check times.

The zone and player panels read `ows_zone_*` (per instance: `players`, `frame_ms_avg`, `frame_ms_max`, `cpu_pct`,
`memory_mb`, `uptime_seconds`, `heartbeat_age_seconds`, `status`; labels `zone`, `zone_instance`, `region`) and
`ows_online_characters_in_zones`, which a second Alloy postgres exporter (`ows_load`) reads from the game database
with the queries in `scripts/hetzner/alloy/ows-load-queries.yaml` (installed next to the config by
`install-alloy.sh`). A column stays empty until zone servers built with that heartbeat field report (`cpu_pct`, in
percent of one core, came after the others). The same file exports `ows_launcher_*` for the
[silent launcher alert](#rule-zone-host-launcher-silent). The
monitor role needs read access to those columns only, granted as `postgres`, in `openworldserver` (safe to run again;
do so when this list grows):

```sql
GRANT SELECT ON mapinstances TO alloy_monitor;
GRANT SELECT (mapid, customerguid, zonename) ON maps TO alloy_monitor;
GRANT SELECT (worldserverid, customerguid, serverregion, serverstatus, lastheartbeat) ON worldservers TO alloy_monitor;
GRANT SELECT (mapinstanceid) ON charonmapinstance TO alloy_monitor;
```

## Persistence And Backups

Postgres and RabbitMQ data are stored in named Docker volumes:

- `ows-hetzner-dev-postgres-data` by default, or `POSTGRES_DATA_VOLUME` after a major upgrade
- `ows-hetzner-dev-rabbitmq-data-v4`

### Scheduled backups

`ows-pg-backup.timer` runs `/usr/local/sbin/ows-pg-backup` hourly: a `pg_dump -Fc` of `openworldserver` into
`/var/backups/ows/openworldserver-<UTC time>.dump`, read back in full with `pg_restore --file=/dev/null` (a cut-off
dump fails), kept 14 days, and copied with `rsync` to a Hetzner Storage Box. A failed run posts to the Discord
webhook in the settings.

The upload never deletes on the box, so an empty or rebuilt host can't remove older dumps. `ows-remote-expire.sh`
then deletes a dump there only when the time in its name is more than `OWS_BACKUP_KEEP_DAYS` (14) days old, it is not
one of the `OWS_BACKUP_REMOTE_KEEP_MIN` newest dumps on the box (default 24 per day kept: 336), and this host no longer
has it. After an outage longer than 14 days, the old dumps go one by one as new hourly dumps arrive, over the next 14
days.

Install or update (from `/opt/owsfork`, as root):

```bash
bash scripts/hetzner/install-pg-backup.sh
```

The first run writes `/etc/default/ows-pg-backup`, prints the backup SSH public key, and stops. Add that key to
the Storage Box from this host (SSH support on; it asks for the Storage Box password, and works with External
Reachability off): `cat /root/.ssh/ows_backup_ed25519.pub | ssh -p 23 u123456@u123456.your-storagebox.de
install-ssh-key`. Set `OWS_BACKUP_REMOTE` to `u123456@u123456.your-storagebox.de:ows-backups` and
`OWS_BACKUP_DISCORD_WEBHOOK_URL`, then run the installer again. It enables the timer and takes the first
backup (rsync creates the remote folder). `OWS_BACKUP_REMOTE=none` keeps dumps on this host only. Turn on the Storage Box's automatic
snapshots too: this host's key can delete on the box, and dumps of a wrong database replace the good ones over time.

On a rebuilt or replacement host, fetch the old dumps and logs before anything else. After the first installer run and
`install-ssh-key`, and before setting `OWS_BACKUP_REMOTE` and running the installer again:

```bash
install -d -m 700 /var/backups/ows /var/backups/ows-logs
BOX=u123456@u123456.your-storagebox.de
rsync -r -e 'ssh -p 23 -i /root/.ssh/ows_backup_ed25519' $BOX:ows-backups/ /var/backups/ows/
rsync -r -e 'ssh -p 23 -i /root/.ssh/ows_backup_ed25519' $BOX:ows-logs/ /var/backups/ows-logs/
```

`-r` and not `-a`: the dumps get today as their file time, so this host keeps them another 14 days. Then set
`OWS_BACKUP_REMOTE` and run the installer again. [Recreate missing roles](#restoring-for-real), including
`alloy_monitor`, before restoring the newest good dump by name.

By hand, before and after a test session or a destructive host change:

```bash
ows-pg-backup                               # one backup now
journalctl -u ows-pg-backup -n 20           # last runs
systemctl list-timers ows-pg-backup.timer   # next run
```

### Restore rehearsal

`ows-pg-restore-check [dump]` restores a dump (default: the newest) into a throwaway container of the same
image with no network, and prints every table's row count next to the live count. Run it right after a backup,
when the counts should match; it fails if the restore or a count fails, or a table is missing:
`ows-pg-backup && ows-pg-restore-check`.

### Restoring for real

Rehearse the chosen dump first and keep a copy outside `/var/backups/ows/` so backup retention can't remove
it. The dump includes grants but omits cluster roles. The rehearsal skips grants (`--no-privileges`), so it
can pass even when a missing role would roll back the live restore.

Before stopping services, recreate any missing roles and memberships on the target. For a rebuilt host
missing `alloy_monitor`, connect with `docker exec -it ows-hetzner-dev-database-1 psql -U postgres -d postgres`.
Run `CREATE ROLE alloy_monitor LOGIN; GRANT pg_monitor TO alloy_monitor;` and use `\password alloy_monitor`
to set the password from Alloy's `POSTGRES_MONITOR_DSN`. Exit with `\q`. The block checks for this role
before shutdown. Omit that check only if the source never used the role and the dump has no grants to it.

Drain game traffic, pause deployments and external writers, and let any manual jobs finish. Leave Postgres
running. Run the whole block as root in Bash. Save the printed lists and the rollback dump path.

```bash
(
set -eu
cd /opt/owsfork/src
read -r -p 'Absolute path of the dump to restore: ' dump
test -s "$dump"
docker exec ows-hetzner-dev-database-1 psql -X -v ON_ERROR_STOP=1 -U postgres -d postgres \
  -c "SELECT 'alloy_monitor'::regrole"
dc() { docker compose --env-file .env.hetzner-dev -f docker-compose.hetzner-dev.yml --profile admin "$@"; }
apps=(owspublicapi owscharacterpersistence owsinstancemanagement owsglobaldata owschat owsparty owsmanagement)
running=$(dc ps --services --status running "${apps[@]}")
timers=()
for timer in ows-pie-purge.timer ows-pg-backup.timer; do
  state=$(systemctl show -p ActiveState --value "$timer")
  if [[ $state == active ]]; then timers+=("$timer"); fi
done
echo "Running apps: $running"
echo "Active timers: ${timers[*]}"

systemctl stop ows-pie-purge.timer ows-pg-backup.timer
dc stop "${apps[@]}"
# Stopping a timer doesn't stop its job. A running oneshot reports "activating".
for job in ows-pie-purge.service ows-pg-backup.service; do
  while true; do
    state=$(systemctl show -p ActiveState --value "$job")
    if [[ $state == inactive || $state == failed ]]; then break; fi
    sleep 2
  done
done

ows-pg-backup
docker exec -i ows-hetzner-dev-database-1 pg_restore -U postgres --single-transaction \
  --clean --if-exists --no-owner -d openworldserver < "$dump"
echo "Restore committed"
if [[ -n $running ]]; then dc start $running; fi
if (( ${#timers[@]} )); then systemctl start "${timers[@]}"; fi
)
```

`--single-transaction` stops at the first SQL error and rolls back the restore, leaving the old data intact.
If the backup or restore fails, keep writers and timers stopped. Fix the cause and rerun the block with
a known-good dump. After a successful retry, resume the apps and timers from the **original** lists by
hand, since the retry saw them stopped. If a restart fails after `Restore committed`, the new data is
already live. Check service status before reopening traffic.

A dump on the Storage Box comes back with
`rsync -e 'ssh -p 23 -i /root/.ssh/ows_backup_ed25519' <remote>/<file> /var/backups/ows/`. A rebuilt host fetches
them all before its first backup (Scheduled backups, above).
Point-in-time recovery (WAL-G or pgBackRest) is not set up.

**Test on a disposable host only.** Start the staff console and purge timer, leaving one app and the
backup timer stopped. Use a dump with a changed test row and a grant to `alloy_monitor`. On a fresh
target missing that role, check that the block exits before stopping anything. Create the role as above.
Try a dump with an additional grant to another missing role. After the grant fails, check that the original
row remains and all apps and timers are stopped. Reset the starting service state and repeat with the
first dump. Verify the changed row, the restored grant and that only the original apps and timers resumed.

### Log archive

Raw zone server logs, with their `SSEVENT` event lines, are kept 90 days (Loki keeps about 14). Each zone host
uploads one zip per UTC day to `/var/backups/ows-logs/<host>/zone-logs-<host>-<yyyymmdd>.zip`; a log belongs to the
day of its last write, so a day is uploaded once it is over. `ows-log-archive.timer` (daily, 18:00 UTC) runs
`/usr/local/sbin/ows-log-archive`: it deletes zips whose day is more than 90 days old and copies the folder with
`rsync` to the backups' Storage Box, folder `ows-logs` (`OWS_LOG_ARCHIVE_REMOTE` overrides it). The copy expires like
the dumps: zips more than 90 days old that this host no longer has, except the newest 90 over all zone hosts
(`OWS_LOG_ARCHIVE_REMOTE_KEEP_MIN`). A failed run posts to the backup webhook. `install-pg-backup.sh` installs it with
the backup.

- Windows zone host (Julian's PC): `scripts\hetzner\Archive-ZoneLogs.ps1` zips every `*.log` in `C:\OWS\Logs` (zone
  servers, their `-backup-` copies, the launcher's daily log) by day, skips days already on the box, and uploads with
  the same SSH key as the admin console. `-Register` adds the daily task `OWS zone log archive` (10:00, or at the next
  logon when the PC was off). Local logs are not deleted.
- Linux zone host: not written yet; it needs the same upload from the deploy bundle (a daily timer with `zip` and
  `scp`, or `rsync` of finished days).

Read an archived day on the box (no `unzip` there): `python3 -m zipfile -l <zip>` lists it, `python3 -m zipfile -e <zip>
<dir>` extracts it. From the Storage Box, fetch it with the same `rsync -e 'ssh -p 23 -i /root/.ssh/ows_backup_ed25519'`
as a dump, from `<storage box>:ows-logs/<host>/`.

### PIE account purge

The editor's PIE character provisioning registers a new account for each PIE client on every run
(`pie_player_<run>_<n>@samsara.local`, first name `PIE`) and removes only its character at the end. The
`PurgePIEAccounts(age)` function (migration `PIEAccountPurge_2026-10-22.sql`) deletes accounts with an
`@samsara.local` email and first name `PIE` older than `age`, with their characters and everything under them, the
shops they own, their sessions, queue entries, join tickets and audit rows. It also deletes stats, abilities, quests,
party and group memberships and inventory items of characters that no longer exist, and parties with no members. One
transaction; real accounts (Steam, other emails) are never matched, whatever their character names.
`ows-pie-purge.timer` (daily, 08:00 UTC) runs `/usr/local/sbin/ows-pie-purge` with `OWS_PIE_PURGE_AGE` (default
`6 hours`, so a PIE session running at the time keeps its account) and logs what it removed; a failed run posts to the
backup webhook. `install-pg-backup.sh` installs it. By hand: `ows-pg-backup && ows-pie-purge`.

## Smoke Tests

```bash
curl https://$OWS_PUBLIC_API_DOMAIN/api/system/status
curl https://$OWS_GLOBAL_DATA_DOMAIN/api/system/status
# or from the box itself, bypassing the proxy:
curl http://127.0.0.1:44302/api/system/status
curl http://127.0.0.1:44325/api/system/status
docker compose --env-file .env.hetzner-dev -f docker-compose.hetzner-dev.yml logs --tail=100 owschat
docker compose --env-file .env.hetzner-dev -f docker-compose.hetzner-dev.yml logs --tail=100 owsparty
```

Then test account creation, login, character persistence, chat connection, and party registration/invite flow from your local UE client.

## Local UE Instance Launcher

If UE dedicated server instances run on your PC, run OWSInstanceLauncher on your
PC too. Keep RabbitMQ and internal APIs private by using an SSH tunnel:

```bash
ssh -N \
  -L 56720:127.0.0.1:5672 \
  -L 18028:127.0.0.1:44328 \
  -L 18023:127.0.0.1:44323 \
  -L 18025:127.0.0.1:44325 \
  -L 18002:127.0.0.1:44302 \
  -L 18006:127.0.0.1:44306 \
  -L 18064:127.0.0.1:44364 \
  root@SERVER_IP
```

Party (REST 44306, gRPC 44364), Global Data (44325), and Public API (44302) are now
loopback-only on the host, so server-side callers must use the tunnel (or the public
HTTPS domains for Public API / Global Data). Zone servers hold an outbound connection
to Party gRPC — update their config to the tunneled port.

Point the local Instance Launcher at:

- RabbitMQ host: `127.0.0.1`
- RabbitMQ port: `56720`
- RabbitMQ user and password: the values in the server's `.env.hetzner-dev`, set as
  [environment variables](rabbitmq.md#host-launchers-and-apis)
- Instance Management URL: `http://127.0.0.1:18028/`
- Character Persistence URL: `http://127.0.0.1:18023/`
- Global Data URL: `http://127.0.0.1:18025/`
- Public API URL: `http://127.0.0.1:18002/`
- Party REST URL: `http://127.0.0.1:18006/`
- Party gRPC: `127.0.0.1:18064`

For UE config while using the tunnel, use the same internal URLs for
Instance Management and Character Persistence.

On Windows, `scripts/hetzner/Start-OWSTunnelTray.cmd` starts a tray helper that
keeps the tunnel alive and lets you copy the UE and Instance Launcher settings.
