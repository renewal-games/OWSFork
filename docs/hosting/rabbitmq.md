# RabbitMQ setup and migration

Both Compose profiles publish AMQP (5672) and management (15672) on `127.0.0.1`.
Container clients use `messaging:5672`; host launchers use `127.0.0.1:5672` or an
SSH tunnel. Do not change the host bind to allow a remote launcher; tunnel it.

A `127.0.0.1` mapping keeps the ports off the network only on **Docker Engine 28.0.0
or newer**. Older Linux engines let hosts on the same network segment reach ports
published on localhost by routing to the host directly; see
[Docker port publishing](https://docs.docker.com/engine/network/port-publishing/).
Check with `docker version --format '{{.Server.Version}}'`. On an older engine, upgrade
it or block inbound 5672 and 15672 on every non-loopback interface with the host
firewall before relying on this change. Either way, run the off-host checks under
[Verification](#verification).

## Credentials

Compose refuses to start unless `RABBITMQ_DEFAULT_USER` (for example `ows-launcher`)
and `RABBITMQ_DEFAULT_PASS` (a unique randomly generated password) are set, including
for local development. Never save the password in the tracked `src/.env` or
appsettings files.

**Base stack, command line.** Put both values in `src/.env.rabbitmq.local`, which is
gitignored:

```sh
RABBITMQ_DEFAULT_USER=ows-launcher
RABBITMQ_DEFAULT_PASS=<unique random password>
```

Load it after `src/.env`, from the `src` directory:

```sh
docker compose --env-file .env --env-file .env.rabbitmq.local -f docker-compose.yml -f docker-compose.override.<os>.yml -f docker-compose-additional.yml up -d
```

Pass both files. An explicit `--env-file` replaces the implicit `src/.env`, so a
credentials-only file loses `DATABASE` and the rest of the stack's settings. Repeating
`--env-file` needs Compose v2 (`docker compose`, 2.17 or newer); the legacy
`docker-compose` v1 binary reads only one. Because Compose reads the files itself, this
also works under `sudo`, which drops exported variables by default.

**Exported variables instead.** Variables exported in the shell override `src/.env`. Under
`sudo`, keep them with `sudo --preserve-env=RABBITMQ_DEFAULT_USER,RABBITMQ_DEFAULT_PASS
docker compose ...` (sudoers may forbid this), or add your user to the `docker` group and
drop `sudo`.

**Visual Studio and VS Code.** The Visual Studio Docker Compose project and the VS Code
"Docker Compose Up" command read only `src/.env` and the IDE's own environment. Set
`RABBITMQ_DEFAULT_USER` and `RABBITMQ_DEFAULT_PASS` as user environment variables, then
restart the IDE so it inherits them.

**Hetzner.** Set both in `.env.hetzner-dev`, the profile's complete env file, along with
`RABBITMQ_NODE_HOSTNAME` (see [Broker node name](#broker-node-name)).

### Host launchers and APIs

Compose supplies the same credentials to the broker and container clients. Its env files
do not configure .NET processes running directly on a host. Give those the same values as
`RabbitMQOptions__RabbitMQUserName` and `RabbitMQOptions__RabbitMQPassword` in the
process environment, and set the broker host to `127.0.0.1` (the appsettings default).

### Management access

The application user has no management tags and only launcher resource permissions.
It cannot log into the management UI/API. For routine diagnostics use
`docker compose exec messaging rabbitmq-diagnostics -q ping` and
`docker compose exec messaging rabbitmqctl list_users`. Use your profile's normal
`-f` and `--env-file` options on all Compose commands. If management UI access is
needed, provision a separate operator account locally and reach it via loopback or
an SSH tunnel. Do not grant the application account administrator access.

## Broker node name

RabbitMQ stores its database under `/var/lib/rabbitmq/mnesia/rabbit@<hostname>`, keyed
by the node name, which defaults to the container hostname. A container that comes up
with a different hostname starts an **empty** database beside the old one in the same
volume. Durable queues and the commands waiting in them stay behind in the old directory.

- The base stack fixes the hostname to `ows2` (`src/.docker/messaging.yml`), so
  recreating its container keeps the same database.
- The Hetzner profile takes it from `RABBITMQ_NODE_HOSTNAME`. Compose refuses to start
  without it. For a new volume, use `ows-rabbitmq` (the value in `.env.hetzner-dev.example`).
  Earlier versions of this profile set no hostname, so an existing broker runs under its
  container ID. To keep a 4.4 broker's database, capture it before recreating, as
  described below.

## Existing volumes

**Still on 3.9?** Follow the [3.9 to 4.4 runbook](hetzner-dev.md#rabbitmq-39-to-44) and skip
the rest of this section. It drains the old broker and starts 4.4 on a fresh volume, which
creates the application account from your settings.

**Already on a 4.4 volume (`-v4`) with the `dev` account?** Rotate the account in place.

RabbitMQ's bootstrap settings apply only to an empty broker database, as described
in [RabbitMQ access control](https://www.rabbitmq.com/docs/access-control).
Recreating a container does **not** rotate the old `dev/test` account or its permissions.
Do not delete a volume containing queued commands to apply this change.

1. Stop launchers and command publishers. Launcher queues are deleted by the broker after
   10 minutes without a consumer (`x-expires`), and their pending commands go with them, so
   finish the migration within that window or expect to re-issue those commands.
2. **Hetzner only:** before editing `.env.hetzner-dev`, record the running broker's node
   name and queue state. Use plain `docker`, because `docker compose` stops at the
   new required variables until the env file is updated:

   ```sh
   C=$(docker ps -q --filter label=com.docker.compose.project=ows-hetzner-dev --filter label=com.docker.compose.service=messaging)
   docker exec "$C" rabbitmqctl eval 'node().'          # e.g. 'rabbit@3f2a9c1b7d4e'
   docker exec "$C" rabbitmqctl list_queues name durable messages > rabbitmq-queues-before.txt
   ```

   Set `RABBITMQ_NODE_HOSTNAME` to the part after `rabbit@` (here `3f2a9c1b7d4e`). The
   volume may hold other `rabbit@...` directories from earlier recreations. The running
   node's name is the one that holds the current data.
3. Set a new application username (different from `dev`) and password in your private
   environment file (`.env.rabbitmq.local` or `.env.hetzner-dev`). Recreate only the
   messaging container so it receives those variables, the loopback port bindings and,
   on Hetzner, the fixed hostname. Keep the existing data volume:

   ```sh
   docker compose <profile -f/--env-file options> up -d --no-deps --force-recreate messaging
   ```

4. **Hetzner only:** before going further, confirm the container reopened the old
   database. `docker compose exec messaging rabbitmqctl eval 'node().'` must print the
   node name recorded in step 2. `list_queues name durable messages` must show the same
   durable queues and message counts as `rabbitmq-queues-before.txt`. Allow for launcher
   queues that expired as described in step 1. If the node name differs, the container
   is on an empty database: correct `RABBITMQ_NODE_HOSTNAME` and repeat step 3. The old
   directory is untouched, so nothing is lost.
5. Create and restrict the new user using the container's supplied environment
   (the following commands use POSIX shell quoting on the host):

   ```sh
   docker compose exec messaging sh -c 'rabbitmqctl add_user "$RABBITMQ_DEFAULT_USER" "$RABBITMQ_DEFAULT_PASS"'
   docker compose exec messaging sh -c 'rabbitmqctl set_user_tags "$RABBITMQ_DEFAULT_USER"'
   docker compose exec messaging sh -c 'rabbitmqctl set_permissions -p / "$RABBITMQ_DEFAULT_USER" "^ows\.(serverspinup|servershutdown)(\.[0-9]+\.launcher)?$" "^ows\.(serverspinup|servershutdown)(\.[0-9]+\.launcher)?$" "^ows\.(serverspinup|servershutdown)(\.[0-9]+\.launcher)?$"'
   ```

6. Configure all host launchers with the new credentials and recreate container
   clients. Remove the old account with `docker compose exec messaging rabbitmqctl
   delete_user dev`. Review `list_users` and `list_permissions -p /` for other old
   accounts, including `guest`. Verify the new user has an empty tag list and only
   the launcher patterns. Resume publishers and launchers and verify spin-up/shutdown.

## Verification

- `docker version --format '{{.Server.Version}}'` is 28.0.0 or newer, or the host
  firewall blocks 5672 and 15672 on non-loopback interfaces (see above).
- `docker port RabbitMQ` for the base stack must list only `127.0.0.1` bindings for
  5672 and 15672. For Hetzner, use `docker compose port messaging 5672` and `15672`.
- From another host on the same network, both ports must refuse or time out:
  `curl --connect-timeout 3 -u dev:test http://<docker-host>:15672/api/whoami` and
  `nc -vz -w 3 <docker-host> 5672`. This requires a second machine and a running
  Docker engine.
- With the password or (Hetzner) `RABBITMQ_NODE_HOSTNAME` unset or empty, `docker compose
  config` must fail before creating containers.
- On a fresh volume, inspect `rabbitmqctl list_users` and `list_permissions -p /`;
  the supplied application user must have no tags and only launcher permissions.
  Verify real launcher delivery before retiring any old account in an existing installation.
