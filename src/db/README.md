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

Neither Compose file declares a named database volume. For a fresh database, from the
repository root (on PostgreSQL, run the full sequence further below instead, which also
removes a data volume left behind by a recreated `db` container):

```sh
# Rebuild the db image from the current scripts before anything is deleted; each step runs
# only once the one before it has succeeded
make build services=db &&
  make clean &&          # down --remove-orphans --volumes --rmi local
  make start
```

`make clean` removes the stack's containers and their volumes, anonymous ones included, so
`make start` initialises an empty database. **This deletes all of the stack's data**, with
one PostgreSQL exception below. The build step is required. `--rmi local` removes the
`easytrade-db-${DB_TYPE}` image only when this Compose project built it; an image of that
name built any other way, for example with `docker build` or under another Compose project
name, survives. `make start` runs `up` without `--build`, which reuses an image that is
already present, so an image built before a script existed would initialise the new
database without that table. When `make clean` removes the image the build has just made,
`make start` builds it again from the same scripts. The build runs before anything is
deleted, and `&&` runs `make clean` only once `make build services=db` has succeeded: a
failed build deletes nothing and leaves the old image and data in place. `make start` runs
only once `make clean` has succeeded.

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
This sequence replaces the one above and is safe on both dialects:

```sh
# Rebuild the db image first; nothing is deleted unless the rebuild succeeds
if make build services=db; then
  # Before teardown: the volume at /var/lib/postgresql/data of the one db container
  cid=$(docker compose -f compose.dev.yaml ps -aq db)
  vol=
  if [ "$(echo "$cid" | wc -w)" -eq 1 ]; then
    vol=$(docker inspect --format \
      '{{range .Mounts}}{{if and (eq .Type "volume") (eq .Destination "/var/lib/postgresql/data")}}{{.Name}}{{end}}{{end}}' \
      "$cid")
  fi
  # Keep vol only if it is the anonymous volume the image created, never a named or external one
  if [ -n "$vol" ] && [ "$(docker volume ls -q --filter label=com.docker.volume.anonymous \
      --filter "name=$vol")" != "$vol" ]; then
    vol=
  fi
  echo "db volume to remove: ${vol:-none}"
  # Start only after a successful clean
  if make clean; then
    if [ -n "$vol" ]; then
      docker volume rm "$vol"   # "no such volume" means make clean already removed it
    fi
    make start
  else
    echo "make clean failed; not starting" >&2
  fi
else
  echo "db image build failed; nothing was deleted" >&2
fi
```

- If the volume cannot be attributed (no `db` container, more than one, no volume at the
  data directory, or a volume there without the `com.docker.volume.anonymous` label), `vol`
  stays empty and no volume is removed. Leave the other volumes alone: the new database
  still starts on a new, empty volume.
- The MSSQL `db` container mounts no volume, so `vol` stays empty and nothing is removed.
- `ps` must see the same Compose files and project as the stack. `make` uses
  `compose.dev.yaml` under its default project name; for a stack started with override
  files or `-p`, pass the same options to `ps` and run `build db`, then
  `down --remove-orphans --volumes`, then `up -d`, with them in place of the `make`
  targets, each only once the step before it has succeeded.

With the runtime `compose.yaml`, run the same sequence with `-f compose.yaml` in the `ps`
command, `docker compose -f compose.yaml pull db` in place of the build,
`docker compose -f compose.yaml down --volumes` in place of `make clean` and
`docker compose -f compose.yaml up -d` in place of `make start`, with a `TAG` whose
`db-${DB_TYPE}` image contains the script. This deletes that stack's data too. The `pull`
is required because `up` does not pull an image that is already present locally, and it
runs first, so a failed pull deletes nothing and leaves the old image and data in place.

### Helm

Persistence is off by default (the commented `persistence` blocks of `db-mssql` and
`db-postgres` in `helm/easytrade/values.yaml`), so a new database pod starts empty and runs
the current scripts.

With persistence enabled, `helm uninstall` (or `make k8s-uninstall`) leaves the
StatefulSet's PersistentVolumeClaim in place. Delete it before reinstalling.
**This destroys the data stored in it.** The claim is `data-easytrade-db-mssql-0` only with
the default names; name overrides, a release name containing the subchart name and
truncation change it, so look it up first. Do not reinstall with `make k8s-install`: it
installs `HELM_RELEASE` into `HELM_NAMESPACE` (both `easytrade` unless set on the `make`
command line or in the environment) from the chart defaults and passes none of your values.
From the repository root, set the release, its namespace and the database's label, and list
the release's StatefulSets with their `app.kubernetes.io/name` label in the last column:

```sh
release=easytrade    # your release name
namespace=easytrade  # its namespace
app=db-mssql         # the database's app.kubernetes.io/name label: db-mssql or db-postgres by default
kubectl get statefulset -n "$namespace" -l "app.kubernetes.io/instance=$release" -L app.kubernetes.io/name
```

The label is the subchart's name unless that subchart sets `nameOverride`; it is then the
override cut to 63 characters, with a trailing `-` removed (`custom-postgres-` gives
`custom-postgres`). If the database's label differs from `app`, set `app` to the value shown.
Then, in the same shell, identify the StatefulSet, the claim its pod mounts and the release's
own values:

```sh
sts=$(kubectl get statefulset -n "$namespace" \
  -l "app.kubernetes.io/instance=$release,app.kubernetes.io/name=$app" \
  -o jsonpath='{.items[*].metadata.name}')
pvc=$(kubectl get pod "$sts-0" -n "$namespace" \
  -o jsonpath='{.spec.volumes[?(@.name=="data")].persistentVolumeClaim.claimName}')
values=$(mktemp)   # new private file (mode 600) outside the checkout
helm get values "$release" -n "$namespace" -o yaml > "$values"
printf 'statefulset: %s\nclaim: %s\nvalues: %s\n' "$sts" "$pvc" "$values"
```

The values file keeps the release's dialect, persistence and image settings, so the
reinstall keeps them. It holds every value you set, passwords such as
`global.database.password` included, so delete it when you are done. The block below runs
nothing destructive unless the lookup found exactly one StatefulSet and one claim and the
values file is not empty. In the same shell:

```sh
if [ "$(echo "$sts" | wc -w)" -eq 1 ] && [ "$(echo "$pvc" | wc -w)" -eq 1 ] && [ -s "$values" ]; then
  helm uninstall "$release" -n "$namespace" &&
    kubectl delete pvc "$pvc" -n "$namespace" &&   # destroys the data
    helm upgrade --install "$release" ./helm/easytrade -n "$namespace" -f "$values" &&
    rm -f "$values"
else
  echo "stopped: expected one StatefulSet, one claim and a non-empty $values" >&2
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

| Dialect    | Command                                                                  |
| ---------- | ------------------------------------------------------------------------ |
| PostgreSQL | `psql -v ON_ERROR_STOP=1 -U postgres -d "$POSTGRES_DB" -f 13-alerts.sql` |
| MSSQL      | `sqlcmd -S localhost -U sa -P "$SA_PASSWORD" -b -I -i sql-alerts.sql`    |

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
  bash -c '/opt/mssql-tools/bin/sqlcmd -S localhost -U sa -P "$SA_PASSWORD" -b -I -i /tmp/sql-alerts.sql'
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
