# Data layer

Every EasyTrade service shares one logical database, and exactly one service is allowed
to open a connection to it: **`db-adapter`**. Everything else goes through gRPC.

```mermaid
flowchart LR
    b[broker-service<br/>.NET] --> A
    u[user-service<br/>Go] --> A
    p[pricing-service<br/>Go] --> A
    o[offerservice<br/>Node] --> A
    c[credit-card-order-service<br/>Java] --> A
    bg[background-service<br/>Go] --> A
    A["db-adapter<br/>gRPC :50051"] --> D[("db<br/>MSSQL or Postgres")]
```

## What the adapter owns

SQL dialect, connection retry, UUID handling, and identifier quoting all live in this
one Go service. Every other service gets the same stack-independent gRPC contract
regardless of which backend is running.

The adapter also owns the `AlertService` gRPC service and the `Alerts` table behind the
Portfolio Insights alerts. The contract is `src/proto/alert_service.proto` (package
`easytrade.dbadapter.alert`), and its consumer is broker-service. Its RPCs are
`CreateAlert`, `ListAlerts`, `GetAlert`, `UpdateAlertEnabled`, `DeleteAlert`,
`TriggerAlert` and `AcknowledgeAlert`. Table and column names are identical on both
dialects. Decimals (`Threshold`, `TriggerValue`) cross gRPC as strings, never as
`double`. The adapter stamps `CreatedAt` and `TriggeredAt` from its own UTC clock, and no
request carries a timestamp.

`TriggerAlert` is the only writer of a non-null `TriggeredAt`. It is one statement, run
by the same GORM code on PostgreSQL and SQL Server, with every value bound as a
parameter, booleans included:

```sql
UPDATE "Alerts" SET "TriggeredAt" = ?, "TriggerValue" = ?, "Acknowledged" = ?
WHERE "Id" = ? AND "ArmingRevision" = ? AND "Enabled" = ? AND "TriggeredAt" IS NULL
```

One affected row means the alert triggered (`triggered = true`). Zero rows is not an
error: another evaluator won, or the alert was disabled, deleted or re-armed meanwhile.
Re-arming (`PATCH {"enabled": true}` → `UpdateAlertEnabled`) clears `TriggeredAt`,
`TriggerValue` and `Acknowledged` and increments `ArmingRevision` in one statement, so an
evaluator still holding the old revision cannot trigger. A successful trigger records
exactly one notification, and each arming therefore produces at most one, even with
concurrent evaluators: under READ COMMITTED, a second statement waits for the first's
row lock, re-checks the predicate and affects zero rows, on PostgreSQL and on SQL Server.
An arming whose threshold is never crossed produces none: the broker calls `TriggerAlert`
only for a crossed alert.

### Recreating the database for alerts

A fresh database gets the `Alerts` table from its init scripts. No init script upgrades an
existing database safely, so it needs one of the procedures below.

- **Fresh databases:** PostgreSQL runs `src/db/postgres/sql-scripts/13-alerts.sql`, which
  sorts after `12-creditcards.sql`. MSSQL's `run-initialization.sh` runs
  `src/db/mssql/sql-scripts/sql-alerts.sql` last, after `sql-creditcards.sql`.
- **Existing databases:** PostgreSQL runs `/docker-entrypoint-initdb.d` only when its
  data directory is empty, so it never reruns the scripts against existing data. MSSQL
  reruns its whole script list on every start without stopping on errors. The guarded
  `sql-alerts.sql` would create a missing table, but the same run replays the seeds against
  the surviving data: the fixed-key inserts, such as the owner account, fail as key
  violations, while the inserts with generated ids add the preset accounts and the seeded
  holdings again. Restarting a persistent MSSQL database is therefore **not** a safe way to
  get the table.
- **Compose:** run `make build services=db`, then `make clean`, which runs `down --volumes`
  and so removes the database's anonymous volume, then `make start`, each only once the
  step before it has succeeded. **This deletes the stack's data**, but only after the
  rebuild has succeeded: a failed rebuild deletes nothing and leaves the old image and data
  in place. The build is required: `make clean` does not reliably remove the custom-tagged
  `easytrade-db-${DB_TYPE}` image, and `make start` (`up` without `--build`) reuses it, so
  an image built before `Alerts` existed would leave it out. Once the PostgreSQL `db`
  container has been recreated (for example by `make restart services=db`), its data
  volume is mounted by name and survives `make clean` as a dangling volume that nothing
  ties to this stack. Take its name from the one `db` container before teardown and
  remove only that volume, and only if Docker labelled it `com.docker.volume.anonymous` as
  the image's own data volume: a named or external volume that an override file mounts
  there is never removed. If it cannot be attributed, leave volumes alone, as the new
  database starts on a new volume anyway. On MSSQL `vol` stays empty. See
  [`src/db/README.md`](https://github.com/Dynatrace/easytrade/blob/main/src/db/README.md#compose):

  ```sh
  # Rebuild the db image first; nothing is deleted unless the rebuild succeeds
  if make build services=db; then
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
    # Start only after a successful clean
    if make clean; then
      if [ -n "$vol" ]; then docker volume rm "$vol"; fi
      make start
    else
      echo "make clean failed; not starting" >&2
    fi
  else
    echo "db image build failed; nothing was deleted" >&2
  fi
  ```

- **Helm:** persistence is off by default, so a new database pod starts empty. With
  persistence enabled, `helm uninstall` keeps the StatefulSet's PVC; delete that PVC
  explicitly, which destroys its data.
- **Keeping data:** back up first, then apply the dialect's script once by hand:
  `sqlcmd -I -i sql-alerts.sql` (MSSQL) or `psql -f 13-alerts.sql` (PostgreSQL). Both
  scripts are guarded (`IF OBJECT_ID(N'dbo.Alerts', N'U') IS NULL` /
  `CREATE TABLE IF NOT EXISTS`), so applying one again is harmless.

See [Portfolio insights (demo feature)](https://github.com/Dynatrace/easytrade/blob/main/README.md#portfolio-insights-demo-feature) for the endpoints, flag, variables and walkthrough.

## Pluggable backends

`DB_TYPE` selects which backend `db-adapter` instantiates. Two ship today:

| `DB_TYPE` | Port | Schema + seed |
|---|---|---|
| `postgres` | 5432 | `src/db/postgres/` |
| `mssql` | 1433 | `src/db/mssql/` |

Any other database that GORM has a driver for can be added without touching any other
service — the rest of the stack only ever sees the gRPC contract.
