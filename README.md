# EasyTrade

A project consisting of many small services that connect to each other.  
It is made like a stock broking application - it allows it's users to buy&sell some stocks/instruments.  
Of course it is all fake data and the price has a 24 hour cycle...

## Architecture diagram

Generated from `compose.dev.yaml` via `make update-graph` — do not edit the block below by hand.

<!-- dependency-graph:start -->
```mermaid
flowchart TD
    background-service --> db-adapter
    background-service --> offer-service
    broker-service --> db-adapter
    broker-service --> feature-flag-service
    broker-service --> pricing-service
    broker-service --> user-service
    credit-card-order-service --> background-service
    credit-card-order-service --> db-adapter
    db-adapter --> db
    loadgen --> reverse-proxy
    offer-service --> db-adapter
    offer-service --> feature-flag-service
    offer-service --> user-service
    pricing-service --> db-adapter
    reverse-proxy --> background-service
    reverse-proxy --> broker-service
    reverse-proxy --> credit-card-order-service
    reverse-proxy --> feature-flag-service
    reverse-proxy --> frontend
    reverse-proxy --> offer-service
    reverse-proxy --> pricing-service
    user-service --> db-adapter
    background-service -.-> credit-card-order-service
    background-service -.-> feature-flag-service
    credit-card-order-service -.-> feature-flag-service

    class broker-service dotnet
    class background-service,db-adapter,feature-flag-service,pricing-service,user-service go
    class credit-card-order-service java
    class frontend,loadgen,offer-service node
    class db,reverse-proxy other

    classDef dotnet fill:#d2b4de,stroke:#6c3483,color:#1a1a1a,stroke-width:1px
    classDef go fill:#a9cce3,stroke:#1f618d,color:#1a1a1a,stroke-width:1px
    classDef java fill:#f8b4b4,stroke:#c0392b,color:#1a1a1a,stroke-width:1px
    classDef node fill:#a9dfbf,stroke:#1e8449,color:#1a1a1a,stroke-width:1px
    classDef other fill:#d5d8dc,stroke:#5d6d7e,color:#1a1a1a,stroke-width:1px

    subgraph Legend[Legend: implementation language]
        direction LR
        legend_dotnet["C# / .NET"]:::dotnet
        legend_go["Go"]:::go
        legend_java["Java"]:::java
        legend_node["TypeScript / Node.js"]:::node
        legend_other["Other / config (no language manifest)"]:::other
    end
```
<!-- dependency-graph:end -->

- solid arrow: `depends_on` in compose
- dashed arrow: inferred from an environment variable value referencing another service
- dashed border: no entry in `compose.dev.yaml` (e.g. Kubernetes-only or build-only service)
- node color: implementation language, detected from the service's manifest file (see the "Legend" group inside the diagram)

## Service list

EasyTrade consists of the following services/components:

| Service                                                              | Proxy port | Proxy endpoint               |
| -------------------------------------------------------------------- | ---------- | ---------------------------- |
| [Background service](src/background-service/README.md)               | 80         | `/background-service`        |
| [Broker service](src/broker-service/README.md)                       | 80         | `/broker-service`            |
| [Credit card order service](src/credit-card-order-service/README.md) | 80         | `/credit-card-order-service` |
| Db                                                                   | --         | `---`                        |
| [Db adapter](src/db-adapter/README.md)                               | --         | `---`                        |
| [Feature flag service](src/feature-flag-service/README.md)           | 80         | `/feature-flag-service`      |
| [Frontend](src/frontend/README.md)                                   | 80         | `/`                          |
| [Loadgen](src/loadgen/README.md)                                     | --         | `---`                        |
| [Offer service](src/offer-service/README.md)                         | 80         | `/offer-service`             |
| [Pricing service](src/pricing-service/README.md)                     | 80         | `/pricing-service`           |
| [Reverse proxy](src/reverse-proxy/README.md)                         | 80         | `---`                        |
| [User service](src/user-service/README.md)                           | 80         | `/user-service`              |

> To learn more about a service's endpoints go to its respective readme. Every service
> also exposes `/livez`, `/readyz` and `/version`, and several ship a `.http` request
> collection next to their readme.

## Database

All persistent state lives in a single `db` service. `db-adapter` is the only component
that holds a database connection - every other service reaches it over gRPC on port
`50051` using the shared contracts in [`src/proto`](src/proto/ADAPTER_SERVICES.md).

The backend is selected by `DB_TYPE` / `DB_URL` in [`.env`](.env). **MSSQL is the
default**; Postgres is supported as an alternate backend by swapping which of the two
pairs is commented out. Schema and seed scripts for each dialect live in
`src/db/mssql/` and `src/db/postgres/`.

The [Portfolio insights](#portfolio-insights-demo-feature) feature adds an `Alerts` table,
created by `src/db/postgres/sql-scripts/13-alerts.sql` and
`src/db/mssql/sql-scripts/sql-alerts.sql`. See [`src/db/README.md`](src/db/README.md) for
the script layout of both dialects.

### Getting the `Alerts` table into an existing database

Whether an existing database gets the table depends on the dialect. PostgreSQL runs
`/docker-entrypoint-initdb.d` only when its data directory is empty, so it never applies its
init scripts, `13-alerts.sql` included, to an existing database. MSSQL reruns its whole
script list on every container start, against the data the container already has, without
stopping on errors. With an image that ships `sql-alerts.sql` and data that outlive the
container (a Helm PVC, for example), that replay can add the table, because the script is
guarded, but it also repeats every seed insert that takes generated ids: each start adds the
preset accounts and the seeded holdings again. Restarting a persistent MSSQL database is
therefore **not** a safe way to get the table; use one of the procedures below.

- **Compose:** neither Compose file declares a named database volume, but the PostgreSQL
  base image keeps its data in an anonymous volume. A fresh volume does not mean a fresh
  image: the empty database is initialised by the `db` image the stack starts with, which
  must ship the `Alerts` script. `make clean` (`down --volumes --rmi local`) does not
  reliably remove the dev stack's `easytrade-db-${DB_TYPE}` image: `--rmi local` removes it
  only when this Compose project built it, and an image of that name built any other way
  survives. `make start` reuses an existing image without rebuilding it, so rebuild that
  image from this checkout with `make build services=db` before `make start`. The
  runtime `compose.yaml` runs `${REGISTRY}/db-${DB_TYPE}:${TAG}`: before deleting any data,
  choose a `TAG` whose image ships the script, such as one built from this checkout with
  `make build-prod` or a published release that includes the feature. Each check prints the
  script's path, and fails when the image lacks it:

  ```sh
  # Dev images shown; runtime stack: "$REGISTRY/db-mssql:$TAG" or "$REGISTRY/db-postgres:$TAG"
  docker run --rm --entrypoint ls easytrade-db-mssql /my-app/sql-alerts.sql                       # MSSQL
  docker run --rm --entrypoint ls easytrade-db-postgres /docker-entrypoint-initdb.d/13-alerts.sql # PostgreSQL
  ```

  For a fresh database, build and check first, and delete only once both have succeeded:
  `make build services=db`, then the check on the image Compose resolves, then `make clean`,
  and `make start` only once the clean succeeded. When `make clean` removes the image the
  build has just made, `make start` builds it again from the same checkout.

  Every step must act on one stack: `make` takes `DOCKER_COMPOSE_CMD` and `COMPOSE_DEV_FILE`
  from the environment when they are set, and `COMPOSE_PROJECT_NAME` or a
  `docker context use` in another shell changes what a bare `docker compose` addresses, so a
  plain `make clean` can remove a project nothing inspected.

  The block below therefore pins the Docker context, sets the Compose file `FILE` and project
  `NAME` once (`NAME` empty means the name Compose gives this checkout; set it for a stack
  started with `-p`), stops with `FAIL` unless `docker compose ls -a` lists `NAME` as started
  from exactly this checkout's `FILE`, and runs every step through
  `docker compose -p "$NAME" -f "$FILE"` (`dc`) or
  `make DOCKER_COMPOSE_CMD="docker compose -p $NAME" COMPOSE_DEV_FILE="$FILE"` (`mk`), whose
  command-line values override the environment.

  With the runtime `compose.yaml` the check comes first as well: run the block with
  `FILE=compose.yaml`, `dc pull db` in place of `mk build services=db`, `dc down --volumes` in
  place of `mk clean` and `dc up -d` in place of `mk start`; its step 2 checks the image
  `compose.yaml` names for your `TAG`.

  **This deletes the stack's data**, except that once the PostgreSQL `db` container has been
  recreated (`make restart services=db`, `make redeploy services=db` or a configuration
  change), its data volume survives as a dangling volume.

  Record the name of the one volume the `db` container mounts at `/var/lib/postgresql/data`
  before cleaning, and remove exactly that volume afterwards, and only if Docker labelled it
  `com.docker.volume.anonymous`, the image's own data volume: a named or external volume that
  an override file mounts there is never removed. If you did not record the name, or the
  volume lacks that label, leave volumes alone: the new database starts on a new volume anyway
  (see [`src/db/README.md`](src/db/README.md#compose), which also covers a stack started with
  override files or from another checkout).

  For the dev stack, the block below runs these steps in that order; any failure before
  `make clean` prints a `FAIL` line and deletes nothing:

  ```sh
  # From the repository root, with the stack's DB_TYPE and DB_URL (shell or .env); needs jq
  (
    # 0. One target for every step: this Docker engine, this Compose file, this project
    ctx=$(docker context show) || { echo "FAIL: no Docker context; nothing was deleted"; exit 1; }
    export DOCKER_CONTEXT="$ctx"   # a `docker context use` elsewhere cannot move a later step
    FILE=compose.dev.yaml          # the file make uses; the stack must have been started from it
    NAME=                          # the stack's project; empty: the name Compose gives this checkout
    [ -n "$NAME" ] || NAME=$(docker compose -f "$FILE" config --format json | jq -re .name) ||
      { echo "FAIL: Compose did not resolve the project name; nothing was deleted"; exit 1; }
    cfg=$PWD/$FILE                 # the ConfigFiles `docker compose ls` must show for NAME
    dc() { docker compose -p "$NAME" -f "$FILE" "$@"; }
    mk() { make DOCKER_COMPOSE_CMD="docker compose -p $NAME" COMPOSE_DEV_FILE="$FILE" "$@"; }
    # NAME must exist on this engine, started from exactly cfg: this checkout's FILE alone
    docker compose ls -a --format json |
      jq -e --arg n "$NAME" --arg f "$cfg" 'any(.[]; .Name == $n and .ConfigFiles == $f)' > /dev/null ||
      { echo "FAIL: no project $NAME on context $ctx started from exactly $cfg; nothing was deleted"; exit 1; }
    echo "Target: project $NAME, files $cfg, Docker context $ctx"
    # 1. Rebuild the db image from this checkout's scripts
    mk build services=db || { echo "FAIL: db image build failed; nothing was deleted"; exit 1; }
    # 2. The image Compose will run must ship its dialect's Alerts script
    img=$(dc config --format json | jq -re '.services.db.image') ||
      { echo "FAIL: Compose did not resolve the db image; nothing was deleted"; exit 1; }
    dialect=$(dc config --format json | jq -re '.services."db-adapter".environment.DB_TYPE') ||
      { echo "FAIL: Compose did not resolve DB_TYPE; nothing was deleted"; exit 1; }
    case $dialect in
      mssql) script=/my-app/sql-alerts.sql ;;
      postgres) script=/docker-entrypoint-initdb.d/13-alerts.sql ;;
      *) echo "FAIL: unknown DB_TYPE '$dialect'; nothing was deleted"; exit 1 ;;
    esac
    docker run --rm --entrypoint ls "$img" "$script" ||
      { echo "FAIL: $img does not ship $script; nothing was deleted"; exit 1; }
    # 3. The one db container must belong to NAME; record its PostgreSQL data volume
    #    (MSSQL mounts none; no db container, no volume)
    id=$(dc ps -aq db) || { echo "FAIL: cannot list the db container; nothing was deleted"; exit 1; }
    vol=
    if [ -n "$id" ]; then
      [ "$(docker inspect --format '{{index .Config.Labels "com.docker.compose.project"}}' "$id")" = "$NAME" ] ||
        { echo "FAIL: $id is not the one db container of $NAME; nothing was deleted"; exit 1; }
      vol=$(docker inspect --format '{{range .Mounts}}{{if and (eq .Type "volume") (eq .Destination "/var/lib/postgresql/data")}}{{.Name}}{{end}}{{end}}' \
        "$id") || { echo "FAIL: cannot inspect the db container; nothing was deleted"; exit 1; }
    fi
    # Keep vol only if it is the image's anonymous volume, never a named or external one
    if [ -n "$vol" ] && [ "$(docker volume ls -q --filter label=com.docker.volume.anonymous \
        --filter "name=$vol")" != "$vol" ]; then
      vol=
    fi
    # 4. Only now delete: NAME's containers and volumes (a db image it built may go too;
    #    make start then rebuilds it from the same scripts), then vol
    echo "Deleting project $NAME on context $ctx (db container ${id:-none}); extra db volume: ${vol:-none}"
    mk clean || { echo "FAIL: make clean failed; not starting"; exit 1; }
    if [ -n "$vol" ] && docker volume inspect "$vol" > /dev/null 2>&1; then
      docker volume rm "$vol" || { echo "FAIL: $vol still holds the old data; not starting"; exit 1; }
    fi
    # 5. Start on an empty database, initialised by the checked image
    mk start
  )
  ```

- **Helm:** persistence is off by default, so a new database pod starts empty. With
  persistence enabled, `helm uninstall` leaves the StatefulSet's PVC in place, so the PVC
  must be deleted explicitly, which destroys its data. See
  [`helm/easytrade/README.md`](helm/easytrade/README.md).
- **Keeping existing data:** back up the database, then apply the dialect's script once by
  hand: `sqlcmd -I -i sql-alerts.sql` (MSSQL) or `psql -f 13-alerts.sql` (PostgreSQL). Both
  scripts are guarded (`IF OBJECT_ID(...) IS NULL` / `CREATE TABLE IF NOT EXISTS`), so a
  repeat apply is harmless.

## Docker compose

To run the easytrade using docker you can use provided `compose.yaml`.
To use it you need to have:

- Docker with minimal version **v20.10.13**
  - you can follow [this](https://docs.docker.com/engine/install/ubuntu/) guide to update Docker
  - this guide also covers installing Docker Compose Plugin
- Docker Compose Plugin
  ```bash
  sudo apt update
  sudo apt install docker-compose-plugin
  ```
  - more information in [this](https://docs.docker.com/compose/install/linux/) guide

With this you can run

```bash
docker compose up
# or to run in the background
docker compose up -d
```

You should be able to access the app at `localhost:80` or simply `localhost`.

> **NOTE:** It make take a few minutes for the app to stabilize, you may experience errors in the frontend or see missing data before that happens.

> **NOTE:** Docker Compose V1 which came as a separate binary (`docker-compose`) will not work with this version. You can check this [guide](https://www.howtogeek.com/devops/how-to-upgrade-to-docker-compose-v2/) on how to upgrade.

## Local development

The root `Makefile` wraps the compose and Helm commands you need while working on
the code. It builds images from local source (`compose.dev.yaml`) rather than
pulling them from the registry.

```bash
make help    # list every target
```

```bash
make build            # build all images from local source
make start            # start the whole stack, building anything missing
make stop             # stop the stack and remove its containers
make clean            # ...and also drop volumes and locally built images
```

Every compose target accepts an optional `services=` to narrow the scope — a single
name, or a quoted space-separated list. Omit it to act on the whole stack:

```bash
make build services=pricing-service
make start services="db reverse-proxy background-service"
```

Two targets act on exactly one service and therefore require `services=`:

```bash
make restart  services=frontend   # recreate the container, no rebuild
make redeploy services=frontend   # rebuild the image, then recreate — use after a code change
```

The dev stack publishes each service on its own host port, so you can hit a service
directly instead of going through nginx:

| Service                     | Host port                     | Container port |
| --------------------------- | ----------------------------- | -------------- |
| `reverse-proxy`             | 80                            | 80             |
| `pricing-service`           | 8083                          | 8080           |
| `broker-service`            | 8084                          | 8080           |
| `offer-service`             | 8087                          | 8080           |
| `user-service`              | 8089                          | 8080           |
| `credit-card-order-service` | 8091                          | 8080           |
| `frontend`                  | 8092                          | 3000           |
| `feature-flag-service`      | 8094                          | 8080           |
| `background-service`        | 8095                          | 8080           |
| `db-adapter`                | 50051 (gRPC), 8096 (health)   | 50051, 8080    |
| `loadgen`                   | 8097                          | 8080           |
| `db`                        | 1433 (MSSQL), 5432 (Postgres) | 1433 / 5432    |

To run the pre-built registry images through the Makefile instead, use
`make start-remote`.

## Kubernetes instructions

To deploy Easytrade in kubernetes you need to have:

- `helm`
  - install [guide](https://helm.sh/docs/intro/install/)
- `kubectl`
  - install [guide](https://kubernetes.io/docs/tasks/tools/install-kubectl-linux/)
- `kubeconfig` to access the cluster you want to deploy it on
  - more info on it [here](https://kubernetes.io/docs/concepts/configuration/organize-cluster-access-kubeconfig/)

Using the Makefile (release name and namespace both default to `easytrade`):

```bash
# create namespace and deploy easytrade from the published chart
make k8s-install-remote

# ...or from the chart in this repo, e.g. to test local chart changes
make k8s-install

# uninstall easytrade
make k8s-uninstall
```

Both install targets are idempotent (`helm upgrade --install`), so re-running one
upgrades an existing release. Override the defaults per invocation:

```bash
make k8s-install HELM_RELEASE=easytrade-test HELM_NAMESPACE=easytrade-test
```

The equivalent raw commands:

```bash
# create namespace and deploy easytrade
helm install easytrade oci://europe-docker.pkg.dev/dynatrace-demoability/helm/easytrade --create-namespace --namespace easytrade

# uninstall easytrade
helm uninstall easytrade -n easytrade

# delete namespace
kubectl delete namespace easytrade
```

## Where to start

After starting easyTrade application you can:

- go to the frontend and try it out. Just go to the machines IP address, or "localhost" and you should see the login page. You can either create a new user, or use the existing "james_norton/pass_james_123" user (see below). Remember that in order to buy stocks you need money, so visit the deposit page first.
- browse a service's API - each service readme documents its endpoints, and several ship a `.http` request collection you can run straight from your editor.
- after some time go to dynatrace to configure your application and see what is going on in easyTrade - to have it work you will need an agent on the machine where you started easyTrade :P

## EasyTrade users

If you want to use easyTrade, then you will need a user. You can either:

- use the existing user - he has some preinserted data and new data is being generated from time to time:

  - login: james_norton
  - pass: pass_james_123

- create a new user - click on "Sign up" on the login page and create a new user.

> **NOTE:** After creating a new user there is no confirmation given, no email sent and you are not redirected... Just go back to login page and try to login. It should work :)

## Problem patterns

Currently there are 4 problem patterns supported in easyTrade (the feature flag service
exposes 9 flags in total - the remaining ones gate frontend flag management, credit card
meltdown, credit card memory leak and credit card validation, plus the
`portfolio-insights-enabled` feature flag, tagged `feature` rather than a problem pattern,
described in [Portfolio insights](#portfolio-insights-demo-feature)):

1. DbNotResponding - after turning it on no new trades can be created as the database will throw an error. This problem pattern is kind of proof on concept that problem patterns work. Running it for around 20 minutes should generate a problem in dynatrace.

2. ErgoAggregatorSlowdown - after turning it on 2 of the aggregators will start receiving slower responses which will make them stop sending requests after some time. A potential run could take:

   - 15 min - then we will notice a small slowdown (for 150 seconds) followed by 40% lower traffic for 15 minutes on some requests
   - 20 min - then we will notice a small slowdown (for 150 seconds) followed by 40% lower traffic for 30 minutes on some requests

3. FactoryCrisis - when enabled, the factory won't produce new cards, which will cause background-service's manufacture scheduler not to process credit card orders. This will block the Credit Card Order service.

4. HighCpuUsage - this problem pattern causes a slowdown of broker-service response time and highly increases CPU usage during that time. If the app is deployed on K8s, a CPU resource limit is also applied by background-service's operator subsystem. This should generate CPU throttling on the pod.

The API identifies each pattern by a snake_case flag id, not by the name used above.
Note there is no trailing slash - the router redirects `/v1/flags/{id}/` and the redirect
drops the request body, so the toggle silently does nothing.

| Problem pattern         | Flag id                    |
| ----------------------- | -------------------------- |
| DbNotResponding         | `db_not_responding`        |
| ErgoAggregatorSlowdown  | `ergo_aggregator_slowdown` |
| FactoryCrisis           | `factory_crisis`           |
| HighCpuUsage            | `high_cpu_usage`           |

To turn a pattern on/off send a request similar to the following:

```sh
curl -X PUT "http://{IP_ADDRESS}/feature-flag-service/v1/flags/{FLAG_ID}" \
-H  "accept: application/json" \
-d '{"enabled": {VALUE}}'
```

You can also manage enabled problem patterns via the easyTrade frontend.

> **NOTE:** More information on the feature flag service's parameters available in [feature flag service's doc](src/feature-flag-service/README.md).

## Portfolio insights (demo feature)

An optional **Portfolio Insights** page shows an account's portfolio value, invested amount,
unrealized profit/loss (P/L), allocation per instrument, largest position and a `LOW` /
`MEDIUM` / `HIGH` concentration-risk badge. It also offers target-price and profit/loss
alerts with in-app notifications. Everything it shows is
**simulated demo data and not financial advice**: prices come from the existing generated
candles, and notifications are in-app Toasts only (no email or SMS). The feature is off by
default, and with it off the application behaves exactly as before.

### Feature flag

- Id `portfolio-insights-enabled`, tag `feature`. Unlike the snake_case problem-pattern ids,
  it is hyphenated. **Disabled by default.**
- Startup default: `ENABLE_PORTFOLIO_INSIGHTS` on `feature-flag-service`. Flag state lives
  in memory, so a restart restores the configured startup default: `false` as shipped,
  `true` where `ENABLE_PORTFOLIO_INSIGHTS=true` is set.
- Runtime toggle, again with no trailing slash:

  ```sh
  curl -X PUT "http://{IP_ADDRESS}/feature-flag-service/v1/flags/portfolio-insights-enabled" \
  -H "accept: application/json" \
  -d '{"enabled": true}'
  ```

- A deployment with `ENABLE_MODIFY=false` locks every flag, this one included. Its state
  then comes only from `ENABLE_PORTFOLIO_INSIGHTS` at startup.
- The flag is **not** listed on the frontend `/feature-flags` page, which shows only
  `problem_pattern` flags. Toggle it through the API.

When a toggle takes effect:

| Consumer                 | Sees the change                                                                     |
| ------------------------ | ----------------------------------------------------------------------------------- |
| broker-service endpoints | On the next request - the flag is read fresh on every request, with a 2 s deadline  |
| Alert evaluation         | At the start of its next cycle                                                      |
| Visible browser tab      | Within 15 s plus the 2 s read; at once on window focus or reconnect, and on any 403 |
| loadgen                  | At the next visit start                                                             |

While the flag is off, or `feature-flag-service` is unreachable, the feature fails closed:

- every new endpoint answers HTTP 403 with `{"error":"feature_disabled"}`;
- the navigation link is hidden, and `/insights` redirects to `/home`;
- alert evaluation does nothing.

### Endpoints

The seven endpoints belong to broker-service and are reached through the reverse proxy
under `/broker-service`, for example `http://{IP_ADDRESS}/broker-service/v1/alerts`.

| Method and path                                               | Purpose                                                                            |
| ------------------------------------------------------------- | ---------------------------------------------------------------------------------- |
| `GET /v1/portfolio/insights/{accountId}`                      | Portfolio figures, allocations, largest position and risk level                    |
| `POST /v1/alerts`                                             | Create an alert from `accountId`, `type`, `instrumentId`, `direction`, `threshold` |
| `GET /v1/alerts?accountId=`                                   | List the account's alerts, newest first                                            |
| `PATCH /v1/alerts/{id}`                                       | Enable or disable an alert with `{"enabled": bool}`; `true` re-arms it             |
| `DELETE /v1/alerts/{id}`                                      | Delete an alert together with its notification                                     |
| `GET /v1/alerts/notifications?accountId=&unacknowledged=true` | List triggered alerts; `unacknowledged=true` keeps only unacknowledged ones        |
| `POST /v1/alerts/{id}/acknowledge`                            | Acknowledge the notification of the alert's current arming                         |

Alert types are `TARGET_PRICE` (the threshold is a price) and `PROFIT_LOSS` (the threshold
is the holding's P/L percentage), and directions are `ABOVE` and `BELOW`. An alert triggers
only when the value strictly crosses its threshold, and each arming of an alert notifies at
most once: only the trigger write that wins records a notification. An evaluation without a
crossing records none, and so does a write that loses to another evaluator, a disable, a
delete or a re-arm. Re-arming starts a new arming. See
[`src/broker-service/README.md`](src/broker-service/README.md#portfolio-insights-and-alerts)
for statuses, error bodies and the `{"results": [...]}` list envelope, and
[`broker-service.http`](src/broker-service/broker-service.http) for runnable requests.

### Configuration

| Variable                            | Service                | Default | Meaning                                                                         |
| ----------------------------------- | ---------------------- | ------- | ------------------------------------------------------------------------------- |
| `ENABLE_PORTFOLIO_INSIGHTS`         | `feature-flag-service` | `false` | Startup value of the flag                                                       |
| `ALERT_EVALUATION_INTERVAL_SECONDS` | `broker-service`       | `60`    | Seconds between alert evaluation cycles                                         |
| `PORTFOLIO_INSIGHTS_ALERT_WEIGHT`   | `loadgen`              | `0`     | Weight of the opt-in `portfolio_insights_alert` visit; 0 keeps today's workload |

Accepted values, and what any other value does:

- `ENABLE_PORTFOLIO_INSIGHTS`: a boolean as Go's `strconv.ParseBool` reads it: `true`, `True`,
  `TRUE`, `t`, `T` or `1`, and `false`, `False`, `FALSE`, `f`, `F` or `0`. Unset, empty or any
  other value gives `false`, with no log line.
- `ALERT_EVALUATION_INTERVAL_SECONDS`: a whole number of seconds from 1 to 4294967. A
  fractional, non-numeric or out-of-range value, or none, gives 60 and the Warning
  `Invalid ALERT_EVALUATION_INTERVAL_SECONDS [<value>], using 60`.
- `PORTFOLIO_INSIGHTS_ALERT_WEIGHT`: a number as JavaScript's `Number()` reads it (an empty
  value is 0). A weight of 0 or below drops the visit. A value that is not a finite number,
  or a positive weight that, relative to the other visit weights, would give a visit more
  than `Number.MAX_SAFE_INTEGER` runs per weighted cycle, stops loadgen at startup with a
  `ConfigError`.

All three are declared in `compose.yaml`, `compose.dev.yaml` and
`helm/easytrade/values.yaml`, with these defaults. For a demo setup with no file edit:

```bash
# Compose: set both values for this start, or put the same two lines in .env
ENABLE_PORTFOLIO_INSIGHTS=true PORTFOLIO_INSIGHTS_ALERT_WEIGHT=1 make start

# Helm
helm upgrade --install easytrade helm/easytrade --namespace easytrade --create-namespace \
--set feature-flag-service.env.ENABLE_PORTFOLIO_INSIGHTS="true" \
--set loadgen.env.PORTFOLIO_INSIGHTS_ALERT_WEIGHT="1"
```

More detail in [`src/feature-flag-service/README.md`](src/feature-flag-service/README.md),
[`src/loadgen/README.md`](src/loadgen/README.md) and
[`helm/easytrade/README.md`](helm/easytrade/README.md).

### Database schema

An existing PostgreSQL database never gets the `Alerts` table by itself, and restarting a
persistent MSSQL database is not a safe way to add it, because that replay also duplicates the
seed data; see
[Getting the `Alerts` table into an existing database](#getting-the-alerts-table-into-an-existing-database)
in [Database](#database).

### Walkthrough

1. Enable the flag: start with `ENABLE_PORTFOLIO_INSIGHTS=true make start`, or, on a running
   stack, send the `PUT` above with `{"enabled": true}`. The broker applies the change on its
   next request, and a visible tab within 15 s plus the 2 s read deadline, at once on focus.
   A restart restores the startup default, and an `ENABLE_MODIFY=false` deployment cannot
   toggle it.
2. Log in with a demo user (see [EasyTrade users](#easytrade-users)) or a new account,
   deposit, and buy an instrument.
3. Open **Portfolio Insights** in the sidebar. Read the figures and the risk badge.
4. Pick an instrument you hold and read its current price `c` (the **Price** column of
   **Owned assets** on the home page), rounded to 8 decimal places. A target-price threshold
   must be above 0 with at most 10 integer and 8 fractional digits, and generated prices can
   be zero or negative, so pick one whose `c` lies in 0.00000002–9999999999.99999998. Before
   waiting, create two target-price alerts on it: `ABOVE` with threshold `c` minus 0.00000001
   and `BELOW` with threshold `c` plus 0.00000001; for a price of 152.37,
   `ABOVE 152.36999999` and `BELOW 152.37000001`. Whatever the next price is, at least one
   of the two is crossed.
5. Keep the tab visible: the notification poll runs every 15 s and pauses while the tab is
   hidden. Within two evaluation cycles (`ALERT_EVALUATION_INTERVAL_SECONDS`, 60 s by
   default) plus the next poll, up to 15 s later, a Toast and a notification appear for at
   least one of them.
6. Acknowledge the notification. Re-arm an alert with its "Re-arm" or "Enable" button to
   receive a new notification on its next crossing.

> **NOTE:** Cost basis is not stored; it is derived from the account's retained executed
> trades. Quantity older than that history, such as seeded holdings, is valued at the
> latest price and therefore shows near-zero P/L.

### Verifying a stack

These checks show that a stack built from this checkout renders, starts on a fresh database
with the `Alerts` table and an intact seed, and serves the feature. They cover six targets:
Compose dev, Compose release and Helm, each on MSSQL and on PostgreSQL. Run them in one
session of bash 5 or later from the repository root, with `curl` and `jq` installed;
`set -o pipefail` makes a failing command fail its pipeline.

**Render.** Every command exits 0; a failure prints `FAIL`.

```bash
set -o pipefail
# Expect ["<file>","false","60","0"], then ["<file>","true","60","1"], for each file
for f in compose.yaml compose.dev.yaml; do
  for opt in '' 'ENABLE_PORTFOLIO_INSIGHTS=true PORTFOLIO_INSIGHTS_ALERT_WEIGHT=1'; do
    env $opt docker compose -f "$f" config --format json | jq -c --arg f "$f" '[$f, (.services |
      ."feature-flag-service".environment.ENABLE_PORTFOLIO_INSIGHTS,
      ."broker-service".environment.ALERT_EVALUATION_INTERVAL_SECONDS,
      .loadgen.environment.PORTFOLIO_INSIGHTS_ALERT_WEIGHT)]' || echo "FAIL $f $opt"
  done
done

# The CI sequence, then the three Deployments on each dialect. Expect, twice:
#   easytrade-feature-flag-service ENABLE_PORTFOLIO_INSIGHTS "false"
#   easytrade-broker-service ALERT_EVALUATION_INTERVAL_SECONDS "60"
#   easytrade-loadgen PORTFOLIO_INSIGHTS_ALERT_WEIGHT "0"
helm dependency update helm/easytrade && helm lint helm/easytrade && helm template easytrade helm/easytrade > /dev/null || echo FAIL
PG='--set global.database.type=postgres --set db-mssql.enabled=false --set db-postgres.enabled=true'
for switches in '' "$PG"; do
  helm template easytrade helm/easytrade $switches \
    --show-only charts/feature-flag-service/templates/deployment.yaml \
    --show-only charts/broker-service/templates/deployment.yaml \
    --show-only charts/loadgen/templates/deployment.yaml |
    awk '/^  name: /{d=$2}
      $3 ~ /^(ENABLE_PORTFOLIO_INSIGHTS|ALERT_EVALUATION_INTERVAL_SECONDS|PORTFOLIO_INSIGHTS_ALERT_WEIGHT)$/ {v=$3; getline; print d, v, $2}' || echo FAIL
done
```

**Isolation.**

- **One target at a time:** every Compose target publishes the same host ports.
- **Before the first target**, `docker compose ls | grep -E 'compose(\.dev)?\.yaml'` must print
  nothing: a running project of either file would hold the ports and could serve stale
  images. Each project it lists is stopped first, with
  `docker compose -p "$NAME" -f "$FILE" stop`, `NAME` and `FILE` set to the name and file it
  lists. Stopping keeps the project's containers and data, and nothing in these checks removes
  a project they did not create.
- **One name per target:** the Compose projects `pi-dev-mssql`, `pi-dev-postgres`,
  `pi-rel-mssql` and `pi-rel-postgres`, and the Helm namespaces `easytrade-pi-mssql` and
  `easytrade-pi-postgres`, or another unused name where one of these is taken. Set `NAME`
  and `FILE`, or `NS`, to it: that one name and the dialect select the build, the start, the
  checks (`--project` of the scripts) and the teardown, and no step acts on another name.
- **One kube context on Helm:** set `CTX` to the disposable cluster's context. Every `helm`
  command below takes `--kube-context "$CTX"` and every `kubectl` command `--context "$CTX"`,
  so neither `HELM_KUBECONTEXT` nor a `kubectl config use-context` between steps can send a
  step to another cluster; keep `KUBECONFIG` unchanged in that shell. Helm also reads the
  `HELM_KUBE*` variables, such as `HELM_KUBEAPISERVER` and `HELM_KUBETOKEN`, and applies them
  over the context's own server and credentials, while kubectl reads none of them. The block
  therefore removes every `HELM_KUBE*` variable from the shell, so both clients take the
  server and credentials from the same kubeconfig context. Before anything else, it prints
  `context ok` only when no `HELM_KUBE*` variable is left, `CTX` is exactly one of the
  kubeconfig's contexts and its cluster answers within 25 s:

  ```bash
  CTX=my-disposable-cluster   # exactly as `kubectl config get-contexts -o name` lists it
  unset "${!HELM_KUBE@}"      # Helm's connection overrides; a readonly one stays and stops below
  if [ -z "${!HELM_KUBE*}" ] && [ -n "$CTX" ] &&
    kubectl config get-contexts -o name | grep -xF -- "$CTX" > /dev/null &&
    timeout -k 5 25 kubectl --context "$CTX" version > /dev/null
  then echo "context ok"
  else echo "STOP: $CTX is not a kubeconfig context, its cluster did not answer, or a HELM_KUBE* variable is still set"; fi
  ```

- **Unused name before each start:** a project that still exists, stopped included, starts
  again on its old database, and a matching name does not prove the project is yours. Check
  the exact name you chose; this prints `unused` only when the project list was read and
  holds no project of that name. On Helm, `kubectl --context "$CTX" get namespace "$NS"` must
  fail with `NotFound`:

  ```bash
  if docker compose ls -a --format json | jq -e --arg n "$NAME" 'all(.[]; .Name != $n)' > /dev/null
  then echo "$NAME unused"; else echo "STOP: $NAME is taken, or the project list was unreadable"; fi
  ```

  If the name is your own leftover from an earlier run of these checks, remove it with the
  teardown below. On Helm, the teardown deletes a namespace only when its `easytrade-pi-run`
  label in `CTX` equals `RUN`, so set `RUN` to the value that run's install printed.
  Otherwise leave it untouched, report the collision and choose another unused name.
- **Dialect:** `DB_TYPE` and `DB_URL` in the shell take precedence over `.env`, which stays
  unedited. The first lines below set `DIALECT` to the target's `mssql` or `postgres` and
  build its `DB_URL`, replacing any `DB_URL` already in the shell, because each target needs
  its own dialect's URL. The commands pass both to `make` as `DB_TYPE` and `DB_URL`, and
  `${DB_URL:?}` stops them when no URL could be built.
- **Credentials:** `DB_PASSWORD`, `DB_URL` and the registry credentials are runtime inputs,
  from `.env`, the shell, `docker login` or `--set`, and are never committed. The password in
  `DB_URL` is the one Compose resolves for the stack's `db`: the shell's exported
  `DB_PASSWORD`, or else the one in `.env`, with Compose's own quote handling. It is
  percent-encoded only in the URL's userinfo, so db-adapter decodes the same password even
  when it holds `/`, `#`, `@` or `%`, and it is never printed.

**Build and start.** Set the values once per target, in the shell that runs its checks and
teardown, then run the target's commands:

```bash
# Values for this target; NAME and FILE, or CTX and NS, are those chosen under Isolation
DIALECT=mssql   # or postgres
# The db password Compose resolves for the stack, percent-encoded for the URL and never
# printed; `compose config` writes each $ as $$, which gsub undoes
DB_URL=
if [[ $DIALECT != mssql && $DIALECT != postgres ]]; then
  echo "FAIL: DIALECT must be mssql or postgres"
elif ! userinfo=$(DB_TYPE="$DIALECT" docker compose -f compose.dev.yaml config --format json |
  jq -er '.services.db.environment.SA_PASSWORD | select(length > 0) | gsub("[$][$]"; "$") | @uri'); then
  echo "FAIL: DB_PASSWORD is unset or empty, or Compose could not read it"
elif [[ $DIALECT == mssql ]]; then
  DB_URL="sqlserver://sa:$userinfo@db:1433?database=TradeManagement&encrypt=disable"
else
  DB_URL="postgres://postgres:$userinfo@db:5432/TradeManagement?sslmode=disable"
fi

# Compose dev, per dialect
DB_TYPE="$DIALECT" DB_URL="${DB_URL:?}" make DOCKER_COMPOSE_CMD="docker compose -p ${NAME:?}" build start

# Compose release: build once, then start per dialect with the same REGISTRY, one you can push
# to, and TAG, one no earlier build used
REGISTRY=registry.example.com/easytrade TAG="pi-$(date +%Y%m%d%H%M%S)"
REGISTRY="$REGISTRY" TAG="$TAG" make build-prod
REGISTRY="$REGISTRY" TAG="$TAG" DB_TYPE="$DIALECT" DB_URL="${DB_URL:?}" \
  make DOCKER_COMPOSE_CMD="docker compose -p ${NAME:?}" start-remote

# Helm: push the build-prod images once, then install per dialect on a disposable cluster,
# adding $PG for PostgreSQL. `create` fails on a namespace that exists, so the install runs
# only in a new namespace in CTX, labelled with this run's RUN for the teardown, and only
# while no HELM_KUBE* variable is set: one exported after the context check moves helm off CTX
REGISTRY="$REGISTRY" TAG="$TAG" make push
RUN="pi-$(date +%Y%m%d%H%M%S)-$RANDOM"; echo "RUN=$RUN"
if [ -z "${!HELM_KUBE*}" ]; then
  kubectl --context "${CTX:?}" create namespace "${NS:?}" &&
    kubectl --context "$CTX" label namespace "$NS" "easytrade-pi-run=$RUN" &&
    helm upgrade --install easytrade helm/easytrade --kube-context "$CTX" \
      --namespace "${NS:?}" --create-namespace \
      --set global.image.baseRepository="$REGISTRY" --set global.image.tag="$TAG" --wait --timeout 15m
else echo "STOP: a HELM_KUBE* variable is set and would override CTX for helm; nothing installed"; fi
```

| Target          | Why no stale image or data is used                                                                                                                      |
| --------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Compose dev     | `build` rebuilds every image from the checkout, the dialect-named `easytrade-db-<dialect>` included, and a new project has no volume yet                |
| Compose release | `compose.build.yaml` builds every image under the unique tag, both database images included, and `compose.yaml` runs `db-${DB_TYPE}` under the same tag |
| Helm            | The unique tag replaces the default `latest`, and persistence is off by default, so each database pod starts empty                                      |

**Runtime checks**, on every target, with the values above and `NAME` and `FILE`, or `CTX`
and `NS`, still set. Set the helpers first, then `BASE`. Every wait is a bounded poll with a
5-minute deadline, and any SQL error fails the check.

`poll` keeps time with `EPOCHREALTIME`, a microsecond clock that needs bash 5 or later;
without it `poll` fails at once. An attempt starts only while at least 1 s is left and gets
`budget`, the whole seconds left, up to 30 s. A success at or after the deadline fails. The
pause after a failed attempt is 5 s or the time left, whichever is shorter, so a failing
`poll` returns by the deadline.

`curl` takes `budget` as its limit. `bound`, which needs GNU `timeout` (coreutils), has a
Docker or kubectl call ended by `budget`: TERM 5 s before it when the budget allows, KILL at
it. In the container, the SQL client gets `(budget - 12) / 2` s, rounded down and at least 1,
to log in and as much for each statement, and the container's `timeout` kills it 2 s after
both. With a 30 s budget that is 9 s each and a kill at 20 s, so the client reports its own
timeout before `bound` sends TERM at 25 s. A helper called outside `poll`, as for the
catalog, has a 30 s budget.

`db` detaches stdin, so Docker never reads the terminal. `mssql` runs the image's own client
with the container's `SA_PASSWORD`, which reaches the client through `SQLCMDPASSWORD`, not
its command line, and its `-b` turns any SQL error into a nonzero exit; `pgsql` stops at the
first error with `ON_ERROR_STOP=1`.

```bash
bound() { local b=${budget:-30}
  if ((b > 5)); then timeout -k 5 $((b - 5)) "$@"; else timeout -s KILL "$b" "$@"; fi; }
db() { bound docker compose -p "$NAME" -f "$FILE" exec -T db "$@" < /dev/null; }
dblog() { bound docker compose -p "$NAME" -f "$FILE" logs db; }
proxylog() { bound docker compose -p "$NAME" -f "$FILE" logs --no-color --no-log-prefix reverse-proxy; }
# Helm instead: POD=easytrade-db-$DIALECT-0
#   db() { bound kubectl --context "$CTX" -n "$NS" exec "$POD" -- "$@"; }
#   dblog() { bound kubectl --context "$CTX" -n "$NS" logs "$POD"; }
#   proxylog() { bound kubectl --context "$CTX" -n "$NS" logs deploy/easytrade-reverse-proxy; }
poll() { local now=${EPOCHREALTIME/[.,]/} end left budget pause
  [[ $now =~ ^[0-9]+$ ]] || { echo "FAIL: poll needs bash 5 or later" >&2; return 1; }
  end=$((now + 300000000))
  while ((left = end - now, (budget = left / 1000000) >= 1)); do ((budget < 30)) || budget=30
    "$@" && { now=${EPOCHREALTIME/[.,]/}; ((now < end)) && return 0; break; }
    now=${EPOCHREALTIME/[.,]/}; ((left = end - now, left > 0)) || break; ((left < 5000000)) || left=5000000
    printf -v pause '%d.%06d' $((left / 1000000)) $((left % 1000000)); sleep "$pause"; now=${EPOCHREALTIME/[.,]/}
  done; echo "FAIL: $*" >&2; return 1; }
sqlt() { local b=${budget:-30}; echo $((b > 14 ? (b - 12) / 2 : 1)); }
mssql() { db sh -c 'SQLCMDPASSWORD="$SA_PASSWORD" timeout -s KILL $(($2 * 2 + 2)) /opt/mssql-tools/bin/sqlcmd -S localhost -U sa -d TradeManagement -b -l "$2" -t "$2" -W -s "|" -Q "$1"' _ "$1" "$(sqlt)"; }
pgsql() { local t; t=$(sqlt); db timeout -s KILL $((t * 2 + 2)) env PGCONNECT_TIMEOUT="$t" PGOPTIONS="-c statement_timeout=${t}000" psql -v ON_ERROR_STOP=1 -U postgres -d TradeManagement -c "$1"; }
```

MSSQL targets run every check but the PostgreSQL schema; PostgreSQL targets skip the two
MSSQL checks.

**Base URL.** `BASE` is the selected target's reverse proxy, never a fixed address. On
Compose it is the host port that `NAME` publishes for the proxy's port 80. On Helm it is a
port-forward in `CTX` and `NS` on `PF_PORT`, a free local port you choose; the forward counts
only while its process runs and once it has printed `Forwarding from 127.0.0.1:$PF_PORT`,
within 20 s, since a forward that cannot claim its port exits and leaves the port to whatever
holds it. Otherwise `BASE` stays empty and the block prints `FAIL`:

```bash
# Compose
BASE=; PORT=$(bound docker compose -p "${NAME:?}" -f "${FILE:?}" port reverse-proxy 80)
if [[ $PORT =~ ^([^[:space:]]+):([0-9]{1,5})$ ]]; then
  case ${BASH_REMATCH[1]} in 0.0.0.0) host=127.0.0.1 ;; '[::]') host='[::1]' ;; *) host=${BASH_REMATCH[1]} ;; esac
  BASE="http://$host:${BASH_REMATCH[2]}"
else echo "FAIL: no reverse-proxy port published by $NAME, BASE not set"; fi
# Helm
BASE=; PF_PORT=18080   # a free local port of your choice
PF_LOG=$(mktemp); kubectl --context "${CTX:?}" -n "${NS:?}" port-forward svc/easytrade-reverse-proxy \
  "${PF_PORT:?}:8080" > "$PF_LOG" 2>&1 & PF=$!
for _ in {1..20}; do kill -0 "$PF" 2> /dev/null || break
  if grep -F "Forwarding from 127.0.0.1:$PF_PORT -> " "$PF_LOG" > /dev/null; then BASE="http://127.0.0.1:$PF_PORT"; break; fi
  sleep 1; done
[ -n "$BASE" ] || { echo "FAIL: no port-forward on $PF_PORT, BASE not set"; kill "$PF" 2> /dev/null; }
```

**Readiness** through the reverse proxy, then the **target**. A 200 from `readyz` shows only
that something answers at `BASE`, not that it is the selected target. `tag` therefore draws
16 random bytes as `NONCE`, which a request carries as `pi-target=<NONCE>`, and
`logged METHOD PATH` polls the target's own reverse-proxy log, read with `proxylog`, for that
request line with status 200. `live` proves `BASE` afresh with such a `readyz` GET, as the
scripts under `scripts/portfolio-insights/` do. `TARGET` keeps `BASE` only once `live`
passes, and the runtime path changes nothing without it:

```bash
ready() { [ "$(curl -s --max-time "${budget:-30}" -o /dev/null -w '%{http_code}' "$BASE$1")" = 200 ]; }
tag() { NONCE=$(od -An -N16 -tx1 /dev/urandom | tr -d ' \r\n') && [[ $NONCE =~ ^[0-9a-f]{32}$ ]]; }
# PATH is a fixed literal; an optional third argument is the query before pi-target, ending in &
logged() { proxylog | grep -E "\"$1 $2[?]$3pi-target=$NONCE HTTP/[0-9.]+\" 200 " > /dev/null; }
live() { [ -n "$BASE" ] && tag && ready "/broker-service/readyz?pi-target=$NONCE" && poll logged GET /broker-service/readyz; }
poll ready /broker-service/readyz && poll ready /feature-flag-service/readyz && echo ready
TARGET=; if live; then TARGET=$BASE; echo "target ok: $BASE"; else echo "FAIL: $BASE is not shown to serve the selected target"; fi
```

**MSSQL initialisation.** `Setup done` is printed even after a failed script, so it only marks
the end of the run. `setup_done` keeps the `db` log it read, and a failed read is a failed
attempt. That log must hold no `Msg <n>, Level <11 or above>` line:

```bash
setup_done() { LOG=$(dblog) && grep 'Setup done' <<< "$LOG" > /dev/null; }
poll setup_done && if grep -E 'Msg [0-9]+, Level (1[1-9]|2[0-9])' <<< "$LOG"; then echo FAIL; else echo "init ok"; fi
```

**MSSQL catalog** of `dbo.Alerts`, read from `sys.columns`, `sys.key_constraints`,
`sys.foreign_keys`, `sys.check_constraints` and `sys.indexes`:

```bash
CATALOG=$(cat <<'SQL'
SET NOCOUNT ON;
DECLARE @t int = OBJECT_ID(N'dbo.Alerts');
SELECT kind, name, detail FROM (
  SELECT 1 AS g, column_id AS n, 'column' AS kind, name,
    TYPE_NAME(user_type_id) + CASE TYPE_NAME(user_type_id)
      WHEN 'varchar' THEN CONCAT('(', max_length, ') ', collation_name)
      WHEN 'decimal' THEN CONCAT('(', precision, ',', scale, ')')
      WHEN 'datetimeoffset' THEN CONCAT('(', scale, ')') ELSE '' END
    + IIF(is_nullable = 1, ' NULL', ' NOT NULL') COLLATE DATABASE_DEFAULT AS detail
  FROM sys.columns WHERE object_id = @t
  UNION ALL SELECT 2, 0, 'key', k.name, CONCAT(k.type_desc, ' ', i.type_desc) COLLATE DATABASE_DEFAULT
  FROM sys.key_constraints k JOIN sys.indexes i ON i.object_id = k.parent_object_id AND i.index_id = k.unique_index_id
  WHERE k.parent_object_id = @t
  UNION ALL SELECT 3, 0, 'foreign key', name,
    CONCAT(OBJECT_NAME(referenced_object_id), ' ON DELETE ', delete_referential_action_desc) COLLATE DATABASE_DEFAULT
  FROM sys.foreign_keys WHERE parent_object_id = @t
  UNION ALL SELECT 4, 0, 'check', NULL, definition COLLATE DATABASE_DEFAULT
  FROM sys.check_constraints WHERE parent_object_id = @t
  UNION ALL SELECT 5, 0, 'index', i.name, CONCAT(i.type_desc, ' (',
    STRING_AGG(COL_NAME(c.object_id, c.column_id), ', ') WITHIN GROUP (ORDER BY c.key_ordinal), ')') COLLATE DATABASE_DEFAULT
  FROM sys.indexes i JOIN sys.index_columns c ON c.object_id = i.object_id AND c.index_id = i.index_id
  WHERE i.object_id = @t AND i.is_primary_key = 0 GROUP BY i.name, i.type_desc
) x ORDER BY g, n, name, detail;
SQL
)
mssql "$CATALOG"
```

It must print exactly:

```text
kind|name|detail
----|----|------
column|Id|uniqueidentifier NOT NULL
column|AccountId|uniqueidentifier NOT NULL
column|Type|varchar(12) Latin1_General_BIN2 NOT NULL
column|InstrumentId|uniqueidentifier NOT NULL
column|Direction|varchar(5) Latin1_General_BIN2 NOT NULL
column|Threshold|decimal(18,8) NOT NULL
column|Enabled|bit NOT NULL
column|ArmingRevision|int NOT NULL
column|TriggeredAt|datetimeoffset(6) NULL
column|TriggerValue|decimal(28,8) NULL
column|Acknowledged|bit NOT NULL
column|CreatedAt|datetimeoffset(6) NOT NULL
key|PK_Alerts|PRIMARY_KEY_CONSTRAINT CLUSTERED
foreign key|FK_Alerts_Accounts|Accounts ON DELETE CASCADE
foreign key|FK_Alerts_Instruments|Instruments ON DELETE NO_ACTION
check|NULL|(([Direction]='BELOW' OR [Direction]='ABOVE') AND datalength([Direction])=(5))
check|NULL|([Type]='TARGET_PRICE' AND datalength([Type])=(12) OR [Type]='PROFIT_LOSS' AND datalength([Type])=(11))
index|IX_Alerts_AccountId|NONCLUSTERED (AccountId, CreatedAt)
```

**PostgreSQL schema.** `poll pgsql '\d "Alerts"'` exits 0 and lists the same twelve columns
with the types of `src/db/postgres/sql-scripts/13-alerts.sql`, `PK_Alerts` and
`IX_Alerts_AccountId` on `("AccountId", "CreatedAt")`, `FK_Alerts_Accounts` with
`ON DELETE CASCADE` and `FK_Alerts_Instruments`. It also lists six checks with generated
names, where MSSQL has two: the `Type` and `Direction` values, `Threshold` and
`TriggerValue` not `NaN`, and finite `CreatedAt` and `TriggeredAt`. The image runs its init
scripts before it accepts external connections, but `psql` inside the container can connect
while they run, hence the poll.

**Seed intact.** `Instruments` holds 15 rows, and the first preset account owns all 15
instruments, so the dialect's query prints 15 and 15. The two readiness endpoints do not show
that db-adapter serves, so the preset account is read with a poll. `preset` keeps the id only
when it is a canonical lowercase GUID, the form user-service returns, and empties `ACCOUNT`
otherwise, so nothing else from the response reaches the SQL. The query runs only after
`poll preset` succeeded:

```bash
is_id() { [[ $1 =~ ^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$ ]]; }
preset() { if ACCOUNT=$(curl -fsS --max-time "${budget:-30}" "$BASE/user-service/api/accounts/presets?limit=1" |
  jq -re '.results[0].id') && is_id "$ACCOUNT"; then return 0; fi; ACCOUNT=; return 1; }
if poll preset; then case $DIALECT in
  mssql) mssql "SELECT (SELECT COUNT(*) FROM Instruments) AS instruments, (SELECT COUNT(DISTINCT InstrumentId)
    FROM Ownedinstruments WHERE AccountId = '$ACCOUNT' AND Quantity > 0) AS owned" ;;
  postgres) pgsql "SELECT (SELECT count(*) FROM \"Instruments\") AS instruments, (SELECT count(DISTINCT \"InstrumentId\")
    FROM \"Ownedinstruments\" WHERE \"AccountId\" = '$ACCOUNT' AND \"Quantity\" > 0) AS owned" ;;
esac; else echo "FAIL: no preset account id"; fi
```

**Runtime path to the table.** Record the flag, which must read `true` or `false`, enable it,
read the same account's alerts, then restore the recorded value, even when the read fails.
Each request carries its own `tag` and counts only once `logged` finds it with status 200 in
the target's proxy log, so no answer from another listener that took over `BASE` is used.
Each `PUT` goes out only right after `live` has proved `BASE` again, and nothing is sent when
that fails. Without `TARGET` equal to `BASE`, an account id from `preset` or a readable flag,
the flag is left unchanged and the block prints `FAIL`. The toggle runs in a subshell whose
trap, installed before the first `PUT`, runs when the subshell exits, on Ctrl-C or TERM
included. Once the enable `PUT` may have gone out, the trap restores the recorded value, reads
the flag back and prints `flag restored` only when the target logged both and holds that value
again. Otherwise its `FAIL` leaves the restore unresolved: the target's flag may still be
`true`, so set the recorded value there once the target is reachable. The read must print
`{"results":[]} 200`, logged by the target, which shows db-adapter reads the new table:

```bash
FLAG=/feature-flag-service/v1/flags/portfolio-insights-enabled
get_flag() { local v; tag && v=$(curl -fsS --max-time 10 "$BASE$FLAG?pi-target=$NONCE" | jq -r '.enabled | booleans') &&
  poll logged GET "$FLAG" && echo "$v"; }
put_flag() { live && tag && SENT=1 && curl -fsS --max-time 10 -X PUT "$BASE$FLAG?pi-target=$NONCE" \
  -H 'accept: application/json' -d "{\"enabled\": $1}" > /dev/null && poll logged PUT "$FLAG"; }
restore() { trap '' INT TERM; trap - EXIT
  if [ -z "$SENT" ]; then echo "flag not changed: no PUT was sent"
  elif put_flag "$PRIOR" && [ "$(get_flag)" = "$PRIOR" ]; then echo "flag restored to $PRIOR"
  else echo "FAIL: restoring $PRIOR on $TARGET is unresolved; its flag may still be true: PUT $PRIOR there once it is reachable"; fi; }
if [[ -z $TARGET || $TARGET != "$BASE" ]]; then echo "FAIL: BASE is not the verified target, flag not changed"
elif ! is_id "$ACCOUNT"; then echo "FAIL: no preset account id, flag not changed"
elif ! PRIOR=$(get_flag) || [[ ! $PRIOR =~ ^(true|false)$ ]]; then echo "FAIL: flag state unreadable, not changed"
else SENT=; (
  trap restore EXIT; trap 'exit 1' INT TERM
  if put_flag true; then
    if tag && OUT=$(curl -sS --max-time 10 -w ' %{http_code}' "$BASE/broker-service/v1/alerts?accountId=$ACCOUNT&pi-target=$NONCE") &&
      poll logged GET /broker-service/v1/alerts "accountId=$ACCOUNT&"; then echo "$OUT"
    else echo "FAIL: the alerts read was not logged with 200 by the target: $OUT"; fi
  else echo "FAIL: flag not enabled"; fi
); fi
```

**Full suites**, on each Compose dev project before its teardown:

- the db-adapter [real-database tests](src/db-adapter/README.md#real-database-tests), with the
  `localhost` form of `DB_URL`, since the dev `db` publishes 1433 and 5432;
- `bash scripts/portfolio-insights/e2e.sh --base-url "$BASE" --compose-file "$FILE" --project "$NAME"`,
  after installing `src/loadgen` for its browser check as
  [its README](src/loadgen/README.md#local-usage) describes. The browser check runs Chrome
  with its sandbox, so it must run as a non-root user (a run as root fails its setup), and
  holds Chrome to the app's host and port through its own local deny proxy. `perf.sh` and
  `loadgen-check.sh` take the same options; run one script at a time. Each script first checks that `--base-url`
  is served by the reverse proxy of `--project`, and stops before any change otherwise.

**Teardown**, before the next target:

```bash
# Compose
VOL=$(docker inspect --format '{{range .Mounts}}{{if and (eq .Type "volume") (eq .Destination "/var/lib/postgresql/data")}}{{.Name}}{{end}}{{end}}' \
  "$(docker compose -p "${NAME:?}" -f "${FILE:?}" ps -aq db)")
# Keep VOL only if it is the image's anonymous volume, never a named or external one
if [ -n "$VOL" ] && [ "$(docker volume ls -q --filter label=com.docker.volume.anonymous \
  --filter "name=$VOL")" != "$VOL" ]; then VOL=; fi
docker compose -p "${NAME:?}" -f "${FILE:?}" down --volumes --remove-orphans
if [ -n "$VOL" ] && docker volume inspect "$VOL" > /dev/null 2>&1; then docker volume rm "$VOL"; fi
# Helm: only the namespace this run created and labelled, in CTX
kill "$PF"; rm -f "$PF_LOG"
LABEL=$(kubectl --context "${CTX:?}" get namespace "${NS:?}" -o jsonpath='{.metadata.labels.easytrade-pi-run}')
if [ -z "${!HELM_KUBE*}" ] && [ -n "$LABEL" ] && [ "$LABEL" = "${RUN:?}" ]; then
  helm uninstall easytrade --kube-context "$CTX" -n "$NS" && kubectl --context "$CTX" delete namespace "$NS"
else echo "STOP: a HELM_KUBE* variable is set, or $NS in $CTX does not carry this run's label $RUN; nothing deleted"; fi
```

The teardown acts only on the `NAME`, `FILE`, `CTX` and `NS` you chose and checked before the
start. `${NAME:?}`, `${FILE:?}`, `${CTX:?}`, `${NS:?}` and `${RUN:?}` stop the command when
that variable is unset or empty, since an empty `-p` falls back to Compose's default project,
an empty `--context` to the current context and an empty `-n` to the context's namespace. On
Helm, every command names `CTX`, and the uninstall and the namespace deletion run only when
no `HELM_KUBE*` variable is set, so helm cannot uninstall from another cluster than the one
kubectl deletes the namespace in, and `NS` in `CTX` carries the `easytrade-pi-run` label with
this run's `RUN`, which the install step set on the namespace it created; otherwise the
teardown prints `STOP` and deletes nothing.
On Compose, `down --volumes` removes the project's containers, its network and the
volume created with its current `db` container. After a PostgreSQL `db`
recreate, the current container mounts the earlier volume by name, which `down --volumes`
leaves behind, so the teardown first records the one volume mounted at
`/var/lib/postgresql/data`, the PostgreSQL data directory, and removes it afterwards, but
only if Docker labelled it `com.docker.volume.anonymous`, the image's own data volume: a
named or external volume that an override file mounts there is never removed. The MSSQL
`db` mounts no volume, and `VOL` stays empty. See
[Getting the `Alerts` table into an existing database](#getting-the-alerts-table-into-an-existing-database).
On Helm, deleting the namespace also deletes any PVC.

## EasyTrade on Dynatrace - how to configure

All Dynatrace configuration required for Easytrade should be applied using [Monaco](https://github.com/Dynatrace/dynatrace-configuration-as-code). More information on how to deploy it can be found in the [`monaco` directory](./monaco).

### Business events in Dynatrace

EasyTrade application has been developed in order to showcase business events. Usually business events can be created in two ways:

- directly - using one of Dynatrace SDKs in the code - so for example in Javascript or Java
- indirectly - configure catch rules for request that are monitored by Dynatrace

If you want to learn more about business events then we suggest looking at the information on our website: [Business event capture](https://docs.dynatrace.com/docs/observe/business-observability/bo-events-capturing). There you will find information on how to create events directly (with OpenKit, Javascript, Android and more) and indirectly with capture rules in Dynatrace.

For those interested in creating capturing rules for easyTrade we suggest to have a look at the configuration exported with Monaco in this repository. Have a look at the [README](./monaco/README.md)

The [Portfolio insights](#portfolio-insights-demo-feature) feature adds two business events.
The frontend sends them directly through its existing business-event helper, so no Monaco
capture rule is needed:

- `com.easytrade.portfolio-insights.view` - once per successful page load, with
  `accountId`, `holdingCount` and `riskLevel`.
- `com.easytrade.alert.create` - after a successful create (201), with `accountId`,
  `alertId`, `type`, `instrumentId`, `direction` and `threshold`, the exact submitted
  decimal as a string.

## Body types

EasyTrade network traffic is handled by REST requests using mostly JSON payloads. However, some of the services
can also handle XML requests. Data types are negotiated based on `Accept` and `Content-Type` headers.

#### XML compatible services

| Service                                                           | Accepted XML MIME types                            |
| ----------------------------------------------------------------- | -------------------------------------------------- |
| [CreditCardOrderService](src/credit-card-order-service/README.md) | `application/xml`                                  |
| [OfferService](src/offer-service/README.md)                       | `application/xml`; `text/xml`                      |
| [PricingService](src/pricing-service/README.md)                   | `application/xml`                                  |

## Local Dynatrace MCP Server

This repository comes with the [local Dynatrace MCP Server](https://github.com/dynatrace-oss/dynatrace-mcp) pre-configured for VSCode. You can read more about [MCP Servers on VSCode](https://code.visualstudio.com/docs/copilot/customization/mcp-servers).
In order to try it out, you need access to the [Dynatrace Playground Environment](https://docs.dynatrace.com/docs/discover-dynatrace#playground), as well as access to [GitHub Copilot](https://github.com/features/copilot).

If everything is setup, please open **Copilot Chat** in VSCode, switch to **Agent mode**, and ask questions like 

> Which environment am I connected to?

> Are there any problems with my components on Dynatrace?

> Are there any security vulnerabilities for my component?
