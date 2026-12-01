# Database images

All of EasyTrade's persistent state lives in one database, `TradeManagement`, served by the
`db` service. This folder holds one Docker build context per dialect: `mssql/` (SQL Server,
the default) and `postgres/`. `DB_TYPE` in the repository's [`.env`](../../.env) selects
which one runs, and `DB_URL` must point at the same dialect.
[db-adapter](../db-adapter/README.md) is the only component that connects to the database;
every other service reaches it over gRPC.

| Where                | What it does with these images                                                                  |
| -------------------- | ----------------------------------------------------------------------------------------------- |
| `compose.dev.yaml`   | Builds `src/db/${DB_TYPE}` and runs it as the `db` service, image `easytrade-db-${DB_TYPE}`     |
| `compose.build.yaml` | Builds `db-mssql` from `src/db/mssql` and `db-postgres` from `src/db/postgres` for the registry |
| `compose.yaml`       | Runs the pre-built `${REGISTRY}/db-${DB_TYPE}:${TAG}` image as the `db` service                 |
| Helm                 | Runs the `db-mssql` StatefulSet (enabled by default) or `db-postgres` (disabled by default)     |

The schema and the seed data ship inside these images. A schema change is a script change in
this folder: it needs no edit to the Compose files or the Helm values, only a rebuilt image
and, for an existing database, the [recreate procedure](#recreating-the-database).

## Layout

```text
mssql/
  Dockerfile               SQL Server 2022 Express; sql-scripts/ -> /my-app, debug/ -> /my-app/debug
  sql-scripts/
    entrypoint.sh          starts run-initialization.sh beside sqlservr on every container start
    run-initialization.sh  creates the database, then runs the table scripts from a fixed list
    create-database.sql    CREATE DATABASE TradeManagement
    sql-<table>.sql        one script per table: its schema, and its seed rows where it has any
  debug/
    _sqlcmd.sh             sqlcmd helper sourced by the other debug scripts
    check-db.sh            row counts, accounts with balances, greatest-Id price row per instrument
    show-account.sh        legacy: takes a numeric account id, so it cannot show a current account
postgres/
  Dockerfile               postgres:16-alpine; sql-scripts/ -> /docker-entrypoint-initdb.d/
  sql-scripts/
    NN-<table>.sql         one script per table, run in filename order
```

Both Dockerfiles copy their whole `sql-scripts/` folder, so a new script is picked up without
a Dockerfile change.

## Script order

| Step     | PostgreSQL (`postgres/sql-scripts/`)         | MSSQL (`mssql/sql-scripts/`)                                    |
| -------- | -------------------------------------------- | --------------------------------------------------------------- |
| Database | Created by the base image from `POSTGRES_DB` | `create-database.sql`, retried up to 50 times until it succeeds |
| 1        | `01-packages.sql`                            | `sql-packages.sql`                                              |
| 2        | `02-accounts.sql`                            | `sql-accounts.sql`                                              |
| 3        | `03-balance.sql`                             | `sql-balance.sql`                                               |
| 4        | `04-products.sql`                            | `sql-products.sql`                                              |
| 5        | `05-instruments.sql`                         | `sql-instruments.sql`                                           |
| 6        | `06-pricing.sql`                             | `sql-pricing.sql`                                               |
| 7        | `07-ownedinstruments.sql`                    | `sql-ownedinstruments.sql`                                      |
| 8        | `08-trades.sql`                              | `sql-trades.sql`                                                |
| 9        | `09-balancehistory.sql`                      | `sql-balancehistory.sql`                                        |
| 10       | `10-creditcardorders.sql`                    | `sql-creditcardorders.sql`                                      |
| 11       | `11-creditcardorderstatus.sql`               | `sql-creditcardorderstatus.sql`                                 |
| 12       | `12-creditcards.sql`                         | `sql-creditcards.sql`                                           |
| 13       | `13-alerts.sql`                              | `sql-alerts.sql`                                                |

- **PostgreSQL:** the base image's entrypoint runs every file in `/docker-entrypoint-initdb.d`
  in filename order, so the numeric prefix encodes the dependency order.
- **MSSQL:** `run-initialization.sh` runs `create-database.sql`, then one `sqlcmd` call per
  script in the order the list is written, not by filename. Each script switches to the
  database with `USE [TradeManagement]`. The script prints `Setup done` after the last call
  whether or not every script succeeded.
- Both dialects create the same tables with identical table and column names. Primary keys,
  foreign keys and indexes are named explicitly, with the same names on both (for example
  `PK_Alerts`, `FK_Alerts_Accounts` and `IX_Alerts_AccountId`).
- CHECK constraints and defaults are declared without names. PostgreSQL names each check
  `<Table>_<Column>_check` and gives defaults no name; SQL Server generates `CK__` and `DF__`
  names from truncated table and column names and a hex suffix (for example
  `CK__Alerts__Directio__09A971A2`). Nothing may refer to them by name.
- Check expressions are written per dialect where the types behave differently. Outside
  `Alerts`, the enum checks lowercase the value on PostgreSQL, while SQL Server's
  case-insensitive default collation already ignores case. The `Alerts` columns `Type`
  (`VARCHAR(12)`) and `Direction` (`VARCHAR(5)`) store only the exact enum values on both.
  db-adapter's `CreateAlert` accepts only those exact values and refuses any other with
  `InvalidArgument` before writing. Raw SQL input is normalised first: spaces beyond the
  column width are dropped before the check, always on PostgreSQL and on SQL Server at its
  default settings, so `'TARGET_PRICE '` or `'ABOVE '` is stored as the exact value. A
  variant within the width, such as `'target_price'` or `'PROFIT_LOSS '`, fails the check;
  SQL Server needs the binary collation and `DATALENGTH` for that, because its `=` ignores
  trailing spaces and, under the default collation, case.
  PostgreSQL also gives `Alerts` four checks refusing `NaN` and infinite timestamps, which
  the SQL Server types cannot store.
- The two script sets are hand-maintained parallel ports and must be kept in sync.

## Adding a table to both dialects

- [ ] **PostgreSQL:** add `NN-<table>.sql` with the next free prefix, so it sorts after every
      table it references.
- [ ] **MSSQL:** add `sql-<table>.sql` in the `USE [TradeManagement]` / `GO` layout of the
      existing scripts. Add its `sqlcmd` line to `run-initialization.sh` after the scripts it
      depends on (in practice, the end of the list) and before the `END=` line; the existing
      lines keep their order.
- [ ] Add a branch for the table to the row-count `UNION ALL` in `mssql/debug/check-db.sh`.
- [ ] Keep table and column names identical on both dialects; db-adapter quotes identifiers,
      so PascalCase names work on both. Name primary keys, foreign keys and indexes
      explicitly, with the same names on both. CHECK expressions may differ per dialect where
      the types behave differently, and nothing may depend on the generated names of CHECK
      constraints or defaults.
- [ ] Use single-quoted string literals in T-SQL, so the script runs with `QUOTED_IDENTIFIER`
      on or off (for example through `sqlcmd -I`).
- [ ] Guard creation, so a rerun or a manual apply is harmless: `CREATE TABLE IF NOT EXISTS`
      on PostgreSQL, `IF OBJECT_ID(N'dbo.<Table>', N'U') IS NULL` on MSSQL.
- [ ] Put the data access in db-adapter (`src/db-adapter/repository/sql/`), never in another
      service.
- [ ] Neither Dockerfile changes. Existing databases need the
      [recreate procedure](#recreating-the-database).

## Debug scripts (MSSQL)

The MSSQL image ships bash helpers under `debug/`. They run inside the container, whose
working directory is `/my-app`, and connect to `TradeManagement` as `sa` with the
container's own `SA_PASSWORD`.

```sh
# Compose dev stack, from the repository root
docker compose -f compose.dev.yaml exec db ./debug/check-db.sh

# Helm: pod 0 of the MSSQL StatefulSet (easytrade-db-mssql-0 with the default names)
release=easytrade    # your release name
namespace=easytrade  # its namespace
app=db-mssql         # its app.kubernetes.io/name label; a nameOverride changes it (see Helm below)
sts=$(kubectl get statefulset -n "$namespace" \
  -l "app.kubernetes.io/instance=$release,app.kubernetes.io/name=$app" \
  -o jsonpath='{.items[*].metadata.name}')
kubectl exec -n "$namespace" "$sts-0" -- ./debug/check-db.sh
```

- `check-db.sh` prints the row count of every table, `Alerts` included, then all accounts
  with their balances, then one price row per instrument: the row with the greatest `Id`.
  `Id` is a `UNIQUEIDENTIFIER`, whose order does not follow `Timestamp`, so that row is not
  necessarily the latest price. A sqlcmd client or login failure stops the script with
  sqlcmd's exit status before the later sections. Two `Alerts` outcomes each make it exit 1
  after the full report:
  - the table is missing: it prints
    `Table [dbo].[Alerts] is missing; sql-alerts.sql must be applied.`
  - the table exists but its count produced no row, because the count failed or the count
    batch did not complete: it prints on stderr
    `The [dbo].[Alerts] row count could not be produced; its count failed or the count batch did not complete.`
- `show-account.sh` is a legacy helper that cannot show a current account. It accepts only an
  all-digit account id, but `Accounts.Id` is a `UNIQUEIDENTIFIER`
  (`mssql/sql-scripts/sql-accounts.sql`): a GUID gets its usage message and exit status 1,
  and a digits-only id gets SQL Server `Operand type clash` errors and no rows. The accounts
  section of `check-db.sh` lists every account's id and balance.

PostgreSQL has no debug scripts; open a `psql` session instead:

```sh
docker compose -f compose.dev.yaml exec db sh -c 'psql -U postgres -d "$POSTGRES_DB"'
```

## Recreating the database

The `Alerts` table used by Portfolio Insights ships as `postgres/sql-scripts/13-alerts.sql`
and `mssql/sql-scripts/sql-alerts.sql`. The procedure below gets it, or any table added
later, into a database that was initialised before the script existed.

### Why existing databases are not upgraded automatically

- **PostgreSQL** runs `/docker-entrypoint-initdb.d` only when its data directory is empty.
  In Compose that directory is the anonymous volume the `postgres` base image declares.
  Compose carries it over when it restarts or recreates the `db` container (for example
  `make restart services=db` or `make redeploy services=db`), so the scripts never run again
  against that data.
- **MSSQL** reruns its whole list on every container start and does not stop on errors.
  The guarded `sql-alerts.sql` (`IF OBJECT_ID(N'dbo.Alerts', N'U') IS NULL`) would create a
  missing `Alerts` table, but the same run replays every seed script against the surviving
  data. The other `CREATE` statements and the inserts with fixed keys, such as the owner
  account, fail on what already exists, but every seed insert that takes generated ids
  (`NEWID()`) succeeds again: the preset accounts and the initial price of each instrument
  are added a second time, and `sql-ownedinstruments.sql` inserts a holding for each row of
  `Accounts CROSS JOIN Instruments`, so every rerun duplicates the seeded holdings.
  Restarting a persistent MSSQL database is therefore **not** a safe way to get the table.

### Compose

Neither Compose file declares a named database volume. For a fresh database, run the
sequence below from the repository root, on either dialect: `make build services=db`, a
check that the image ships the `Alerts` script, `make clean`
(`down --remove-orphans --volumes --rmi local`), then `make start`, each only once the step
before it has succeeded.

`make clean` removes the stack's containers and their volumes, anonymous ones included, so
`make start` initialises an empty database. **This deletes all of the stack's data**, with
one PostgreSQL exception below. The build step is required. `--rmi local` removes the
`easytrade-db-${DB_TYPE}` image only when this Compose project built it; an image of that
name built any other way, for example with `docker build` or under another Compose project
name, survives. `make start` runs `up` without `--build`, which reuses an image that is
already present, so an image built before a script existed would initialise the new
database without that table. When `make clean` removes the image the build has just made,
`make start` builds it again from the same scripts. The build and the check run before
anything is deleted: a failed build or check deletes nothing and leaves the old image and
data in place. `make start` runs only once `make clean` has succeeded.

Every step must act on one stack. The Makefile takes `DOCKER_COMPOSE_CMD` and
`COMPOSE_DEV_FILE` from the environment when they are set, and `COMPOSE_PROJECT_NAME` or a
`docker context use` in another shell changes what a bare `docker compose` addresses, so a
plain `make clean` can remove a project nothing inspected. The sequence therefore sets its
target once, at the top: it exports the current Docker context as `DOCKER_CONTEXT`, so every
`docker` and `make` call addresses one engine, and sets the Compose file `FILE` and the
project `NAME` (empty means the name Compose gives this checkout; set it for a stack started
with `-p`). Before it builds or deletes anything, it stops with `FAIL` unless
`docker compose ls -a` lists `NAME` with `ConfigFiles` equal to `cfg`, this checkout's
`FILE` alone; before it deletes anything, also unless the `db` container that `ps` returns
carries the `com.docker.compose.project` label `NAME`. Every step runs through `dc`
(`docker compose -p "$NAME" -f "$FILE"`) or `mk`
(`make DOCKER_COMPOSE_CMD="docker compose -p $NAME" COMPOSE_DEV_FILE="$FILE"`, whose
command-line values override the environment). Before `make clean` it prints the project,
the context, the `db` container and the extra volume it is about to remove.

Once the PostgreSQL `db` container has been recreated, the volume Compose carried over (see
[above](#why-existing-databases-are-not-upgraded-automatically)) is mounted by name, and
Docker does not delete a volume mounted by name when it removes the container. `make clean`
then leaves it behind as a dangling volume that still holds the database's data;
`make start` gets a new, empty volume regardless. The volume carries no Compose project
label, and other stacks on the same engine leave dangling volumes too, so after teardown
nothing ties a dangling volume to this stack. Before cleaning, take the name of the volume
mounted at PostgreSQL's data directory in the stack's one `db` container, and remove only
that volume, and only if it is the anonymous volume the image's `VOLUME` created: Docker
labels such a volume `com.docker.volume.anonymous`. A named or external volume that an
override file mounts there is never removed by the `docker volume rm` step; `down --volumes`
removes a named volume the Compose files declare and keeps an external one on purpose.
The sequence, safe on both dialects:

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

- If the volume cannot be attributed (no `db` container, no volume at the data directory, or
  a volume there without the `com.docker.volume.anonymous` label), `vol` stays empty and no
  volume is removed. Leave the other volumes alone: the new database still starts on a new,
  empty volume. More than one `db` container, or one without the project's label, stops the
  sequence with `FAIL` before anything is deleted.
- The MSSQL `db` container mounts no volume, so `vol` stays empty and nothing is removed.
- For a stack started with override files, or from another checkout, the `mk` steps cannot
  carry its file list: use explicit `docker compose` commands with the same `-p "$NAME"` and
  `-f` list, in the order the stack was started with, in every step. In the sequence, give
  `dc` that list (`docker compose -p "$NAME" -f compose.dev.yaml -f <override>`), set `cfg`
  to the files' absolute paths joined by commas in the same order, as `docker compose ls`
  prints them, and run `dc build db`, `dc down --remove-orphans --volumes --rmi local` and
  `dc up --detach --remove-orphans` in place of `mk build services=db`, `mk clean` and
  `mk start`. For another checkout, list that checkout's files.

With the runtime `compose.yaml`, run the same sequence with `FILE=compose.yaml`, `dc pull db`
in place of `mk build services=db`, `dc down --volumes` in place of `mk clean` and
`dc up -d` in place of `mk start`, with a `TAG` whose `db-${DB_TYPE}` image contains the
script. This deletes that stack's data too. The `pull` is required because `up` does not
pull an image that is already present locally, and it runs first, so a failed pull deletes
nothing and leaves the old image and data in place.

### Helm

Persistence is off by default (the commented `persistence` blocks of `db-mssql` and
`db-postgres` in `helm/easytrade/values.yaml`), so a new database pod starts empty and runs
the current scripts.

With persistence enabled, `helm uninstall` (or `make k8s-uninstall`) leaves the
StatefulSet's PersistentVolumeClaim in place. Delete it before reinstalling.
**This destroys the data stored in it.** The claim is `data-easytrade-db-mssql-0` only with
the default names; name overrides, a release name containing the subchart name and
truncation change it, so look it up first.

Do not reinstall with `make k8s-install`: it installs `HELM_RELEASE` into `HELM_NAMESPACE`
(both `easytrade` unless set on the `make` command line or in the environment) from the chart
defaults and passes none of your values.

From the repository root, set the kube context of the release's cluster, the release, its
namespace and the database's label. Every command below names that context, helm with
`--kube-context` and kubectl with `--context`, so both act on one cluster whatever
`HELM_KUBECONTEXT` or the current context say.

Helm also reads the `HELM_KUBE*` variables, such as `HELM_KUBEAPISERVER` and `HELM_KUBETOKEN`,
and applies them over the context's own server and credentials, while kubectl reads none of
them, so the block removes every `HELM_KUBE*` variable from the shell and both clients take the
server and credentials from the same kubeconfig context; keep `KUBECONFIG` unchanged in that
shell, which must be bash.

The block sets `verified` and lists the release's StatefulSets with their
`app.kubernetes.io/name` label in the last column only when no `HELM_KUBE*` variable is left,
`ctx` is exactly one of the kubeconfig's contexts, its cluster answers within 20 s and
`helm status` finds the release there:

```bash
ctx=my-cluster       # the release's kube context, exactly as `kubectl config get-contexts -o name` lists it
release=easytrade    # your release name
namespace=easytrade  # its namespace
app=db-mssql         # the database's app.kubernetes.io/name label: db-mssql or db-postgres by default
verified=
unset "${!HELM_KUBE@}"   # Helm's connection overrides; a readonly one stays and stops below
if [ -z "${!HELM_KUBE*}" ] && [ -n "$ctx" ] &&
  kubectl config get-contexts -o name | grep -xF -- "$ctx" > /dev/null &&
  kubectl --context "$ctx" --request-timeout 20s version > /dev/null &&
  helm --kube-context "$ctx" status "$release" -n "$namespace" > /dev/null; then
  verified="$ctx/$namespace/$release"
  kubectl --context "$ctx" get statefulset -n "$namespace" -l "app.kubernetes.io/instance=$release" -L app.kubernetes.io/name
else
  echo "stopped: a HELM_KUBE* variable is still set, $ctx is not a kubeconfig context, its cluster did not answer, or it has no release $release in $namespace" >&2
fi
```

The label is the subchart's name unless that subchart sets `nameOverride`; it is then the
override cut to 63 characters, with a trailing `-` removed (`custom-postgres-` gives
`custom-postgres`). If the database's label differs from `app`, set `app` to the value shown.
Then, in the same shell, identify the StatefulSet, the claim its pod mounts and the release's
own values:

```sh
sts=$(kubectl --context "$ctx" get statefulset -n "$namespace" \
  -l "app.kubernetes.io/instance=$release,app.kubernetes.io/name=$app" \
  -o jsonpath='{.items[*].metadata.name}')
pvc=$(kubectl --context "$ctx" get pod "$sts-0" -n "$namespace" \
  -o jsonpath='{.spec.volumes[?(@.name=="data")].persistentVolumeClaim.claimName}')
values=$(mktemp)   # new private file (mode 600) outside the checkout
helm --kube-context "$ctx" get values "$release" -n "$namespace" -o yaml > "$values"
printf 'context: %s\nstatefulset: %s\nclaim: %s\nvalues: %s\n' "$ctx" "$sts" "$pvc" "$values"
```

The values file keeps the release's dialect, persistence and image settings, so the
reinstall keeps them. It holds every value you set, passwords such as
`global.database.password` included, so delete it when you are done. The block below runs
nothing destructive unless no `HELM_KUBE*` variable has been set since the first block,
`verified` still names `ctx`, `namespace` and `release`, the lookup found exactly one
StatefulSet and one claim, that claim exists in `ctx`, and the values file is not empty. The
`HELM_KUBE*` check keeps helm's uninstall and reinstall in the cluster where kubectl deletes
the claim. In the same shell:

```bash
if [ -z "${!HELM_KUBE*}" ] && [ -n "$verified" ] && [ "$verified" = "$ctx/$namespace/$release" ] &&
  [ "$(echo "$sts" | wc -w)" -eq 1 ] && [ "$(echo "$pvc" | wc -w)" -eq 1 ] && [ -s "$values" ] &&
  kubectl --context "$ctx" get pvc "$pvc" -n "$namespace" > /dev/null; then
  helm --kube-context "$ctx" uninstall "$release" -n "$namespace" &&
    kubectl --context "$ctx" delete pvc "$pvc" -n "$namespace" &&   # destroys the data
    helm --kube-context "$ctx" upgrade --install "$release" ./helm/easytrade -n "$namespace" -f "$values" &&
    rm -f "$values"
else
  echo "stopped: expected no HELM_KUBE* variable, a verified context, one StatefulSet, one existing claim and a non-empty $values" >&2
fi
```

Each step runs only when the one before it succeeded. After a failure the remaining steps do
not run and the values file stays at the printed path for a retry; only a successful
reinstall removes it.

The database image's tag is `db-mssql.image.tag` or `db-postgres.image.tag` where the values
set it, which takes precedence, and `global.image.tag` otherwise. It must name a database
image that contains the script; where it does not, set that key to a newer tag on the
`helm upgrade` line, for example with `--set global.image.tag=` followed by the tag.
[`helm/easytrade/README.md`](../../helm/easytrade/README.md) covers the persistence values
and applies the script inside a running pod.

### Keeping existing data

Back up the database first (for example with `pg_dump`, or `BACKUP DATABASE` through
`sqlcmd`), then apply the dialect's script once by hand:

| Dialect    | Command                                                                           |
| ---------- | --------------------------------------------------------------------------------- |
| PostgreSQL | `psql -v ON_ERROR_STOP=1 -U postgres -d "$POSTGRES_DB" -f 13-alerts.sql`          |
| MSSQL      | `SQLCMDPASSWORD="$SA_PASSWORD" sqlcmd -S localhost -U sa -b -I -i sql-alerts.sql` |

`POSTGRES_DB` is the database the PostgreSQL container was configured with: `DB_NAME` in
Compose and `global.database.name` in Helm, `TradeManagement` by default. Run the PostgreSQL
command in a shell inside the container, as below, so that it reads the container's own value.
The MSSQL scripts always use `TradeManagement`: `create-database.sql` creates it and every
script starts with `USE [TradeManagement]`, so the MSSQL commands need no database option.

On the Compose dev stack, from the repository root:

```sh
# PostgreSQL: pipe the script from the checkout into the container's configured database
docker compose -f compose.dev.yaml exec -T db \
  sh -c 'psql -v ON_ERROR_STOP=1 -U postgres -d "$POSTGRES_DB"' \
  < src/db/postgres/sql-scripts/13-alerts.sql

# MSSQL: copy the script in, then run it with the container's own SA_PASSWORD
docker compose -f compose.dev.yaml cp src/db/mssql/sql-scripts/sql-alerts.sql db:/tmp/sql-alerts.sql
docker compose -f compose.dev.yaml exec db \
  bash -c 'SQLCMDPASSWORD="$SA_PASSWORD" /opt/mssql-tools/bin/sqlcmd -S localhost -U sa -b -I -i /tmp/sql-alerts.sql'
```

Both scripts are guarded, so a second run changes nothing.

### Verify

- **MSSQL:** `./debug/check-db.sh` lists an `Alerts` row and exits 0. `Setup done` in the
  `db` log is not proof of success; on a fresh database the log
  (`docker compose -f compose.dev.yaml logs db`) must show no `Msg <n>, Level 11` or higher
  line.
- **PostgreSQL:** `\d "Alerts"` in `psql` shows the table with `PK_Alerts`, both foreign keys
  (`FK_Alerts_Accounts`, `FK_Alerts_Instruments`) and `IX_Alerts_AccountId`:

  ```sh
  docker compose -f compose.dev.yaml exec db \
    sh -c 'psql -U postgres -d "$POSTGRES_DB" -c "$1"' sh '\d "Alerts"'
  ```

- **Every target:** the full fresh-database check of each Compose and Helm target, with the
  typed catalog, the seed and the runtime path, is in
  [Verifying a stack](../../README.md#verifying-a-stack).

## Portfolio Insights

Endpoints, the `portfolio-insights-enabled` flag, its environment variables and the demo walkthrough: see [Portfolio insights (demo feature)](../../README.md#portfolio-insights-demo-feature).
